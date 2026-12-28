using System;
using System.Collections.Generic;
using System.Globalization;
using CS2M.Commands.Data.Tools;

namespace CS2M.Systems
{
    internal static class ToolBindingMatcher
    {
        private const int HorizontalCm = 25;
        private const int VerticalCm = 50;
        private const string PositionPrefix = "cm1|";
        private static readonly char[] Separator = { '|' };

        internal static string PositionKey(string identity, int x, int y, int z) =>
            string.IsNullOrWhiteSpace(identity) ? string.Empty :
                FormattableString.Invariant($"{PositionPrefix}{x}|{y}|{z}|{identity}");

        internal static bool Equivalent(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            if (string.Equals(a, b, StringComparison.Ordinal)) return true;
            Point left = Parse(a, 0);
            Point right = Parse(b, 0);
            return left != null && right != null && left.Near(right);
        }

        // Refine only collisions. Runtime allocation order is not shared between machines.
        private const string DetailMarker = "|ctx:";
        internal static bool HasDetail(string key) =>
            key != null && key.IndexOf(DetailMarker, StringComparison.Ordinal) >= 0;

        internal static string WithDetail(string key, string detail) =>
            string.IsNullOrEmpty(key) ? key : key + DetailMarker + detail;

        // A temporary collision can disappear as the game settles the positions.
        // Drop its old suffix only for an exact, unrefined key sent by the host.
        // An ambiguous key still fails the full batch check in Match.
        internal static void RefreshUnbound<T>(List<(T entity, string key)> items,
            IReadOnlyList<EntityNetIdBinding> host, Func<T, string> readUnboundKey, Func<T, string> describe)
        {
            HashSet<string> hostKeys = null;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                string key = readUnboundKey(item.entity);
                if (key == null) continue;
                if (HasDetail(item.key))
                {
                    if (hostKeys == null)
                    {
                        hostKeys = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var binding in host)
                            if (binding != null) hostKeys.Add(binding.CanonicalKey);
                    }
                    if (!hostKeys.Contains(key)) key = WithDetail(key, describe(item.entity));
                }
                items[i] = (item.entity, key);
            }
        }

        public static void RefineDuplicates<T>(List<(T entity, string key)> items, Func<T, string> describe)
        {
            if (items.Count < 2) return;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> collisions = null;
            foreach (var item in items)
            {
                if (string.IsNullOrEmpty(item.key) || keys.Add(item.key)) continue;
                collisions ??= new HashSet<string>(StringComparer.Ordinal);
                collisions.Add(item.key);
            }
            if (collisions == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (collisions.Contains(item.key))
                    items[i] = (item.entity, WithDetail(item.key, describe(item.entity)));
            }
        }

        private static void AddKey(Dictionary<string, int> indices, string key, int index)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                indices[key] = indices.ContainsKey(key) ? -1 : index;
            }
        }

        public static IEnumerable<(int localIndex, ulong netId)> Match(
            IReadOnlyList<string> localKeys, IReadOnlyList<EntityNetIdBinding> bindings, bool exactOnly = false)
        {
            if (localKeys == null || localKeys.Count == 0 || bindings == null || bindings.Count == 0)
            {
                yield break;
            }

            var localIndices = new Dictionary<string, int>(localKeys.Count, StringComparer.Ordinal);
            for (int i = 0; i < localKeys.Count; i++)
            {
                AddKey(localIndices, localKeys[i], i);
            }

            // Check the entire batch before yielding. A later conflict invalidates both bindings.
            var remoteIndices = new Dictionary<string, int>(bindings.Count, StringComparer.Ordinal);
            var seenIds = new HashSet<ulong>();
            HashSet<ulong> duplicateIds = null;
            for (int i = 0; i < bindings.Count; i++)
            {
                EntityNetIdBinding binding = bindings[i];
                if (binding == null) continue;
                AddKey(remoteIndices, binding.CanonicalKey, i);
                if (!seenIds.Add(binding.NetId)) (duplicateIds ??= new HashSet<ulong>()).Add(binding.NetId);
            }

            foreach (EntityNetIdBinding binding in bindings)
            {
                string key = binding?.CanonicalKey;
                if (key == null || !remoteIndices.TryGetValue(key, out int remote) || remote < 0) continue;
                if (binding.NetId == 0 || duplicateIds?.Contains(binding.NetId) == true)
                {
                    remoteIndices[key] = -1;
                    continue;
                }

                if (localIndices.TryGetValue(key, out int index) && index >= 0)
                {
                    localIndices.Remove(key);
                    remoteIndices.Remove(key);
                    yield return (index, binding.NetId);
                }
            }

            if (exactOnly || localIndices.Count == 0 || remoteIndices.Count == 0) yield break;

            // Freeze both sets after exact matches. Resolving a nearby pair must never
            // turn another ambiguous pair into a match by virtue of iteration order.
            var locals = new SpatialIndex(localIndices);
            var remotes = new SpatialIndex(remoteIndices);
            foreach (List<Point> cell in remotes.Cells)
            {
                foreach (Point remote in cell)
                {
                    if (remote.Index < 0) continue;
                    Point local = locals.UniqueNeighbor(remote);
                    if (local != null && remotes.UniqueNeighbor(local) == remote)
                    {
                        yield return (local.Index, bindings[remote.Index].NetId);
                    }
                }
            }
        }

        private sealed class Point
        {
            public string Identity;
            public int X, Y, Z, Index;

            public bool Near(Point other)
            {
                long dx = (long)X - other.X;
                long dz = (long)Z - other.Z;
                return Identity == other.Identity && Math.Abs((long)Y - other.Y) <= VerticalCm &&
                    Math.Abs(dx) <= HorizontalCm && Math.Abs(dz) <= HorizontalCm &&
                    dx * dx + dz * dz <= HorizontalCm * HorizontalCm;
            }
        }

        private static Point Parse(string key, int index)
        {
            if (!key.StartsWith(PositionPrefix, StringComparison.Ordinal)) return null;
            // Split only the prefix and coordinates. The identity can itself contain pipes.
            string[] parts = key.Split(Separator, 5);
            const NumberStyles style = NumberStyles.AllowLeadingSign;
            if (parts.Length != 5 || string.IsNullOrWhiteSpace(parts[4]) ||
                !int.TryParse(parts[1], style, CultureInfo.InvariantCulture, out int x) ||
                !int.TryParse(parts[2], style, CultureInfo.InvariantCulture, out int y) ||
                !int.TryParse(parts[3], style, CultureInfo.InvariantCulture, out int z)) return null;

            return new Point { Identity = parts[4], X = x, Y = y, Z = z, Index = index };
        }

        private sealed class SpatialIndex
        {
            private readonly Dictionary<(string, int, int, int), List<Point>> _cells = new();
            public IEnumerable<List<Point>> Cells => _cells.Values;

            public SpatialIndex(Dictionary<string, int> indices)
            {
                foreach (KeyValuePair<string, int> entry in indices)
                {
                    Point p = Parse(entry.Key, entry.Value);
                    if (p == null) continue;
                    var key = (p.Identity, p.X / HorizontalCm, p.Y / VerticalCm, p.Z / HorizontalCm);
                    if (!_cells.TryGetValue(key, out List<Point> cell))
                    {
                        _cells[key] = cell = new List<Point>();
                    }
                    cell.Add(p);
                }
            }

            public Point UniqueNeighbor(Point p)
            {
                Point match = null;
                for (int x = p.X / HorizontalCm - 1; x <= p.X / HorizontalCm + 1; x++)
                for (int y = p.Y / VerticalCm - 1; y <= p.Y / VerticalCm + 1; y++)
                for (int z = p.Z / HorizontalCm - 1; z <= p.Z / HorizontalCm + 1; z++)
                {
                    if (!_cells.TryGetValue((p.Identity, x, y, z), out List<Point> cell)) continue;
                    foreach (Point candidate in cell)
                    {
                        if (!p.Near(candidate)) continue;
                        // Duplicate keys and invalid IDs still block ambiguous neighbors.
                        if (candidate.Index < 0 || match != null) return null;
                        match = candidate;
                    }
                }
                return match;
            }
        }
    }
}
