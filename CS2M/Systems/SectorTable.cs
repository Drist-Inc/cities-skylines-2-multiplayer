using System;
using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Networking;

namespace CS2M.Systems
{
    // One workspace per live registry. Reuse 1 KiB pages between 5-second samples.
    // Zero denotes an absent ID, including after a deletion.
    internal sealed class SectorTable
    {
        internal const int Width = 128;
        internal const int Window = 1024;
        internal const int Limit = 128;
        private sealed class Page
        {
            internal readonly ulong[] Entries = new ulong[Width];
            internal ulong Digest;
            // Staged separately so registering or removing a tree does not
            // mutate the last published sample while a peer is reading it.
            internal ulong[] Trees;
            internal ulong TreeDigest;
            internal int TreeCount;
            internal bool Dirty;
        }
        private readonly Dictionary<ulong, Page> _pages = new();
        private Page _last;
        private ulong _lastPage;
        internal ulong MaxPage { get; private set; }
        internal ulong WorldHash { get; private set; }
        internal long Revision { get; private set; } = -1;
        internal long Sample { get; private set; }
        internal void Begin()
        {
            MaxPage = 0;
            foreach (var pair in _pages)
            {
                var page = pair.Value;
                if (page.TreeCount != 0) MaxPage = Math.Max(pair.Key, MaxPage);
                if (!page.Dirty) continue;
                if (page.TreeCount == 0) Array.Clear(page.Entries, 0, Width);
                else Array.Copy(page.Trees, page.Entries, Width);
                page.Digest = page.TreeDigest;
                page.Dirty = false;
            }
            Revision = -1;
        }

        internal void Reset()
        {
            _pages.Clear();
            _last = null;
            MaxPage = WorldHash = 0;
            Revision = -1;
        }

        internal void Finish(long revision, ulong hash)
        {
            WorldHash = hash;
            Revision = revision;
            ++Sample;
        }

        private Page FindPage(ulong id)
        {
            if (id == 0) throw new ArgumentOutOfRangeException(nameof(id));
            ulong index = (id - 1) / Width;
            if (_last == null || _lastPage != index)
            {
                if (!_pages.TryGetValue(index, out _last)) _pages[index] = _last = new Page();
                _lastPage = index;
            }
            return _last;
        }

        internal ulong StageTree(ulong id, ulong value)
        {
            var page = FindPage(id);
            int offset = (int)((id - 1) % Width);
            page.Trees ??= new ulong[Width];
            ulong old = page.Trees[offset];
            if (value == old) return old;
            if (old == 0) ++page.TreeCount;
            else if (value == 0) --page.TreeCount;
            page.TreeDigest ^= old ^ value;
            page.Trees[offset] = value;
            page.Dirty = true;
            return old;
        }

        internal void Put(ulong id, ulong fingerprint)
        {
            var page = FindPage(id);
            MaxPage = Math.Max(_lastPage, MaxPage);
            int offset = (int)((id - 1) % Width);
            // Fingerprints include the stable ID, so swapping two bindings changes this digest.
            if (fingerprint == 0) fingerprint = 1;
            page.Digest ^= page.Entries[offset] ^ fingerprint;
            page.Entries[offset] = fingerprint;
            page.Dirty = true;
        }

        internal ulong Digest(ulong page) => _pages.TryGetValue(page, out var item) ? item.Digest : 0;
        internal ulong[] Values(ulong page) => _pages.TryGetValue(page, out var item)
            ? (ulong[])item.Entries.Clone() : new ulong[Width];

        // The client walks non-overlapping windows from the lowest ID upwards.
        internal ulong[] Summaries(ulong start)
        {
            var result = new ulong[Window];
            for (int i = 0; i < Window; i++) result[i] = Digest(start + (ulong)i);
            return result;
        }

        internal static ulong Id(ulong page, int offset) => checked(page * Width + (ulong)offset + 1);

        // A page XOR on its own cannot prove that the reply lists every difference.
        // Rebuild both world hashes from the local snapshot, substituting only the
        // independently verified rows. Run this only on a candidate for tolerance.
        internal bool Explains(long revision, int count, ulong hostHash,
            IReadOnlyList<SectorRecord> local, IReadOnlyList<SectorRecord> host, bool complete)
        {
            if (!complete || revision < 0 || Revision != revision || WorldHash == hostHash ||
                local == null || host == null || host.Count == 0 || local.Count != host.Count ||
                host.Count > Limit || host.Count > count || !SectorPlan.CanSurvey(MaxPage, MaxPage)) return false;
            ulong previous = 0, deltaXor = 0, deltaSum = 0;
            for (int i = 0; i < host.Count; i++)
            {
                var a = local[i];
                var b = host[i];
                if (SectorPrecision.Classify(a, b) != SectorPrecision.Rounding || a.Id <= previous ||
                    !_pages.TryGetValue((a.Id - 1) / Width, out var page) ||
                    page.Entries[(a.Id - 1) % Width] != a.Fingerprint) return false;
                previous = a.Id;
                deltaXor ^= a.Fingerprint ^ b.Fingerprint;
                deltaSum = unchecked(deltaSum + b.Fingerprint - a.Fingerprint);
            }
            int seen = 0;
            ulong xor = 0, sum = 0;
            foreach (var page in _pages.Values)
            foreach (ulong value in page.Entries)
            {
                if (value == 0) continue;
                ++seen;
                xor ^= value;
                sum = unchecked(sum + value);
            }
            return seen == count && SectorPrecision.World(xor, sum, count) == WorldHash &&
                SectorPrecision.World(xor ^ deltaXor, unchecked(sum + deltaSum), count) == hostHash;
        }
    }

    public sealed class SectorRecord
    {
        public ulong Id { get; set; }
        public ulong Fingerprint { get; set; }
        public ulong ContentDigest { get; set; }
        public string Key { get; set; }
        public string Detail { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        // Only present on a detailed sector response. Never use entity indices.
        public ulong[] Links { get; set; }
        public float[] Curve { get; set; }
        public float[] Rotation { get; set; }

        internal bool CanBind => Fingerprint != 0 && !string.IsNullOrEmpty(Key) && !string.IsNullOrEmpty(Detail);
    }

    internal static class SectorPrecision
    {
        internal const string Rounding = "position-rounding";
        private const string TreeKind = "64";
        internal const int MaxLinks = 3 * 32;
        private const double MaxDistance = 0.02; // 2 cm in 3D, including vertical displacement
        private static readonly char[] Separator = { '|' };

        internal static ulong Mix(ulong x)
        {
            unchecked
            {
                x += 0x9E3779B97F4A7C15UL;
                x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
                x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
                return x ^ (x >> 31);
            }
        }

        internal static ulong World(ulong xor, ulong sum, int count) => Mix(xor ^ Mix(sum ^ (ulong)count));

        internal static ulong PrefabHash(string prefab)
        {
            ulong h = 14695981039346656037UL;
            foreach (char ch in prefab) h = unchecked((h ^ ch) * 1099511628211UL);
            return h;
        }

        // Terrain can change Y after a save or a landscaping operation. Growth
        // and age are simulated locally. Mix the ID with the placement before
        // accumulating a page so swapping two IDs changes even its XOR.
        internal static ulong TreeFingerprint(ulong id, ulong prefab, float x, float z)
        {
            ulong h = Mix(Mix(id) ^ prefab);
            h = Mix(h ^ unchecked((ulong)(long)Math.Round(x * 10f)));
            h = Mix(h ^ unchecked((ulong)(long)Math.Round(z * 10f)));
            return h == 0 ? 1UL : h;
        }

        internal static ulong WithContent(ulong fingerprint, ulong digest) =>
            digest == 0 ? fingerprint : Mix(fingerprint ^ digest);

        // Mirror the registry's decimetre hash from the evidence in each row.
        // A familiar prefab and a near position alone never explain an arbitrary hash.
        internal static ulong Fingerprint(SectorRecord row, string prefab)
        {
            ulong h = Mix(Mix(row.Id) ^ PrefabHash(prefab));
            void Add(float value) => h = Mix(h ^ unchecked((ulong)(long)Math.Round(value * 10f)));
            Add(row.X);
            Add(row.Y);
            Add(row.Z);
            if (row.Curve != null)
            {
                h = Mix(Mix(h ^ row.Links[0]) ^ row.Links[1]);
                foreach (float coordinate in row.Curve) Add(coordinate);
            }
            return WithContent(h, row.ContentDigest);
        }

        private static bool ValidKey(SectorRecord row, string[] key)
        {
            if (key.Length != 7 || key[6].IndexOf(':') <= 0 || key[6].EndsWith(":", StringComparison.Ordinal) ||
                !(Math.Abs(row.X) < 100000 && Math.Abs(row.Y) < 100000 && Math.Abs(row.Z) < 100000)) return false;
            return row.Key == ToolBindingMatcher.PositionKey($"{key[4]}|{key[5]}|{key[6]}",
                (int)Math.Round(row.X * 100f), (int)Math.Round(row.Y * 100f), (int)Math.Round(row.Z * 100f));
        }

        // Keep the original creation key on the wire for missing action
        // verification. Ignore terrain height only when matching a permutation.
        internal static string BindingKey(SectorRecord row)
        {
            string[] key = row.Key.Split(Separator, 7);
            if (key.Length != 7 || key[4] != TreeKind || !ValidKey(row, key)) return row.Key;
            return ToolBindingMatcher.PositionKey($"{key[4]}|{key[5]}|{key[6]}",
                (int)Math.Round(row.X * 100f), 0, (int)Math.Round(row.Z * 100f));
        }

        // Check the actual candidate, including its road owner and endpoints,
        // before swapping tree bindings. The IDs differ during a permutation.
        internal static bool MatchesTreeBinding(SectorRecord local, SectorRecord host)
        {
            if (!local.CanBind || !host.CanBind || BindingKey(local) != BindingKey(host) || local.Detail != host.Detail ||
                local.Links == null || host.Links == null || local.Links.Length != host.Links.Length ||
                local.Curve != null || host.Curve != null) return false;
            for (int i = 0; i < local.Links.Length; ++i)
                if (local.Links[i] == 0 || local.Links[i] != host.Links[i]) return false;
            string[] key = local.Key.Split(Separator, 7);
            if (!ValidKey(local, key) || !ValidKey(host, key) || key[4] != TreeKind ||
                !key[5].StartsWith("t", StringComparison.Ordinal)) return false;
            ulong prefab = PrefabHash(key[6]);
            return TreeFingerprint(local.Id, prefab, local.X, local.Z) == local.Fingerprint &&
                TreeFingerprint(host.Id, prefab, host.X, host.Z) == host.Fingerprint;
        }

        private static double Distance(double x, double y, double z) => Math.Sqrt(x * x + y * y + z * z);

        internal static double CurveDelta(float[] a, float[] b)
        {
            if (a == null && b == null) return 0;
            if (a?.Length != 12 || b?.Length != 12) return double.PositiveInfinity;
            double max = 0;
            for (int i = 0; i < 12; i += 3)
                max = Math.Max(max, Distance(a[i] - b[i], a[i + 1] - b[i + 1], a[i + 2] - b[i + 2]));
            return max;
        }

        internal static string Classify(SectorRecord a, SectorRecord b)
        {
            if (a == null || b == null || a.Id == 0 || a.Id != b.Id) return "invalid-id";
            if (a.Fingerprint == 0) return "missing-local";
            if (b.Fingerprint == 0) return "missing-host";
            if (a.Fingerprint == b.Fingerprint) return "unchanged";
            if (a.ContentDigest != b.ContentDigest) return "content";
            if (!a.CanBind || !b.CanBind) return "missing-identity";
            string[] left = a.Key.Split(Separator, 7), right = b.Key.Split(Separator, 7);
            if (!ValidKey(a, left) || !ValidKey(b, right)) return "invalid-key";
            if (left[4] != right[4]) return "kind";
            if (left[6] != right[6]) return "prefab";
            if (left[5] != right[5]) return "shape";
            if (a.Detail != b.Detail) return "context";
            if (a.Links == null || b.Links == null || a.Links.Length > MaxLinks ||
                a.Links.Length != b.Links.Length) return "unverified-links";
            for (int i = 0; i < a.Links.Length; i++)
                if (a.Links[i] == 0 || a.Links[i] != b.Links[i]) return "bindings";
            if (left[4] == TreeKind)
            {
                if (!left[5].StartsWith("t", StringComparison.Ordinal) || a.Curve != null || b.Curve != null)
                    return "unsupported-shape";
                if (!(Distance(a.X - b.X, 0, a.Z - b.Z) <= MaxDistance)) return "position";
                ulong prefab = PrefabHash(left[6]);
                return TreeFingerprint(a.Id, prefab, a.X, a.Z) == a.Fingerprint &&
                    TreeFingerprint(b.Id, prefab, b.X, b.Z) == b.Fingerprint ? Rounding : "unexplained-hash";
            }
            if (left[4] == "2")
            {
                if (!left[5].StartsWith("e", StringComparison.Ordinal) || a.Links.Length != 2 ||
                    a.Links[0] == a.Links[1] || a.Curve?.Length != 12 || b.Curve?.Length != 12)
                    return "unverified-edge";
                for (int i = 0; i < 12; i++)
                    if (!(Math.Abs(a.Curve[i]) < 100000 && Math.Abs(b.Curve[i]) < 100000)) return "invalid-curve";
                if (!(CurveDelta(a.Curve, b.Curve) <= MaxDistance)) return "curve";
            }
            else
            {
                if (a.Curve != null || b.Curve != null) return "unexpected-curve";
                if (left[4] == "1")
                {
                    if (left[5].Length != 0 || a.Links.Length == 0 || a.Links.Length % 3 != 0)
                        return "unverified-node";
                }
                else
                {
                    // Blocks carry size and direction, static objects and buildings a rotation.
                    string shape = left[4] switch { "8" => "z", "0" or "4" => "t", _ => null };
                    if (shape == null || !left[5].StartsWith(shape, StringComparison.Ordinal)) return "unsupported-shape";
                }
            }
            if (!(Distance(a.X - b.X, a.Y - b.Y, a.Z - b.Z) <= MaxDistance)) return "position";
            return Fingerprint(a, left[6]) == a.Fingerprint && Fingerprint(b, right[6]) == b.Fingerprint
                ? Rounding : "unexplained-hash";
        }
    }

    // Two full surveys from different world samples are required. No result
    // survives a new registry, revision, object count or either checksum changing.
    internal sealed class SectorAgreement
    {
        private SectorTable _table;
        private long _revision, _firstSample;
        private ulong _localHash, _hostHash;
        private int _count;
        private bool _confirmed;
        internal bool Confirmed => _confirmed && _table.Revision == _revision && _table.WorldHash == _localHash;

        internal bool ConfirmBindings(ConstructionReceiver stream) =>
            Confirmed && stream.ConfirmCompleteBindings(_revision);

        internal void Reset()
        {
            _table = null;
            _confirmed = false;
        }

        internal bool Current(SectorTable table, long revision, int count, ulong hostHash)
        {
            if (table == null || _table != table || table.Revision != revision || revision != _revision ||
                table.WorldHash != _localHash || hostHash != _hostHash || count != _count) Reset();
            return Confirmed;
        }

        internal bool Verify(SectorTable table, long revision, int count, ulong hostHash,
            IReadOnlyList<SectorRecord> local, IReadOnlyList<SectorRecord> host, bool complete)
        {
            Current(table, revision, count, hostHash);
            if (table == null || !table.Explains(revision, count, hostHash, local, host, complete))
            {
                Reset();
                return false;
            }
            if (_table == null)
            {
                _table = table;
                _firstSample = table.Sample;
                _revision = revision;
                _localHash = table.WorldHash;
                _hostHash = hostHash;
                _count = count;
            }
            _confirmed = table.Sample != _firstSample;
            return true;
        }
    }

    public sealed class SectorCommand : CommandBase
    {
        public uint Survey { get; set; }
        public long Revision { get; set; }
        public ulong WorldHash { get; set; }
        public ulong Page { get; set; }
        public ulong MaxPage { get; set; }
        public bool Summary { get; set; }
        public bool Reply { get; set; }
        public ulong[] Values { get; set; }
        public List<SectorRecord> Rows { get; set; }
    }

    internal static class SectorPlan
    {
        // An atomic permutation of a complete set only. No overwrite of a third
        // binding and no guessing the identity of a deleted or overlapping entity.
        internal static int[] Match(IReadOnlyList<SectorRecord> local, IReadOnlyList<SectorRecord> host)
        {
            if (local == null || host == null || local.Count != host.Count ||
                local.Count < 2 || local.Count > SectorTable.Limit) return null;
            var index = new Dictionary<(string, string), int>();
            var ids = new HashSet<ulong>();
            for (int i = 0; i < local.Count; i++)
            {
                var a = local[i];
                var b = host[i];
                if (a == null || b == null || !a.CanBind || !b.CanBind || a.Id == 0 ||
                    a.Id != b.Id || !ids.Add(a.Id)) return null;
                var key = (SectorPrecision.BindingKey(a), a.Detail);
                if (index.ContainsKey(key)) return null;
                index.Add(key, i);
            }
            int[] map = new int[host.Count];
            for (int i = 0; i < host.Count; i++)
            {
                var key = (SectorPrecision.BindingKey(host[i]), host[i].Detail);
                if (!index.TryGetValue(key, out int source) || source == i ||
                    local[source].ContentDigest != host[i].ContentDigest) return null;
                index.Remove(key);
                map[i] = source;
            }
            return map;
        }

        internal const ulong LastPage = ulong.MaxValue / SectorTable.Width - 1;
        // An incomplete survey must never authorize a repair.
        internal static bool CanSurvey(ulong localMax, ulong hostMax) =>
            Math.Max(localMax, hostMax) < 128UL * SectorTable.Window;

        internal static bool ValidatePage(SectorCommand command, ulong[] local, ulong digest, ulong expected)
        {
            if (command == null || !command.Reply || command.Summary || command.Values != null ||
                command.Rows == null || command.Rows.Count == 0 || command.Rows.Count > SectorTable.Width ||
                local?.Length != SectorTable.Width || command.Page > LastPage) return false;
            ulong previous = 0;
            foreach (var row in command.Rows)
            {
                if (row == null || row.Id <= previous || (row.Id - 1) / SectorTable.Width != command.Page ||
                    row.Key?.Length > 1024 || row.Detail?.Length > 128 ||
                    row.Links?.Length > SectorPrecision.MaxLinks || row.Curve != null && row.Curve.Length != 12 ||
                    row.Rotation != null && (row.Curve != null || !ChildPose.ValidRotation(row.Rotation)) ||
                    !(Math.Abs(row.X) < 100000 && Math.Abs(row.Y) < 100000 && Math.Abs(row.Z) < 100000)) return false;
                if (row.Curve != null)
                    foreach (float coordinate in row.Curve)
                        if (!(Math.Abs(coordinate) < 100000)) return false;
                previous = row.Id;
                ulong before = local[(row.Id - 1) % SectorTable.Width];
                if (before == row.Fingerprint) return false;
                digest ^= before ^ row.Fingerprint;
            }
            return digest == expected;
        }

        internal static bool IsRequest(SectorCommand cmd, long revision, ulong worldHash) =>
            cmd != null && !cmd.Reply && cmd.Survey != 0 && revision >= 0 && cmd.Revision == revision &&
            cmd.WorldHash == worldHash && cmd.Page <= LastPage && cmd.Rows == null && cmd.MaxPage == 0 &&
            (cmd.Summary ? cmd.Values == null && cmd.Page % SectorTable.Window == 0 :
                cmd.Values?.Length == SectorTable.Width);
    }
}
