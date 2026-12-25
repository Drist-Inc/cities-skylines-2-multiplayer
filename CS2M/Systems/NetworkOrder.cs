using System;
using System.Collections.Generic;
using CS2M.Commands.Data.Tools;
using Game.Common;
using Game.Net;
using Game.Tools;
using Unity.Entities;
using NetData = Game.Prefabs.NetData;
using PrefabRef = Game.Prefabs.PrefabRef;
using RoadData = Game.Prefabs.RoadData;

namespace CS2M.Systems
{
    internal static class JunctionOrder
    {
        internal const int MaxDegree = 32;

        // FindNodePrefab keeps the first edge at equal priority. Preserve each
        // priority's slots, sorting only its tied candidates by stable NetId.
        internal static int[] Plan(ulong[] ids, float[] priorities)
        {
            if (ids == null || ids.Length < 2 || ids.Length > MaxDegree ||
                priorities?.Length != ids.Length) return null;
            var order = new int[ids.Length];
            bool changed = false;
            for (int i = 0; i < ids.Length; i++)
            {
                if (ids[i] == 0 || float.IsNaN(priorities[i]) || float.IsInfinity(priorities[i])) return null;
                for (int j = 0; j < i; j++)
                    if (ids[j] == ids[i]) return null;
                order[i] = i;
                int slot = i;
                for (int j = i - 1; j >= 0; --j)
                {
                    if (priorities[j] != priorities[i]) continue;
                    if (ids[order[j]] < ids[i]) break;
                    order[slot] = order[j];
                    slot = j;
                    changed = true;
                }
                order[slot] = i;
            }
            return changed ? order : null;
        }

        // Seed all endpoints before expanding. A node reachable from several
        // definitions is visited once, at its shortest distance from any seed.
        internal static void Visit<T>(IEnumerable<T> seeds, Func<T, T[]> inspect)
        {
            var seen = new HashSet<T>();
            var queue = new Queue<(T node, int depth)>();
            foreach (var node in seeds)
                if (seen.Add(node)) queue.Enqueue((node, 0));
            while (queue.Count != 0)
            {
                var (node, depth) = queue.Dequeue();
                var neighbors = inspect(node);
                if (depth == 2 || neighbors == null) continue;
                foreach (var other in neighbors)
                    if (seen.Add(other)) queue.Enqueue((other, depth + 1));
            }
        }
    }

    public partial class NetworkEntityRegistrySystem
    {
        internal void OrderJunctions(ToolActionCommand cmd)
        {
            if (cmd?.Definitions == null) return;
            var seeds = new List<Entity>();
            void Seed(ulong id)
            {
                if (id == 0 || !TryGetEntity(id, out var item) || !LiveBinding(item, out var back) || back != id)
                    return;
                if (EntityManager.HasComponent<Node>(item)) seeds.Add(item);
                else if (EntityManager.HasComponent<Road>(item) && EntityManager.HasComponent<Edge>(item))
                {
                    var road = EntityManager.GetComponentData<Edge>(item);
                    seeds.Add(road.m_Start);
                    seeds.Add(road.m_End);
                }
            }

            foreach (var def in cmd.Definitions)
            {
                if (def == null) continue;
                if ((def.Flags & (uint)CreationFlags.Delete) != 0)
                {
                    Seed(def.OriginalNetId);
                    continue;
                }
                if (def.NetCourse == null || !_prefabTable.TryResolvePrefab(def.Prefab, out var prefab) ||
                    !EntityManager.HasComponent<RoadData>(prefab)) continue;
                Seed(def.OriginalNetId);
                Seed(def.NetCourse.Start?.EntityNetId ?? 0);
                Seed(def.NetCourse.End?.EntityNetId ?? 0);
            }
            if (seeds.Count != 0) JunctionOrder.Visit(seeds, OrderRoadNode);
        }

        private bool LiveBinding(Entity entity, out ulong id) =>
            TryGetNetId(entity, out id) && id != 0 && TryGetEntity(id, out var back) && back == entity &&
            !EntityManager.HasComponent<Deleted>(entity) && !EntityManager.HasComponent<Temp>(entity) &&
            !EntityManager.HasComponent<Hidden>(entity);

        private bool PlainRoad(Entity entity, out Entity prefab)
        {
            prefab = Entity.Null;
            if (EntityManager.HasComponent<Owner>(entity) || EntityManager.HasComponent<Fixed>(entity) ||
                EntityManager.HasComponent<Game.Objects.Attached>(entity) || EntityManager.HasComponent<Roundabout>(entity) ||
                EntityManager.HasComponent<OutsideConnection>(entity) ||
                !EntityManager.HasComponent<PrefabRef>(entity)) return false;
            prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
            return EntityManager.Exists(prefab) && EntityManager.HasComponent<RoadData>(prefab) &&
                EntityManager.HasComponent<NetData>(prefab);
        }

        private Entity[] OrderRoadNode(Entity node)
        {
            if (!LiveBinding(node, out _) || !EntityManager.HasComponent<Node>(node) ||
                !EntityManager.HasBuffer<ConnectedEdge>(node) || !PlainRoad(node, out _)) return null;
            var edges = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            int count = edges.Length;
            if (count == 0 || count > JunctionOrder.MaxDegree) return null;
            var original = new ConnectedEdge[count];
            var neighbors = new Entity[count];
            var ids = new ulong[count];
            var priorities = new float[count];
            for (int i = 0; i < count; ++i)
            {
                original[i] = edges[i];
                var entity = original[i].m_Edge;
                if (!LiveBinding(entity, out ids[i]) || !EntityManager.HasComponent<Road>(entity) ||
                    !EntityManager.HasComponent<Edge>(entity) || !PlainRoad(entity, out var prefab)) return null;
                var edge = EntityManager.GetComponentData<Edge>(entity);
                // Skip the entire junction for a loop, mid-edge attachment,
                // missing endpoint or mixed network. Never sort a partial buffer.
                if ((edge.m_Start == node) == (edge.m_End == node)) return null;
                var other = edge.m_Start == node ? edge.m_End : edge.m_Start;
                if (!LiveBinding(other, out _) || !EntityManager.HasComponent<Node>(other)) return null;
                neighbors[i] = other;
                priorities[i] = EntityManager.GetComponentData<NetData>(prefab).m_NodePriority;
            }
            var order = JunctionOrder.Plan(ids, priorities);
            if (order == null) return neighbors;
            // Main thread, immediately before preview. Do not resize, enqueue
            // structural changes, or mark the junction for regeneration.
            var writable = EntityManager.GetBuffer<ConnectedEdge>(node, false);
            if (writable.Length != count) return null;
            for (int i = 0; i < count; ++i)
                if (writable[i].m_Edge != original[i].m_Edge) return null;
            for (int i = 0; i < count; ++i)
                if (order[i] != i) writable[i] = original[order[i]];
            return neighbors;
        }
    }
}
