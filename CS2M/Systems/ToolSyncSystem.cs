using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using CS2M.API;
using CS2M.API.Commands;
using CS2M.API.Helpers;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Injections;
using CS2M.Networking;
using Game;
using Game.Areas;
using Game.Common;
using Game.Input;
using Game.Net;
using Game.Prefabs;
using Game.Routes;
using Game.Tools;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2M.Systems
{
    /// <summary>
    ///     Shared helper coordinating capture, commit, and remote replay of Cities: Skylines II
    ///     CreationDefinition batches across ToolUpdate / ApplyTool / ModificationEnd phases.
    /// </summary>
    internal static class ToolSyncState
    {
        public static readonly ToolReplayGuard Guard = new();
        public static readonly Queue<CommandBase> Incoming = new();
        public static ToolActionCommand RemotePreview;
        public static ToolActionCommand PendingRemoteAction;
        public static bool RemoteFrame;
        public static uint NextActionSeq = 1;
        public static int Session { get; private set; }
        public static readonly ConstructionOutbox Outbox = new();
        public static readonly ConstructionHistory History = new();
        public static ToolActionCommand PendingLocalAction;
        public static ServiceDistrictSelection PendingServiceDistricts;
        public static readonly LocalConstructionBatches<(Entity entity, string key)> PendingClientCreated = new();

        public static bool CanCompareWorld => Incoming.Count == 0 && PendingRemoteAction == null &&
            RemotePreview == null && !TransformSync.Previewing;

        internal const string HostQueueFull = "Host construction queue full";

        // Only uncommitted host requests may be refused. A client must keep
        // every revision it has already accepted from the host.
        internal static bool TryQueueHost(ToolActionCommand cmd)
        {
            int inCommit = PendingRemoteAction == null ? 0 : 1;
            if (Incoming.Count + inCommit >= ConstructionOutbox.Capacity) return false;
            Incoming.Enqueue(cmd);
            return true;
        }

        internal static ToolActionCommand LocalAction(string toolName, List<SerializedToolDefinition> definitions, bool awaitHost)
        {
            var network = NetworkInterface.Instance;
            var local = network.LocalPlayer;
            return new ToolActionCommand
            {
                SenderId = local.PlayerId,
                AwaitHost = awaitHost,
                BaseRevision = local.PlayerType == PlayerType.CLIENT ? local.Construction.AppliedThrough : network.Journal.Revision,
                ActionSeq = NextActionSeq++,
                ToolName = toolName ?? "Unknown",
                Definitions = definitions
            };
        }

        internal static bool QueueLocalRequest(ToolActionCommand cmd, PlayerType type, long now, bool reviewing = false)
        {
            if (type != PlayerType.CLIENT && type != PlayerType.SERVER) return false;
            bool full = type == PlayerType.CLIENT && !reviewing &&
                Outbox.Count + NetworkInterface.Instance.LocalPlayer.Review.Count >= ConstructionOutbox.Capacity;
            if (type == PlayerType.SERVER ? !TryQueueHost(cmd) : full || !Outbox.Enqueue(cmd, now))
            {
                if (type == PlayerType.CLIENT && Outbox.IsAwaitingRemoval(cmd, now)) return false;
                string reason = type == PlayerType.SERVER ? HostQueueFull : "Construction queue full";
                History.Record(cmd, "rejected", reason);
                if (Guard.ShouldWarn())
                    Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning, $"{reason}. Wait before retrying.");
                return false;
            }
            History.Record(cmd, "pending");
            return true;
        }

        private static bool _offerInput;
        internal static void OfferInputAfterCommit() => _offerInput = Incoming.Count > 0;

        public static bool ReserveRemoteFrame(bool playing, bool editing = false, bool drawing = false)
        {
            // A busy peer must not monopolize ToolUpdate for an entire burst.
            // Never interrupt a preview, its cleanup, or a pending commit.
            bool yield = (drawing || (_offerInput && editing)) && playing && RemotePreview == null && PendingRemoteAction == null;
            _offerInput = false;
            if (yield) return RemoteFrame = false;
            RemoteFrame = RemotePreview != null || (playing && Incoming.Count > 0 && Incoming.Peek() is ToolActionCommand);
            return RemoteFrame;
        }

        public static void Reset(bool preserveHistory = false)
        {
            TransformSync.Reset();
            // Keep RemotePreview until PostTool clears the Temp objects or the map unloads.
            Session++;
            Outbox.Reset();
            if (preserveHistory) History.OnResync();
            else History.Clear();
            Guard.Reset();
            Incoming.Clear();
            PendingRemoteAction = null;
            RemoteFrame = false;
            _offerInput = false;
            PendingLocalAction = null;
            PendingServiceDistricts = null;
            PendingClientCreated.Clear();
        }
    }

    /// <summary>
    ///     Runs right before ApplyTool executes to capture all active CreationDefinition entities
    ///     (roads, buildings, upgrades, bulldoze, zones, areas, routes, terrain brushes).
    /// </summary>
    public partial class ToolSyncCaptureSystem : GameSystemBase
    {
        private ToolSystem _toolSystem;
        private PrefabTableSystem _prefabTable;
        private NetworkEntityRegistrySystem _registry;
        private EntityQuery _definitionQuery;
        private EntityQuery _zonePreviews;
        internal readonly ToolInputOverrides InputOverrides = new();

        protected override void OnCreate()
        {
            base.OnCreate();
            _toolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            _prefabTable = World.GetOrCreateSystemManaged<PrefabTableSystem>();
            _registry = World.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            _definitionQuery = GetEntityQuery(
                ComponentType.ReadOnly<CreationDefinition>(),
                ComponentType.Exclude<Deleted>());
            _zonePreviews = GetEntityQuery(ComponentType.ReadOnly<Game.Zones.Block>(),
                ComponentType.ReadOnly<Game.Zones.Cell>(), ComponentType.ReadOnly<Temp>(),
                ComponentType.Exclude<Deleted>());
        }

        protected override void OnUpdate()
        {
            if (!Command.IsMultiplayerActive || IgnoreHelper.Instance.IsIgnored())
            {
                return;
            }

            var local = NetworkInterface.Instance.LocalPlayer;
            if (local.PlayerStatus != PlayerStatus.PLAYING || !local.CanEdit)
            {
                return;
            }

            if (_toolSystem == null || _toolSystem.applyMode != ApplyMode.Apply)
            {
                return;
            }

            string toolName = _toolSystem.activeTool?.toolID ?? _toolSystem.activeTool?.GetType().Name ?? "Unknown";
            CaptureDefinitionsNow(toolName);
        }

        internal int CaptureDefinitionsNow(string toolName)
        {
            var cmd = Capture(toolName);
            if (cmd == null) return 0;
            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.CLIENT &&
                !ToolSyncState.Outbox.ReserveLocal(cmd))
            {
                ToolSyncState.History.Record(cmd, "failed", "Could not reserve local construction");
                Log.Warn($"[ToolSync] Could not reserve local {toolName} #{cmd.ActionSeq}.");
                return 0;
            }
            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER) _registry.RememberOwners(cmd);
            ToolSyncState.PendingLocalAction = cmd;
            return cmd.Definitions.Count;
        }

        internal bool DeferConstruction()
        {
            if (_toolSystem.applyMode != ApplyMode.Apply || _toolSystem.activeTool == null)
                return false;
            var local = NetworkInterface.Instance.LocalPlayer;
            if (local.CanEdit && (ToolSyncState.PendingLocalAction != null ||
                (local.PlayerType == PlayerType.CLIENT && !ToolSyncState.Outbox.CanQueue)))
            {
                if (ToolSyncState.Guard.ShouldWarn())
                    Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning, "Construction queue full. Wait for the host before retrying.");
            }
            else if (local.CanEdit && RequestAuthoritative(_toolSystem.activeTool.toolID) == 0) return false;
            // Same phase and barrier as ToolOutputSystem's ApplyMode.Clear branch.
            World.GetExistingSystemManaged<UpdateSystem>().Update(SystemUpdatePhase.ClearTool);
            _toolSystem.RequireFullUpdate();
            return true;
        }

        // Zero delegates non-construction modes to the game. A negative result must
        // still clear the preview, but has not queued an additional request.
        internal int RequestAuthoritative(string toolName)
        {
            try
            {
                var local = NetworkInterface.Instance.LocalPlayer;
                if (local.PlayerType == PlayerType.NONE || local.PlayerStatus != PlayerStatus.PLAYING || !local.CanEdit) return -1;
                var cmd = Capture(toolName, constructionOnly: true);
                // An unchanged zone selection or a missing brush is not a local-only
                // edit. Clear it without falling through to speculative ApplyTool.
                if (cmd == null)
                    return _toolSystem.activeTool is ZoneToolSystem or TerrainToolSystem || TrafficTool.IsTool(toolName)
                        ? -1 : 0;
                string reason = ToolSyncState.Guard.GetRejection(cmd);
                if (reason != null)
                {
                    ToolSyncState.History.Record(cmd, "rejected", reason);
                    Log.Warn($"[ToolSync] Cancelled local {toolName} #{cmd.ActionSeq}: {reason}.");
                    if (ToolSyncState.Guard.ShouldWarn())
                        Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning, "Construction cancelled. A target could not be verified.");
                }
                else if (ToolSyncState.QueueLocalRequest(cmd, local.PlayerType, local.NowMs))
                {
                    if (local.PlayerType == PlayerType.CLIENT)
                    {
                        ToolSyncState.Outbox.Pump(local.NowMs, local.SendToServer);
                        Log.Info($"[ToolSync] Awaiting host before {toolName} #{cmd.ActionSeq}.");
                    }
                    return cmd.Definitions.Count;
                }
            }
            catch (Exception ex)
            {
                Log.Error("[ToolSync] Could not request construction. Cancelling local preview.", ex);
            }
            return -1;
        }

        private SelectionTarget LiveTarget(ulong id)
        {
            bool Live(Entity item) => item != Entity.Null && EntityManager.Exists(item) &&
                !EntityManager.HasComponent<Deleted>(item) && !EntityManager.HasComponent<Temp>(item);
            ulong NodeId(Entity node) => Live(node) && EntityManager.HasComponent<Game.Net.Node>(node) &&
                _registry.TryGetNetId(node, out ulong value) &&
                _registry.TryGetEntity(value, out var bound) && bound == node ? value : 0;

            if (!_registry.TryGetEntity(id, out var entity) || !Live(entity) ||
                !_registry.TryGetNetId(entity, out var back) || back != id) return default;
            if (EntityManager.HasComponent<Game.Net.Node>(entity)) return SelectionTarget.Node;
            if (!EntityManager.HasComponent<Edge>(entity))
                return SelectionTarget.Object(_registry.SelectionDetail(entity));
            if (!EntityManager.HasComponent<Curve>(entity)) return default;
            var edge = EntityManager.GetComponentData<Edge>(entity);
            return SelectionTarget.Edge(NodeId(edge.m_Start), NodeId(edge.m_End));
        }

        private ToolActionCommand Capture(string toolName, bool constructionOnly = false)
        {
            if (_toolSystem.activeTool is ZoneToolSystem zoneTool)
            {
                if (!constructionOnly) return null;
                var rows = ZoneCapture.Read(World, _zonePreviews, _prefabTable, zoneTool);
                if (rows == null || rows.Count == 0) return null;
                return ToolSyncState.LocalAction(toolName, rows, awaitHost: true);
            }
            using NativeArray<Entity> entities = _definitionQuery.ToEntityArray(Allocator.Temp);
            if (entities.Length == 0)
            {
                return null;
            }

            if (constructionOnly)
            {
                bool construction = TrafficTool.IsTool(toolName);
                foreach (var e in entities)
                {
                    var flags = EntityManager.GetComponentData<CreationDefinition>(e).m_Flags;
                    if ((flags & CreationFlags.Permanent) != 0) continue;
                    if ((flags & CreationFlags.Delete) != 0 ||
                        EntityManager.HasComponent<BrushDefinition>(e) || EntityManager.HasComponent<Zoning>(e) ||
                        EntityManager.HasComponent<NetCourse>(e) || EntityManager.HasComponent<ObjectDefinition>(e) ||
                        EntityManager.HasComponent<Upgraded>(e) || EntityManager.HasBuffer<WaypointDefinition>(e) ||
                        EntityManager.HasBuffer<Game.Areas.Node>(e))
                    {
                        construction = true;
                        break;
                    }
                }
                if (!construction) return null;
            }

            var local = NetworkInterface.Instance.LocalPlayer;
            var cmd = ToolSyncState.LocalAction(toolName, new List<SerializedToolDefinition>(entities.Length), constructionOnly);

            int missing = 0;
            bool hasDelete = false;
            for (int i = 0; i < entities.Length; i++)
            {
                Entity e = entities[i];
                SerializedToolDefinition dto = SerializeDefinition(e);
                if (dto != null)
                {
                    if (dto.MissingDeleteDependency) missing++;
                    if ((dto.Flags & (uint)CreationFlags.Delete) != 0) hasDelete = true;
                    cmd.Definitions.Add(dto);
                }
            }

            if (cmd.Definitions.Count > 0)
            {
                HashSet<ulong> referenced = null;
                void Remember(ulong id, bool includeEndpoints = true)
                {
                    if (id != 0 && (referenced ??= new HashSet<ulong>()).Add(id) && _registry.TryGetEntity(id, out var item))
                    {
                        bool edge = EntityManager.HasComponent<Edge>(item);
                        bool networkTarget = edge || EntityManager.HasComponent<Game.Net.Node>(item);
                        var witness = networkTarget ? RoadWitness.Capture(_registry, item) : null;
                        cmd.References.Add(new EntityNetIdBinding
                        {
                            NetId = id,
                            CanonicalKey = _registry.GetCanonicalKey(item),
                            // A witness already covers the junction context. Only a
                            // demolition receipt or a missing witness needs its exact digest.
                            Detail = networkTarget && (hasDelete || witness == null) ? _registry.Describe(item) : null,
                            Witness = witness
                        });
                        // A bulldozer definition often has no NetCourse. Include both
                        // junctions so splitting a neighbouring edge invalidates the click.
                        if (edge && includeEndpoints)
                        {
                            var segment = EntityManager.GetComponentData<Edge>(item);
                            if (_registry.TryGetNetId(segment.m_Start, out ulong start)) Remember(start, false);
                            if (_registry.TryGetNetId(segment.m_End, out ulong end)) Remember(end, false);
                        }
                    }
                }
                foreach (var def in cmd.Definitions)
                {
                    Remember(def.OriginalNetId);
                    Remember(def.OwnerNetId);
                    Remember(def.AttachedNetId);
                    if (def.Extras?.Traffic != null)
                        foreach (var id in def.Extras.Traffic.References()) Remember(id);
                    if (def.RouteWaypoints != null)
                    {
                        foreach (var waypoint in def.RouteWaypoints)
                        {
                            Remember(waypoint.OriginalNetId);
                            Remember(waypoint.ConnectionNetId);
                        }
                    }
                    if (def.NetCourse != null)
                    {
                        Remember(def.NetCourse.Start.EntityNetId);
                        Remember(def.NetCourse.End.EntityNetId);
                    }
                }
                if (local.PlayerType == PlayerType.CLIENT && local.Construction.FailedRevision != 0 &&
                    ToolSelection.TryUseSelectionRevision(cmd, local.Construction, LiveTarget))
                    Log.Info($"[ToolSync] Fresh {cmd.ToolName} seq={cmd.ActionSeq}, selected at {cmd.BaseRevision}, " +
                             $"applied through {local.Construction.AppliedThrough}, first failure {local.Construction.FailedRevision}.");
                if (missing > 0)
                    Log.Warn($"[ToolSync] {cmd.ToolName} seq={cmd.ActionSeq} has {missing} unresolved deletion dependencies.");
                SerializedToolDefinition first = cmd.Definitions[0];
                Log.Info($"[ToolSync] Captured {cmd.Definitions.Count} definitions from {cmd.ToolName} (seq={cmd.ActionSeq}, firstPrefab={first.Prefab?.Name}, flags={first.Flags}, hasNet={first.NetCourse != null}, hasObj={first.ObjectDef != null}).");
            }

            return cmd.Definitions.Count == 0 ? null : cmd;
        }

        private SerializedToolDefinition SerializeDefinition(Entity e)
        {
            CreationDefinition cd = EntityManager.GetComponentData<CreationDefinition>(e);
            if ((cd.m_Flags & CreationFlags.Permanent) != 0)
            {
                return null;
            }

            bool route = EntityManager.HasBuffer<WaypointDefinition>(e);
            if (route) cd.m_Original = RouteOriginal(cd.m_Original);
            _prefabTable.TryGetPrefabKey(cd.m_Prefab, out NetPrefabKey prefabKey);
            _prefabTable.TryGetPrefabKey(cd.m_SubPrefab, out NetPrefabKey subPrefabKey);
            _registry.TryGetNetId(cd.m_Original, out ulong originalNetId);
            _registry.TryGetNetId(cd.m_Owner, out ulong ownerNetId);
            _registry.TryGetNetId(cd.m_Attached, out ulong attachedNetId);
            NetPrefabKey attachedPrefab = null;
            if (cd.m_Attached != Entity.Null && attachedNetId == 0)
                _prefabTable.TryGetPrefabKey(cd.m_Attached, out attachedPrefab);

            var dto = new SerializedToolDefinition
            {
                Prefab = prefabKey,
                SubPrefab = subPrefabKey,
                OriginalNetId = originalNetId,
                OwnerNetId = ownerNetId,
                AttachedNetId = attachedNetId,
                AttachedPrefab = attachedPrefab,
                Flags = (uint)cd.m_Flags,
                RandomSeed = cd.m_RandomSeed
            };

            bool deleting = (cd.m_Flags & CreationFlags.Delete) != 0;
            if (deleting || route || EntityManager.HasComponent<NetCourse>(e) || EntityManager.HasComponent<ObjectDefinition>(e)
                || EntityManager.HasBuffer<Game.Areas.Node>(e) || EntityManager.HasComponent<Upgraded>(e)
                || EntityManager.HasComponent<BrushDefinition>(e) || EntityManager.HasComponent<Zoning>(e))
            {
                dto.MissingDependency = (cd.m_Prefab != Entity.Null && prefabKey == null) ||
                    (cd.m_SubPrefab != Entity.Null && subPrefabKey == null) ||
                    (cd.m_Original != Entity.Null && originalNetId == 0) ||
                    (cd.m_Owner != Entity.Null && ownerNetId == 0) ||
                    (cd.m_Attached != Entity.Null && attachedNetId == 0 && attachedPrefab == null);
                if (deleting) dto.MissingDeleteDependency = originalNetId == 0 || dto.MissingDependency;
            }

            if (EntityManager.HasComponent<NetCourse>(e))
            {
                NetCourse nc = EntityManager.GetComponentData<NetCourse>(e);
                dto.NetCourse = new NetCourseDto
                {
                    Start = SerializeCoursePos(nc.m_StartPosition),
                    End = SerializeCoursePos(nc.m_EndPosition),
                    Ax = nc.m_Curve.a.x, Ay = nc.m_Curve.a.y, Az = nc.m_Curve.a.z,
                    Bx = nc.m_Curve.b.x, By = nc.m_Curve.b.y, Bz = nc.m_Curve.b.z,
                    Cx = nc.m_Curve.c.x, Cy = nc.m_Curve.c.y, Cz = nc.m_Curve.c.z,
                    Dx = nc.m_Curve.d.x, Dy = nc.m_Curve.d.y, Dz = nc.m_Curve.d.z,
                    ElevX = nc.m_Elevation.x, ElevY = nc.m_Elevation.y,
                    Length = nc.m_Length,
                    FixedIndex = nc.m_FixedIndex
                };
                dto.MissingDependency |=
                    (nc.m_StartPosition.m_Entity != Entity.Null && dto.NetCourse.Start.EntityNetId == 0) ||
                    (nc.m_EndPosition.m_Entity != Entity.Null && dto.NetCourse.End.EntityNetId == 0);
            }

            if (EntityManager.HasComponent<ObjectDefinition>(e))
            {
                ObjectDefinition od = EntityManager.GetComponentData<ObjectDefinition>(e);
                dto.ObjectDef = new ObjectDefinitionDto
                {
                    PosX = od.m_Position.x, PosY = od.m_Position.y, PosZ = od.m_Position.z,
                    LocalPosX = od.m_LocalPosition.x, LocalPosY = od.m_LocalPosition.y, LocalPosZ = od.m_LocalPosition.z,
                    ScaleX = od.m_Scale.x, ScaleY = od.m_Scale.y, ScaleZ = od.m_Scale.z,
                    RotX = od.m_Rotation.value.x, RotY = od.m_Rotation.value.y, RotZ = od.m_Rotation.value.z, RotW = od.m_Rotation.value.w,
                    LocalRotX = od.m_LocalRotation.value.x, LocalRotY = od.m_LocalRotation.value.y, LocalRotZ = od.m_LocalRotation.value.z, LocalRotW = od.m_LocalRotation.value.w,
                    Elevation = od.m_Elevation,
                    Intensity = od.m_Intensity,
                    Age = od.m_Age,
                    IsDecoration = od.m_IsDecoration,
                    ParentMesh = od.m_ParentMesh,
                    GroupIndex = od.m_GroupIndex,
                    Probability = od.m_Probability,
                    PrefabSubIndex = od.m_PrefabSubIndex,
                    ColorVariationNumber = od.m_ColorVariationNumber
                };
            }

            if (EntityManager.HasComponent<OwnerDefinition>(e))
            {
                OwnerDefinition ow = EntityManager.GetComponentData<OwnerDefinition>(e);
                _prefabTable.TryGetPrefabKey(ow.m_Prefab, out NetPrefabKey owPrefab);
                dto.MissingDependency |= ow.m_Prefab != Entity.Null && owPrefab == null;
                dto.OwnerDef = new OwnerDefinitionDto
                {
                    Prefab = owPrefab,
                    PosX = ow.m_Position.x, PosY = ow.m_Position.y, PosZ = ow.m_Position.z,
                    RotX = ow.m_Rotation.value.x, RotY = ow.m_Rotation.value.y, RotZ = ow.m_Rotation.value.z, RotW = ow.m_Rotation.value.w
                };
            }

            if (EntityManager.HasComponent<BrushDefinition>(e))
            {
                BrushDefinition bd = EntityManager.GetComponentData<BrushDefinition>(e);
                _prefabTable.TryGetPrefabKey(bd.m_Tool, out NetPrefabKey toolPrefab);
                dto.MissingDependency |= bd.m_Tool != Entity.Null && toolPrefab == null;
                dto.BrushDef = new BrushDefinitionDto
                {
                    ToolPrefab = toolPrefab,
                    LineAx = bd.m_Line.a.x, LineAy = bd.m_Line.a.y, LineAz = bd.m_Line.a.z,
                    LineBx = bd.m_Line.b.x, LineBy = bd.m_Line.b.y, LineBz = bd.m_Line.b.z,
                    Angle = bd.m_Angle,
                    Size = bd.m_Size,
                    Strength = InputOverrides.BrushStrength(bd.m_Strength, UnityEngine.Time.frameCount),
                    Time = bd.m_Time,
                    TargetX = bd.m_Target.x, TargetY = bd.m_Target.y, TargetZ = bd.m_Target.z,
                    StartX = bd.m_Start.x, StartY = bd.m_Start.y, StartZ = bd.m_Start.z
                };
            }

            if (EntityManager.HasComponent<Zoning>(e))
            {
                Zoning z = EntityManager.GetComponentData<Zoning>(e);
                dto.Zoning = new ZoningDto
                {
                    Ax = z.m_Position.a.x, Ay = z.m_Position.a.y, Az = z.m_Position.a.z,
                    Bx = z.m_Position.b.x, By = z.m_Position.b.y, Bz = z.m_Position.b.z,
                    Cx = z.m_Position.c.x, Cy = z.m_Position.c.y, Cz = z.m_Position.c.z,
                    Dx = z.m_Position.d.x, Dy = z.m_Position.d.y, Dz = z.m_Position.d.z,
                    Flags = InputOverrides.ZoneFlags((uint)z.m_Flags, UnityEngine.Time.frameCount)
                };
            }

            if (EntityManager.HasComponent<Upgraded>(e))
            {
                Upgraded up = EntityManager.GetComponentData<Upgraded>(e);
                dto.Upgraded = new UpgradedDto
                {
                    General = (uint)up.m_Flags.m_General,
                    Left = (uint)up.m_Flags.m_Left,
                    Right = (uint)up.m_Flags.m_Right
                };
            }

            if (EntityManager.HasBuffer<Game.Areas.Node>(e))
            {
                DynamicBuffer<Game.Areas.Node> buf = EntityManager.GetBuffer<Game.Areas.Node>(e, true);
                dto.AreaNodes = new List<AreaNodeDto>(buf.Length);
                for (int i = 0; i < buf.Length; i++)
                {
                    dto.AreaNodes.Add(new AreaNodeDto
                    {
                        X = buf[i].m_Position.x,
                        Y = buf[i].m_Position.y,
                        Z = buf[i].m_Position.z,
                        Elevation = buf[i].m_Elevation
                    });
                }
            }

            if (route)
            {
                if (EntityManager.HasComponent<ColorDefinition>(e))
                {
                    var c = EntityManager.GetComponentData<ColorDefinition>(e).m_Color;
                    dto.RouteColor = new RouteColorDto { R = c.r, G = c.g, B = c.b, A = c.a };
                }
                DynamicBuffer<WaypointDefinition> buf = EntityManager.GetBuffer<WaypointDefinition>(e, true);
                dto.RouteWaypoints = new List<RouteWaypointDto>(buf.Length);
                for (int i = 0; i < buf.Length; i++)
                {
                    var point = buf[i];
                    Entity original = RouteOriginal(point.m_Original);
                    Entity connection = RouteOriginal(point.m_Connection);
                    _registry.TryGetNetId(connection, out ulong connId);
                    _registry.TryGetNetId(original, out ulong origId);
                    // A preview-only waypoint is new. A specified stop, however, must
                    // resolve on the host or this would silently turn it into a free point.
                    dto.MissingDependency |= (point.m_Connection != Entity.Null && connId == 0) ||
                        (original != Entity.Null && origId == 0);
                    dto.RouteWaypoints.Add(new RouteWaypointDto
                    {
                        X = point.m_Position.x,
                        Y = point.m_Position.y,
                        Z = point.m_Position.z,
                        ConnectionNetId = connId,
                        OriginalNetId = origId
                    });
                }
            }

            ToolExtras.Capture(EntityManager, e, _prefabTable, dto, _registry);
            return dto;
        }

        // RouteToolSystem may read the previous preview's RouteWaypoint buffer
        // while adding the next point. Temp entities never get network IDs.
        private Entity RouteOriginal(Entity entity) =>
            entity != Entity.Null && EntityManager.Exists(entity) && EntityManager.HasComponent<Temp>(entity)
                ? EntityManager.GetComponentData<Temp>(entity).m_Original
                : entity;

        private CoursePosDto SerializeCoursePos(CoursePos cp)
        {
            _registry.TryGetNetId(cp.m_Entity, out ulong entId);
            return new CoursePosDto
            {
                EntityNetId = entId,
                PosX = cp.m_Position.x, PosY = cp.m_Position.y, PosZ = cp.m_Position.z,
                RotX = cp.m_Rotation.value.x, RotY = cp.m_Rotation.value.y, RotZ = cp.m_Rotation.value.z, RotW = cp.m_Rotation.value.w,
                ElevX = cp.m_Elevation.x, ElevY = cp.m_Elevation.y,
                CourseDelta = cp.m_CourseDelta,
                SplitPosition = cp.m_SplitPosition,
                Flags = (uint)cp.m_Flags,
                ParentMesh = cp.m_ParentMesh
            };
        }
    }

    // On the first secondary click the game changes the Temp cells or brushes
    // in place. The definitions still describe the primary preview until the
    // next ToolOutputBarrier. Subsequent drag frames carry their own sign/flags.
    internal sealed class ToolInputOverrides
    {
        internal int? DezoneFrame;
        internal int? InvertBrushFrame;

        internal uint ZoneFlags(uint flags, int frame) => DezoneFrame == frame
            ? (flags & ~(uint)ZoningFlags.Zone) | (uint)(ZoningFlags.Dezone | ZoningFlags.Overwrite)
            : flags;

        internal float BrushStrength(float strength, int frame) =>
            InvertBrushFrame == frame ? -strength : strength;
    }

    [HarmonyPatch(typeof(ZoneToolSystem), "SetZoneType")]
    internal static class DezonePatch
    {
        private static void Postfix(ZoneToolSystem __instance)
        {
            if (__instance.applyMode != ApplyMode.Apply || !CityPatchGuard.ShouldSend()) return;
            var capture = __instance.World.GetExistingSystemManaged<ToolSyncCaptureSystem>();
            if (capture != null) capture.InputOverrides.DezoneFrame = UnityEngine.Time.frameCount;
        }
    }

    [HarmonyPatch(typeof(ToolBaseSystem), "InvertBrushes")]
    internal static class InvertBrushesPatch
    {
        private static void Postfix(ToolBaseSystem __instance)
        {
            if (__instance.applyMode != ApplyMode.Apply || !CityPatchGuard.ShouldSend()) return;
            var capture = __instance.World.GetExistingSystemManaged<ToolSyncCaptureSystem>();
            if (capture != null) capture.InputOverrides.InvertBrushFrame = UnityEngine.Time.frameCount;
        }
    }

    // SelectionToolSystem schedules the district buffer update and then uses
    // ApplyMode.Clear. It never enters ApplyTool. Snapshot before scheduling,
    // and only publish a changed selection after ToolOutputBarrier has run.
    [HarmonyPatch(typeof(SelectionToolSystem), "UpdateServiceDistricts")]
    internal static class ServiceDistrictSelectionPatch
    {
        private static void Prefix(SelectionToolSystem __instance)
        {
            if (!CityPatchGuard.ShouldSend() || __instance.selectionType != SelectionType.ServiceDistrict) return;
            ToolSyncState.PendingServiceDistricts ??=
                ServiceDistrictSelection.Capture(__instance.World.EntityManager, __instance.selectionOwner);
        }
    }

    // Queue the edit before the host or client creates or removes any entities.
    // A refusal leaves no speculative objects. Remote replay invokes
    // ApplyTool directly and cannot produce another request.
    [HarmonyPatch(typeof(ToolOutputSystem), "OnUpdate")]
    internal static class DeferredConstructionPatch
    {
        private static bool Prefix(ToolOutputSystem __instance)
        {
            if (!Command.IsMultiplayerActive || IgnoreHelper.Instance.IsIgnored()) return true;
            var local = NetworkInterface.Instance.LocalPlayer;
            if (local.PlayerType == PlayerType.NONE || local.PlayerStatus != PlayerStatus.PLAYING) return true;
            var capture = __instance.World.GetExistingSystemManaged<ToolSyncCaptureSystem>();
            return capture == null || !capture.DeferConstruction();
        }
    }

    /// <summary>
    ///     Runs after ModificationEnd when a local ToolActionCommand has finished applying:
    ///     registers newly Created entities (authoritatively on server, provisionally on client)
    ///     and transmits the ToolActionCommand over the network.
    /// </summary>
    public partial class ToolSyncCommitSystem : GameSystemBase
    {
        private NetworkEntityRegistrySystem _registry;

        protected override void OnCreate()
        {
            base.OnCreate();
            _registry = World.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
        }

        protected override void OnUpdate()
        {
            if (IgnoreHelper.Instance.IsIgnored()) return;

            var remote = ToolSyncState.PendingRemoteAction;
            if (remote != null)
            {
                ToolSyncState.PendingRemoteAction = null;
                using (IgnoreHelper.Instance.Scope())
                {
                    try
                    {
                        World.GetExistingSystemManaged<ToolSyncReplaySystem>().CompleteReplay(remote);
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"[ToolSync] Could not bind {remote.ToolName} seq={remote.ActionSeq}", ex);
                        World.GetExistingSystemManaged<ToolSyncReplaySystem>().FailCommit(remote);
                    }
                    finally
                    {
                        ToolSyncState.OfferInputAfterCommit();
                    }
                }
                return;
            }

            if (ToolSyncState.PendingServiceDistricts is { } before)
            {
                ToolSyncState.PendingServiceDistricts = null;
                if (CityPatchGuard.ShouldSend() && before.ChangedTo(ServiceDistrictSelection.Capture(EntityManager, before.Owner)))
                    CityPatchGuard.BroadcastServiceDistricts(before.Owner);
            }

            ToolActionCommand pending = ToolSyncState.PendingLocalAction;
            if (pending == null)
            {
                return;
            }

            ToolSyncState.PendingLocalAction = null;
            var local = NetworkInterface.Instance.LocalPlayer;
            if (local.PlayerType == PlayerType.CLIENT && !ToolSyncState.Outbox.CommitLocal(pending))
            {
                Log.Warn($"[ToolSync] Lost reservation for local {pending.ToolName} #{pending.ActionSeq}.");
                return;
            }
            if (!Command.IsMultiplayerActive)
            {
                return;
            }

            var created = _registry.CollectCreated();

            if (local.PlayerType == PlayerType.SERVER)
            {
                pending.AssignedBindings = new List<EntityNetIdBinding>(created.Count);
                foreach (var (e, key) in created)
                {
                    ulong netId = _registry.RegisterEntity(e);
                    pending.AssignedBindings.Add(new EntityNetIdBinding
                    {
                        NetId = netId,
                        CanonicalKey = key
                    });
                }

                pending.Outcome = _registry.CaptureOutcome(pending);
                CommandInternal.Instance.SendToClients(pending);
                NetworkInterface.Instance.Journal.ConfirmRemovals(pending, id => _registry.TryGetEntity(id, out _));
                ToolSyncState.History.Record(pending, "applied");
                Log.Debug($"[ToolSync] Server broadcast {pending.ToolName} seq={pending.ActionSeq} with {pending.AssignedBindings.Count} NetId bindings.");
            }
            else if (local.PlayerType == PlayerType.CLIENT)
            {
                ToolSyncState.PendingClientCreated.Add(pending.ActionSeq, created);
                ToolSyncState.History.Record(pending, "pending");
                ToolSyncState.Outbox.Pump(local.NowMs, local.SendToServer);
                Log.Debug($"[ToolSync] Client sent {pending.ToolName} seq={pending.ActionSeq} ({created.Count} local entities awaiting NetId bind).");
            }
        }
    }

    // The local tool and the remote tool share one Temp preview. Reserve only the
    // frames needed by a queued action, leaving the normal main loop and render pass intact.
    [HarmonyPatch(typeof(ToolSystem), "ToolUpdate")]
    internal static class RemoteToolFramePatch
    {
        private static readonly Func<ToolBaseSystem, IProxyAction> Primary =
            AccessTools.MethodDelegate<Func<ToolBaseSystem, IProxyAction>>(AccessTools.PropertyGetter(typeof(ToolBaseSystem), "applyAction"));
        private static readonly Func<ToolBaseSystem, IProxyAction> Secondary =
            AccessTools.MethodDelegate<Func<ToolBaseSystem, IProxyAction>>(AccessTools.PropertyGetter(typeof(ToolBaseSystem), "secondaryApplyAction"));

        // The native tools switch modes on the release frame. Skipping that
        // frame can leave a brush painting after the button was released.
        private static bool Active(IProxyAction action) => action != null &&
            (action.IsPressed() || action.WasPressedThisFrame() || action.WasReleasedThisFrame());

        private static bool Prefix(ToolSystem __instance)
        {
            if (!Command.IsMultiplayerActive) return true;
            var tool = __instance.activeTool;
            var local = NetworkInterface.Instance.LocalPlayer;
            if (ToolSyncState.Incoming.Count == 0 && ToolSyncState.RemotePreview == null) return true;
            bool drawing = TransformSync.Previewing || local.CanEdit &&
                (tool is ZoneToolSystem or TerrainToolSystem) && (Active(Primary(tool)) || Active(Secondary(tool)));
            return !ToolSyncState.ReserveRemoteFrame(
                local.PlayerStatus == PlayerStatus.PLAYING,
                local.CanEdit && tool != null && tool is not DefaultToolSystem, drawing);
        }
    }

    /// <summary>
    ///     Each preview and apply step runs on its own frame. The game runs Modification,
    ///     rendering and cleanup once per frame, as it does for a local tool.
    /// </summary>
    public partial class ToolSyncReplaySystem : GameSystemBase
    {
        private UpdateSystem _updateSystem;
        private ToolSystem _toolSystem;
        private ToolOutputBarrier _toolOutputBarrier;
        private OriginalDeletedSystem _originalDeleted;
        private PrefabTableSystem _prefabTable;
        private NetworkEntityRegistrySystem _registry;
        private EntityQuery _tempQuery;
        private EntityQuery _definitionQuery;
        private EntityQuery _errorQuery;
        private readonly List<Entity> _spawnedDefinitions = new();
        private Entity _ownedTrafficNode;
        private readonly ToolPreviewGate _previewGate = new();
        private SyncWatch _previewWait;
        private SyncWatch _commitWait;

        protected override void OnCreate()
        {
            base.OnCreate();
            _updateSystem = World.GetOrCreateSystemManaged<UpdateSystem>();
            _toolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            _toolOutputBarrier = World.GetOrCreateSystemManaged<ToolOutputBarrier>();
            _originalDeleted = World.GetOrCreateSystemManaged<OriginalDeletedSystem>();
            _prefabTable = World.GetOrCreateSystemManaged<PrefabTableSystem>();
            _registry = World.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            _tempQuery = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.Exclude<Deleted>());
            _definitionQuery = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(),
                ComponentType.Exclude<Updated>(), ComponentType.Exclude<Deleted>());
            _errorQuery = GetEntityQuery(ComponentType.ReadOnly<Error>());
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            // Entity indices from the previous world can be reused by the new one.
            _spawnedDefinitions.Clear();
            _ownedTrafficNode = Entity.Null;
            _repairs.Clear();
            _endingDistrict = null;
            ClearInventory();
            _previewGate.Reset();
            ToolSyncState.RemotePreview = null;
        }

        public void EnqueueToolAction(ToolActionCommand cmd)
        {
            if (cmd == null) return;
            var network = NetworkInterface.Instance;
            if (network.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                if (!network.LocalPlayer.Construction.Accept(cmd.Revision)) return;
                if (cmd.SenderId == network.LocalPlayer.PlayerId)
                    ToolSyncState.Outbox.MarkReceived(cmd.ActionSeq);
                ToolSyncState.Incoming.Enqueue(cmd);
            }
            else
            {
                var player = network.GetPlayerById(cmd.SenderId);
                if (player == null || cmd.ActionSeq == 0) return;
                if (cmd.ActionSeq <= player.LastAcceptedAction)
                {
                    if (network.Journal.TryGetReceipt(player.PlayerId, cmd.ActionSeq, out var receipt))
                        player.SendConstruction(receipt);
                    return;
                }
                player.LastAcceptedAction = cmd.ActionSeq;
                cmd.Revision = 0;
                cmd.AssignedBindings = null;
                cmd.Outcome = null;
                cmd.PreviousOwners = null;
                if (!ToolSyncState.TryQueueHost(cmd))
                {
                    Decide(cmd, ConstructionResult.Rejected, ToolSyncState.HostQueueFull);
                    return;
                }
            }
            ToolSyncState.History.Record(cmd, "pending");
        }

        public void EnqueueBindings(EntityNetIdBindCommand cmd)
        {
            var local = NetworkInterface.Instance.LocalPlayer;
            if (local.PlayerType != PlayerType.CLIENT ||
                !ToolSyncState.Outbox.AcceptReceipt(cmd, local.Construction, local.NowMs)) return;
            ToolSyncState.PendingClientCreated.Received(cmd.ActionSeq);
            ToolSyncState.Incoming.Enqueue(cmd);
        }

        protected override void OnUpdate()
        {
            TransformSync.Flush();
            PollBindingRepairs();
            var queue = ToolSyncState.Incoming;
            bool reserved = ToolSyncState.RemoteFrame;
            ToolSyncState.RemoteFrame = false;
            if (queue.Count == 0 && ToolSyncState.RemotePreview == null)
            {
                _previewGate.Reset();
                return;
            }

            int session = ToolSyncState.Session;
            bool playing = NetworkInterface.Instance.LocalPlayer.PlayerStatus == PlayerStatus.PLAYING;
            if (ToolSyncState.RemotePreview != null &&
                (!playing || queue.Count == 0 || !ReferenceEquals(ToolSyncState.RemotePreview, queue.Peek()) ||
                 !_previewGate.Owns(ToolSyncState.RemotePreview, session)))
            {
                using (IgnoreHelper.Instance.Scope()) CancelPreview();
                return;
            }
            if (!playing) return;

            // Keep acknowledgements in network order relative to construction commands.
            while (queue.Count > 0 && queue.Peek() is EntityNetIdBindCommand bind)
            {
                queue.Dequeue();
                try
                {
                    ApplyBindings(bind);
                }
                catch (Exception ex)
                {
                    Log.Error($"[ToolSync] Receipt failed seq={bind.ActionSeq}", ex);
                    FinishReceipt(bind, "failed", "Could not bind receipt");
                }
                finally
                {
                    ToolSyncState.Outbox.Acknowledge(bind.ActionSeq);
                }
            }

            if (!reserved && ToolSyncState.RemotePreview == null) _previewGate.Reset();
            if (!reserved || queue.Count == 0 || ToolSyncState.PendingRemoteAction != null) return;

            var cmd = (ToolActionCommand)queue.Peek();
            bool keepQueued = false;
            using (IgnoreHelper.Instance.Scope())
            {
                try
                {
                    var network = NetworkInterface.Instance;
                    bool hosting = network.LocalPlayer.PlayerType == PlayerType.SERVER;
                    if (ReferenceEquals(_endingDistrict, cmd))
                    {
                        if (!_submittedRemoval.HasValue) keepQueued = true;
                        else
                        {
                            _endingDistrict = null;
                            if (_submittedRemoval.Value) CompleteReplay(cmd);
                            else Reject(cmd, "Removal target changed or unavailable");
                        }
                        return;
                    }
                    var validation = SyncWatch.Start();
                    if (ReferenceEquals(_retryingCreation, cmd) &&
                        !network.LocalPlayer.Construction.CanRetryCreation(cmd.Revision))
                    {
                        Reject(cmd, "Construction changed during sector repair");
                        return;
                    }
                    string reason = ToolSyncState.Guard.GetRejection(cmd, hosting);
                    if (hosting && reason == null)
                    {
                        var result = network.Journal.CheckTargets(cmd, CanResolve, out reason);
                        if (result == ConstructionResult.AlreadyRemoved)
                        {
                            Decide(cmd, result, "Already removed");
                            return;
                        }
                    }
                    reason ??= ValidateReferences(cmd, network.LocalPlayer.PlayerType == PlayerType.CLIENT);
                    if (hosting && reason == null) _registry.RememberOwners(cmd);
                    validation.Report("validate", cmd);
                    if (session != ToolSyncState.Session || queue.Count == 0 || !ReferenceEquals(queue.Peek(), cmd))
                        return;
                    if (reason != null && ToolSyncState.RemotePreview == null && AwaitBindingRepair(cmd))
                    {
                        keepQueued = true;
                        return;
                    }
                    if (reason != null)
                    {
                        if (ToolSyncState.RemotePreview == null) RememberSkipped(cmd);
                        Reject(cmd, reason);
                    }
                    else if (DirectEdits.Handles(cmd))
                    {
                        string error = DirectEdits.Apply(cmd, _registry);
                        if (error == null)
                        {
                            // An edit can regenerate owned objects later in the
                            // modification phase. Include their IDs in this revision.
                            _commitWait = SyncWatch.Start();
                            ToolSyncState.PendingRemoteAction = cmd;
                        }
                        else
                        {
                            Reject(cmd, error);
                            ToolSyncState.OfferInputAfterCommit();
                        }
                    }
                    else if (cmd.Removal != AreaRemoval.None)
                    {
                        // EndFrameBarrier applies the same deletion as the information panel.
                        // Verify the result next frame before assigning a revision.
                        SchedulePanelRemoval(cmd);
                        keepQueued = true;
                    }
                    else if (ReferenceEquals(ToolSyncState.RemotePreview, cmd))
                    {
                        bool ready = !_tempQuery.IsEmpty || !cmd.Definitions.Exists(d => d.NetCourse != null || d.RouteWaypoints != null ||
                            d.ObjectDef != null || d.AreaNodes?.Count > 0 || (d.Flags & (uint)CreationFlags.Delete) != 0);
                        string previewError = PreviewError(cmd);
                        if (ready && previewError == null) previewError = TrafficRuntime.PreviewError(cmd, _registry);
                        var result = _previewGate.Result(cmd, session, UnityEngine.Time.frameCount, ready, previewError != null);
                        if (result == PreviewStep.Wait)
                        {
                            keepQueued = true;
                            return;
                        }
                        _previewWait.Report("preview result", cmd, 65);
                        if (result == PreviewStep.Missing)
                        {
                            RememberSkipped(cmd);
                            Reject(cmd, "No construction preview was generated");
                        }
                        else if (result == PreviewStep.Error)
                        {
                            Reject(cmd, previewError);
                        }
                        else if (result == PreviewStep.Apply)
                        {
                            Log.Info($"[ToolSync] Applying {cmd.ToolName} seq={cmd.ActionSeq}.");
                            var apply = SyncWatch.Start();
                            RunToolPhase(SystemUpdatePhase.ApplyTool);
                            apply.Report("ApplyTool", cmd);
                            _commitWait = SyncWatch.Start();
                            ToolSyncState.PendingRemoteAction = cmd;
                        }
                        else Reject(cmd, "Construction preview changed");
                    }
                    else
                    {
                        var step = _previewGate.Prepare(cmd, session, UnityEngine.Time.frameCount,
                            !_tempQuery.IsEmpty || HasLocalDefinitions());
                        if (step == PreviewStep.Clear)
                        {
                            RunToolPhase(SystemUpdatePhase.ClearTool);
                            ClearLocalDefinitions();
                        }
                        if (step == PreviewStep.Clear || step == PreviewStep.Wait)
                        {
                            keepQueued = true;
                            return;
                        }
                        if (step != PreviewStep.Spawn)
                        {
                            Reject(cmd, step == PreviewStep.Blocked ? "Local preview was not cleared" : "Construction preview changed");
                            return;
                        }
                        // PostTool already ran CourseSplitSystem. These definitions were
                        // captured from the host after splitting and must not be split again.
                        Log.Info($"[ToolSync] Preview {cmd.ToolName} seq={cmd.ActionSeq}, definitions={cmd.Definitions.Count}, network={cmd.Definitions.Exists(d => d.NetCourse != null)}.");
                        ToolSyncState.RemotePreview = cmd;
                        var spawn = SyncWatch.Start();
                        _registry.OrderJunctions(cmd);
                        foreach (var dto in cmd.Definitions) SpawnDefinition(dto);
                        _ownedTrafficNode = TrafficRuntime.BeginPreview(cmd, _registry);
                        spawn.Report("spawn", cmd);
                        _previewWait = SyncWatch.Start();
                        keepQueued = true;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"[ToolSync] Replay failed for {cmd.ToolName} seq={cmd.ActionSeq}", ex);
                    Reject(cmd, "Replay exception");
                }
                finally
                {
                    _toolSystem.RequireFullUpdate();
                    if (!keepQueued)
                    {
                        if (session == ToolSyncState.Session && queue.Count > 0 && ReferenceEquals(queue.Peek(), cmd))
                            queue.Dequeue();
                        _previewGate.Reset();
                        if (ReferenceEquals(ToolSyncState.PendingRemoteAction, cmd))
                            DestroySpawnedDefinitions();
                        else if (ReferenceEquals(ToolSyncState.RemotePreview, cmd))
                            CancelPreview();
                    }
                }
            }
        }

        private string PreviewError(ToolActionCommand cmd)
        {
            var check = SyncWatch.Start();
            string error = !_errorQuery.IsEmptyIgnoreFilter ? "Game rejected the preview" :
                _originalDeleted.GetOriginalDeletedResult(0) ? "Original entity was deleted during preview" : null;
            check.Report("preview validation", cmd);
            return error;
        }

        private bool HasLocalDefinitions()
        {
            using var definitions = _definitionQuery.ToComponentDataArray<CreationDefinition>(Allocator.Temp);
            for (int i = 0; i < definitions.Length; i++)
                if ((definitions[i].m_Flags & CreationFlags.Permanent) == 0) return true;
            return false;
        }

        private void ClearLocalDefinitions()
        {
            using var entities = _definitionQuery.ToEntityArray(Allocator.Temp);
            foreach (Entity e in entities)
            {
                var definition = EntityManager.GetComponentData<CreationDefinition>(e);
                if ((definition.m_Flags & CreationFlags.Permanent) == 0)
                    EntityManager.DestroyEntity(e);
            }
        }

        private void CancelPreview()
        {
            try
            {
                if (!_tempQuery.IsEmpty) RunToolPhase(SystemUpdatePhase.ClearTool);
            }
            finally
            {
                _previewGate.Reset();
                DestroySpawnedDefinitions();
                _toolSystem.RequireFullUpdate();
            }
        }

        internal void FailCommit(ToolActionCommand cmd)
        {
            // A transport failure can happen after the journal already appended the action.
            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER && cmd.Revision > 0 &&
                cmd.Revision == NetworkInterface.Instance.Journal.Revision)
                ToolSyncState.History.Record(cmd, "applied");
            else
                Reject(cmd, "Could not finish construction");
        }

        private static void Decide(ToolActionCommand cmd, ConstructionResult result, string reason)
        {
            var network = NetworkInterface.Instance;
            ToolSyncState.History.Record(cmd, result == ConstructionResult.AlreadyRemoved ? "applied" : "rejected", reason);
            if (cmd.SenderId == network.LocalPlayer.PlayerId) return;
            byte[] packet = network.Journal.Decide(cmd.SenderId, cmd.ActionSeq, result, reason, CommandInternal.Instance.Serialize);
            var sender = network.GetPlayerById(cmd.SenderId);
            if (sender != null && sender.Upload == null) sender.SendConstruction(packet);
        }

        private void Reject(ToolActionCommand cmd, string reason)
        {
            Log.Warn($"[ToolSync] Skipped {cmd.ToolName} seq={cmd.ActionSeq}: {reason}.");
            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                if (ReferenceEquals(_retryingCreation, cmd)) _retryingCreation = null;
                ReleaseAuthor(cmd);
                NetworkInterface.Instance.LocalPlayer.Construction.Complete(cmd.Revision, reason);
                ToolSyncState.History.Record(cmd, "failed", reason);
                if (ToolSyncState.Guard.ShouldWarn())
                    Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning,
                        "Remote construction skipped. Type /resync to reload the host's city.");
            }
            else if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER)
            {
                Decide(cmd, ConstructionResult.Rejected, reason);
            }
        }

        private void RunToolPhase(SystemUpdatePhase phase)
        {
            _toolOutputBarrier.AllowUsage();
            _updateSystem.Update(phase);
            _toolOutputBarrier.Update();
        }

        private void DestroySpawnedDefinitions()
        {
            ToolSyncState.RemotePreview = null;
            TrafficRuntime.EndPreview(EntityManager, _ownedTrafficNode);
            _ownedTrafficNode = Entity.Null;
            foreach (Entity e in _spawnedDefinitions)
            {
                if (EntityManager.Exists(e) && EntityManager.HasComponent<CreationDefinition>(e))
                    EntityManager.DestroyEntity(e);
            }
            _spawnedDefinitions.Clear();
        }

        private void ApplyBindings(EntityNetIdBindCommand bindCmd)
        {
            var created = ToolSyncState.PendingClientCreated.Take(bindCmd.ActionSeq);
            if (bindCmd.Result == ConstructionResult.Rejected)
            {
                FinishReceipt(bindCmd, "rejected", bindCmd.Reason);
                Log.Warn($"[ToolSync] Host rejected #{bindCmd.ActionSeq}: {bindCmd.Reason}.");
                if (ToolSyncState.Guard.ShouldWarn())
                    Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning,
                        $"Host rejected #{bindCmd.ActionSeq}. {bindCmd.Reason}. " +
                        (created == null ? "Check the target before retrying." : "Check the city before continuing."));
            }
            else if (bindCmd.Result == ConstructionResult.AlreadyRemoved)
                FinishReceipt(bindCmd, "applied", bindCmd.Reason);
            else
            {
                var failure = created == null ? ConstructionReceiver.IncompleteBindings :
                    BindOutcome(created, bindCmd.Bindings, bindCmd.Revision, bindCmd.Outcome);
                FinishReceipt(bindCmd, failure == null ? "applied" : "failed", failure);
            }
        }

        private static void FinishReceipt(EntityNetIdBindCommand bind, string result, string reason = null)
        {
            var local = NetworkInterface.Instance.LocalPlayer;
            if (bind.Revision != 0) local.Construction.Complete(bind.Revision, result == "failed" ? reason : null);
            ToolSyncState.History.Finish(local.PlayerId, bind.ActionSeq, bind.Revision, result, reason);
        }

        private static void ReleaseAuthor(ToolActionCommand cmd)
        {
            if (cmd.SenderId == NetworkInterface.Instance.LocalPlayer.PlayerId)
                ToolSyncState.Outbox.Acknowledge(cmd.ActionSeq);
        }

        internal void CompleteReplay(ToolActionCommand cmd)
        {
            bool direct = DirectEdits.Handles(cmd);
            bool creates = cmd.Removal == AreaRemoval.None && !direct;
            if (creates) _commitWait.Report("ModificationEnd", cmd, 65);
            var collect = SyncWatch.Start();
            var created = creates ? _registry.CollectCreated() : direct ? _registry.CollectCreated(cmd.References) :
                new List<(Entity entity, string key)>();
            collect.Report("collect", cmd);
            var commit = SyncWatch.Start();
            string incomplete = ToolReplayGuard.VerifyDemolition(cmd, CanResolve);
            incomplete ??= TrafficRuntime.Verify(cmd, _registry);
            if (incomplete != null)
            {
                // Never send an approval that could destroy a target still present
                // on the host. A partial batch is diagnosed by the world comparison.
                Reject(cmd, incomplete);
                return;
            }

            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER)
            {
                var bindings = new List<EntityNetIdBinding>(created.Count);
                foreach (var (e, key) in created)
                {
                    ulong netId = _registry.RegisterEntity(e);
                    bindings.Add(new EntityNetIdBinding
                    {
                        NetId = netId,
                        CanonicalKey = key
                    });
                }

                // The journal assigns one revision to both the receipt and the replay.
                RemotePlayer sender = NetworkInterface.Instance.GetPlayerById(cmd.SenderId);
                cmd.AssignedBindings = bindings;
                cmd.Outcome = _registry.CaptureOutcome(cmd);
                cmd.Outcome?.CompactTransform(cmd);
                CommandInternal.Instance.SendToOtherClients(cmd, sender);
                NetworkInterface.Instance.Journal.ConfirmRemovals(cmd, CanResolve);
                ToolSyncState.History.Record(cmd, "applied");
                Log.Debug($"[ToolSync] Server replayed client #{cmd.SenderId} {cmd.ToolName} seq={cmd.ActionSeq}, assigned {bindings.Count} NetIds.");
            }
            else if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                string failure = BindOutcome(created, cmd.AssignedBindings, cmd.Revision, cmd.Outcome);
                bool bound = failure == null;
                ReleaseAuthor(cmd);
                var stream = NetworkInterface.Instance.LocalPlayer.Construction;
                if (ReferenceEquals(_retryingCreation, cmd))
                {
                    _retryingCreation = null;
                    stream.CompleteCreationRetry(cmd.Revision, bound);
                }
                else stream.Complete(cmd.Revision, failure);
                ToolSyncState.History.Record(cmd, bound ? "applied" : "failed", failure);
            }

            commit.Report("commit and bind", cmd);
            Log.Info($"[ToolSync] Completed {cmd.ToolName} seq={cmd.ActionSeq}, created={created.Count}.");
        }

        private bool IsLive(Entity entity) => entity != Entity.Null && EntityManager.Exists(entity) &&
            !EntityManager.HasComponent<Deleted>(entity) && !EntityManager.HasComponent<Temp>(entity);

        private bool CanResolve(ulong id) =>
            id == 0 || (_registry.TryGetEntity(id, out Entity entity) && IsLive(entity));

        private bool CanResolve(NetPrefabKey key) => CanResolve(key, out _);

        private bool CanResolve(NetPrefabKey key, out Entity entity)
        {
            entity = Entity.Null;
            return key == null || (_prefabTable.TryResolvePrefab(key, out entity) &&
                IsLive(entity) && EntityManager.HasComponent<PrefabData>(entity));
        }

        private Entity OriginalPrefab(ulong id)
        {
            if (!_registry.TryGetEntity(id, out Entity original) || !EntityManager.HasComponent<PrefabRef>(original))
                return Entity.Null;
            var source = EntityManager.GetComponentData<PrefabRef>(original).m_Prefab;
            return IsLive(source) && EntityManager.HasComponent<PrefabData>(source) ? source : Entity.Null;
        }

        private bool ValidRoute(SerializedToolDefinition dto)
        {
            // GenerateRoutesSystem reads the original line's color and prefab
            // directly. Its waypoint updates must never target a different line.
            Entity prefab;
            HashSet<Entity> existing = null;
            if (dto.OriginalNetId != 0)
            {
                if (!_registry.TryGetEntity(dto.OriginalNetId, out Entity route) || !IsLive(route) ||
                    !EntityManager.HasComponent<Route>(route) || !EntityManager.HasComponent<Game.Routes.Color>(route) ||
                    !EntityManager.HasComponent<PrefabRef>(route) || !EntityManager.HasBuffer<RouteWaypoint>(route) ||
                    !EntityManager.HasBuffer<RouteSegment>(route))
                    return false;
                prefab = EntityManager.GetComponentData<PrefabRef>(route).m_Prefab;
                var waypoints = EntityManager.GetBuffer<RouteWaypoint>(route, true);
                // GenerateWaypointsSystem.FillOriginalSegments reads each old
                // segment directly, including segments omitted by this edit.
                foreach (var item in EntityManager.GetBuffer<RouteSegment>(route, true))
                {
                    var segment = item.m_Segment;
                    if (!IsLive(segment) || !EntityManager.HasComponent<Game.Routes.Segment>(segment) ||
                        (uint)EntityManager.GetComponentData<Game.Routes.Segment>(segment).m_Index >= (uint)waypoints.Length)
                        return false;
                }
                existing = new HashSet<Entity>();
                for (int i = 0; i < waypoints.Length; i++) existing.Add(waypoints[i].m_Waypoint);
            }
            else if (!_prefabTable.TryResolvePrefab(dto.Prefab, out prefab)) return false;
            if (!IsLive(prefab) || !EntityManager.HasComponent<RouteData>(prefab)) return false;

            foreach (var wp in dto.RouteWaypoints)
            {
                if (wp == null || !CanResolve(wp.ConnectionNetId)) return false;
                if (wp.OriginalNetId == 0) continue;
                if (existing == null || !_registry.TryGetEntity(wp.OriginalNetId, out Entity original) ||
                    !existing.Contains(original) || !IsLive(original) || !EntityManager.HasComponent<Waypoint>(original))
                    return false;
            }
            return true;
        }

        // Check the whole batch before changing the local preview. Check it again
        // before ApplyTool because the simulation ran between the two frames.
        internal string ValidateReferences(ToolActionCommand cmd, bool clientReplay = false)
        {
            if (cmd.References != null)
            {
                foreach (var reference in cmd.References)
                {
                    if (reference == null || !_registry.TryGetEntity(reference.NetId, out Entity target) || !IsLive(target))
                        return $"Missing target #{reference?.NetId}";
                    bool network = EntityManager.HasComponent<Edge>(target) || EntityManager.HasComponent<Game.Net.Node>(target);
                    var key = _registry.GetCanonicalKey(target);
                    if (network && cmd.EditKind == DirectEditKind.Transform)
                    {
                        var current = _registry.CaptureRoadWitness(target, movement: true);
                        if (!TransformSync.MatchesRoad(cmd, reference, key, current, clientReplay, out var difference))
                        {
                            Log.Warn($"[ToolSync] Movement proof mismatch={difference}, target={reference.NetId}, " +
                                $"seq={cmd.ActionSeq}, base={cmd.BaseRevision}, revision={cmd.Revision}.");
                            return $"Changed road geometry or junction #{reference.NetId}";
                        }
                        continue;
                    }
                    if (!ToolBindingMatcher.Equivalent(reference.CanonicalKey, key))
                        return $"Changed target #{reference.NetId}";
                    if (network)
                    {
                        if (reference.Witness == null ? reference.Detail != _registry.Describe(target) :
                            !RoadWitness.Matches(reference.Witness, RoadWitness.Capture(_registry, target)))
                            return $"Changed road geometry or junction #{reference.NetId}";
                    }
                    else if (cmd.Removal == AreaRemoval.None && (reference.Witness != null ||
                             reference.Detail != null && reference.Detail != _registry.SelectionDetail(target)))
                        return $"Changed target detail #{reference.NetId}";
                }
            }
            // Direct edits never spawn a vanilla CreationDefinition. The adapter
            // checks component types and topology against all live targets first.
            if (DirectEdits.Handles(cmd)) return null;
            foreach (var dto in cmd.Definitions)
            {
                if ((dto.Flags & (uint)CreationFlags.Delete) != 0 &&
                    (!_registry.TryGetEntity(dto.OriginalNetId, out Entity victim) || !IsLive(victim) ||
                     !EntityManager.HasComponent<PrefabRef>(victim)))
                    return $"Unsafe demolition target #{dto.OriginalNetId}";
                if (!ToolExtras.CanResolve(dto.Extras, _prefabTable, _registry))
                    return dto.Extras?.Traffic != null ? "Changed traffic junction or lane" : "Unresolved tool component prefab";
                if (!CanResolve(dto.Prefab, out var prefab) || !CanResolve(dto.SubPrefab) || !CanResolve(dto.AttachedPrefab) ||
                    !CanResolve(dto.OwnerDef?.Prefab) || !CanResolve(dto.BrushDef?.ToolPrefab))
                    return "Unresolved tool prefab";

                if (!CanResolve(dto.OriginalNetId) || !CanResolve(dto.OwnerNetId) || !CanResolve(dto.AttachedNetId))
                    return "Missing or deleted tool target";

                // GenerateZones reads the supplied prefab even for dezoning.
                // GenerateBrushes and GenerateAreas can read the original's prefab instead.
                if (dto.Zoning != null && !EntityManager.HasComponent<ZoneData>(prefab))
                    return "Invalid zoning prefab";
                if (dto.BrushDef != null && !EntityManager.HasComponent<BrushData>(
                        dto.OriginalNetId != 0 ? OriginalPrefab(dto.OriginalNetId) : prefab))
                    return "Invalid brush prefab";
                if (dto.AreaNodes != null && !EntityManager.HasComponent<AreaData>(
                        dto.OriginalNetId != 0 && (dto.Flags & (uint)CreationFlags.Replace) == 0
                            ? OriginalPrefab(dto.OriginalNetId) : prefab))
                    return "Invalid area prefab";
                if (dto.ObjectDef != null && !EntityManager.HasComponent<ObjectData>(prefab) &&
                    !EntityManager.HasComponent<ObjectData>(OriginalPrefab(dto.OriginalNetId)))
                    return "Invalid object prefab";

                if (dto.RouteWaypoints != null && !ValidRoute(dto))
                    return "Unresolved route or waypoint";

                var course = dto.NetCourse;
                if (course == null) continue;
                if (!CanResolve(course.Start.EntityNetId) || !CanResolve(course.End.EntityNetId))
                    return "Missing or deleted course endpoint";

                if (dto.OriginalNetId != 0)
                {
                    if (!_registry.TryGetEntity(dto.OriginalNetId, out Entity original) ||
                        !EntityManager.HasComponent<PrefabRef>(original) ||
                        (!EntityManager.HasComponent<Game.Net.Node>(original) && !EntityManager.HasComponent<Edge>(original)))
                        return "Invalid network original";

                    Entity source = EntityManager.GetComponentData<PrefabRef>(original).m_Prefab;
                    if (TrafficTool.IsTool(cmd.ToolName) &&
                        (source != prefab || !TrafficRuntime.AtNode(EntityManager, original, course)))
                        return "Changed Traffic node";
                    if (!IsLive(source) || !EntityManager.HasComponent<PrefabData>(source) ||
                        !EntityManager.HasComponent<NetData>(source))
                        return "Invalid original network prefab";
                }

                if (dto.Prefab != null && !EntityManager.HasComponent<NetData>(prefab))
                    return "Invalid network prefab";
            }
            return null;
        }

        // Archetypes belong to this system's World. Never reuse their handles across worlds.
        // Leave the two uncommon variable-length buffers on the existing AddBuffer path.
        private readonly Dictionary<(bool road, bool obj, bool owner, bool brush, bool zone, bool upgrade),
            EntityArchetype> _definitionArchetypes = new();

        private EntityArchetype DefinitionArchetype(SerializedToolDefinition dto)
        {
            var parts = (road: dto.NetCourse != null, obj: dto.ObjectDef != null, owner: dto.OwnerDef != null,
                brush: dto.BrushDef != null, zone: dto.Zoning != null, upgrade: dto.Upgraded != null);
            if (_definitionArchetypes.TryGetValue(parts, out var archetype)) return archetype;

            var types = new List<ComponentType>(8)
            {
                ComponentType.ReadWrite<CreationDefinition>(),
                ComponentType.ReadWrite<Updated>()
            };
            if (parts.road) types.Add(ComponentType.ReadWrite<NetCourse>());
            if (parts.obj) types.Add(ComponentType.ReadWrite<ObjectDefinition>());
            if (parts.owner) types.Add(ComponentType.ReadWrite<OwnerDefinition>());
            if (parts.brush) types.Add(ComponentType.ReadWrite<BrushDefinition>());
            if (parts.zone) types.Add(ComponentType.ReadWrite<Zoning>());
            if (parts.upgrade) types.Add(ComponentType.ReadWrite<Upgraded>());
            // Supplying two or more arguments selects Unity's params overload.
            // The one-argument ReadOnlySpan overload references Unity's mscorlib
            // and cannot participate in overload resolution on .NET Framework.
            var em = EntityManager;
            archetype = types.Count switch
            {
                2 => em.CreateArchetype(types[0], types[1]),
                3 => em.CreateArchetype(types[0], types[1], types[2]),
                4 => em.CreateArchetype(types[0], types[1], types[2], types[3]),
                5 => em.CreateArchetype(types[0], types[1], types[2], types[3], types[4]),
                6 => em.CreateArchetype(types[0], types[1], types[2], types[3], types[4], types[5]),
                7 => em.CreateArchetype(types[0], types[1], types[2], types[3], types[4], types[5], types[6]),
                8 => em.CreateArchetype(types[0], types[1], types[2], types[3], types[4], types[5], types[6], types[7]),
                _ => throw new InvalidOperationException("Unexpected tool component count")
            };
            _definitionArchetypes.Add(parts, archetype);
            return archetype;
        }

        private void SpawnDefinition(SerializedToolDefinition dto)
        {
            _prefabTable.TryResolvePrefab(dto.Prefab, out Entity prefab);
            _prefabTable.TryResolvePrefab(dto.SubPrefab, out Entity subPrefab);
            _registry.TryGetEntity(dto.OriginalNetId, out Entity original);
            _registry.TryGetEntity(dto.OwnerNetId, out Entity owner);
            _registry.TryGetEntity(dto.AttachedNetId, out Entity attached);
            if (dto.AttachedPrefab != null) _prefabTable.TryResolvePrefab(dto.AttachedPrefab, out attached);

            Entity e = EntityManager.CreateEntity(archetype: DefinitionArchetype(dto));
            _spawnedDefinitions.Add(e);
            EntityManager.SetComponentData(e, new CreationDefinition
            {
                m_Prefab = prefab,
                m_SubPrefab = subPrefab,
                m_Original = original,
                m_Owner = owner,
                m_Attached = attached,
                m_Flags = (CreationFlags)dto.Flags,
                m_RandomSeed = dto.RandomSeed
            });

            if (dto.NetCourse != null)
            {
                NetCourseDto nc = dto.NetCourse;
                EntityManager.SetComponentData(e, new NetCourse
                {
                    m_StartPosition = DeserializeCoursePos(nc.Start),
                    m_EndPosition = DeserializeCoursePos(nc.End),
                    m_Curve = new Bezier4x3(
                        new float3(nc.Ax, nc.Ay, nc.Az),
                        new float3(nc.Bx, nc.By, nc.Bz),
                        new float3(nc.Cx, nc.Cy, nc.Cz),
                        new float3(nc.Dx, nc.Dy, nc.Dz)),
                    m_Elevation = new float2(nc.ElevX, nc.ElevY),
                    m_Length = nc.Length,
                    m_FixedIndex = nc.FixedIndex
                });
            }

            if (dto.ObjectDef != null)
            {
                ObjectDefinitionDto od = dto.ObjectDef;
                EntityManager.SetComponentData(e, new ObjectDefinition
                {
                    m_Position = new float3(od.PosX, od.PosY, od.PosZ),
                    m_LocalPosition = new float3(od.LocalPosX, od.LocalPosY, od.LocalPosZ),
                    m_Scale = new float3(od.ScaleX, od.ScaleY, od.ScaleZ),
                    m_Rotation = new quaternion(od.RotX, od.RotY, od.RotZ, od.RotW),
                    m_LocalRotation = new quaternion(od.LocalRotX, od.LocalRotY, od.LocalRotZ, od.LocalRotW),
                    m_Elevation = od.Elevation,
                    m_Intensity = od.Intensity,
                    m_Age = od.Age,
                    m_IsDecoration = od.IsDecoration,
                    m_ParentMesh = od.ParentMesh,
                    m_GroupIndex = od.GroupIndex,
                    m_Probability = od.Probability,
                    m_PrefabSubIndex = od.PrefabSubIndex,
                    m_ColorVariationNumber = od.ColorVariationNumber
                });
            }

            if (dto.OwnerDef != null)
            {
                OwnerDefinitionDto ow = dto.OwnerDef;
                _prefabTable.TryResolvePrefab(ow.Prefab, out Entity owPrefab);
                EntityManager.SetComponentData(e, new OwnerDefinition
                {
                    m_Prefab = owPrefab,
                    m_Position = new float3(ow.PosX, ow.PosY, ow.PosZ),
                    m_Rotation = new quaternion(ow.RotX, ow.RotY, ow.RotZ, ow.RotW)
                });
            }

            if (dto.BrushDef != null)
            {
                BrushDefinitionDto bd = dto.BrushDef;
                _prefabTable.TryResolvePrefab(bd.ToolPrefab, out Entity toolPrefab);
                EntityManager.SetComponentData(e, new BrushDefinition
                {
                    m_Tool = toolPrefab,
                    m_Line = new Line3.Segment(
                        new float3(bd.LineAx, bd.LineAy, bd.LineAz),
                        new float3(bd.LineBx, bd.LineBy, bd.LineBz)),
                    m_Angle = bd.Angle,
                    m_Size = bd.Size,
                    m_Strength = bd.Strength,
                    m_Time = bd.Time,
                    m_Target = new float3(bd.TargetX, bd.TargetY, bd.TargetZ),
                    m_Start = new float3(bd.StartX, bd.StartY, bd.StartZ)
                });
            }

            if (dto.Zoning != null)
            {
                ZoningDto z = dto.Zoning;
                EntityManager.SetComponentData(e, new Zoning
                {
                    m_Position = new Quad3(
                        new float3(z.Ax, z.Ay, z.Az),
                        new float3(z.Bx, z.By, z.Bz),
                        new float3(z.Cx, z.Cy, z.Cz),
                        new float3(z.Dx, z.Dy, z.Dz)),
                    m_Flags = (ZoningFlags)z.Flags
                });
            }

            if (dto.Upgraded != null)
            {
                EntityManager.SetComponentData(e, new Upgraded
                {
                    m_Flags = new CompositionFlags(
                        (CompositionFlags.General)dto.Upgraded.General,
                        (CompositionFlags.Side)dto.Upgraded.Left,
                        (CompositionFlags.Side)dto.Upgraded.Right)
                });
            }

            ToolExtras.Spawn(EntityManager, e, _prefabTable, dto.Extras, _registry);
            if (dto.AreaNodes != null)
            {
                DynamicBuffer<Game.Areas.Node> buf = EntityManager.AddBuffer<Game.Areas.Node>(e);
                foreach (AreaNodeDto n in dto.AreaNodes)
                {
                    buf.Add(new Game.Areas.Node(new float3(n.X, n.Y, n.Z), n.Elevation));
                }
            }

            if (dto.RouteWaypoints != null)
            {
                if (dto.RouteColor is { } c)
                    EntityManager.AddComponentData(e, new ColorDefinition
                    {
                        m_Color = new UnityEngine.Color32(c.R, c.G, c.B, c.A)
                    });
                DynamicBuffer<WaypointDefinition> buf = EntityManager.AddBuffer<WaypointDefinition>(e);
                foreach (RouteWaypointDto wp in dto.RouteWaypoints)
                {
                    _registry.TryGetEntity(wp.ConnectionNetId, out Entity conn);
                    _registry.TryGetEntity(wp.OriginalNetId, out Entity orig);
                    buf.Add(new WaypointDefinition
                    {
                        m_Position = new float3(wp.X, wp.Y, wp.Z),
                        m_Connection = conn,
                        m_Original = orig
                    });
                }
            }
        }

        private CoursePos DeserializeCoursePos(CoursePosDto dto)
        {
            if (dto == null) return default;
            _registry.TryGetEntity(dto.EntityNetId, out Entity entity);
            return new CoursePos
            {
                m_Entity = entity,
                m_Position = new float3(dto.PosX, dto.PosY, dto.PosZ),
                m_Rotation = new quaternion(dto.RotX, dto.RotY, dto.RotZ, dto.RotW),
                m_Elevation = new float2(dto.ElevX, dto.ElevY),
                m_CourseDelta = dto.CourseDelta,
                m_SplitPosition = dto.SplitPosition,
                m_Flags = (CoursePosFlags)dto.Flags,
                m_ParentMesh = dto.ParentMesh
            };
        }
    }
}
