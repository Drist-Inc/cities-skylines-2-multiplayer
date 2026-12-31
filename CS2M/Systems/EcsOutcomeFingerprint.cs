using System;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Zones;
using Unity.Entities;
using Unity.Mathematics;
using PrefabRef = Game.Prefabs.PrefabRef;

namespace CS2M.Systems
{
    // Wire-stable values only. Keep the same 10 cm grid as sector checks.
    internal struct OutcomeHash
    {
        private ulong _hash;
        internal ulong Value => _hash == 0 ? 1UL : _hash;
        internal void Add(ulong value) => _hash = SectorPrecision.Mix(_hash ^ value);

        internal void Number(float value, int scale = 10)
        {
            // Some heights use a sentinel outside the range of world coordinates.
            double n = Math.Round(value * scale);
            if (n >= int.MinValue && n <= int.MaxValue) Add(unchecked((ulong)(long)n));
            else Add(n < 0 ? 1UL << 62 : n > 0 ? 2UL << 62 : 3UL << 62);
        }

        internal void Point(float3 p, int scale = 10)
        {
            Number(p.x, scale);
            Number(p.y, scale);
            Number(p.z, scale);
        }

        internal void Rotation(quaternion rotation)
        {
            // q and -q are identical. A forward vector alone would lose roll.
            Point(math.forward(rotation), 100);
            Point(math.mul(rotation, new float3(0, 1, 0)), 100);
        }

        // Use the same precision as the zone binding key on every peer.
        internal void ZoneShape(Block block)
        {
            Add((uint)block.m_Size.x);
            Add((uint)block.m_Size.y);
            Number(block.m_Direction.x);
            Number(block.m_Direction.y);
        }

        internal void Upgrade(Upgraded upgrade)
        {
            var flags = upgrade.m_Flags;
            Add((uint)flags.m_General);
            Add((uint)flags.m_Left);
            Add((uint)flags.m_Right);
        }

        internal void Waypoint(ulong point, ulong stop)
        {
            Add(point);
            Add(stop);
        }
    }

    // Keep adjacent pairs even when the polygon starts at a different vertex
    // or the game writes the closing vertex twice.
    internal struct AreaBoundaryHash
    {
        private OutcomeSet _segments;
        private ulong _first, _previous;

        internal void Add(float3 position, float elevation)
        {
            var vertex = new OutcomeHash();
            vertex.Point(position);
            vertex.Number(elevation);
            if (_first == 0) _first = vertex.Value;
            else _segments.Boundary(_previous, vertex.Value);
            _previous = vertex.Value;
        }

        internal readonly ulong Value
        {
            get
            {
                var closed = _segments;
                closed.Boundary(_previous, _first);
                return closed.Value;
            }
        }
    }

    // Parallel jobs can populate buffers in a different order. Include multiplicity.
    internal struct OutcomeSet
    {
        private ulong _xor, _sum;
        private int _count;
        internal ulong Value => SectorPrecision.World(_xor, _sum, _count);

        internal void Add(ulong value)
        {
            ulong h = SectorPrecision.Mix(value);
            _xor ^= h;
            _sum = unchecked(_sum + h);
            _count++;
        }

        internal void Boundary(ulong a, ulong b)
        {
            if (a == b) return;
            if (a > b) (a, b) = (b, a);
            Add(SectorPrecision.Mix(a) ^ b);
        }
    }

    public partial class NetworkEntityRegistrySystem
    {
        // A missing binding is distinct from an absent link. Never substitute
        // the local Entity index, or traverse into another object's contents.
        private ulong OutcomeLink(Entity target)
        {
            if (target == Entity.Null || !EntityManager.Exists(target) ||
                EntityManager.HasComponent<Deleted>(target) || EntityManager.HasComponent<Game.Tools.Temp>(target))
                return 0;
            return TryGetNetId(target, out var id) && _netIdToEntity.TryGetValue(id, out var back) &&
                back == target ? id : ulong.MaxValue;
        }

        internal ulong OutcomeFingerprint(Entity entity, ulong id)
        {
            var em = EntityManager;
            if (entity == Entity.Null || !em.Exists(entity) || em.HasComponent<Deleted>(entity) ||
                em.HasComponent<Game.Tools.Temp>(entity)) return 0;

            var hash = new OutcomeHash();
            hash.Add(id);
            byte kind = ClassifyEntity(entity);
            hash.Add(kind);
            hash.Add(em.HasComponent<PrefabRef>(entity)
                ? GetCachedPrefabHash(em.GetComponentData<PrefabRef>(entity).m_Prefab) : 0);
            hash.Add(em.HasComponent<Owner>(entity) ? OutcomeLink(em.GetComponentData<Owner>(entity).m_Owner) : 0);

            if (em.HasComponent<Fixed>(entity))
                hash.Add(unchecked((ulong)em.GetComponentData<Fixed>(entity).m_Index));
            if (em.HasComponent<Transform>(entity))
            {
                var pose = em.GetComponentData<Transform>(entity);
                if (em.HasComponent<Aligned>(entity))
                    hash.Add(em.GetComponentData<Aligned>(entity).m_SubObjectIndex);
                if (kind == KindTree)
                {
                    // Terrain height, growth and seasonal state can change independently.
                    hash.Number(pose.m_Position.x);
                    hash.Number(pose.m_Position.z);
                    hash.Add(em.HasComponent<Decoration>(entity) && em.IsComponentEnabled<Decoration>(entity) ? 1UL : 0);
                    return hash.Value;
                }
                hash.Point(pose.m_Position);
                hash.Rotation(pose.m_Rotation);
                if (em.HasComponent<Game.Objects.Elevation>(entity))
                {
                    var elevation = em.GetComponentData<Game.Objects.Elevation>(entity);
                    hash.Number(elevation.m_Elevation);
                    hash.Add((ulong)elevation.m_Flags);
                }
                if (em.HasComponent<Relative>(entity))
                {
                    var relative = em.GetComponentData<Relative>(entity);
                    hash.Point(relative.m_Position);
                    hash.Rotation(relative.m_Rotation);
                    hash.Add(unchecked((ulong)relative.m_BoneIndex.x));
                    hash.Add(unchecked((ulong)relative.m_BoneIndex.y));
                    hash.Add(unchecked((ulong)relative.m_BoneIndex.z));
                }
            }
            if (em.HasComponent<Attached>(entity))
            {
                var link = em.GetComponentData<Attached>(entity);
                hash.Add(OutcomeLink(link.m_Parent));
                hash.Number(link.m_CurvePosition, 1000);
            }
            if ((kind & KindBuilding) != 0)
            {
                var building = em.GetComponentData<Game.Buildings.Building>(entity);
                hash.Add(OutcomeLink(building.m_RoadEdge));
                hash.Number(building.m_CurvePosition, 1000);
                hash.Add(building.m_OptionMask);
                var upgrades = new OutcomeSet();
                if (em.HasBuffer<Game.Buildings.InstalledUpgrade>(entity))
                    foreach (var item in em.GetBuffer<Game.Buildings.InstalledUpgrade>(entity, true))
                    {
                        ulong link = OutcomeLink(item.m_Upgrade);
                        if (link != 0) upgrades.Add(SectorPrecision.Mix(link) ^ item.m_OptionMask);
                    }
                hash.Add(upgrades.Value);
            }
            if ((kind & (KindEdge | KindNode)) != 0)
                NetworkOutcome(entity, kind, ref hash);
            if ((kind & KindBlock) != 0)
                ZoneOutcome(entity, ref hash);
            if (em.HasBuffer<Game.Areas.Node>(entity))
            {
                var boundary = new AreaBoundaryHash();
                foreach (var node in em.GetBuffer<Game.Areas.Node>(entity, true))
                    boundary.Add(node.m_Position, node.m_Elevation);
                hash.Add(boundary.Value);
            }
            if ((kind & KindRoute) != 0)
            {
                hash.Add(em.GetComponentData<Game.Routes.Route>(entity).m_OptionMask);
                if (em.HasComponent<Game.Routes.Color>(entity))
                {
                    var color = em.GetComponentData<Game.Routes.Color>(entity).m_Color;
                    hash.Add(color.r | (ulong)color.g << 8 | (ulong)color.b << 16 | (ulong)color.a << 24);
                }
                // Unlike connected edges, the waypoint sequence is meaningful.
                if (em.HasBuffer<Game.Routes.RouteWaypoint>(entity))
                    foreach (var waypoint in em.GetBuffer<Game.Routes.RouteWaypoint>(entity, true))
                        hash.Add(OutcomeLink(waypoint.m_Waypoint));
            }
            if (em.HasComponent<Game.Routes.Waypoint>(entity))
            {
                hash.Add(unchecked((ulong)em.GetComponentData<Game.Routes.Waypoint>(entity).m_Index));
                if (em.HasComponent<Game.Routes.Position>(entity))
                    hash.Point(em.GetComponentData<Game.Routes.Position>(entity).m_Position);
                if (em.HasComponent<Game.Routes.Connected>(entity))
                    hash.Add(OutcomeLink(em.GetComponentData<Game.Routes.Connected>(entity).m_Connected));
            }
            return hash.Value;
        }

        private void NetworkOutcome(Entity entity, byte kind, ref OutcomeHash hash)
        {
            var em = EntityManager;
            var links = new OutcomeSet();
            if ((kind & KindNode) != 0)
            {
                var node = em.GetComponentData<Node>(entity);
                hash.Point(node.m_Position);
                hash.Rotation(node.m_Rotation);
                if (em.HasBuffer<ConnectedEdge>(entity))
                    foreach (var item in em.GetBuffer<ConnectedEdge>(entity, true))
                    {
                        ulong link = OutcomeLink(item.m_Edge);
                        if (link != 0) links.Add(link);
                    }
            }
            if ((kind & KindEdge) != 0)
            {
                var edge = em.GetComponentData<Edge>(entity);
                hash.Add(OutcomeLink(edge.m_Start));
                hash.Add(OutcomeLink(edge.m_End));
                if (em.HasComponent<Curve>(entity))
                {
                    var c = em.GetComponentData<Curve>(entity).m_Bezier;
                    hash.Point(c.a);
                    hash.Point(c.b);
                    hash.Point(c.c);
                    hash.Point(c.d);
                }
                if (em.HasBuffer<ConnectedNode>(entity))
                    foreach (var item in em.GetBuffer<ConnectedNode>(entity, true))
                    {
                        ulong link = OutcomeLink(item.m_Node);
                        if (link == 0) continue;
                        var entry = new OutcomeHash();
                        entry.Add(link);
                        entry.Number(item.m_CurvePosition, 1000);
                        links.Add(entry.Value);
                    }
            }
            hash.Add(links.Value);
            if (em.HasComponent<Game.Net.Elevation>(entity))
            {
                var height = em.GetComponentData<Game.Net.Elevation>(entity).m_Elevation;
                hash.Number(height.x);
                hash.Number(height.y);
            }
            if (em.HasComponent<Upgraded>(entity))
                hash.Upgrade(em.GetComponentData<Upgraded>(entity));
        }

        private void ZoneOutcome(Entity entity, ref OutcomeHash hash)
        {
            var em = EntityManager;
            var block = em.GetComponentData<Block>(entity);
            hash.Point(block.m_Position);
            hash.ZoneShape(block);
            if (!em.HasBuffer<Cell>(entity)) return;
            var zones = World.GetExistingSystemManaged<Game.Prefabs.ZoneSystem>();
            // ZoneType indices are local. Ignore occupancy, preview and other cell flags.
            foreach (var cell in em.GetBuffer<Cell>(entity, true))
            {
                if (cell.m_Zone.Equals(ZoneType.None)) { hash.Add(0); continue; }
                var prefab = zones == null ? Entity.Null : zones.GetPrefab(cell.m_Zone);
                hash.Add(prefab == Entity.Null ? ulong.MaxValue : GetCachedPrefabHash(prefab));
            }
        }
    }
}
