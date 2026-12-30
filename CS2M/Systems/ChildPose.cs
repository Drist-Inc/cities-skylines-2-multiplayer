using System;
using System.Collections.Generic;
using Game.Common;
using Game.Net;
using Game.Objects;
using Unity.Entities;
using Unity.Mathematics;
using PrefabRef = Game.Prefabs.PrefabRef;

namespace CS2M.Systems
{
    // Stable identity for leaf objects that a tool can regenerate or reuse.
    public sealed class ChildPose
    {
        internal const int Limit = 12288;
        private const float ExactDistanceSq = 0.0001f;
        private const float RoadDistanceSq = 4f;

        // An empty proof is reserved for road secondaries. Other objects
        // require the same slot, owner context, orientation and canonical key.
        public string Proof { get; set; }
        internal bool IsRoad => Proof == null;
        internal bool Valid() => Id != ulong.MaxValue && OwnerId != ulong.MaxValue &&
            !string.IsNullOrWhiteSpace(Prefab) && Prefab.Length <= 512 &&
            (IsRoad || !string.IsNullOrWhiteSpace(Proof) && Proof.Length <= 1024) &&
            CanAlign(OwnerId, Prefab, Position);

        private float3 Position => new(X, Y, Z);

        // Compare the final scoped inventories, including objects Unity reused.
        // Local IDs may be absent or permuted. Only positions within the same
        // owner and prefab are eligible, and each local object can be used once.
        internal static int[] PlanBindings(List<ChildPose> host, List<ChildPose> local,
            Func<ulong, bool> occupiedOutside = null)
        {
            if (host == null || local == null || host.Count > Limit || local.Count > Limit) return null;
            var here = GroupByOwner(local);
            var plan = new int[host.Count];
            for (int i = 0; i < plan.Length; i++) plan[i] = -1;
            var requested = GroupByOwner(host);
            var bound = new Dictionary<ulong, (ulong, string, bool)>();
            foreach (var row in local)
            {
                if (row.Id == 0) continue;
                if (bound.ContainsKey(row.Id)) return null;
                bound.Add(row.Id, (row.OwnerId, row.Prefab, row.IsRoad));
            }

            // A conflict blocks only that owner and prefab. Do not evict an
            // occupied ID from a different group, even within the same move.
            foreach (var group in requested)
            {
                if (!here.TryGetValue(group.Key, out var indices) || indices.Count != group.Value.Count) continue;
                var rows = group.Value.ConvertAll(i => host[i]);
                if (rows.Exists(r => bound.TryGetValue(r.Id, out var key)
                    ? key != group.Key : occupiedOutside?.Invoke(r.Id) == true)) continue;
                var matches = MatchDecorations(rows, indices.ConvertAll(i => local[i].Position), indices.ConvertAll(i => local[i].Proof));
                if (matches == null) continue;
                for (int i = 0; i < matches.Length; i++)
                    plan[group.Value[i]] = indices[matches[i]];
            }
            return plan;
        }

        private static Dictionary<(ulong, string, bool), List<int>> GroupByOwner(List<ChildPose> rows)
        {
            var groups = new Dictionary<(ulong, string, bool), List<int>>();
            for (int i = 0; i < rows.Count; i++)
            {
                var key = (rows[i].OwnerId, rows[i].Prefab, rows[i].IsRoad);
                if (!groups.TryGetValue(key, out var indices)) groups.Add(key, indices = new());
                indices.Add(i);
            }
            return groups;
        }

        // Unity may keep a different set of old entities for two identical
        // signs or cabinets after rebuilding an intersection. Match the entire
        // owner + prefab group before replacing any ID. Never move an object
        // across the junction just to make its ID match.
        internal static int[] MatchDecorations(IReadOnlyList<ChildPose> host,
            IReadOnlyList<float3> positions, IReadOnlyList<string> proofs = null)
        {
            if (host == null || host.Count == 0 || host.Count != positions?.Count || host.Count > Limit ||
                proofs != null && proofs.Count != host.Count)
                return null;
            if (host.Count == 1)
            {
                var row = host[0];
                return row != null && row.Valid() && row.Proof == proofs?[0] &&
                    row.CanAlign(row.OwnerId, row.Prefab, positions[0])
                    ? new[] { 0 } : null;
            }

            var order = new int[host.Count];
            var used = new bool[host.Count];
            var ids = new HashSet<ulong>();
            for (int i = 0; i < host.Count; i++)
            {
                var row = host[i];
                if (row == null || !row.Valid() || !ids.Add(row.Id) || host[0].OwnerId != row.OwnerId ||
                    host[0].Prefab != row.Prefab || !math.all(math.isfinite(positions[i]))) return null;
                order[i] = -1;
            }

            // Index all local candidates in both passes. An exact match must not
            // make a different row's ambiguous 2 m neighborhood appear unique.
            var heads = new Dictionary<(int3, string), int>(host.Count);
            var next = new int[host.Count];
            int remaining = host.Count;
            int budget = host.Count * 256; // Bound work even for coincident or tightly clustered points.
            if (proofs != null && !Match(exact: true)) return null;
            if (remaining > 0 && !Match(exact: false)) return null;
            return order;

            bool Match(bool exact)
            {
                // Cell widths are powers of two larger than the search
                // radii, so the adjacent cells cover boundary rounding as well.
                float scale = exact ? 64f : 0.25f;
                float radiusSq = exact ? ExactDistanceSq : RoadDistanceSq;
                heads.Clear();
                for (int i = 0; i < positions.Count; i++)
                {
                    var key = (Cell(positions[i], scale), proofs?[i]);
                    next[i] = heads.TryGetValue(key, out int head) ? head : -1;
                    heads[key] = i;
                }
                for (int i = 0; i < host.Count; i++)
                {
                    if (order[i] >= 0) continue;
                    var row = host[i];
                    if (!exact && !row.IsRoad) return false;
                    int3 cell = Cell(row.Position, scale);
                    int match = -1;
                    for (int x = cell.x - 1; x <= cell.x + 1; x++)
                    for (int y = cell.y - 1; y <= cell.y + 1; y++)
                    for (int z = cell.z - 1; z <= cell.z + 1; z++)
                    {
                        if (!heads.TryGetValue((new int3(x, y, z), row.Proof), out int j)) continue;
                        for (; j >= 0; j = next[j])
                        {
                            if (--budget < 0) return false;
                            if (math.distancesq(row.Position, positions[j]) > radiusSq) continue;
                            if (match >= 0 || used[j]) return false;
                            match = j;
                        }
                    }
                    if (match < 0)
                    {
                        if (!exact || !row.IsRoad) return false;
                        continue;
                    }
                    used[match] = true;
                    order[i] = match;
                    remaining--;
                }
                return true;
            }
        }

        // Keep room for neighbor offsets even at the extremes of finite input.
        private static int3 Cell(float3 position, float scale)
        {
            const float limit = 1 << 30;
            return (int3)math.clamp(math.floor(position * scale), -limit, limit);
        }

        public ulong Id { get; set; }
        public ulong OwnerId { get; set; }
        public string Prefab { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Qx { get; set; }
        public float Qy { get; set; }
        public float Qz { get; set; }
        public float Qw { get; set; }

        private static float4 QuaternionValues(float[] q) => new(q[0], q[1], q[2], q[3]);

        internal static bool ValidRotation(float[] q)
        {
            if (q?.Length != 4) return false;
            float length = math.lengthsq(QuaternionValues(q));
            return length >= .999f && length <= 1.001f;
        }

        // Sector evidence is accepted only for the same registered leaf. The
        // game can settle objects on sloping terrain after the replay finishes.
        internal static bool CanRestoreSurface(SectorRecord local, SectorRecord host, string prefab, bool network)
        {
            if (local == null || host == null || !local.CanBind || !host.CanBind || local.Id == 0 ||
                local.Id == ulong.MaxValue || local.Id != host.Id || string.IsNullOrEmpty(prefab) ||
                local.Curve != null || host.Curve != null || local.Links == null || host.Links == null ||
                local.Links.Length != host.Links.Length || local.Links.Length is not (1 or 3) ||
                local.Links[0] == local.Id || !ValidRotation(local.Rotation) || !ValidRotation(host.Rotation)) return false;
            for (int i = 0; i < local.Links.Length; i++)
                if (local.Links[i] == 0 || local.Links[i] == ulong.MaxValue || local.Links[i] != host.Links[i]) return false;
            var a = new float3(local.X, local.Y, local.Z);
            var b = new float3(host.X, host.Y, host.Z);
            // Re-seating a building's decorative children on a slope can
            // change their height by more than half a metre at identical XZ.
            if (math.all(a == b) || !(math.distancesq(a, b) <= (network ? .25f : 1f)) ||
                !(math.distancesq(a.xz, b.xz) <= (network ? .0625f : 0f)) ||
                math.abs(math.dot(QuaternionValues(local.Rotation), QuaternionValues(host.Rotation))) < .98f)
                return false;
            return Matches(local) && Matches(host);

            bool Matches(SectorRecord row)
            {
                if (SectorPrecision.Fingerprint(row, prefab) != row.Fingerprint) return false;
                var forward = math.forward(new quaternion(QuaternionValues(row.Rotation)));
                var identity = FormattableString.Invariant($"0|t{(int)math.round(forward.x * 10)},{(int)math.round(forward.z * 10)}|{prefab}");
                return row.Key == ToolBindingMatcher.PositionKey(identity,
                    (int)math.round(row.X * 100), (int)math.round(row.Y * 100), (int)math.round(row.Z * 100));
            }
        }

        internal bool CanAlign(ulong owner, string prefab, float3 position)
        {
            if (Id == 0 || OwnerId == 0 || Id == OwnerId || owner != OwnerId ||
                string.IsNullOrEmpty(prefab) || Prefab != prefab) return false;
            float rotationLength = Qx * Qx + Qy * Qy + Qz * Qz + Qw * Qw;
            return rotationLength >= 0.999f && rotationLength <= 1.001f &&
                math.distancesq(position, Position) <= (IsRoad ? RoadDistanceSq : ExactDistanceSq);
        }
    }

    public partial class NetworkEntityRegistrySystem
    {
        private bool TrySurfaceChild(Entity item, out ChildPose pose, out bool network)
        {
            pose = null;
            network = false;
            var em = EntityManager;
            if (!em.HasComponent<Owner>(item) || !em.HasComponent<Static>(item) ||
                em.HasComponent<Overridden>(item) || ClassifyEntity(item) != 0) return false;
            var parent = em.GetComponentData<Owner>(item).m_Owner;
            network = em.HasComponent<Secondary>(item) && (em.HasComponent<Edge>(parent) || em.HasComponent<Node>(parent));
            if (!network && !em.HasComponent<Game.Buildings.Building>(parent)) return false;
            if (!em.HasBuffer<SubObject>(parent)) return false;
            foreach (var child in em.GetBuffer<SubObject>(parent, true))
                if (child.m_SubObject == item) return TryChildPose(parent, item, out pose);
            return false;
        }

        internal int AlignSectorDecorations(IReadOnlyList<SectorRecord> here, IReadOnlyList<SectorRecord> remote)
        {
            int restored = 0;
            for (int i = 0; i < here.Count; i++)
            {
                var a = here[i];
                var b = remote[i];
                if (a.Rotation == null || b.Rotation == null || !TryGetEntity(a.Id, out var item) ||
                    !TrySurfaceChild(item, out var pose, out bool network) || pose.Id != a.Id ||
                    !ChildPose.CanRestoreSurface(a, b, pose.Prefab, network) || pose.OwnerId != a.Links[0]) continue;
                var t = EntityManager.GetComponentData<Transform>(item);
                if (!t.m_Position.Equals(new float3(a.X, a.Y, a.Z)) ||
                    !t.m_Rotation.value.Equals(new float4(a.Rotation[0], a.Rotation[1], a.Rotation[2], a.Rotation[3])) ||
                    Describe(item) != a.Detail) continue;
                var rotation = new quaternion(b.Rotation[0], b.Rotation[1], b.Rotation[2], b.Rotation[3]);
                if (ToolEntityIdentity.Describe(EntityManager, item, _prefabTable, proposedRotation: rotation) != b.Detail)
                    continue;
                t.m_Position = new float3(b.X, b.Y, b.Z);
                t.m_Rotation = rotation;
                EntityManager.SetComponentData(item, t);
                restored++;
            }
            return restored;
        }

        private bool SecondaryObject(Entity item, out Entity owner, out string prefab)
        {
            owner = Entity.Null;
            prefab = null;
            var em = EntityManager;
            if (!em.Exists(item) || !em.HasComponent<Secondary>(item) ||
                !em.HasComponent<Static>(item) || !em.HasComponent<Transform>(item) ||
                !em.HasComponent<Owner>(item) || !em.HasComponent<PrefabRef>(item) ||
                em.HasComponent<Deleted>(item) || em.HasComponent<Game.Tools.Temp>(item) ||
                em.HasComponent<Game.Buildings.Building>(item)) return false;
            owner = em.GetComponentData<Owner>(item).m_Owner;
            if (!em.Exists(owner) || !em.HasComponent<Game.Net.Road>(owner) ||
                (!em.HasComponent<Node>(owner) && !em.HasComponent<Edge>(owner))) return false;
            prefab = _prefabTable.GetPrefabDebugName(em.GetComponentData<PrefabRef>(item).m_Prefab);
            return !string.IsNullOrEmpty(prefab);
        }

        private bool AlignPose(Entity item, ChildPose row)
        {
            var t = EntityManager.GetComponentData<Transform>(item);
            var position = new float3(row.X, row.Y, row.Z);
            var rotation = new quaternion(row.Qx, row.Qy, row.Qz, row.Qw);
            if (t.m_Position.Equals(position) && t.m_Rotation.Equals(rotation)) return false;
            t.m_Position = position;
            t.m_Rotation = rotation;
            EntityManager.SetComponentData(item, t);
            return true;
        }
    }
}
