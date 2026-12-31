using System;
using CS2M.Systems;
using Game.Common;
using Game.Net;
using Game.Tools;
using Unity.Entities;

namespace CS2M.Commands.Handler.City
{
    // The game stores the street name on an Aggregate. Only its individual
    // edges have network IDs. Reject a changed street after a split or merge.
    internal static class StreetName
    {
        private const int MaxEdges = 4096;

        internal static ulong[] Capture(NetworkEntityRegistrySystem registry, Entity street)
        {
            var em = registry.EntityManager;
            if (street == Entity.Null || !em.HasComponent<Aggregate>(street) ||
                em.HasComponent<Deleted>(street) || em.HasComponent<Temp>(street) ||
                !em.HasBuffer<AggregateElement>(street)) return null;
            var elements = em.GetBuffer<AggregateElement>(street, true);
            if (elements.Length == 0 || elements.Length > MaxEdges) return null;
            var ids = new ulong[elements.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                var edge = elements[i].m_Edge;
                if (!registry.TryGetNetId(edge, out ids[i]) || !em.HasComponent<Edge>(edge) ||
                    em.HasComponent<Deleted>(edge) || em.HasComponent<Temp>(edge) ||
                    !em.HasComponent<Aggregated>(edge) ||
                    em.GetComponentData<Aggregated>(edge).m_Aggregate != street) return null;
            }
            return Normalize(ids) ? ids : null;
        }

        internal static bool Normalize(ulong[] ids)
        {
            if (ids == null || ids.Length == 0 || ids.Length > MaxEdges) return false;
            Array.Sort(ids);
            if (ids[0] == 0) return false;
            for (int i = 1; i < ids.Length; i++)
                if (ids[i - 1] == ids[i]) return false;
            return true;
        }

        internal static bool Matches(ulong[] expected, ulong[] current)
        {
            if (current == null || expected.Length != current.Length) return false;
            for (int i = 0; i < current.Length; i++)
                if (expected[i] != current[i]) return false;
            return true;
        }

        internal static Entity Resolve(NetworkEntityRegistrySystem registry, ulong[] ids)
        {
            var em = registry.EntityManager;
            if (ids.Length == 0 || ids.Length > MaxEdges || !registry.TryGetEntity(ids[0], out var edge) ||
                !em.HasComponent<Aggregated>(edge)) return Entity.Null;
            var street = em.GetComponentData<Aggregated>(edge).m_Aggregate;
            return Matches(ids, Capture(registry, street)) ? street : Entity.Null;
        }
    }
}
