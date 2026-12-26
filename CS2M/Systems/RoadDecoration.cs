using System;
using System.Collections.Generic;
using CS2M.Commands.Data.Tools;
using Game.Common;
using Game.Net;
using Game.Objects;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using PrefabRef = Game.Prefabs.PrefabRef;

namespace CS2M.Systems
{
    // Terrain-dependent placement of secondary road objects is calculated
    // independently on each PC. Carry the host result with its original edit.
    public sealed class RoadDecoration
    {
        // Unity may keep a different set of old entities for two identical
        // signs or cabinets after rebuilding an intersection. Match the entire
        // owner + prefab group before replacing any ID. Never move an object
        // across the junction just to make its ID match.
        internal static int[] MatchDecorations(IReadOnlyList<RoadDecoration> host,
            IReadOnlyList<float3> positions)
        {
            if (host == null || host.Count == 0 || host.Count != positions?.Count || host.Count > 256)
                return null;
            var order = new int[host.Count];
            var used = new bool[host.Count];
            var ids = new HashSet<ulong>();
            for (int i = 0; i < host.Count; i++)
            {
                var row = host[i];
                if (row == null || !ids.Add(row.Id) || host[0].OwnerId != row.OwnerId ||
                    host[0].Prefab != row.Prefab) return null;
                int match = -1;
                for (int j = 0; j < positions.Count; j++)
                {
                    if (!row.CanAlign(row.OwnerId, row.Prefab, positions[j])) continue;
                    if (match >= 0) return null;
                    match = j;
                }
                if (match < 0 || used[match]) return null;
                used[match] = true;
                order[i] = match;
            }
            return order;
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

        internal bool CanAlign(ulong owner, string prefab, float3 position)
        {
            if (Id == 0 || OwnerId == 0 || Id == OwnerId || owner != OwnerId ||
                string.IsNullOrEmpty(prefab) || Prefab != prefab) return false;
            float rotationLength = Qx * Qx + Qy * Qy + Qz * Qz + Qw * Qw;
            return rotationLength >= 0.999f && rotationLength <= 1.001f &&
                math.distancesq(position, new float3(X, Y, Z)) <= 4f;
        }
    }

    public partial class NetworkEntityRegistrySystem
    {
        private const int MaxDecorationRows = 2048;
        private EntityQuery _changedDecorations;

        internal int AlignSectorDecorations(IReadOnlyList<SectorRecord> here, IReadOnlyList<SectorRecord> remote)
        {
            int restored = 0;
            for (int i = 0; i < here.Count; i++)
            {
                var a = here[i];
                var b = remote[i];
                if (!a.CanBind || !b.CanBind || a.Id != b.Id || a.Detail != b.Detail ||
                    a.Links == null || b.Links == null || a.Links.Length == 0 ||
                    a.Links.Length != b.Links.Length || !ToolBindingMatcher.Equivalent(a.Key, b.Key) ||
                    !TryGetEntity(a.Id, out var item) || !SecondaryObject(item, out var parent, out var prefab) ||
                    !TryGetNetId(parent, out var ownerId) || a.Links[0] != ownerId) continue;
                bool sameOwner = true;
                for (int j = 0; j < a.Links.Length; j++) sameOwner &= a.Links[j] == b.Links[j];
                if (!sameOwner || b.Curve != null || SectorPrecision.Fingerprint(b, prefab) != b.Fingerprint) continue;
                var t = EntityManager.GetComponentData<Transform>(item);
                var position = new float3(b.X, b.Y, b.Z);
                if (!t.m_Position.Equals(new float3(a.X, a.Y, a.Z)) ||
                    math.distancesq(position, t.m_Position) > 0.25f || t.m_Position.Equals(position)) continue;
                t.m_Position = position;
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

        internal List<RoadDecoration> CaptureDecorations(ToolActionCommand cmd)
        {
            if (!cmd.Definitions.Exists(d => d.NetCourse != null || d.OriginalNetId != 0)) return null;
            var em = EntityManager;
            var seen = new HashSet<Entity>();
            var pending = new Queue<(Entity item, int depth)>();
            void Add(Entity e, int depth)
            {
                if (e == Entity.Null || !seen.Add(e) || !em.Exists(e) || em.HasComponent<Deleted>(e)) return;
                if (em.HasComponent<Node>(e) || em.HasComponent<Edge>(e)) pending.Enqueue((e, depth));
            }
            if (cmd.References != null)
                foreach (var binding in cmd.References)
                    if (TryGetEntity(binding.NetId, out var item)) Add(item, 0);
            if (cmd.AssignedBindings != null)
                foreach (var binding in cmd.AssignedBindings)
                    if (TryGetEntity(binding.NetId, out var created)) Add(created, 0);

            // A rebuild can touch a nearby road even after the removed edge has
            // disconnected it from the junction. Include all actually updated
            // parents before walking the neighbourhood.
            if (pending.Count != 0 && !_changedDecorations.IsEmptyIgnoreFilter)
            {
                using var changed = _changedDecorations.ToComponentDataArray<Owner>(Allocator.Temp);
                foreach (var owner in changed) Add(owner.m_Owner, 3);
            }

            List<RoadDecoration> rows = null;
            while (pending.Count != 0)
            {
                var (e, depth) = pending.Dequeue();
                if (em.HasBuffer<SubObject>(e) && TryGetNetId(e, out ulong ownerId))
                {
                    var children = em.GetBuffer<SubObject>(e, true);
                    for (int i = 0; i < children.Length; i++)
                    {
                        var child = children[i].m_SubObject;
                        if (!TryGetNetId(child, out ulong id) ||
                            !SecondaryObject(child, out var owner, out var prefab) || owner != e) continue;
                        var t = em.GetComponentData<Transform>(child);
                        var p = t.m_Position;
                        var q = t.m_Rotation.value;
                        (rows ??= new List<RoadDecoration>()).Add(new RoadDecoration
                        {
                            Id = id, OwnerId = ownerId, Prefab = prefab,
                            X = p.x, Y = p.y, Z = p.z, Qx = q.x, Qy = q.y, Qz = q.z, Qw = q.w
                        });
                        if (rows.Count == MaxDecorationRows) return rows;
                    }
                }
                if (depth >= 3) continue;
                if (em.HasComponent<Edge>(e))
                {
                    var edge = em.GetComponentData<Edge>(e);
                    Add(edge.m_Start, depth + 1);
                    Add(edge.m_End, depth + 1);
                }
                else if (em.HasBuffer<ConnectedEdge>(e))
                {
                    var edges = em.GetBuffer<ConnectedEdge>(e, true);
                    for (int i = 0; i < edges.Length; i++) Add(edges[i].m_Edge, depth + 1);
                }
            }
            return rows;
        }

        private int RebindDecorations(IReadOnlyList<RoadDecoration> rows)
        {
            HashSet<(ulong owner, string prefab)> repair = null;
            foreach (var row in rows)
            {
                if (row == null || row.OwnerId == 0 || string.IsNullOrEmpty(row.Prefab)) continue;
                if (TryGetEntity(row.Id, out var item) &&
                    SecondaryObject(item, out var owner, out var name) && TryGetNetId(owner, out var id) &&
                    row.CanAlign(id, name, EntityManager.GetComponentData<Transform>(item).m_Position)) continue;
                (repair ??= new()).Add((row.OwnerId, row.Prefab));
            }
            if (repair == null) return 0;

            int adjusted = 0;
            foreach (var group in repair)
            {
                if (!TryGetEntity(group.owner, out var parent) || !EntityManager.HasBuffer<SubObject>(parent)) continue;
                var host = new List<RoadDecoration>();
                foreach (var row in rows)
                    if (row?.OwnerId == group.owner && row.Prefab == group.prefab) host.Add(row);
                var children = EntityManager.GetBuffer<SubObject>(parent, true);
                var entities = new List<Entity>();
                var positions = new List<float3>();
                for (int i = 0; i < children.Length; ++i)
                {
                    var child = children[i].m_SubObject;
                    if (!SecondaryObject(child, out var owner, out var prefab) || owner != parent ||
                        prefab != group.prefab) continue;
                    entities.Add(child);
                    positions.Add(EntityManager.GetComponentData<Transform>(child).m_Position);
                }
                var order = RoadDecoration.MatchDecorations(host, positions);
                if (order == null) continue;
                // An ID occupied outside this one group can only be fixed by a
                // wider reconciliation. Validate the complete plan first.
                if (host.Exists(r => _netIdToEntity.TryGetValue(r.Id, out var e) && !entities.Contains(e)))
                    continue;
                foreach (var e in entities)
                {
                    if (!TryGetNetId(e, out ulong prior)) continue;
                    _entityToNetId.Remove(e);
                    _netIdToEntity.Remove(prior);
                }
                for (int i = 0; i < order.Length; i++)
                    RegisterWithExplicitId(entities[order[i]], host[i].Id);
                adjusted += order.Length;
            }
            return adjusted;
        }

        internal int AlignDecorations(IReadOnlyList<RoadDecoration> rows)
        {
            if (rows == null || rows.Count > MaxDecorationRows) return 0;
            int adjusted = RebindDecorations(rows);
            foreach (var row in rows)
            {
                if (row == null || !TryGetEntity(row.Id, out var item) ||
                    !SecondaryObject(item, out var parent, out var prefab) ||
                    !TryGetNetId(parent, out ulong ownerId)) continue;
                var t = EntityManager.GetComponentData<Transform>(item);
                if (!row.CanAlign(ownerId, prefab, t.m_Position)) continue;
                var position = new float3(row.X, row.Y, row.Z);
                var rotation = new quaternion(row.Qx, row.Qy, row.Qz, row.Qw);
                if (t.m_Position.Equals(position) && t.m_Rotation.Equals(rotation)) continue;
                t.m_Position = position;
                t.m_Rotation = rotation;
                EntityManager.SetComponentData(item, t);
                adjusted++;
            }
            return adjusted;
        }
    }
}
