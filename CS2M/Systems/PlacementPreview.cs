using CS2M.API.Commands;
using Game;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Game.Zones;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using AreaNode = Game.Areas.Node;
using Transform = Game.Objects.Transform;

namespace CS2M.Systems
{
    // The local and remote tools share a Temp world. PostTool can clear the
    // replay flags before Rendering, so require evidence of a local update.
    internal readonly struct LocalToolSample
    {
        private readonly object _tool;
        private readonly int _frame, _session;

        internal LocalToolSample(object tool, int frame, int session) =>
            (_tool, _frame, _session) = (tool, frame, session);

        internal bool Owns(object active, int frame, int session) =>
            _tool != null && ReferenceEquals(active, _tool) && frame == _frame && session == _session;

        internal static bool Visible(TempFlags flags, bool original, bool brush, bool selection)
        {
            if ((flags & (TempFlags.Delete | TempFlags.Hidden | TempFlags.Duplicate | TempFlags.SubDetail)) != 0 ||
                !brush && (flags & TempFlags.Cancel) != 0) return false;
            if ((flags & (TempFlags.Create | TempFlags.Replace | TempFlags.Upgrade |
                TempFlags.Modify | TempFlags.Dragging)) != 0) return true;
            // A brush can be marked Cancel to stay transient. A selected block
            // carries its edits in the cell buffer. Ignore regenerated neighbours.
            if ((flags & TempFlags.Regenerate) != 0) return false;
            return brush || selection || !original && (flags & TempFlags.Select) == 0;
        }
    }

    public partial class ToolPreviewSystem : GameSystemBase
    {
        private EntityQuery _placementObjects, _placementEdges, _placementAreas, _placementZones;
        private EntityQuery _placementBrushes, _placementDefinitions, _modTemps;
        private PrefabSystem _placementPrefabs;
        private LocalToolSample _localSample;

        private static bool ExternalTool(ToolBaseSystem tool) =>
            tool.GetType().Assembly != typeof(ToolBaseSystem).Assembly;

        [HarmonyPatch(typeof(ToolSystem), "ToolUpdate")]
        private static class LocalToolUpdate
        {
            private static void Postfix(ToolSystem __instance, bool __runOriginal)
            {
                var tool = __instance.activeTool;
                if (!Command.IsMultiplayerActive || tool == null || !ExternalTool(tool)) return;
                var preview = __instance.World.GetExistingSystemManaged<ToolPreviewSystem>();
                if (preview == null) return;
                preview._localSample = __runOriginal && tool.Enabled
                    ? new LocalToolSample(tool, UnityEngine.Time.frameCount, ToolSyncState.Session)
                    : default;
            }
        }

        private bool CanSampleMod(ToolBaseSystem tool)
        {
            int frame = UnityEngine.Time.frameCount;
            if (!_localSample.Owns(tool, frame, ToolSyncState.Session) || ToolSyncState.PendingLocalAction != null)
                return false;
            // An explicit gesture from a tool adapter already described this preview.
            if (_preview.Count != 0 && _hover.frame == frame && ReferenceEquals(_hover.tool, tool)) return false;
            return PlayerCursorSystem.PointerOverWorld;
        }

        private void CreatePlacementQueries()
        {
            _placementPrefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            _placementObjects = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Transform>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Deleted>());
            _placementEdges = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Net.Edge>(),
                ComponentType.ReadOnly<Game.Net.Curve>(), ComponentType.Exclude<Deleted>());
            _placementAreas = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<AreaNode>(),
                ComponentType.Exclude<Deleted>());
            _placementZones = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Block>(),
                ComponentType.ReadOnly<Cell>(), ComponentType.Exclude<Deleted>());
            _placementBrushes = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Brush>(),
                ComponentType.Exclude<Deleted>());
            _placementDefinitions = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(),
                ComponentType.Exclude<Deleted>());
            // A single query emits each entity once even if it supplies several shapes.
            _modTemps = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Temp>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Game.Tools.Hidden>() },
                Any = new[]
                {
                    ComponentType.ReadOnly<Transform>(), ComponentType.ReadOnly<Game.Net.Edge>(),
                    ComponentType.ReadOnly<AreaNode>(), ComponentType.ReadOnly<Block>(),
                    ComponentType.ReadOnly<Brush>(), ComponentType.ReadOnly<BrushDefinition>(),
                    ComponentType.ReadOnly<Zoning>(), ComponentType.ReadOnly<ObjectDefinition>(),
                    ComponentType.ReadOnly<NetCourse>()
                }
            });
        }

        private void CapturePlacement()
        {
            ToolBaseSystem tool = _tools.activeTool;
            if (tool == null || _tools.applyMode == ApplyMode.Apply || _preview.Full) return;
            bool external = ExternalTool(tool);
            if (external ? !CanSampleMod(tool) : tool is BulldozeToolSystem or DefaultToolSystem or SelectionToolSystem)
                return;

            // Dedicated previews carry road/utility styling and single-lot collision warnings.
            if (tool is NetToolSystem net && net.prefab is RoadPrefab or PipelinePrefab or PowerLinePrefab)
                return;
            Entity singleBuilding = Entity.Null;
            if (tool is ObjectToolSystem obj && obj.actualMode == ObjectToolSystem.Mode.Create &&
                obj.prefab is BuildingPrefab building)
                _placementPrefabs.TryGetEntity(building, out singleBuilding);

            int before = _preview.Count;
            if (external)
            {
                bool dedicated = CaptureTemps(_modTemps, singleBuilding, true);
                if (!dedicated && before == _preview.Count && !_placementDefinitions.IsEmptyIgnoreFilter)
                    CaptureDefinitions(tool, singleBuilding);
                // Tools that edit an existing entity can have a selection but no
                // placement. Never substitute a hover for a more precise gesture.
                if (!dedicated && _preview.Count == 0 && !ToolSelection.TryPreview(tool, EntityManager, _preview))
                    CaptureToolHit();
                return;
            }
            if (tool is TerrainToolSystem || tool is ObjectToolSystem { actualMode: ObjectToolSystem.Mode.Brush })
                CaptureTemps(_placementBrushes);
            bool dedicatedLot = false;
            if (tool is ObjectToolSystem or UpgradeToolSystem or WaterToolSystem)
                dedicatedLot = CaptureTemps(_placementObjects, singleBuilding);
            if (tool is NetToolSystem || tool is ObjectToolSystem { actualMode: ObjectToolSystem.Mode.Stamp })
                CaptureTemps(_placementEdges);
            if (tool is AreaToolSystem || tool is ObjectToolSystem { actualMode: ObjectToolSystem.Mode.Stamp })
                CaptureTemps(_placementAreas);
            if (tool is ZoneToolSystem) CaptureTemps(_placementZones);

            // A definition can precede its snapped result. Routes also expose their proposed
            // stops this way, before the game computes the final path between them.
            if (!dedicatedLot && _preview.Count == before && !_placementDefinitions.IsEmptyIgnoreFilter)
                CaptureDefinitions(tool, singleBuilding);
        }

        private void CaptureToolHit()
        {
            // Use this tool's completed raycast. Do not issue another query or
            // change pick filters for a mod that owns its own selection.
            if (!_demolitionRaycast.GetRaycastResult(out RaycastResult result)) return;
            Entity e = result.m_Owner;
            if (e == Entity.Null || !EntityManager.Exists(e) || EntityManager.HasComponent<Deleted>(e) ||
                EntityManager.HasComponent<Temp>(e) || EntityManager.HasComponent<Game.Tools.Hidden>(e)) return;
            if (EntityManager.HasComponent<Game.Net.Node>(e) || EntityManager.HasComponent<Game.Net.Edge>(e) ||
                EntityManager.HasComponent<Game.Areas.Area>(e) || EntityManager.HasComponent<Game.Objects.Static>(e))
                _preview.AddTarget(EntityManager, e, false);
        }

        private bool CaptureTemps(EntityQuery query, Entity singleBuilding = default, bool external = false)
        {
            if (_preview.Full || query.IsEmptyIgnoreFilter) return false;
            // Read only the chunks for the active tool. No whole-city scan or per-item allocation.
            query.CompleteDependency();
            var entities = GetEntityTypeHandle();
            var temps = GetComponentTypeHandle<Temp>(true);
            using var chunks = query.ToArchetypeChunkArray(Allocator.Temp);
            Entity? deferred = null;
            foreach (var chunk in chunks)
            {
                var ids = chunk.GetNativeArray(entities);
                var values = chunk.GetNativeArray(ref temps);
                for (int i = 0; i < ids.Length && !_preview.Full; i++)
                {
                    Temp t = values[i];
                    if ((t.m_Flags & (TempFlags.Delete | TempFlags.Hidden | TempFlags.Duplicate |
                        TempFlags.SubDetail)) != 0) continue;
                    Entity e = ids[i];
                    if (external && !LocalToolSample.Visible(t.m_Flags, t.m_Original != Entity.Null,
                        EntityManager.HasComponent<Brush>(e) || EntityManager.HasComponent<BrushDefinition>(e),
                        EntityManager.HasComponent<Block>(e) || EntityManager.HasBuffer<AreaNode>(e) ||
                        EntityManager.HasComponent<Zoning>(e))) continue;
                    // The game marks the visible vegetation brush as Cancel to keep it
                    // transient. Its generated trees are separate, ordinary Temp objects.
                    if (!external && (t.m_Flags & TempFlags.Cancel) != 0 && !EntityManager.HasComponent<Brush>(e)) continue;
                    // Snapping regenerates neighbours. Zoning, however, always references
                    // the original block and puts selection flags on its temporary cells.
                    if (!external && t.m_Original != Entity.Null && (t.m_Flags & (TempFlags.Create | TempFlags.Replace |
                        TempFlags.Upgrade | TempFlags.Modify | TempFlags.Dragging)) == 0 &&
                        !EntityManager.HasComponent<Block>(e) && !EntityManager.HasBuffer<AreaNode>(e)) continue;
                    if (EntityManager.HasComponent<Owner>(e) && (t.m_Flags & TempFlags.Upgrade) == 0 &&
                        _tools.activeTool is not (UpgradeToolSystem or AreaToolSystem or
                            ObjectToolSystem { actualMode: ObjectToolSystem.Mode.Upgrade or ObjectToolSystem.Mode.Stamp }))
                        continue;
                    bool dedicated = singleBuilding != Entity.Null && t.m_Original == Entity.Null &&
                        (t.m_Flags & (TempFlags.Create | TempFlags.Upgrade)) == TempFlags.Create &&
                        EntityManager.HasComponent<Game.Buildings.Building>(e) &&
                        EntityManager.HasComponent<PrefabRef>(e) &&
                        EntityManager.GetComponentData<PrefabRef>(e).m_Prefab == singleBuilding;
                    AddPlacement(e, dedicated, ref deferred);
                }
                if (_preview.Full) break;
            }
            return deferred.HasValue && deferred.Value != Entity.Null;
        }

        private void CaptureDefinitions(ToolBaseSystem tool, Entity singleBuilding)
        {
            _placementDefinitions.CompleteDependency();
            var entities = GetEntityTypeHandle();
            bool external = ExternalTool(tool);
            var hidden = GetComponentTypeHandle<Game.Tools.Hidden>(true);
            var temporary = GetComponentTypeHandle<Temp>(true);
            var definitions = GetComponentTypeHandle<CreationDefinition>(true);
            using var chunks = _placementDefinitions.ToArchetypeChunkArray(Allocator.Temp);
            Entity? deferred = null;
            foreach (var chunk in chunks)
            {
                if (external && (chunk.Has(ref hidden) || chunk.Has(ref temporary))) continue;
                var ids = chunk.GetNativeArray(entities);
                var values = chunk.GetNativeArray(ref definitions);
                for (int i = 0; i < ids.Length && !_preview.Full; i++)
                {
                    CreationDefinition d = values[i];
                    if (external && d.m_Flags == CreationFlags.Select) continue;
                    if ((d.m_Flags & (CreationFlags.Permanent | CreationFlags.Delete |
                        CreationFlags.Hidden | CreationFlags.Duplicate)) != 0) continue;
                    if (d.m_Owner != Entity.Null && (d.m_Flags & (CreationFlags.Upgrade | CreationFlags.Stamping)) == 0 &&
                        tool is not (UpgradeToolSystem or AreaToolSystem)) continue;
                    Entity e = ids[i];
                    bool dedicated = singleBuilding != Entity.Null && d.m_Prefab == singleBuilding &&
                        d.m_Original == Entity.Null && d.m_Owner == Entity.Null &&
                        (d.m_Flags & (CreationFlags.Upgrade | CreationFlags.Relocate)) == 0 &&
                        EntityManager.HasComponent<ObjectDefinition>(e) &&
                        !EntityManager.GetComponentData<ObjectDefinition>(e).m_IsDecoration;
                    // Some in-place upgrades have only a target and new flags, no transform.
                    if (d.m_Original != Entity.Null &&
                        ((d.m_Flags & (CreationFlags.Upgrade | CreationFlags.Repair)) != 0 ||
                            EntityManager.HasComponent<Game.Net.Upgraded>(e)) &&
                        !EntityManager.HasComponent<ObjectDefinition>(e) && !EntityManager.HasComponent<NetCourse>(e))
                        _preview.AddTarget(EntityManager, d.m_Original, false);
                    else AddPlacement(e, dedicated, ref deferred);
                }
                if (_preview.Full) return;
            }
        }

        private void AddPlacement(Entity e, bool dedicated, ref Entity? deferred)
        {
            // BuildingPreviewSystem accepts exactly one matching root. If there are
            // several, include the first one too, without a second ECS pass.
            if (dedicated)
            {
                if (!deferred.HasValue) { deferred = e; return; }
                if (deferred.Value != Entity.Null)
                {
                    _preview.AddTarget(EntityManager, deferred.Value, false);
                    deferred = Entity.Null;
                }
            }
            _preview.AddTarget(EntityManager, e, false);
        }
    }

    internal sealed partial class ToolPreviewBatch
    {
        internal void AddTarget(EntityManager manager, Entity e, bool deleting)
        {
            if (Full || e == Entity.Null || !manager.Exists(e) || manager.HasComponent<Deleted>(e)) return;
            Entity prefab = manager.HasComponent<PrefabRef>(e) ? manager.GetComponentData<PrefabRef>(e).m_Prefab :
                manager.HasComponent<CreationDefinition>(e) ? manager.GetComponentData<CreationDefinition>(e).m_Prefab : Entity.Null;
            if (prefab != Entity.Null && !manager.Exists(prefab)) prefab = Entity.Null;

            if (manager.HasComponent<Game.Net.Curve>(e))
                Curve(manager.GetComponentData<Game.Net.Curve>(e).m_Bezier, NetWidth(manager, e, prefab), deleting);
            else if (manager.HasComponent<NetCourse>(e))
                Curve(manager.GetComponentData<NetCourse>(e).m_Curve, NetWidth(manager, e, prefab), deleting);
            else if (manager.HasComponent<Game.Net.Edge>(e))
            {
                var edge = manager.GetComponentData<Game.Net.Edge>(e);
                if (manager.HasComponent<Game.Net.Node>(edge.m_Start) && manager.HasComponent<Game.Net.Node>(edge.m_End))
                    Line(manager.GetComponentData<Game.Net.Node>(edge.m_Start).m_Position,
                        manager.GetComponentData<Game.Net.Node>(edge.m_End).m_Position, NetWidth(manager, e, prefab), deleting);
            }
            else if (manager.HasComponent<Game.Net.Node>(e))
                Point(manager.GetComponentData<Game.Net.Node>(e).m_Position, NetWidth(manager, e, prefab) * 0.5f, deleting);
            else if (manager.HasBuffer<AreaNode>(e))
            {
                bool closed = manager.HasComponent<Game.Areas.Area>(e) &&
                    (manager.GetComponentData<Game.Areas.Area>(e).m_Flags & Game.Areas.AreaFlags.Complete) != 0;
                AddBoundary(manager.GetBuffer<AreaNode>(e, true), closed, deleting);
            }
            else if (manager.HasComponent<Block>(e) && manager.HasBuffer<Cell>(e))
                AddZones(manager.GetComponentData<Block>(e), manager.GetBuffer<Cell>(e, true), deleting);
            else if (manager.HasComponent<Zoning>(e))
            {
                var z = manager.GetComponentData<Zoning>(e);
                var q = z.m_Position;
                bool erase = deleting || (z.m_Flags & ZoningFlags.Dezone) != 0;
                if (math.distancesq(q.a.xz, q.c.xz) < 0.001f) Point(q.c, 4f, erase);
                else if ((z.m_Flags & ZoningFlags.Marquee) != 0)
                {
                    Line(q.a, q.b, 1f, erase);
                    Line(q.b, q.c, 1f, erase);
                    Line(q.c, q.d, 1f, erase);
                    Line(q.d, q.a, 1f, erase);
                }
                else Line(q.a, q.c, ZoneUtils.CELL_SIZE, erase);
            }
            else if (manager.HasComponent<Brush>(e))
            {
                var b = manager.GetComponentData<Brush>(e);
                Point(b.m_Position, b.m_Size * 0.5f, deleting);
            }
            else if (manager.HasComponent<BrushDefinition>(e))
            {
                var b = manager.GetComponentData<BrushDefinition>(e);
                Point(b.m_Line.b, b.m_Size * 0.5f, deleting);
            }
            else if (manager.HasComponent<WaterSourceDefinition>(e))
            {
                var water = manager.GetComponentData<WaterSourceDefinition>(e);
                Point(water.m_Position, water.m_Radius, deleting);
            }
            else if (manager.HasComponent<Transform>(e))
            {
                var t = manager.GetComponentData<Transform>(e);
                if (manager.HasComponent<Game.Simulation.WaterSourceData>(e))
                    Point(t.m_Position, manager.GetComponentData<Game.Simulation.WaterSourceData>(e).m_Radius, deleting);
                else AddObject(manager, prefab, t.m_Position, t.m_Rotation, deleting);
            }
            else if (manager.HasComponent<ObjectDefinition>(e))
            {
                var t = manager.GetComponentData<ObjectDefinition>(e);
                AddObject(manager, prefab, t.m_Position, t.m_Rotation, deleting);
            }
            else if (manager.HasBuffer<Game.Routes.WaypointDefinition>(e))
            {
                var stops = manager.GetBuffer<Game.Routes.WaypointDefinition>(e, true);
                for (int i = stops.Length - 1; i >= 0 && !Full; --i)
                {
                    Point(stops[i].m_Position, 3f, deleting);
                    if (i > 0) Line(stops[i - 1].m_Position, stops[i].m_Position, 1.5f, deleting);
                }
            }
            else if (manager.HasBuffer<Game.Routes.CurveElement>(e))
            {
                var path = manager.GetBuffer<Game.Routes.CurveElement>(e, true);
                for (int i = 0; i < path.Length && !Full; ++i) Curve(path[i].m_Curve, 2f, deleting);
            }
            else if (manager.HasBuffer<Game.Routes.RouteWaypoint>(e))
            {
                var waypoints = manager.GetBuffer<Game.Routes.RouteWaypoint>(e, true);
                for (int i = 0; i < waypoints.Length && !Full; ++i)
                {
                    Entity stop = waypoints[i].m_Waypoint;
                    if (manager.HasComponent<Game.Routes.Position>(stop))
                        Point(manager.GetComponentData<Game.Routes.Position>(stop).m_Position, 3f, deleting);
                }
            }
            else if (manager.HasComponent<Game.Routes.Position>(e))
                Point(manager.GetComponentData<Game.Routes.Position>(e).m_Position, 3f, deleting);
        }

        private static float NetWidth(EntityManager manager, Entity e, Entity prefab)
        {
            if (manager.HasComponent<Game.Net.Composition>(e))
            {
                Entity edge = manager.GetComponentData<Game.Net.Composition>(e).m_Edge;
                if (edge != Entity.Null && manager.Exists(edge) && manager.HasComponent<NetCompositionData>(edge))
                {
                    float width = manager.GetComponentData<NetCompositionData>(edge).m_Width;
                    if (width > 0f) return math.max(1f, width);
                }
            }
            if (prefab != Entity.Null && manager.HasComponent<NetGeometryData>(prefab))
                return math.max(1f, manager.GetComponentData<NetGeometryData>(prefab).m_DefaultWidth);
            return 2f;
        }

        private void AddObject(EntityManager manager, Entity prefab, float3 position, quaternion rotation, bool deleting)
        {
            float3 forward = math.forward(math.normalizesafe(rotation));
            float yaw = math.atan2(forward.x, forward.z);
            if (prefab != Entity.Null && manager.HasComponent<BuildingData>(prefab))
            {
                int2 cells = manager.GetComponentData<BuildingData>(prefab).m_LotSize;
                if (math.all(cells > 0))
                {
                    Lot(position, yaw, cells.x * BuildingPreviewStream.CellSize, cells.y * BuildingPreviewStream.CellSize, deleting);
                    return;
                }
            }
            if (prefab != Entity.Null && manager.HasComponent<ObjectGeometryData>(prefab))
            {
                var geometry = manager.GetComponentData<ObjectGeometryData>(prefab);
                float2 size = geometry.m_Size.xz;
                if (manager.HasComponent<TreeData>(prefab))
                    Point(position, math.max(1f, math.cmax(size) * 0.5f), deleting);
                else
                {
                    float3 offset = (geometry.m_Bounds.min + geometry.m_Bounds.max) * 0.5f;
                    offset.y = 0f;
                    Lot(position + math.mul(quaternion.RotateY(yaw), offset), yaw, math.max(1f, size.x), math.max(1f, size.y), deleting);
                }
                return;
            }
            Point(position, 2f, deleting);
        }

        private void AddBoundary(DynamicBuffer<AreaNode> nodes, bool closed, bool deleting)
        {
            if (nodes.Length == 0) return;
            if (nodes.Length == 1) { Point(nodes[0].m_Position, 2f, deleting); return; }
            // Start at the moving vertex. Sample oversized polygons across their
            // entire boundary instead of discarding one side of the district.
            int last = nodes.Length - 1;
            int segments = closed && last > 1 ? nodes.Length : last;
            int budget = math.min(segments, MaxPages * PageSize / Stride - Count);
            float3 previous = nodes[last].m_Position;
            for (int i = 1; i <= budget; ++i)
            {
                int index = last - (int)((long)i * segments / budget);
                float3 next = nodes[index < 0 ? last : index].m_Position;
                if (math.distancesq(previous.xz, next.xz) > 0.001f)
                    Line(previous, next, 1.5f, deleting);
                previous = next;
            }
        }

        private void AddZones(Block block, DynamicBuffer<Cell> cells, bool deleting)
        {
            int width = block.m_Size.x;
            if (width <= 0 || block.m_Size.y <= 0 || cells.Length / width < block.m_Size.y) return;
            float yaw = math.atan2(block.m_Direction.x, block.m_Direction.y);
            // A flood fill can contain hundreds of cells. Send one strip per selected run.
            for (int y = 0; y < block.m_Size.y && !Full; ++y)
            for (int x = 0; x < width && !Full;)
            {
                int row = y * width;
                Cell cell = cells[row + x];
                int start = x++;
                if ((cell.m_State & CellFlags.Selected) == 0) continue;
                while (x < width && (cells[row + x].m_State & CellFlags.Selected) != 0 &&
                    cells[row + x].m_Zone.Equals(cell.m_Zone)) x++;
                float3 center = ZoneUtils.GetPosition(block, new int2(start, y), new int2(x, y + 1));
                Lot(center, yaw, (x - start) * ZoneUtils.CELL_SIZE, ZoneUtils.CELL_SIZE,
                    deleting || cell.m_Zone.Equals(ZoneType.None));
            }
        }
    }
}
