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
        // Move It writes directly into the live road, even before release.
        // Keep its working copy only for the synchronous Transform call. No
        // intermediate curve should rebuild zones, terrain or other networks.
        internal sealed class NetworkPreview
        {
            private readonly EntityManager _em;
            private readonly List<Entity> _edges = new(), _nodes = new(), _geometry = new(), _heights = new();
            private readonly Dictionary<Entity, NodeGeometry> _junctions = new();
            private readonly Dictionary<Entity, NetHeight> _elevations = new();
            internal readonly Dictionary<Entity, Curve> Curves = new();
            internal readonly Dictionary<Entity, Node> Nodes = new();
            internal bool Open { get; private set; }

            internal static bool Eligible(IEnumerable<SerializedToolDefinition> items)
            {
                bool edge = false;
                foreach (var item in items)
                {
                    if (item?.Move?.Kind == MovedKind.Edge) edge = true;
                    else if (item?.Move?.Kind != MovedKind.Node) return false;
                }
                return edge;
            }

            internal NetworkPreview(EntityManager em, IEnumerable<Entity> items)
            {
                _em = em;
                foreach (var item in items)
                {
                    if (em.HasComponent<Edge>(item)) _edges.Add(item);
                    else
                    {
                        _nodes.Add(item);
                        if (em.HasComponent<NodeGeometry>(item)) _geometry.Add(item);
                    }
                    if (em.HasComponent<NetHeight>(item)) _heights.Add(item);
                }
            }

            internal void Enter()
            {
                if (Open) return;
                Exchange();
                Open = true;
            }

            internal void Leave()
            {
                if (!Open) return;
                Exchange();
                Open = false;
            }

            private void Exchange()
            {
                Swap(_edges, Curves);
                Swap(_nodes, Nodes);
                Swap(_geometry, _junctions);
                Swap(_heights, _elevations);
            }

            private void Swap<T>(List<Entity> items, Dictionary<Entity, T> other) where T : unmanaged, IComponentData
            {
                foreach (var item in items)
                {
                    if (!_em.HasComponent<T>(item)) continue;
                    var current = _em.GetComponentData<T>(item);
                    if (other.TryGetValue(item, out var saved)) _em.SetComponentData(item, saved);
                    other[item] = current;
                }
            }
        }

        // A live drag can deform the terrain far outside the original and final
        // road footprints. Keep the area the pointer has already left.
        internal struct TerrainSweep
        {
            private float2 _min, _max;
            internal bool HasBounds { get; private set; }

            internal void Include(float2 point)
            {
                if (!math.all(math.isfinite(point)) || math.any(math.abs(point) > 100000f)) return;
                _min = HasBounds ? math.min(_min, point) : point;
                _max = HasBounds ? math.max(_max, point) : point;
                HasBounds = true;
            }

            internal void Include(Bezier4x3 curve)
            {
                // Bound the two halves by their control hulls. A control
                // point can be kilometres beyond any point on the road.
                // Refreshing that empty area can re-seat unrelated buildings.
                float2 ab = (curve.a.xz + curve.b.xz) * .5f;
                float2 bc = (curve.b.xz + curve.c.xz) * .5f;
                float2 cd = (curve.c.xz + curve.d.xz) * .5f;
                Include(curve.a.xz);
                Include(ab);
                Include((ab + bc) * .5f);
                Include((bc + cd) * .5f);
                Include(cd);
                Include(curve.d.xz);
            }

            private void Include(Bounds3 bounds)
            {
                // Empty junction geometry has default or inverted bounds.
                if (!math.all(bounds.min.xz < bounds.max.xz)) return;
                Include(bounds.min.xz);
                Include(bounds.max.xz);
            }

            // TerrainSystem draws the edge and its two junctions separately.
            // A corner can extend beyond the bounds of the centre curve.
            internal void IncludeGeometry(EntityManager em, Entity entity)
            {
                if (!em.Exists(entity) || em.HasComponent<Deleted>(entity)) return;
                if (em.HasComponent<EdgeGeometry>(entity))
                    Include(em.GetComponentData<EdgeGeometry>(entity).m_Bounds);
                if (em.HasComponent<StartNodeGeometry>(entity))
                    Include(em.GetComponentData<StartNodeGeometry>(entity).m_Geometry.m_Bounds);
                if (em.HasComponent<EndNodeGeometry>(entity))
                    Include(em.GetComponentData<EndNodeGeometry>(entity).m_Geometry.m_Bounds);
                if (em.HasComponent<NodeGeometry>(entity))
                    Include(em.GetComponentData<NodeGeometry>(entity).m_Bounds);
            }

            internal Bounds2 Bounds => new(_min - 16f, _max + 16f);

            internal void Refresh(World world)
            {
                if (HasBounds) world.GetExistingSystemManaged<Game.Simulation.TerrainSystem>()?.OnAreaChanged(Bounds);
            }
        }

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

        // Some tools interpolate neighbouring handles independently on each
        // axis. On an almost axis-aligned chord that can turn a short drag
        // into kilometres of extrapolation. Keep the bend offset from the
        // chord instead, but only where the tool actually used that formula.
        internal static bool StabilizeHandles(Bezier4x3 original, ref Bezier4x3 moved)
        {
            if (math.all(original.a == moved.a) && math.all(original.d == moved.d)) return false;
            bool changed = false;
            for (int axis = 0; axis < 3; axis++)
            {
                float span = original.d[axis] - original.a[axis];
                float next = moved.d[axis] - moved.a[axis];
                if (!math.isfinite(span) || !math.isfinite(next) || span == next && span != 0) continue;
                float b = original.b[axis] - original.a[axis];
                float c = original.c[axis] - original.a[axis];
                float bend = math.max(math.abs(b - span / 3), math.abs(c - span * (2f / 3)));
                if (bend <= math.max(.01f, 4f * math.min(math.abs(span), math.abs(next)))) continue;
                float expectedB = moved.a[axis] + next * (span == 0 ? .333f : b / span);
                float expectedC = moved.a[axis] + next * (span == 0 ? .667f : c / span);
                if (!Projected(moved.b[axis], expectedB) || !Projected(moved.c[axis], expectedC)) continue;
                float start = moved.a[axis] - original.a[axis];
                float end = moved.d[axis] - original.d[axis];
                moved.b[axis] = original.b[axis] + math.lerp(start, end, 1f / 3);
                moved.c[axis] = original.c[axis] + math.lerp(start, end, 2f / 3);
                changed = true;
            }
            return changed;

            static bool Projected(float actual, float expected) =>
                math.isfinite(expected) && math.abs(actual - expected) <= .002f + math.abs(expected) * .000002f;
        }

        internal static void StabilizeNeighbours(object action, IEnumerable<Entity> neighbours)
        {
            if (_active == null || !_active.Action.TryGetTarget(out var source) || !ReferenceEquals(source, action)) return;
            var em = World.DefaultGameObjectInjectionWorld.EntityManager;
            foreach (var entity in neighbours)
            {
                if (!_active.Before.TryGetValue(entity, out var before) || before.NetCourse == null ||
                    !Live(em, entity) || !em.HasComponent<Curve>(entity)) continue;
                var curve = em.GetComponentData<Curve>(entity);
                if (!StabilizeHandles(Bezier(before.NetCourse), ref curve.m_Bezier)) continue;
                curve.m_Length = MathUtils.Length(curve.m_Bezier);
                em.SetComponentData(entity, curve);
            }
        }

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

        private static void Write(NetworkEntityRegistrySystem registry, List<SerializedToolDefinition> changes,
            TerrainSweep terrain = default)
        {
            var em = registry.EntityManager;
            var updated = new HashSet<Entity>();
            var junctions = new HashSet<Entity>();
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
                        terrain.Include(curve.m_Bezier);
                        curve.m_Bezier = Bezier(d.NetCourse);
                        terrain.Include(curve.m_Bezier);
                        curve.m_Length = MathUtils.Length(curve.m_Bezier);
                        em.SetComponentData(e, curve);
                        var segment = em.GetComponentData<Edge>(e);
                        junctions.Add(segment.m_Start);
                        junctions.Add(segment.m_End);
                        MarkEdge(em, e, updated);
                        break;
                    case MovedKind.Node:
                        var node = em.GetComponentData<Node>(e);
                        terrain.Include(node.m_Position.xz);
                        var delta = Position(d.ObjectDef) - node.m_Position;
                        node.m_Position = Position(d.ObjectDef);
                        terrain.Include(node.m_Position.xz);
                        node.m_Rotation = Rotation(d.ObjectDef);
                        em.SetComponentData(e, node);
                        if (em.HasComponent<NodeGeometry>(e))
                        {
                            var geometry = em.GetComponentData<NodeGeometry>(e);
                            geometry.m_Bounds += delta;
                            geometry.m_Offset += delta.y;
                            em.SetComponentData(e, geometry);
                        }
                        junctions.Add(e);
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
            // A bend changes the junction cut on *both* sides of each endpoint.
            // Recompute the incident geometry in the same pass on all peers,
            // including rollback. Do not cascade into the rest of the network.
            foreach (var node in junctions) MarkIncidentEdges(em, node, updated);
            // Recompute the far cut of each incident edge as well. If a
            // connection there lacks Updated, the game can reuse the cut
            // from a transient local drag. Stop at this second ring.
            if (junctions.Count != 0)
            {
                var outer = new List<Entity>();
                foreach (var item in updated)
                    if (!junctions.Contains(item) && em.HasComponent<Node>(item)) outer.Add(item);
                foreach (var node in outer) MarkIncidentEdges(em, node, updated);
            }
            // Owner-relative transform locks require the entire group in its final pose.
            foreach (var e in objects) Moved?.Invoke(e, em.GetComponentData<Transform>(e));
            foreach (var e in updated)
            {
                if (e == Entity.Null || !em.Exists(e) || em.HasComponent<Deleted>(e)) continue;
                if (junctions.Count != 0) terrain.IncludeGeometry(em, e);
                em.AddComponent<Updated>(e);
                em.AddComponent<BatchesUpdated>(e);
            }
            if (terrain.HasBounds)
            {
                terrain.Refresh(registry.World);
                TerrainUpdates.Enqueue((ToolSyncState.Session, terrain, updated));
            }
        }

        private static void MarkIncidentEdges(EntityManager em, Entity node, HashSet<Entity> updated)
        {
            if (node == Entity.Null || !em.HasBuffer<ConnectedEdge>(node)) return;
            var edges = em.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < edges.Length; i++)
            {
                var edge = edges[i].m_Edge;
                if (!em.HasComponent<Edge>(edge)) continue;
                var data = em.GetComponentData<Edge>(edge);
                if (data.m_Start == node || data.m_End == node) MarkEdge(em, edge, updated);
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
