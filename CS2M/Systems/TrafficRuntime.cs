using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using CS2M.Commands.Data.Tools;
using CS2M.Mods;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Edge = Game.Net.Edge;

namespace CS2M.Systems
{
    // The reviewed Traffic 0.2.14.2 jobs consume CreationDefinition, PriorityDefinition
    // and ConnectionDefinition in Generate* and apply their temporary buffers later.
    // Do not load an optional DLL or deserialize arbitrary component types from the wire.
    internal sealed class TrafficRuntime : IToolAdapter
    {
        private static readonly Guid ReviewedModule = new("64dc4c37-1d43-44b9-9c68-2aa762e2d6ae");
        private static IAdapter _adapter;
        private static Type _toolManaged, _toolActionBlocked;

        public string AssemblyName => "Traffic";

        public void Attach(IToolHooks hooks, Assembly assembly, ICollection<string> capabilities)
        {
            _adapter = null;
            if (assembly.ManifestModule.ModuleVersionId != ReviewedModule)
                throw new NotSupportedException("Unsupported lane data layout");
            Type Signs(string name) => assembly.GetType("Traffic.Components.PrioritySigns." + name, true);
            Type Lanes(string name) => assembly.GetType("Traffic.Components.LaneConnections." + name, true);
            var adapter = typeof(Adapter<,,,,,,,>).MakeGenericType(
                Signs("PriorityDefinition"), Signs("TempLanePriority"), Signs("LanePriority"),
                Lanes("ConnectionDefinition"), Lanes("TempLaneConnection"),
                Lanes("ModifiedLaneConnections"), Lanes("GeneratedConnection"),
                assembly.GetType("Traffic.Components.DataTemp", true));
            _toolManaged = assembly.GetType("Traffic.Components.ToolManaged", true);
            _toolActionBlocked = assembly.GetType("Traffic.Components.ToolActionBlocked", true);
            _adapter = (IAdapter)Activator.CreateInstance(adapter, true);
            capabilities.Add("Traffic/lanes.v1");
        }

        private interface IAdapter
        {
            TrafficEdit Capture(NetworkEntityRegistrySystem registry, Entity definition);
            bool Matches(NetworkEntityRegistrySystem registry, TrafficEdit edit, bool applied, out Entity owner);
            bool PreviewMatches(NetworkEntityRegistrySystem registry, Entity temporary, TrafficEdit edit);
            void Spawn(NetworkEntityRegistrySystem registry, Entity definition, TrafficEdit edit, Entity owner);
        }

        internal static TrafficEdit Capture(NetworkEntityRegistrySystem registry, Entity definition)
        {
            try { return _adapter?.Capture(registry, definition); }
            catch (Exception ex)
            {
                Log.Warn($"[ToolSync] Cannot capture Traffic edit: {ex.Message}");
                return null;
            }
        }

        internal static bool CanResolve(NetworkEntityRegistrySystem registry, TrafficEdit edit)
        {
            try { return _adapter?.Matches(registry, edit, false, out _) == true; }
            catch (Exception ex)
            {
                Log.Warn($"[ToolSync] Cannot resolve Traffic junction: {ex.Message}");
                return false;
            }
        }

        internal static bool AtNode(EntityManager em, Entity entity, NetCourseDto course)
        {
            if (!em.HasComponent<Game.Net.Node>(entity)) return false;
            var position = em.GetComponentData<Game.Net.Node>(entity).m_Position;
            return math.distancesq(position, new float3(course.Ax, course.Ay, course.Az)) <= 0.0001f;
        }

        internal static void Spawn(NetworkEntityRegistrySystem registry, Entity definition, TrafficEdit edit)
        {
            var adapter = _adapter;
            if (registry == null || adapter == null || !adapter.Matches(registry, edit, false, out var owner))
                throw new InvalidDataException("Traffic junction changed before replay.");
            adapter.Spawn(registry, definition, edit, owner);
        }

        // The native lane tool marks the original junction while it is selected.
        // Without this tag SyncCustomLaneConnectionsSystem replaces the generated
        // preview with a copy of the old turns when the junction has any overrides.
        internal static Entity BeginPreview(ToolActionCommand cmd, NetworkEntityRegistrySystem registry)
        {
            if (cmd.ToolName != TrafficTool.Connector) return Entity.Null;
            // ValidBatch requires the course and every connection to name the same node.
            var node = Resolve(registry, cmd.Definitions[0].OriginalNetId);
            var em = registry.EntityManager;
            if (_adapter == null || !em.HasComponent<Game.Net.Node>(node))
                throw new InvalidDataException("Missing Traffic junction.");
            var marker = ComponentType.ReadWrite(_toolManaged);
            if (em.HasComponent(node, marker)) return Entity.Null; // Local selection owns this tag.
            if (!em.AddComponent(node, marker)) throw new InvalidDataException("Cannot select Traffic junction.");
            return node;
        }

        internal static void EndPreview(EntityManager em, Entity ownedNode)
        {
            if (ownedNode != Entity.Null && em.Exists(ownedNode))
                em.RemoveComponent(ownedNode, ComponentType.ReadWrite(_toolManaged));
        }

        // GenerateTempConnectionsJob silently drops any destination missing from its
        // temp edge map. An empty override would then prohibit all turns on the lane.
        // Check the generated buffers before ApplyLaneConnectionsSystem changes the city.
        internal static string PreviewError(ToolActionCommand cmd, NetworkEntityRegistrySystem registry)
        {
            if (cmd.ToolName != TrafficTool.Connector) return null;
            try
            {
                var em = registry.EntityManager;
                using var query = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Net.Node>(),
                    ComponentType.ReadOnly<Temp>(), ComponentType.Exclude<Deleted>());
                using var nodes = query.ToEntityArray(Allocator.Temp);
                foreach (var def in cmd.Definitions)
                {
                    if (def.Extras?.Traffic is not { } edit) continue;
                    Entity node = Resolve(registry, edit.NodeNetId);
                    if (!em.HasComponent(node, ComponentType.ReadOnly(_toolManaged)))
                        return "Traffic junction selection changed";
                    Entity temporary = Entity.Null;
                    foreach (var candidate in nodes)
                    {
                        if (em.GetComponentData<Temp>(candidate).m_Original != node) continue;
                        if (temporary != Entity.Null) return "Ambiguous Traffic preview";
                        temporary = candidate;
                    }
                    if (temporary == Entity.Null) return "Missing Traffic junction preview";
                    if (em.HasComponent(temporary, ComponentType.ReadOnly(_toolActionBlocked)))
                        return "Traffic blocked this lane connection";
                    if (_adapter?.PreviewMatches(registry, temporary, edit) != true)
                        return $"Incomplete Traffic preview at edge #{edit.EdgeNetId}";
                }
                return null;
            }
            catch (Exception ex)
            {
                Log.Warn($"[ToolSync] Cannot verify Traffic preview: {ex.Message}");
                return "Invalid Traffic preview";
            }
        }

        internal static string Verify(ToolActionCommand cmd, NetworkEntityRegistrySystem registry)
        {
            if (!TrafficTool.IsTool(cmd.ToolName)) return null;
            try
            {
                foreach (var d in cmd.Definitions)
                    if (d.Extras?.Traffic is { } edit && _adapter?.Matches(registry, edit, true, out _) != true)
                        return $"Traffic edit was not applied at edge #{edit.EdgeNetId}";
                return null;
            }
            catch (Exception ex)
            {
                Log.Warn($"[ToolSync] Cannot verify Traffic result: {ex.Message}");
                return "Unknown Traffic result";
            }
        }

        private static T Read<T>(object value, string name) => (T)value.GetType().GetField(name).GetValue(value);

        private static void Set(object value, string name, object data)
        {
            var field = value.GetType().GetField(name);
            field.SetValue(value, field.FieldType.IsEnum ? Enum.ToObject(field.FieldType, data) : data);
        }

        private static ulong Id(NetworkEntityRegistrySystem registry, Entity entity) =>
            registry.TryGetNetId(entity, out ulong id) && id != 0 ? id :
                throw new InvalidDataException("Unregistered Traffic road entity.");

        private static Entity Resolve(NetworkEntityRegistrySystem registry, ulong id)
        {
            var em = registry.World.EntityManager;
            if (!registry.TryGetEntity(id, out var entity) || !em.Exists(entity) ||
                em.HasComponent<Deleted>(entity) || em.HasComponent<Temp>(entity) || Id(registry, entity) != id)
                throw new InvalidDataException("Missing Traffic road entity.");
            return entity;
        }

        private static TrafficLane Lane(int index, int2 group, float3 position) => checked(new TrafficLane
        {
            Index = (byte)index, Carriageway = (byte)group.x, Group = (byte)group.y,
            X = position.x, Y = position.y, Z = position.z
        });

        private static TrafficLane Source(object row) =>
            Lane(Read<int>(row, "laneIndex"), Read<int2>(row, "carriagewayAndGroup"), Read<float3>(row, "lanePosition"));

        private static float3 Position(TrafficLane lane) => new(lane.X, lane.Y, lane.Z);

        private static bool JunctionEdge(EntityManager em, Entity node, Entity edge)
        {
            if (!em.HasComponent<Edge>(edge) || !em.HasComponent<Game.Net.Composition>(edge)) return false;
            var e = em.GetComponentData<Edge>(edge);
            if (e.m_Start != node && e.m_End != node) return false;
            var links = em.GetBuffer<ConnectedEdge>(node, true);
            foreach (var link in links) if (link.m_Edge == edge) return true;
            return false;
        }

        private static bool HasSignLane(EntityManager em, Entity edge, TrafficPriority sign)
        {
            var composition = em.GetComponentData<Game.Net.Composition>(edge).m_Edge;
            if (!em.HasBuffer<NetCompositionLane>(composition)) return false;
            foreach (var lane in em.GetBuffer<NetCompositionLane>(composition, true))
                if (lane.m_Index == sign.Index && lane.m_Group == sign.Group && lane.m_Carriageway == sign.Carriageway)
                    return true;
            return false;
        }

        private static TrafficLane Connector(EntityManager em, Entity node, Entity edge, byte index)
        {
            // Traffic.GetAdditionalLaneDetails indexes this buffer with the low byte of
            // the PathNode index and mirrors the lateral offset at the start of an edge.
            if (!em.HasComponent<Edge>(edge) || !em.HasComponent<Game.Net.Composition>(edge) ||
                em.HasComponent<Deleted>(edge)) return null;
            var segment = em.GetComponentData<Edge>(edge);
            if (segment.m_Start != node && segment.m_End != node) return null;
            var composition = em.GetComponentData<Game.Net.Composition>(edge).m_Edge;
            if (!em.HasBuffer<NetCompositionLane>(composition)) return null;
            var lanes = em.GetBuffer<NetCompositionLane>(composition, true);
            if (index >= lanes.Length) return null;
            var lane = lanes[index];
            var position = lane.m_Position;
            position.x = TrafficLane.ConnectorX(position.x, segment.m_End == node);
            return Lane(index, new int2(lane.m_Carriageway, lane.m_Group), position);
        }

        private static TrafficLane LocalLane(EntityManager em, Entity node, Entity edge, TrafficLane row)
        {
            var canonical = Connector(em, node, edge, row.Index);
            if (canonical?.MatchesLocal(row) != true) throw new InvalidDataException("Changed Traffic lane composition.");
            return canonical;
        }

        private static TrafficPriority[] Signs<T>(EntityManager em, Entity entity)
            where T : unmanaged, IBufferElementData
        {
            var buffer = em.GetBuffer<T>(entity, true);
            if (buffer.Length > TrafficEdit.Limit) throw new InvalidDataException("Too many Traffic priorities.");
            var result = new TrafficPriority[buffer.Length];
            for (int i = 0; i < buffer.Length; i++)
            {
                object row = buffer[i];
                var lane = Read<int3>(row, "laneIndex");
                result[i] = new TrafficPriority
                {
                    Index = checked((byte)lane.x), Group = checked((byte)lane.y), Carriageway = checked((byte)lane.z),
                    Priority = Convert.ToByte(Read<object>(row, "priority")), IsEnd = Read<bool>(row, "isEnd")
                };
            }
            return result;
        }

        private static TrafficLink[] Links<T>(NetworkEntityRegistrySystem registry, Entity entity,
            Entity node, Entity edge, TrafficLane source, bool temporary = false) where T : unmanaged, IBufferElementData
        {
            var buffer = registry.World.EntityManager.GetBuffer<T>(entity, true);
            if (buffer.Length > TrafficEdit.Limit) throw new InvalidDataException("Too many Traffic lane links.");
            var result = new TrafficLink[buffer.Length];
            for (int i = 0; i < buffer.Length; i++)
            {
                object row = buffer[i];
                var indices = Read<int2>(row, "laneIndexMap");
                var groups = Read<int4>(row, "carriagewayAndGroupIndexMap");
                var positions = Read<float3x2>(row, "lanePositionMap");
                if (Read<Entity>(row, "sourceEntity") != edge ||
                    !source.MatchesLocal(Lane(indices.x, groups.xy, positions.c0)))
                    throw new InvalidDataException("Inconsistent Traffic link source.");
                Entity destination = Read<Entity>(row, "targetEntity");
                if (temporary)
                {
                    if (!registry.EntityManager.HasComponent<Temp>(destination))
                        throw new InvalidDataException("Missing Traffic preview destination.");
                    destination = registry.EntityManager.GetComponentData<Temp>(destination).m_Original;
                }
                result[i] = new TrafficLink
                {
                    TargetNetId = Id(registry, destination),
                    Target = LocalLane(registry.EntityManager, node, destination, Lane(indices.y, groups.zw, positions.c1)),
                    Method = (ushort)Read<PathMethod>(row, "method"), Unsafe = Read<bool>(row, "isUnsafe")
                };
            }
            return result;
        }

        // Close only over the local, known ECS component types. No raw Entity index,
        // UI lane handle or generated connection owner crosses the network.
        private sealed class Adapter<TPriority, TSign, TStoredSign, TConnection, TLink, TModified, TStoredLink, TDataTemp> : IAdapter
            where TPriority : unmanaged, IComponentData
            where TSign : unmanaged, IBufferElementData
            where TStoredSign : unmanaged, IBufferElementData
            where TConnection : unmanaged, IComponentData
            where TLink : unmanaged, IBufferElementData
            where TModified : unmanaged, IBufferElementData
            where TStoredLink : unmanaged, IBufferElementData
            where TDataTemp : unmanaged, IComponentData
        {
            private static TrafficPriority[] CurrentSigns(EntityManager em, Entity edge) =>
                em.HasBuffer<TStoredSign>(edge) ? Signs<TStoredSign>(em, edge) : Array.Empty<TrafficPriority>();

            private static TrafficLink[] CurrentLinks(NetworkEntityRegistrySystem registry, Entity node, Entity edge,
                TrafficLane source, out Entity owner)
            {
                owner = Entity.Null;
                var em = registry.World.EntityManager;
                if (!em.HasBuffer<TModified>(node)) return null;
                foreach (var item in em.GetBuffer<TModified>(node, true))
                {
                    object row = item;
                    if (Read<Entity>(row, "edgeEntity") != edge || Read<int>(row, "laneIndex") != source.Index)
                        continue;
                    if (owner != Entity.Null || !source.MatchesLocal(Source(row)))
                        throw new InvalidDataException("Ambiguous Traffic lane.");
                    owner = Read<Entity>(row, "modifiedConnections");
                    if (!em.Exists(owner) || em.HasComponent<Deleted>(owner) || !em.HasBuffer<TStoredLink>(owner))
                        throw new InvalidDataException("Missing local Traffic connection owner.");
                }
                return owner == Entity.Null ? null : Links<TStoredLink>(registry, owner, node, edge, source);
            }

            public TrafficEdit Capture(NetworkEntityRegistrySystem registry, Entity definition)
            {
                var em = registry.World.EntityManager;
                bool signs = em.HasComponent<TPriority>(definition);
                if (signs == em.HasComponent<TConnection>(definition)) return null;
                object data = signs ? (object)em.GetComponentData<TPriority>(definition) :
                    em.GetComponentData<TConnection>(definition);
                var node = Read<Entity>(data, "node");
                var edge = Read<Entity>(data, "edge");
                var edit = new TrafficEdit { NodeNetId = Id(registry, node), EdgeNetId = Id(registry, edge) };
                if (signs)
                {
                    if (!em.HasBuffer<TSign>(definition)) return null;
                    edit.Priorities = Signs<TSign>(em, definition);
                    edit.BeforePriorities = CurrentSigns(em, edge);
                }
                else
                {
                    edit.Source = LocalLane(em, node, edge, Source(data));
                    edit.Flags = Convert.ToByte(Read<object>(data, "flags"));
                    edit.BeforeLinks = CurrentLinks(registry, node, edge, edit.Source, out var owner);
                    if (Read<Entity>(data, "owner") != owner) return null;
                    if (em.HasBuffer<TLink>(definition)) edit.Links = Links<TLink>(registry, definition, node, edge, edit.Source);
                }
                return edit.IsWellFormed() ? edit : null;
            }

            private static string Describe(TrafficLink[] links)
            {
                if (links == null) return "default";
                if (links.Length == 0) return "blocked";
                var first = links[0];
                var t = first.Target;
                return $"{links.Length} turns, first=#{first.TargetNetId}/{t.Index} carriage={t.Carriageway} " +
                    $"group={t.Group} pos={Position(t)} method={first.Method} unsafe={first.Unsafe}";
            }

            private static bool CheckTurns(TrafficEdit edit, TrafficLink[] actual, string stage)
            {
                if (TrafficTool.SameLinks(edit.Links, actual)) return true;
                Log.Warn($"[ToolSync] Traffic {stage} edge=#{edit.EdgeNetId}/{edit.Source.Index} " +
                    $"expected {Describe(edit.Links)}, got {Describe(actual)}.");
                return false;
            }

            public bool PreviewMatches(NetworkEntityRegistrySystem registry, Entity temporary, TrafficEdit edit)
            {
                var em = registry.EntityManager;
                Entity edge = Resolve(registry, edit.EdgeNetId);
                if (!em.HasBuffer<TModified>(temporary)) return false;
                var original = em.GetComponentData<Temp>(temporary).m_Original;
                CurrentLinks(registry, original, edge, edit.Source, out Entity previous);
                var flags = edit.Flags == TrafficEdit.Remove ? TempFlags.Delete :
                    previous == Entity.Null ? TempFlags.Create : TempFlags.Modify;
                bool found = false;
                foreach (var item in em.GetBuffer<TModified>(temporary, true))
                {
                    object row = item;
                    Entity segment = Read<Entity>(row, "edgeEntity");
                    if (!em.HasComponent<Temp>(segment) || em.GetComponentData<Temp>(segment).m_Original != edge ||
                        Read<int>(row, "laneIndex") != edit.Source.Index) continue;
                    if (found || !edit.Source.MatchesLocal(Source(row))) return false;
                    found = true;
                    var owner = Read<Entity>(row, "modifiedConnections");
                    if (!em.HasComponent<TDataTemp>(owner)) return false;
                    object change = em.GetComponentData<TDataTemp>(owner);
                    // ApplyLaneConnectionsSystem deletes by DataTemp.original, not by lane.
                    var actual = Read<TempFlags>(change, "flags");
                    var originalOwner = Read<Entity>(change, "original");
                    if (originalOwner != previous || actual != flags)
                    {
                        Log.Warn($"[ToolSync] Traffic preview edge=#{edit.EdgeNetId}/{edit.Source.Index} " +
                            $"expected {flags} owner={previous}, got {actual} owner={originalOwner}.");
                        return false;
                    }
                    if (flags == TempFlags.Delete) continue;
                    var links = em.HasBuffer<TStoredLink>(owner)
                        ? Links<TStoredLink>(registry, owner, original, segment, edit.Source, true) : null;
                    if (!CheckTurns(edit, links, "preview")) return false;
                }
                return found;
            }

            public bool Matches(NetworkEntityRegistrySystem registry, TrafficEdit edit, bool applied, out Entity owner)
            {
                owner = Entity.Null;
                var em = registry.World.EntityManager;
                Entity node = Resolve(registry, edit.NodeNetId), edge = Resolve(registry, edit.EdgeNetId);
                if (!em.HasComponent<Game.Net.Node>(node) || !em.HasBuffer<ConnectedEdge>(node) ||
                    !JunctionEdge(em, node, edge)) return false;
                if (edit.Priorities != null)
                {
                    foreach (var sign in edit.Priorities)
                        if (!HasSignLane(em, edge, sign)) return false;
                    return TrafficTool.SameSigns(applied ? edit.Priorities : edit.BeforePriorities, CurrentSigns(em, edge));
                }
                var lane = edit.Source;
                if (Connector(em, node, edge, lane.Index)?.Same(lane) != true) return false;
                if (edit.Links != null)
                {
                    foreach (var link in edit.Links)
                    {
                        var target = Resolve(registry, link.TargetNetId);
                        if (!JunctionEdge(em, node, target) || Connector(em, node, target, link.Target.Index)?.Same(link.Target) != true)
                            return false;
                    }
                }
                var current = CurrentLinks(registry, node, edge, lane, out owner);
                return applied ? CheckTurns(edit, current, "commit") : TrafficTool.SameLinks(edit.BeforeLinks, current);
            }

            public void Spawn(NetworkEntityRegistrySystem registry, Entity definition, TrafficEdit edit, Entity owner)
            {
                var em = registry.World.EntityManager;
                Entity node = Resolve(registry, edit.NodeNetId), edge = Resolve(registry, edit.EdgeNetId);
                if (edit.Priorities != null)
                {
                    // GenerateTempPrioritiesJob only reads edge. laneHandle belongs to the local UI.
                    object priority = default(TPriority);
                    Set(priority, "node", node);
                    Set(priority, "edge", edge);
                    em.AddComponentData(definition, (TPriority)priority);
                    var signs = em.AddBuffer<TSign>(definition);
                    foreach (var sign in edit.Priorities)
                    {
                        object row = default(TSign);
                        Set(row, "laneIndex", new int3(sign.Index, sign.Group, sign.Carriageway));
                        Set(row, "priority", sign.Priority);
                        Set(row, "isEnd", sign.IsEnd);
                        signs.Add((TSign)row);
                    }
                    return;
                }

                object connection = default(TConnection);
                var from = edit.Source;
                Set(connection, "node", node);
                Set(connection, "edge", edge);
                Set(connection, "owner", owner);
                Set(connection, "laneIndex", (int)from.Index);
                Set(connection, "carriagewayAndGroup", new int2(from.Carriageway, from.Group));
                Set(connection, "lanePosition", Position(from));
                Set(connection, "flags", edit.Flags);
                em.AddComponentData(definition, (TConnection)connection);
                if (edit.Links == null) return;
                var links = em.AddBuffer<TLink>(definition);
                foreach (var link in edit.Links)
                {
                    // The Bezier and highlight flags are tool overlay data only.
                    var to = link.Target;
                    object row = default(TLink);
                    Set(row, "sourceEntity", edge);
                    Set(row, "targetEntity", Resolve(registry, link.TargetNetId));
                    Set(row, "laneIndexMap", new int2(from.Index, to.Index));
                    Set(row, "carriagewayAndGroupIndexMap", new int4(from.Carriageway, from.Group, to.Carriageway, to.Group));
                    Set(row, "lanePositionMap", new float3x2(Position(from), Position(to)));
                    Set(row, "method", link.Method);
                    Set(row, "isUnsafe", link.Unsafe);
                    links.Add((TLink)row);
                }
            }
        }
    }
}
