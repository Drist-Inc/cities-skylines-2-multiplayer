using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using CS2M.Commands.Data.Tools;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Rendering;
using Unity.Entities;
using Unity.Mathematics;
using NetHeight = Game.Net.Elevation;
using ObjectHeight = Game.Objects.Elevation;

namespace CS2M.Systems
{
    internal static partial class TransformSync
    {
        internal static Func<World, Entity, bool> CanMove;
        internal static Action<Entity, Transform> Moved;

        private static ObjectDefinitionDto Pose(float3 position, quaternion rotation) => new()
        {
            PosX = position.x, PosY = position.y, PosZ = position.z,
            RotX = rotation.value.x, RotY = rotation.value.y, RotZ = rotation.value.z, RotW = rotation.value.w
        };

        private static float3 Position(ObjectDefinitionDto p) => new(p.PosX, p.PosY, p.PosZ);
        private static quaternion Rotation(ObjectDefinitionDto p) => new(p.RotX, p.RotY, p.RotZ, p.RotW);
        private static Bezier4x3 Bezier(NetCourseDto c) => new(
            new float3(c.Ax, c.Ay, c.Az), new float3(c.Bx, c.By, c.Bz),
            new float3(c.Cx, c.Cy, c.Cz), new float3(c.Dx, c.Dy, c.Dz));

        private static SerializedToolDefinition Read(NetworkEntityRegistrySystem registry, Entity e)
        {
            var em = registry.EntityManager;
            if (!Live(em, e)) return null;
            ulong id = Id(registry, e);
            if (id == 0) return null;
            var move = new MoveProperties();
            var d = new SerializedToolDefinition { OriginalNetId = id, Move = move };
            if (em.HasComponent<Edge>(e) && em.HasComponent<Curve>(e))
            {
                move.Kind = MovedKind.Edge;
                var edge = em.GetComponentData<Edge>(e);
                var curve = em.GetComponentData<Curve>(e).m_Bezier;
                d.NetCourse = new NetCourseDto
                {
                    Start = new CoursePosDto { EntityNetId = Id(registry, edge.m_Start) },
                    End = new CoursePosDto { EntityNetId = Id(registry, edge.m_End) },
                    Ax = curve.a.x, Ay = curve.a.y, Az = curve.a.z,
                    Bx = curve.b.x, By = curve.b.y, Bz = curve.b.z,
                    Cx = curve.c.x, Cy = curve.c.y, Cz = curve.c.z,
                    Dx = curve.d.x, Dy = curve.d.y, Dz = curve.d.z
                };
            }
            else if (em.HasComponent<Node>(e))
            {
                move.Kind = MovedKind.Node;
                var node = em.GetComponentData<Node>(e);
                d.ObjectDef = Pose(node.m_Position, node.m_Rotation);
            }
            else if (em.HasComponent<Game.Areas.Surface>(e) && em.HasComponent<Game.Areas.Geometry>(e) &&
                em.HasBuffer<Game.Areas.Node>(e))
            {
                move.Kind = MovedKind.Surface;
                d.ObjectDef = Pose(em.GetComponentData<Game.Areas.Geometry>(e).m_CenterPosition, quaternion.identity);
                var nodes = em.GetBuffer<Game.Areas.Node>(e, true);
                if (nodes.Length > 1024) return null;
                d.AreaNodes = new List<AreaNodeDto>(nodes.Length);
                foreach (var n in nodes)
                    d.AreaNodes.Add(new AreaNodeDto
                    {
                        X = n.m_Position.x, Y = n.m_Position.y, Z = n.m_Position.z, Elevation = n.m_Elevation
                    });
            }
            else if (em.HasComponent<Transform>(e) && (em.HasComponent<Static>(e) ||
                     em.HasComponent<Tree>(e) || em.HasComponent<Game.Buildings.Building>(e)))
            {
                move.Kind = MovedKind.Object;
                var t = em.GetComponentData<Transform>(e);
                d.ObjectDef = Pose(t.m_Position, t.m_Rotation);
                if (em.HasComponent<Attached>(e))
                {
                    var parent = em.GetComponentData<Attached>(e).m_Parent;
                    d.AttachedNetId = Id(registry, parent);
                    if (parent != Entity.Null && d.AttachedNetId == 0) return null;
                }
                if (em.HasComponent<ObjectHeight>(e))
                {
                    var h = em.GetComponentData<ObjectHeight>(e);
                    move.Elevated = true;
                    move.ElevationX = h.m_Elevation;
                    move.ElevationFlags = (int)h.m_Flags;
                }
            }
            else return null;

            if (move.Kind is MovedKind.Node or MovedKind.Edge && em.HasComponent<NetHeight>(e))
            {
                var h = em.GetComponentData<NetHeight>(e).m_Elevation;
                move.Elevated = true;
                move.ElevationX = h.x;
                move.ElevationY = h.y;
            }
            return d;
        }

        private static bool Same(SerializedToolDefinition a, SerializedToolDefinition b)
        {
            if (a == null || b == null || a.OriginalNetId != b.OriginalNetId ||
                a.AttachedNetId != b.AttachedNetId || a.Move.Kind != b.Move.Kind ||
                a.Move.Elevated != b.Move.Elevated || a.Move.ElevationFlags != b.Move.ElevationFlags ||
                a.Move.ElevationX != b.Move.ElevationX || a.Move.ElevationY != b.Move.ElevationY) return false;
            if (a.NetCourse != null)
            {
                var x = Bezier(a.NetCourse);
                var y = Bezier(b.NetCourse);
                return !CurveChanged(x, y) &&
                    a.NetCourse.Start.EntityNetId == b.NetCourse.Start.EntityNetId &&
                    a.NetCourse.End.EntityNetId == b.NetCourse.End.EntityNetId;
            }
            if (!Position(a.ObjectDef).Equals(Position(b.ObjectDef)) ||
                !Rotation(a.ObjectDef).value.Equals(Rotation(b.ObjectDef).value)) return false;
            if (a.AreaNodes == null) return true;
            if (a.AreaNodes.Count != b.AreaNodes.Count) return false;
            for (int i = 0; i < a.AreaNodes.Count; i++)
            {
                var x = a.AreaNodes[i];
                var y = b.AreaNodes[i];
                if (x.X != y.X || x.Y != y.Y || x.Z != y.Z || x.Elevation != y.Elevation) return false;
            }
            return true;
        }

        // A parent proof in a batch can belong to a different object. Verify the
        // link on each target before allowing the batch to mutate the world.
        internal static bool MatchesAttachment(SerializedToolDefinition d, ulong actualParent)
        {
            ulong previous = d.Move.PreviousAttachedNetId;
            if (actualParent == 0) return previous == 0 && d.AttachedNetId == 0;
            if (d.Move.Kind != MovedKind.Object || actualParent == d.OriginalNetId) return false;
            return previous == 0 ? actualParent == d.AttachedNetId :
                d.AttachedNetId == 0 && actualParent == previous;
        }

        internal static string Apply(ToolActionCommand cmd, NetworkEntityRegistrySystem registry)
        {
            // Validate every target before changing any of them. A segment may move
            // control points but must never rewire its endpoints or change prefab.
            var before = new List<SerializedToolDefinition>();
            foreach (var d in cmd.Definitions)
            {
                if (!registry.TryGetEntity(d.OriginalNetId, out var e)) return "Missing movement target";
                var old = Read(registry, e);
                if (d.Move.Kind == MovedKind.Object && CanMove?.Invoke(registry.World, e) == false)
                    return "Transform lock cannot be updated";
                if (old == null || old.OriginalNetId != d.OriginalNetId || old.Move.Kind != d.Move.Kind ||
                    !MatchesAttachment(d, old.AttachedNetId) ||
                    old.AttachedNetId != 0 && !cmd.References.Exists(r => r.NetId == old.AttachedNetId) ||
                    old.AreaNodes?.Count != d.AreaNodes?.Count ||
                    old.NetCourse?.Start.EntityNetId != d.NetCourse?.Start.EntityNetId ||
                    old.NetCourse?.End.EntityNetId != d.NetCourse?.End.EntityNetId)
                    return "Movement topology changed";
                before.Add(old);
            }
            try { Write(registry, cmd.Definitions); }
            catch
            {
                Write(registry, before);
                throw;
            }
            return null;
        }

        private static void Write(NetworkEntityRegistrySystem registry, List<SerializedToolDefinition> changes)
        {
            var em = registry.EntityManager;
            var updated = new HashSet<Entity>();
            var objects = new List<Entity>();
            foreach (var d in changes)
            {
                if (!registry.TryGetEntity(d.OriginalNetId, out var e)) continue;
                updated.Add(e);
                var m = d.Move;
                switch (m.Kind)
                {
                    case MovedKind.Edge:
                        var curve = em.GetComponentData<Curve>(e);
                        curve.m_Bezier = Bezier(d.NetCourse);
                        em.SetComponentData(e, curve);
                        MarkEdge(em, e, updated);
                        break;
                    case MovedKind.Node:
                        var node = em.GetComponentData<Node>(e);
                        var delta = Position(d.ObjectDef) - node.m_Position;
                        node.m_Position = Position(d.ObjectDef);
                        node.m_Rotation = Rotation(d.ObjectDef);
                        em.SetComponentData(e, node);
                        if (em.HasComponent<NodeGeometry>(e))
                        {
                            var geometry = em.GetComponentData<NodeGeometry>(e);
                            geometry.m_Bounds += delta;
                            geometry.m_Offset += delta.y;
                            em.SetComponentData(e, geometry);
                        }
                        if (em.HasBuffer<ConnectedEdge>(e))
                        {
                            var edges = em.GetBuffer<ConnectedEdge>(e, true);
                            for (int i = 0; i < edges.Length; i++) MarkEdge(em, edges[i].m_Edge, updated);
                        }
                        break;
                    case MovedKind.Object:
                        var t = em.GetComponentData<Transform>(e);
                        var shift = Position(d.ObjectDef) - t.m_Position;
                        t.m_Position = Position(d.ObjectDef);
                        t.m_Rotation = Rotation(d.ObjectDef);
                        em.SetComponentData(e, t);
                        if (em.HasComponent<CullingInfo>(e))
                        {
                            var info = em.GetComponentData<CullingInfo>(e);
                            info.m_Bounds += shift;
                            em.SetComponentData(e, info);
                        }
                        SetParent(registry, e, d.AttachedNetId, updated);
                        Height(em, e, m.Elevated, new ObjectHeight
                        {
                            m_Elevation = m.ElevationX, m_Flags = (Game.Objects.ElevationFlags)m.ElevationFlags
                        });
                        objects.Add(e);
                        break;
                    case MovedKind.Surface:
                        var g = em.GetComponentData<Game.Areas.Geometry>(e);
                        g.m_Bounds += Position(d.ObjectDef) - g.m_CenterPosition;
                        g.m_CenterPosition = Position(d.ObjectDef);
                        em.SetComponentData(e, g);
                        var nodes = em.GetBuffer<Game.Areas.Node>(e);
                        for (int i = 0; i < nodes.Length; i++)
                        {
                            var n = d.AreaNodes[i];
                            var nodeData = nodes[i];
                            nodeData.m_Position = new float3(n.X, n.Y, n.Z);
                            nodeData.m_Elevation = n.Elevation;
                            nodes[i] = nodeData;
                        }
                        break;
                }
                if (m.Kind is MovedKind.Node or MovedKind.Edge)
                    Height(em, e, m.Elevated, new NetHeight { m_Elevation = new float2(m.ElevationX, m.ElevationY) });
                registry.MarkMoved(e);
            }
            // Owner-relative transform locks require the entire group in its final pose.
            foreach (var e in objects) Moved?.Invoke(e, em.GetComponentData<Transform>(e));
            foreach (var e in updated)
            {
                if (e == Entity.Null || !em.Exists(e) || em.HasComponent<Deleted>(e)) continue;
                em.AddComponent<Updated>(e);
                em.AddComponent<BatchesUpdated>(e);
            }
        }

        private static void Height<T>(EntityManager em, Entity e, bool enabled, T value) where T : unmanaged, IComponentData
        {
            if (enabled)
            {
                if (em.HasComponent<T>(e)) em.SetComponentData(e, value);
                else em.AddComponentData(e, value);
            }
            else if (em.HasComponent<T>(e)) em.RemoveComponent<T>(e);
        }

        private static void SetParent(NetworkEntityRegistrySystem registry, Entity e, ulong id, HashSet<Entity> updated)
        {
            var em = registry.EntityManager;
            if (!em.HasComponent<Attached>(e)) return;
            var link = em.GetComponentData<Attached>(e);
            var parent = Entity.Null;
            if (id != 0 && !registry.TryGetEntity(id, out parent))
                throw new InvalidOperationException("Missing movement parent");
            if (parent == link.m_Parent) return;
            if (link.m_Parent != Entity.Null && em.HasBuffer<SubObject>(link.m_Parent))
            {
                updated.Add(link.m_Parent);
                var children = em.GetBuffer<SubObject>(link.m_Parent);
                for (int i = children.Length - 1; i >= 0; i--)
                    if (children[i].m_SubObject == e) children.RemoveAt(i);
            }
            // Only rollback of a local detach can restore an attachment.
            if (parent != Entity.Null && em.HasBuffer<SubObject>(parent))
            {
                updated.Add(parent);
                var children = em.GetBuffer<SubObject>(parent);
                int i = 0;
                while (i < children.Length && children[i].m_SubObject != e) i++;
                if (i == children.Length) children.Add(new SubObject { m_SubObject = e });
            }
            link.m_Parent = parent;
            em.SetComponentData(e, link);
        }

        private static void MarkEdge(EntityManager em, Entity e, HashSet<Entity> updated)
        {
            if (e == Entity.Null || !em.HasComponent<Edge>(e)) return;
            updated.Add(e);
            var edge = em.GetComponentData<Edge>(e);
            updated.Add(edge.m_Start);
            updated.Add(edge.m_End);
            if (em.HasComponent<Aggregated>(e)) updated.Add(em.GetComponentData<Aggregated>(e).m_Aggregate);
        }
    }
}
