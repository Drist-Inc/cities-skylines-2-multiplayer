using System;
using System.Collections.Generic;
using Game.Common;
using Game.Net;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2M.Systems
{
    public partial class NetworkEntityRegistrySystem
    {
        internal readonly SectorTable Sectors = new();

        private static ulong HashPoint(ulong seed, float3 point)
        {
            seed = SplitMix64(seed ^ (ulong)(long)math.round(point.x * 10f));
            seed = SplitMix64(seed ^ (ulong)(long)math.round(point.y * 10f));
            return SplitMix64(seed ^ (ulong)(long)math.round(point.z * 10f));
        }

        // Two curves can have the same midpoint. Include their shape and the
        // ordered endpoint bindings, never Unity's machine-local entity index.
        private ulong HashRoad(Entity entity, byte kind, ulong seed)
        {
            if ((kind & KindEdge) == 0) return seed;
            if (EntityManager.HasComponent<Edge>(entity))
            {
                var edge = EntityManager.GetComponentData<Edge>(entity);
                TryGetNetId(edge.m_Start, out ulong start);
                TryGetNetId(edge.m_End, out ulong end);
                seed = SplitMix64(SplitMix64(seed ^ start) ^ end);
            }
            if (!EntityManager.HasComponent<Curve>(entity)) return seed;
            var curve = EntityManager.GetComponentData<Curve>(entity).m_Bezier;
            return HashPoint(HashPoint(HashPoint(HashPoint(seed, curve.a), curve.b), curve.c), curve.d);
        }

        internal SectorRecord ReadSectorRecord(ulong id, ulong fingerprint)
        {
            var item = new SectorRecord { Id = id, Fingerprint = fingerprint };
            if (fingerprint == 0) return _netIdToEntity.ContainsKey(id) ? null : item;
            if (!TryGetEntity(id, out var entity) || EntityManager.HasComponent<Deleted>(entity) ||
                EntityManager.HasComponent<Temp>(entity)) return null;
            float3 p = GetEntityPosition(entity);
            item.X = p.x;
            item.Y = p.y;
            item.Z = p.z;
            item.Key = GetCanonicalKey(entity);
            item.Detail = Describe(entity);
            item.Links = ReadSectorLinks(entity, item);
            if (item.Links is { Length: > 0 } && TrySurfaceChild(entity, out var pose, out _))
                item.Rotation = new[] { pose.Qx, pose.Qy, pose.Qz, pose.Qw };
            return item;
        }

        // null means that a binding could not be proven. An empty array means
        // a standalone object with no network attachments. Never guess an ID.
        private ulong[] ReadSectorLinks(Entity entity, SectorRecord row)
        {
            bool Bound(Entity e, out ulong id) =>
                TryGetNetId(e, out id) && id != 0 && TryGetEntity(id, out var back) && back == e &&
                !EntityManager.HasComponent<Deleted>(e) && !EntityManager.HasComponent<Temp>(e);

            bool Endpoints(Entity e, ulong[] links, int offset)
            {
                if (!EntityManager.HasComponent<Edge>(e)) return false;
                var edge = EntityManager.GetComponentData<Edge>(e);
                return edge.m_Start != edge.m_End && Bound(edge.m_Start, out links[offset]) &&
                    Bound(edge.m_End, out links[offset + 1]) &&
                    EntityManager.HasComponent<Node>(edge.m_Start) && EntityManager.HasComponent<Node>(edge.m_End);
            }

            if (!Bound(entity, out ulong current) || current != row.Id) return null;
            if (EntityManager.HasComponent<Edge>(entity))
            {
                if (!EntityManager.HasComponent<Curve>(entity)) return null;
                var c = EntityManager.GetComponentData<Curve>(entity).m_Bezier;
                row.Curve = new[] { c.a.x, c.a.y, c.a.z, c.b.x, c.b.y, c.b.z,
                    c.c.x, c.c.y, c.c.z, c.d.x, c.d.y, c.d.z };
                var ids = new ulong[2];
                return Endpoints(entity, ids, 0) ? ids : null;
            }
            if (EntityManager.HasComponent<Node>(entity))
            {
                if (!EntityManager.HasBuffer<ConnectedEdge>(entity)) return null;
                var edges = EntityManager.GetBuffer<ConnectedEdge>(entity, true);
                if (edges.Length == 0 || edges.Length > SectorPrecision.MaxLinks / 3) return null;
                var ids = new ulong[edges.Length * 3];
                for (int i = 0; i < edges.Length; ++i)
                    if (!Bound(edges[i].m_Edge, out ids[i])) return null;
                // Buffer order can differ. Expand the sorted edge IDs backwards.
                Array.Sort(ids, 0, edges.Length);
                for (int i = edges.Length - 1; i >= 0; --i)
                {
                    if (i > 0 && ids[i - 1] == ids[i]) return null;
                    ids[3 * i] = ids[i];
                    if (!TryGetEntity(ids[i], out var edge) || !Endpoints(edge, ids, 3 * i + 1)) return null;
                }
                return ids;
            }
            if (!EntityManager.HasComponent<Owner>(entity)) return Array.Empty<ulong>();
            var owner = EntityManager.GetComponentData<Owner>(entity).m_Owner;
            if (!Bound(owner, out ulong ownerId)) return null;
            if (!EntityManager.HasComponent<Edge>(owner)) return new[] { ownerId };
            var anchors = new[] { ownerId, 0UL, 0UL };
            return Endpoints(owner, anchors, 1) ? anchors : null;
        }

        internal bool ApplySectorPlan(IReadOnlyList<SectorRecord> local, IReadOnlyList<SectorRecord> host)
        {
            int[] map = SectorPlan.Match(local, host);
            if (map == null) return false;
            var entities = new Entity[map.Length];
            // Check every binding again immediately before updating either index.
            // No callbacks, await or ECS structural changes during the swap.
            for (int i = 0; i < map.Length; i++)
            {
                var expected = local[map[i]];
                var current = ReadSectorRecord(expected.Id, expected.Fingerprint);
                if (current == null || current.Key != expected.Key || current.Detail != expected.Detail ||
                    !TryGetEntity(expected.Id, out entities[i]) ||
                    !TryGetNetId(entities[i], out ulong prior) || prior != expected.Id) return false;
                if (EntityManager.HasComponent<Game.Objects.Tree>(entities[i]) && ClassifyEntity(entities[i]) == KindTree &&
                    !SectorPrecision.MatchesTreeBinding(current, host[i])) return false;
            }
            for (int i = 0; i < map.Length; i++)
            {
                ForgetKind(entities[i]);
                _pendingKinds.Add(entities[i]);
                _netIdToEntity[host[i].Id] = entities[i];
                _entityToNetId[entities[i]] = host[i].Id;
            }
            return true;
        }
    }
}
