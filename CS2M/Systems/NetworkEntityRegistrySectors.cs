using System;
using System.Collections.Generic;
using Game.Common;
using Game.Net;
using Game.Tools;
using Game.Zones;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2M.Systems
{
    // Local zone indices may differ after loading the same assets in a different
    // order. Resolve each used type once per sample, regardless of block count.
    internal sealed class ZoneCellHashes
    {
        private readonly Dictionary<ushort, ulong> _prefabs = new();
        private readonly Func<ZoneType, ulong> _resolve;

        internal ZoneCellHashes(Func<ZoneType, ulong> resolve) => _resolve = resolve;

        internal void Add(ref OutcomeHash hash, Cell cell)
        {
            var zone = cell.m_Zone;
            if (zone.Equals(ZoneType.None))
            {
                hash.Add(0);
                return;
            }
            if (!_prefabs.TryGetValue(zone.m_Index, out var value))
                _prefabs.Add(zone.m_Index, value = _resolve(zone));
            hash.Add(value);
        }
    }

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

        private ZoneCellHashes NewZoneSample()
        {
            var zones = World.GetExistingSystemManaged<Game.Prefabs.ZoneSystem>();
            return new ZoneCellHashes(type =>
            {
                var prefab = zones == null ? Entity.Null : zones.GetPrefab(type);
                return prefab == Entity.Null ? ulong.MaxValue : GetCachedPrefabHash(prefab);
            });
        }

        // The position and prefab survive repainting a block, editing a line,
        // upgrading one road side or redrawing a district around the same center.
        // Fold the authored state into the existing registry walk.
        private ulong SectorContent(Entity entity, byte kind, ref ZoneCellHashes zones)
        {
            var em = EntityManager;
            var hash = new OutcomeHash();
            if ((kind & KindBlock) != 0 && em.HasBuffer<Cell>(entity))
            {
                zones ??= NewZoneSample();
                var block = em.GetComponentData<Block>(entity);
                hash.ZoneShape(block);
                foreach (var cell in em.GetBuffer<Cell>(entity, true)) zones.Add(ref hash, cell);
                return hash.Value;
            }
            if ((kind & KindRoute) != 0 && em.HasComponent<Game.Routes.TransportLine>(entity) &&
                em.HasBuffer<Game.Routes.RouteWaypoint>(entity))
            {
                foreach (var item in em.GetBuffer<Game.Routes.RouteWaypoint>(entity, true))
                {
                    var point = item.m_Waypoint;
                    ulong id = OutcomeLink(point);
                    var stop = id != 0 && em.HasComponent<Game.Routes.Connected>(point)
                        ? em.GetComponentData<Game.Routes.Connected>(point).m_Connected : Entity.Null;
                    hash.Waypoint(id, OutcomeLink(stop));
                }
                return hash.Value;
            }
            if ((kind & KindArea) != 0)
            {
                if (em.HasComponent<Game.Areas.MapTile>(entity))
                    return em.HasComponent<Native>(entity) ? 1UL : 2UL;
                if (DistrictDeletePatch.IsDistrict(em, entity) && em.HasBuffer<Game.Areas.Node>(entity))
                {
                    var boundary = new AreaBoundaryHash();
                    foreach (var node in em.GetBuffer<Game.Areas.Node>(entity, true))
                        boundary.Add(new float3(node.m_Position.x, 0, node.m_Position.z), 0);
                    return boundary.Value;
                }
            }
            if ((kind & (KindEdge | KindNode)) != 0 && em.HasComponent<Upgraded>(entity))
            {
                hash.Upgrade(em.GetComponentData<Upgraded>(entity));
                return hash.Value;
            }
            return 0;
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
            ZoneCellHashes zones = null;
            item.ContentDigest = SectorContent(entity, ClassifyEntity(entity), ref zones);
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
                    current.ContentDigest != expected.ContentDigest ||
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
