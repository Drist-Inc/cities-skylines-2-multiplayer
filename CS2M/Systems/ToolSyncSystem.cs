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
        public static ToolActionCommand PendingLocalAction;
        public static Entity PendingServiceDistrictOwner;
        public static readonly Dictionary<uint, List<(Entity entity, string key)>> PendingClientCreated = new();

        public static bool CanCompareWorld => Incoming.Count == 0 && PendingRemoteAction == null && RemotePreview == null;

        public static bool ReserveRemoteFrame(bool playing)
        {
            RemoteFrame = RemotePreview != null || (playing && Incoming.Count > 0 && Incoming.Peek() is ToolActionCommand);
            return RemoteFrame;
        }

        public static void Reset()
        {
            // Keep RemotePreview until PostTool clears the Temp objects or the map unloads.
            Session++;
            Outbox.Reset();
            Guard.Reset();
            Incoming.Clear();
            PendingRemoteAction = null;
            RemoteFrame = false;
            PendingLocalAction = null;
            PendingServiceDistrictOwner = Entity.Null;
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
        private EntityQuery _tempBrushQuery;

        protected override void OnCreate()
        {
            base.OnCreate();
            _toolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            _prefabTable = World.GetOrCreateSystemManaged<PrefabTableSystem>();
            _registry = World.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            _definitionQuery = GetEntityQuery(
                ComponentType.ReadOnly<CreationDefinition>(),
                ComponentType.Exclude<Deleted>());
            _tempBrushQuery = GetEntityQuery(
                ComponentType.ReadOnly<Brush>(),
                ComponentType.ReadOnly<Temp>());
        }

        protected override void OnUpdate()
        {
            if (!Command.IsMultiplayerActive || IgnoreHelper.Instance.IsIgnored())
            {
                return;
            }

            if (NetworkInterface.Instance.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING)
            {
                return;
            }

            if (_toolSystem == null || _toolSystem.applyMode != ApplyMode.Apply)
            {
                return;
            }

            if (_toolSystem.activeTool is SelectionToolSystem selTool &&
                selTool.selectionType == SelectionType.ServiceDistrict &&
                selTool.selectionOwner != Entity.Null)
            {
                ToolSyncState.PendingServiceDistrictOwner = selTool.selectionOwner;
            }

            string toolName = _toolSystem.activeTool?.toolID ?? _toolSystem.activeTool?.GetType().Name ?? "Unknown";
            CaptureDefinitionsNow(toolName);
        }

        internal int CaptureDefinitionsNow(string toolName)
        {
            using NativeArray<Entity> entities = _definitionQuery.ToEntityArray(Allocator.Temp);
            if (entities.Length == 0)
            {
                return 0;
            }

            var cmd = new ToolActionCommand
            {
                ActionSeq = ToolSyncState.NextActionSeq++,
                ToolName = toolName ?? "Unknown",
                Definitions = new List<SerializedToolDefinition>(entities.Length)
            };

            for (int i = 0; i < entities.Length; i++)
            {
                Entity e = entities[i];
                SerializedToolDefinition dto = SerializeDefinition(e);
                if (dto != null)
                {
                    cmd.Definitions.Add(dto);
                }
            }

            if (cmd.Definitions.Count > 0)
            {
                var referenced = new HashSet<ulong>();
                void Remember(ulong id)
                {
                    if (id != 0 && referenced.Add(id) && _registry.TryGetEntity(id, out var item))
                        cmd.References.Add(new EntityNetIdBinding { NetId = id, CanonicalKey = _registry.GetCanonicalKey(item) });
                }
                foreach (var def in cmd.Definitions)
                {
                    Remember(def.OriginalNetId);
                    Remember(def.OwnerNetId);
                    Remember(def.AttachedNetId);
                    if (def.NetCourse != null)
                    {
                        Remember(def.NetCourse.Start.EntityNetId);
                        Remember(def.NetCourse.End.EntityNetId);
                    }
                }
                int missing = cmd.Definitions.FindAll(d => d.MissingDeleteDependency).Count;
                if (missing > 0)
                    Log.Warn($"[ToolSync] {cmd.ToolName} seq={cmd.ActionSeq} has {missing} unresolved deletion dependencies.");
                ToolSyncState.PendingLocalAction = cmd;
                SerializedToolDefinition first = cmd.Definitions[0];
                Log.Info($"[ToolSync] Captured {cmd.Definitions.Count} definitions from {cmd.ToolName} (seq={cmd.ActionSeq}, firstPrefab={first.Prefab?.Name}, flags={first.Flags}, hasNet={first.NetCourse != null}, hasObj={first.ObjectDef != null}).");
            }

            return cmd.Definitions.Count;
        }

        private SerializedToolDefinition SerializeDefinition(Entity e)
        {
            CreationDefinition cd = EntityManager.GetComponentData<CreationDefinition>(e);
            if ((cd.m_Flags & CreationFlags.Permanent) != 0)
            {
                return null;
            }

            _prefabTable.TryGetPrefabKey(cd.m_Prefab, out NetPrefabKey prefabKey);
            _prefabTable.TryGetPrefabKey(cd.m_SubPrefab, out NetPrefabKey subPrefabKey);
            _registry.TryGetNetId(cd.m_Original, out ulong originalNetId);
            _registry.TryGetNetId(cd.m_Owner, out ulong ownerNetId);
            _registry.TryGetNetId(cd.m_Attached, out ulong attachedNetId);

            var dto = new SerializedToolDefinition
            {
                Prefab = prefabKey,
                SubPrefab = subPrefabKey,
                OriginalNetId = originalNetId,
                OwnerNetId = ownerNetId,
                AttachedNetId = attachedNetId,
                Flags = (uint)cd.m_Flags,
                RandomSeed = cd.m_RandomSeed
            };

            bool deleting = (cd.m_Flags & CreationFlags.Delete) != 0;
            if (deleting)
            {
                dto.MissingDeleteDependency = originalNetId == 0 ||
                    (cd.m_Owner != Entity.Null && ownerNetId == 0) ||
                    (cd.m_Attached != Entity.Null && attachedNetId == 0);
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
                if (deleting)
                    dto.MissingDeleteDependency |=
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
                float strength = bd.m_Strength;
                // TerrainToolSystem.Cancel inverts Temp Brush.m_Strength without negating BrushDefinition
                if (!_tempBrushQuery.IsEmptyIgnoreFilter)
                {
                    using NativeArray<Brush> tempBrushes = _tempBrushQuery.ToComponentDataArray<Brush>(Allocator.Temp);
                    if (tempBrushes.Length > 0 && tempBrushes[0].m_Strength < 0f && strength > 0f)
                    {
                        strength = -strength;
                    }
                }
                _prefabTable.TryGetPrefabKey(bd.m_Tool, out NetPrefabKey toolPrefab);
                dto.BrushDef = new BrushDefinitionDto
                {
                    ToolPrefab = toolPrefab,
                    LineAx = bd.m_Line.a.x, LineAy = bd.m_Line.a.y, LineAz = bd.m_Line.a.z,
                    LineBx = bd.m_Line.b.x, LineBy = bd.m_Line.b.y, LineBz = bd.m_Line.b.z,
                    Angle = bd.m_Angle,
                    Size = bd.m_Size,
                    Strength = strength,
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
                    Flags = (uint)z.m_Flags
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

            if (EntityManager.HasBuffer<WaypointDefinition>(e))
            {
                DynamicBuffer<WaypointDefinition> buf = EntityManager.GetBuffer<WaypointDefinition>(e, true);
                dto.RouteWaypoints = new List<RouteWaypointDto>(buf.Length);
                for (int i = 0; i < buf.Length; i++)
                {
                    _registry.TryGetNetId(buf[i].m_Connection, out ulong connId);
                    _registry.TryGetNetId(buf[i].m_Original, out ulong origId);
                    dto.RouteWaypoints.Add(new RouteWaypointDto
                    {
                        X = buf[i].m_Position.x,
                        Y = buf[i].m_Position.y,
                        Z = buf[i].m_Position.z,
                        ConnectionNetId = connId,
                        OriginalNetId = origId
                    });
                }
            }

            return dto;
        }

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
                    }
                }
                return;
            }

            if (ToolSyncState.PendingServiceDistrictOwner != Entity.Null)
            {
                Entity owner = ToolSyncState.PendingServiceDistrictOwner;
                ToolSyncState.PendingServiceDistrictOwner = Entity.Null;
                CityPatchGuard.BroadcastServiceDistricts(owner);
            }

            ToolActionCommand pending = ToolSyncState.PendingLocalAction;
            if (pending == null)
            {
                return;
            }

            ToolSyncState.PendingLocalAction = null;
            if (!Command.IsMultiplayerActive)
            {
                return;
            }

            var created = _registry.CollectCreated();

            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER)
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

                CommandInternal.Instance.SendToClients(pending);
                Log.Debug($"[ToolSync] Server broadcast {pending.ToolName} seq={pending.ActionSeq} with {pending.AssignedBindings.Count} NetId bindings.");
            }
            else if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                ToolSyncState.PendingClientCreated[pending.ActionSeq] = created;
                ToolSyncState.Outbox.Track(pending, NetworkInterface.Instance.LocalPlayer.NowMs);
                CommandInternal.Instance.SendToServer(pending);
                Log.Debug($"[ToolSync] Client sent {pending.ToolName} seq={pending.ActionSeq} ({created.Count} local entities awaiting NetId bind).");
            }
        }
    }

    // The local tool and the remote tool share one Temp preview. Reserve only the
    // frames needed by a queued action, leaving the normal main loop and render pass intact.
    [HarmonyPatch(typeof(ToolSystem), "ToolUpdate")]
    internal static class RemoteToolFramePatch
    {
        private static bool Prefix()
        {
            if (ToolSyncState.Incoming.Count == 0 && ToolSyncState.RemotePreview == null) return true;
            return !ToolSyncState.ReserveRemoteFrame(NetworkInterface.Instance.LocalPlayer.PlayerStatus == PlayerStatus.PLAYING);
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
        private ToolActionCommand _clearing;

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
            _repairs.Clear();
            ClearInventory();
            _clearing = null;
            ToolSyncState.RemotePreview = null;
        }

        public void EnqueueToolAction(ToolActionCommand cmd)
        {
            if (cmd == null) return;
            var network = NetworkInterface.Instance;
            if (network.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                if (!network.LocalPlayer.Construction.Accept(cmd.Revision)) return;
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
            }
            ToolSyncState.Incoming.Enqueue(cmd);
        }

        public void EnqueueBindings(EntityNetIdBindCommand cmd)
        {
            var local = NetworkInterface.Instance.LocalPlayer;
            if (cmd == null || local.PlayerType != PlayerType.CLIENT) return;
            // A rejected request has no world revision but releases the local preview.
            if (cmd.Revision != 0 && !local.Construction.Accept(cmd.Revision)) return;
            ToolSyncState.Outbox.Acknowledge(cmd.ActionSeq);
            ToolSyncState.Incoming.Enqueue(cmd);
        }

        protected override void OnUpdate()
        {
            PollBindingRepairs();
            var queue = ToolSyncState.Incoming;
            bool reserved = ToolSyncState.RemoteFrame;
            ToolSyncState.RemoteFrame = false;
            if (queue.Count == 0 && ToolSyncState.RemotePreview == null) return;

            bool playing = NetworkInterface.Instance.LocalPlayer.PlayerStatus == PlayerStatus.PLAYING;
            if (ToolSyncState.RemotePreview != null &&
                (!playing || queue.Count == 0 || !ReferenceEquals(ToolSyncState.RemotePreview, queue.Peek())))
            {
                using (IgnoreHelper.Instance.Scope()) CancelPreview();
                return;
            }
            if (!playing) return;

            // Keep acknowledgements in network order relative to construction commands.
            while (queue.Count > 0 && queue.Peek() is EntityNetIdBindCommand bind)
            {
                queue.Dequeue();
                ApplyBindings(bind);
            }

            if (!reserved || queue.Count == 0) return;

            var cmd = (ToolActionCommand)queue.Peek();
            bool keepQueued = false;
            using (IgnoreHelper.Instance.Scope())
            {
                try
                {
                    string reason = ToolSyncState.Guard.GetRejection(cmd) ?? ValidateReferences(cmd);
                    if (reason != null && ToolSyncState.RemotePreview == null && AwaitBindingRepair(cmd))
                    {
                        keepQueued = true;
                        return;
                    }
                    if (reason != null)
                    {
                        Reject(cmd, reason);
                    }
                    else if (ToolSyncState.RemotePreview == cmd)
                    {
                        if (_tempQuery.IsEmpty && cmd.Definitions.Exists(d => d.NetCourse != null || d.ObjectDef != null))
                        {
                            Reject(cmd, "No construction preview was generated");
                        }
                        else if (!_errorQuery.IsEmptyIgnoreFilter || _originalDeleted.GetOriginalDeletedResult(0))
                        {
                            Reject(cmd, "Game rejected the preview or an original entity was deleted");
                        }
                        else
                        {
                            Log.Info($"[ToolSync] Applying {cmd.ToolName} seq={cmd.ActionSeq}.");
                            RunToolPhase(SystemUpdatePhase.ApplyTool);
                            ToolSyncState.PendingRemoteAction = cmd;
                        }
                    }
                    else if (!_tempQuery.IsEmpty || HasLocalDefinitions())
                    {
                        if (_clearing == cmd)
                        {
                            Reject(cmd, "Local preview was not cleared");
                        }
                        else
                        {
                            _clearing = cmd;
                            RunToolPhase(SystemUpdatePhase.ClearTool);
                            ClearLocalDefinitions();
                            keepQueued = true;
                        }
                    }
                    else
                    {
                        // PostTool already ran CourseSplitSystem. These definitions were
                        // captured from the host after splitting and must not be split again.
                        Log.Info($"[ToolSync] Preview {cmd.ToolName} seq={cmd.ActionSeq}, definitions={cmd.Definitions.Count}, network={cmd.Definitions.Exists(d => d.NetCourse != null)}.");
                        ToolSyncState.RemotePreview = cmd;
                        foreach (var dto in cmd.Definitions) SpawnDefinition(dto);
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
                        if (queue.Count > 0 && ReferenceEquals(queue.Peek(), cmd)) queue.Dequeue();
                        _clearing = null;
                        if (ToolSyncState.PendingRemoteAction == cmd)
                            DestroySpawnedDefinitions();
                        else if (ToolSyncState.RemotePreview == cmd)
                            CancelPreview();
                    }
                }
            }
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
                _clearing = null;
                DestroySpawnedDefinitions();
                _toolSystem.RequireFullUpdate();
            }
        }

        private void Reject(ToolActionCommand cmd, string reason)
        {
            Log.Warn($"[ToolSync] Skipped {cmd.ToolName} seq={cmd.ActionSeq}: {reason}.");
            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                if (ToolSyncState.Guard.ShouldWarn())
                    Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning,
                        "Remote construction skipped. Type /resync to reload the host's city.");
            }
            else if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER)
            {
                var sender = NetworkInterface.Instance.GetPlayerById(cmd.SenderId);
                if (sender != null)
                {
                    // Release the sender's pending local list even when the action was rejected.
                    CommandInternal.Instance.SendToClient(sender, new EntityNetIdBindCommand { ActionSeq = cmd.ActionSeq });
                    CommandInternal.Instance.SendToClient(sender, new CS2M.Commands.Data.Internal.ChatMessageCommand
                    {
                        Username = Mod.Name,
                        Message = $"Host skipped construction #{cmd.ActionSeq}. {reason}. Type /resync to reload the host's city."
                    });
                }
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
            foreach (Entity e in _spawnedDefinitions)
            {
                if (EntityManager.Exists(e) && EntityManager.HasComponent<CreationDefinition>(e))
                    EntityManager.DestroyEntity(e);
            }
            _spawnedDefinitions.Clear();
        }

        private void ApplyBindings(EntityNetIdBindCommand bindCmd)
        {
            if (!ToolSyncState.PendingClientCreated.TryGetValue(bindCmd.ActionSeq, out var created)) return;
            ToolSyncState.PendingClientCreated.Remove(bindCmd.ActionSeq);
            BindEntitiesToServerIds(created, bindCmd.Bindings);
        }

        internal void CompleteReplay(ToolActionCommand cmd)
        {
            var created = _registry.CollectCreated();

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
                CommandInternal.Instance.SendToOtherClients(cmd, sender);
                Log.Debug($"[ToolSync] Server replayed client #{cmd.SenderId} {cmd.ToolName} seq={cmd.ActionSeq}, assigned {bindings.Count} NetIds.");
            }
            else if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                BindEntitiesToServerIds(created, cmd.AssignedBindings);
            }

            Log.Info($"[ToolSync] Completed {cmd.ToolName} seq={cmd.ActionSeq}, created={created.Count}.");
        }

        private bool IsLive(Entity entity) => entity != Entity.Null && EntityManager.Exists(entity) &&
            !EntityManager.HasComponent<Deleted>(entity) && !EntityManager.HasComponent<Temp>(entity);

        private bool CanResolve(ulong id) =>
            id == 0 || (_registry.TryGetEntity(id, out Entity entity) && IsLive(entity));

        private bool CanResolve(NetPrefabKey key) =>
            key == null || (_prefabTable.TryResolvePrefab(key, out Entity entity) &&
                            IsLive(entity) && EntityManager.HasComponent<PrefabData>(entity));

        // Check the whole batch before changing the local preview. Check it again
        // before ApplyTool because the simulation ran between the two frames.
        private string ValidateReferences(ToolActionCommand cmd)
        {
            if (cmd.References != null)
            {
                foreach (var reference in cmd.References)
                {
                    if (reference == null || !_registry.TryGetEntity(reference.NetId, out Entity target) || !IsLive(target))
                        return $"Missing target #{reference?.NetId}";
                    if (!ToolBindingMatcher.Equivalent(reference.CanonicalKey, _registry.GetCanonicalKey(target)))
                        return $"Changed target #{reference.NetId}";
                }
            }
            foreach (var dto in cmd.Definitions)
            {
                if ((dto.Flags & (uint)CreationFlags.Delete) != 0 &&
                    (!_registry.TryGetEntity(dto.OriginalNetId, out Entity victim) || !IsLive(victim) ||
                     !EntityManager.HasComponent<PrefabRef>(victim)))
                    return $"Unsafe demolition target #{dto.OriginalNetId}";
                if (!CanResolve(dto.Prefab) || !CanResolve(dto.SubPrefab) ||
                    !CanResolve(dto.OwnerDef?.Prefab) || !CanResolve(dto.BrushDef?.ToolPrefab))
                    return "Unresolved tool prefab";

                if (!CanResolve(dto.OriginalNetId) || !CanResolve(dto.OwnerNetId) || !CanResolve(dto.AttachedNetId))
                    return "Missing or deleted tool target";

                if (dto.RouteWaypoints != null)
                {
                    foreach (var wp in dto.RouteWaypoints)
                    {
                        if (wp == null || !CanResolve(wp.ConnectionNetId) || !CanResolve(wp.OriginalNetId))
                            return "Unresolved route waypoint";
                    }
                }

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
                    if (!IsLive(source) || !EntityManager.HasComponent<PrefabData>(source) ||
                        !EntityManager.HasComponent<NetData>(source))
                        return "Invalid original network prefab";
                }

                if (dto.Prefab != null && (!_prefabTable.TryResolvePrefab(dto.Prefab, out Entity prefab) ||
                    !EntityManager.HasComponent<NetData>(prefab)))
                    return "Invalid network prefab";
            }
            return null;
        }

        private void SpawnDefinition(SerializedToolDefinition dto)
        {
            _prefabTable.TryResolvePrefab(dto.Prefab, out Entity prefab);
            _prefabTable.TryResolvePrefab(dto.SubPrefab, out Entity subPrefab);
            _registry.TryGetEntity(dto.OriginalNetId, out Entity original);
            _registry.TryGetEntity(dto.OwnerNetId, out Entity owner);
            _registry.TryGetEntity(dto.AttachedNetId, out Entity attached);

            Entity e = EntityManager.CreateEntity();
            _spawnedDefinitions.Add(e);
            EntityManager.AddComponentData(e, new CreationDefinition
            {
                m_Prefab = prefab,
                m_SubPrefab = subPrefab,
                m_Original = original,
                m_Owner = owner,
                m_Attached = attached,
                m_Flags = (CreationFlags)dto.Flags,
                m_RandomSeed = dto.RandomSeed
            });
            EntityManager.AddComponentData(e, default(Updated));

            if (dto.NetCourse != null)
            {
                NetCourseDto nc = dto.NetCourse;
                EntityManager.AddComponentData(e, new NetCourse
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
                EntityManager.AddComponentData(e, new ObjectDefinition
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
                EntityManager.AddComponentData(e, new OwnerDefinition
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
                EntityManager.AddComponentData(e, new BrushDefinition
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
                EntityManager.AddComponentData(e, new Zoning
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
                EntityManager.AddComponentData(e, new Upgraded
                {
                    m_Flags = new CompositionFlags(
                        (CompositionFlags.General)dto.Upgraded.General,
                        (CompositionFlags.Side)dto.Upgraded.Left,
                        (CompositionFlags.Side)dto.Upgraded.Right)
                });
            }

            if (dto.AreaNodes != null && dto.AreaNodes.Count > 0)
            {
                DynamicBuffer<Game.Areas.Node> buf = EntityManager.AddBuffer<Game.Areas.Node>(e);
                foreach (AreaNodeDto n in dto.AreaNodes)
                {
                    buf.Add(new Game.Areas.Node(new float3(n.X, n.Y, n.Z), n.Elevation));
                }
            }

            if (dto.RouteWaypoints != null && dto.RouteWaypoints.Count > 0)
            {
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
