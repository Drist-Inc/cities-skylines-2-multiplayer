using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace CS2M.Mods
{
    // RoadBuilder 0.8.2, save format 5. The wire format excludes CLR type names,
    // original file IDs, the uploader, playsets and local toolbar preferences.
    internal sealed class RoadBuilderTemplate
    {
        internal enum Family : byte { Road, Track, Fence, Path }
        internal sealed class Lane
        {
            internal string Section;
            internal string Group;
            internal string Resolved;
            internal bool Invert;
            internal readonly SortedDictionary<string, string> Options = new(StringComparer.Ordinal);
        }

        private static readonly UTF8Encoding Utf8 = new(false, true);
        private const int MaxBytes = 32768;
        private const int SuffixOffset = 38; // Family, canonical GUID and hyphen
        private const string SharedMarker = "cs2m_";
        private const int TagBytes = 12;
        internal Family Kind;
        internal string Name;
        internal string Pillar;
        internal float Speed;
        internal float Slope;
        internal ushort Category;
        internal ushort Addons;
        internal bool OmitSides;
        internal readonly List<Lane> Lanes = new();

        // A second queued edit must not reassign the same three entities after
        // another participant has already changed any of their prefabs.
        internal static string NewKey(Family kind, string[] sources) =>
            $"{Prefix(kind)}{Guid.NewGuid():D}-{SharedMarker}{SourceTag(sources)}";

        internal static bool MatchesSource(string key, string[] sources) =>
            ValidKey(key) && key.Substring(SuffixOffset) == SharedMarker + SourceTag(sources);

        // After reload the edge already references the new prefab. This identifies
        // the reserved namespace for local saves only. Creation still checks all three sources.
        internal static bool IsSharedKey(string key)
        {
            int tagStart = SuffixOffset + SharedMarker.Length;
            if (key?.Length != tagStart + TagBytes * 2 || !ValidKey(key) ||
                string.CompareOrdinal(key, SuffixOffset, SharedMarker, 0, SharedMarker.Length) != 0) return false;
            for (int i = tagStart; i < key.Length; i++)
                if (key[i] is not (>= '0' and <= '9' or >= 'A' and <= 'F')) return false;
            return true;
        }

        private static string SourceTag(string[] sources)
        {
            if (sources == null || sources.Length != 3 || sources.Any(s => string.IsNullOrEmpty(s) || s.Contains("\0")))
                throw new InvalidDataException("Expected edge, start and end prefab names");
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Utf8.GetBytes(string.Join("\0", sources))), 0, TagBytes).Replace("-", "");
        }
        private static char Prefix(Family kind) => "rtfp"[(int)kind];

        // The native thumbnail generator uses this ID as a file name.
        internal static bool ValidKey(string key) =>
            key != null && key.Length is >= 39 and <= 128 && "rtfp".IndexOf(key[0]) >= 0 &&
            key[SuffixOffset - 1] == '-' && Guid.TryParseExact(key.Substring(1, 36), "D", out var guid) &&
            guid != Guid.Empty && guid.ToString("D") == key.Substring(1, 36) &&
            key.Skip(SuffixOffset).All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');

        internal static bool ValidValue(string key, byte[] value) => ValidKey(key) && value != null &&
            (value.Length == 0 || TryDecode(key, value, out _));

        // An empty before-value is a new road, always bound to its edge and
        // endpoints. An empty after-value is reserved for immediate rollback.
        internal static bool ValidTransition(string key, byte[] before, byte[] after, int targetCount,
            bool snapshot, out RoadBuilderTemplate road)
        {
            road = null;
            // Before loading the city only reserved prefabs can be registered.
            // The game will resolve their references, never retarget an existing edge here.
            return ValidValue(key, before) &&
                (snapshot ? targetCount == 0 && IsSharedKey(key) : targetCount == (before.Length == 0 ? 3 : 0)) &&
                TryDecode(key, after, out road);
        }

        private static bool Text(string value) => !string.IsNullOrWhiteSpace(value)
            && value.Length <= 256 && !value.Any(c => char.IsControl(c) || c is '<' or '>');

        private bool Valid(string key)
        {
            if (!ValidKey(key) || (int)Kind > (int)Family.Path || key[0] != Prefix(Kind) ||
                !Text(Name) || !string.IsNullOrEmpty(Pillar) && !Text(Pillar) ||
                !(Slope >= 0 && Slope <= 2) || !(Speed >= 0 && Speed <= 500) ||
                Addons > 2047 || Lanes.Count is < 1 or > 32) return false;
            bool categoryMatches = Kind switch
            {
                Family.Road => (Category & ~0xe3) == 0,
                Family.Track => Category is 4 or 8 or 16,
                Family.Fence => Category == 256 && Speed == 0,
                Family.Path => Category == 512 && Speed == 0,
                _ => false
            };
            if (!categoryMatches) return false;
            foreach (var lane in Lanes)
            {
                if (lane == null || !Text(lane.Resolved) || lane.Options.Count > 16) return false;
                if (string.IsNullOrEmpty(lane.Group))
                {
                    if (lane.Section != lane.Resolved || lane.Options.Count != 0) return false;
                }
                else if (!Text(lane.Group) || !string.IsNullOrEmpty(lane.Section)) return false;
                foreach (var pair in lane.Options)
                    if (!Text(pair.Key) || !string.IsNullOrEmpty(pair.Value) && !Text(pair.Value)) return false;
            }
            return true;
        }

        internal byte[] Encode(string key)
        {
            if (!Valid(key)) throw new InvalidDataException("Invalid road template");
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Utf8);
            void Put(string value)
            {
                var bytes = Utf8.GetBytes(value ?? "");
                writer.Write((ushort)bytes.Length);
                writer.Write(bytes);
                if (stream.Length > MaxBytes) throw new InvalidDataException("Road template too large");
            }

            writer.Write((byte)Kind);
            writer.Write(Category);
            writer.Write(Addons);
            writer.Write(Speed);
            writer.Write(Slope);
            writer.Write(OmitSides);
            Put(Name);
            Put(Pillar);
            writer.Write((byte)Lanes.Count);
            foreach (var lane in Lanes)
            {
                writer.Write(lane.Invert);
                Put(lane.Section);
                Put(lane.Group);
                Put(lane.Resolved);
                writer.Write((byte)lane.Options.Count);
                foreach (var pair in lane.Options)
                {
                    Put(pair.Key);
                    writer.Write(pair.Value != null);
                    if (pair.Value != null) Put(pair.Value);
                }
            }
            if (stream.Length > MaxBytes) throw new InvalidDataException("Road template too large");
            return stream.ToArray();
        }

        internal static bool TryDecode(string key, byte[] value, out RoadBuilderTemplate result)
        {
            result = null;
            if (!ValidKey(key) || value == null || value.Length is 0 or > MaxBytes) return false;
            try
            {
                using var stream = new MemoryStream(value, false);
                using var reader = new BinaryReader(stream, Utf8);
                string Get()
                {
                    var length = reader.ReadUInt16();
                    if (length > 1024 || length > stream.Length - stream.Position) throw new EndOfStreamException();
                    return Utf8.GetString(reader.ReadBytes(length));
                }
                bool Flag() => reader.ReadByte() switch { 0 => false, 1 => true, _ => throw new InvalidDataException() };

                var road = new RoadBuilderTemplate
                {
                    Kind = (Family)reader.ReadByte(), Category = reader.ReadUInt16(), Addons = reader.ReadUInt16(),
                    Speed = reader.ReadSingle(), Slope = reader.ReadSingle(), OmitSides = Flag(),
                    Name = Get(), Pillar = Get()
                };
                int count = reader.ReadByte();
                if (count > 32) return false;
                for (int i = 0; i < count; i++)
                {
                    var lane = new Lane { Invert = Flag(), Section = Get(), Group = Get(), Resolved = Get() };
                    int options = reader.ReadByte();
                    if (options > 16) return false;
                    string previous = null;
                    for (int j = 0; j < options; j++)
                    {
                        string name = Get();
                        if (string.CompareOrdinal(previous, name) >= 0) return false;
                        lane.Options.Add(name, Flag() ? Get() : null);
                        previous = name;
                    }
                    road.Lanes.Add(lane);
                }
                if (stream.Position != stream.Length || !road.Valid(key)) return false;
                result = road;
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or DecoderFallbackException)
            {
                return false;
            }
        }
    }
}
