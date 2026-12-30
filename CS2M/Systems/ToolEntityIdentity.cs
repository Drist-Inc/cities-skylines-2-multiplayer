using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Tools;
using Game.Zones;
using Unity.Entities;
using Unity.Mathematics;
using PrefabRef = Game.Prefabs.PrefabRef;

namespace CS2M.Systems
{
    // Extra evidence for colliding creation keys only. Equal descriptions must
    // remain ambiguous: never use entity indices or the order of ECS buffers.
    internal static class ToolEntityIdentity
    {
        private static int Quantize(float value, float scale) => (int)math.round(value * scale);

        private static string Vector(float3 value, float scale = 10) =>
            FormattableString.Invariant($"{Quantize(value.x, scale)},{Quantize(value.y, scale)},{Quantize(value.z, scale)}");

        private static string Orientation(quaternion rotation) =>
            Vector(math.forward(rotation), 100) + "/" + Vector(math.mul(rotation, new float3(0, 1, 0)), 100);

        internal static string Describe(EntityManager em, Entity entity, PrefabTableSystem prefabs,
            Func<Entity, string> witnessAnchor = null, quaternion? proposedRotation = null)
        {
            bool Live(Entity e) => e != Entity.Null && em.Exists(e) &&
                !em.HasComponent<Deleted>(e) && !em.HasComponent<Temp>(e);

            if (!Live(entity)) return string.Empty;
            var parts = new List<string>();

            // These slots belong to the authored asset, unlike the order in which
            // a SubObject or SubNet buffer is populated by parallel jobs.
            string Slots(Entity e)
            {
                string slots = string.Empty;
                if (em.HasComponent<Aligned>(e))
                    slots += FormattableString.Invariant($"a{em.GetComponentData<Aligned>(e).m_SubObjectIndex}");
                if (em.HasComponent<Fixed>(e))
                    slots += FormattableString.Invariant($"f{em.GetComponentData<Fixed>(e).m_Index}");
                if (em.HasComponent<SpawnLocation>(e))
                    slots += FormattableString.Invariant($"s{em.GetComponentData<SpawnLocation>(e).m_GroupIndex}");
                if (em.HasComponent<Game.Routes.Waypoint>(e))
                    slots += FormattableString.Invariant($"w{em.GetComponentData<Game.Routes.Waypoint>(e).m_Index}");
                return slots;
            }

            string NodePosition(Entity node) => Live(node) && em.HasComponent<Node>(node)
                ? Vector(em.GetComponentData<Node>(node).m_Position) : "?";

            // One hop only. Owners and connected edges may link back to this entity.
            string Anchor(Entity e)
            {
                string name = em.HasComponent<PrefabRef>(e)
                    ? prefabs.GetPrefabDebugName(em.GetComponentData<PrefabRef>(e).m_Prefab) : string.Empty;
                string key = FormattableString.Invariant($"{name.Length}:{name}/{Slots(e)}");
                if (witnessAnchor != null)
                {
                    // Only the witness path moves network coordinates out of the
                    // digest. Keep roles, slots, ownership and every child in it.
                    key += "/bound:" + witnessAnchor(e);
                    if (em.HasComponent<Edge>(e) || em.HasComponent<Node>(e)) return key;
                }
                if (em.HasComponent<Edge>(e))
                {
                    var edge = em.GetComponentData<Edge>(e);
                    key += "/edge:" + NodePosition(edge.m_Start) + ">" + NodePosition(edge.m_End);
                    if (em.HasComponent<Curve>(e))
                    {
                        var curve = em.GetComponentData<Curve>(e).m_Bezier;
                        key += "/" + Vector(curve.b) + "/" + Vector(curve.c);
                    }
                }
                else if (em.HasComponent<Node>(e))
                    key += "/node:" + NodePosition(e);
                else if (em.HasComponent<Transform>(e))
                {
                    var transform = em.GetComponentData<Transform>(e);
                    key += "/object:" + Vector(transform.m_Position) + "/" + Orientation(transform.m_Rotation);
                }
                else if (em.HasComponent<Block>(e))
                    key += "/block:" + Vector(em.GetComponentData<Block>(e).m_Position);
                else if (em.HasComponent<Game.Areas.Geometry>(e))
                    key += "/area:" + Vector(em.GetComponentData<Game.Areas.Geometry>(e).m_CenterPosition);
                return key;
            }

            string slot = Slots(entity);
            if (slot.Length > 0) parts.Add("slot:" + slot);
            if (em.HasComponent<Owner>(entity))
            {
                Entity owner = em.GetComponentData<Owner>(entity).m_Owner;
                if (Live(owner)) parts.Add("owner:" + Anchor(owner));
                else if (witnessAnchor != null) return string.Empty;
            }
            if (em.HasComponent<Attached>(entity))
            {
                var attachment = em.GetComponentData<Attached>(entity);
                if (Live(attachment.m_Parent))
                    parts.Add(FormattableString.Invariant($"attached:{Quantize(attachment.m_CurvePosition, 1000)}:{Anchor(attachment.m_Parent)}"));
                else if (witnessAnchor != null) return string.Empty;
            }
            if (em.HasComponent<Relative>(entity))
            {
                var relative = em.GetComponentData<Relative>(entity);
                int3 bone = relative.m_BoneIndex;
                parts.Add(FormattableString.Invariant($"relative:{bone.x},{bone.y},{bone.z}/{Vector(relative.m_Position, 100)}/{Orientation(relative.m_Rotation)}"));
            }
            if (em.HasComponent<Transform>(entity))
                parts.Add("rotation:" + Orientation(proposedRotation ?? em.GetComponentData<Transform>(entity).m_Rotation));

            if (em.HasBuffer<SubObject>(entity))
            {
                var children = em.GetBuffer<SubObject>(entity, true);
                for (int i = 0; i < children.Length; i++)
                {
                    Entity child = children[i].m_SubObject;
                    if (Live(child)) parts.Add("object:" + Anchor(child));
                    else if (witnessAnchor != null) return string.Empty;
                }
            }
            if (em.HasBuffer<SubNet>(entity))
            {
                var children = em.GetBuffer<SubNet>(entity, true);
                for (int i = 0; i < children.Length; i++)
                {
                    Entity child = children[i].m_SubNet;
                    if (Live(child)) parts.Add("network:" + Anchor(child));
                    else if (witnessAnchor != null) return string.Empty;
                }
            }
            if (em.HasComponent<Edge>(entity)) parts.Add("segment:" + Anchor(entity));
            int beforeEdges = parts.Count;
            if (em.HasBuffer<ConnectedEdge>(entity))
            {
                var edges = em.GetBuffer<ConnectedEdge>(entity, true);
                for (int i = 0; i < edges.Length; i++)
                {
                    Entity neighbor = edges[i].m_Edge;
                    if (!Live(neighbor) || !em.HasComponent<Edge>(neighbor))
                    {
                        if (witnessAnchor != null) return string.Empty;
                        continue;
                    }
                    var edge = em.GetComponentData<Edge>(neighbor);
                    string end = edge.m_Start == entity ? "start:" : edge.m_End == entity ? "end:" : "middle:";
                    parts.Add(end + Anchor(neighbor));
                }
            }
            if (beforeEdges == parts.Count && em.HasComponent<Node>(entity))
                parts.Add("isolated:" + Orientation(em.GetComponentData<Node>(entity).m_Rotation));
            if (em.HasComponent<Game.Net.Elevation>(entity))
            {
                float2 height = em.GetComponentData<Game.Net.Elevation>(entity).m_Elevation;
                parts.Add(FormattableString.Invariant($"height:{Quantize(height.x, 10)},{Quantize(height.y, 10)}"));
            }
            if (em.HasComponent<Block>(entity))
            {
                var block = em.GetComponentData<Block>(entity);
                parts.Add(FormattableString.Invariant($"block:{block.m_Size.x},{block.m_Size.y}/{Quantize(block.m_Direction.x, 100)},{Quantize(block.m_Direction.y, 100)}"));
                if (em.HasComponent<CurvePosition>(entity))
                {
                    float2 span = em.GetComponentData<CurvePosition>(entity).m_CurvePosition;
                    parts.Add(FormattableString.Invariant($"span:{Quantize(span.x, 1000)},{Quantize(span.y, 1000)}"));
                }
            }

            // Areas can have no Transform at all. Undirected boundary segments
            // preserve the shape regardless of winding and the first vertex.
            if (em.HasBuffer<Game.Areas.Node>(entity))
            {
                var nodes = em.GetBuffer<Game.Areas.Node>(entity, true);
                for (int i = 0; i < nodes.Length; i++)
                {
                    string a = Vector(nodes[i].m_Position);
                    string b = Vector(nodes[(i + 1) % nodes.Length].m_Position);
                    if (a == b) continue;
                    parts.Add("boundary:" + (string.CompareOrdinal(a, b) < 0 ? a + "/" + b : b + "/" + a));
                }
            }

            if (parts.Count == 0) return string.Empty;
            parts.Sort(StringComparer.Ordinal);
            var description = new StringBuilder();
            foreach (string part in parts)
                description.Append(FormattableString.Invariant($"{part.Length}:")).Append(part);
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(description.ToString())));
        }
    }
}
