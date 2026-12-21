using System;
using System.Collections.Generic;
using Colossal.Mathematics;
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
        public static uint NextActionSeq = 1;
        public static ToolActionCommand PendingLocalAction;
        public static Entity PendingServiceDistrictOwner;
        public static readonly Dictionary<uint, List<(Entity entity, string key)>> PendingClientCreated = new();

        public static void Reset()
        {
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

            _registry.PurgeDestroyed();
            List<Entity> created = _registry.GetCanonicalCreatedEntities();

            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER)
            {
                pending.AssignedBindings = new List<EntityNetIdBinding>(created.Count);
                foreach (Entity e in created)
                {
                    ulong netId = _registry.RegisterEntity(e);
                    pending.AssignedBindings.Add(new EntityNetIdBinding
                    {
                        NetId = netId,
                        CanonicalKey = _registry.GetCanonicalKey(e)
                    });
                }

                CommandInternal.Instance.SendToClients(pending);
                Log.Debug($"[ToolSync] Server broadcast {pending.ToolName} seq={pending.ActionSeq} with {pending.AssignedBindings.Count} NetId bindings.");
            }
            else if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                var localList = new List<(Entity, string)>(created.Count);
                foreach (Entity e in created)
                {
                    localList.Add((e, _registry.GetCanonicalKey(e)));
                }

                ToolSyncState.PendingClientCreated[pending.ActionSeq] = localList;
                CommandInternal.Instance.SendToServer(pending);
                Log.Debug($"[ToolSync] Client sent {pending.ToolName} seq={pending.ActionSeq} ({localList.Count} local entities awaiting NetId bind).");
            }
        }
    }

    /// <summary>
    ///     Replays incoming remote ToolActionCommands through Cities: Skylines II's native
    ///     Modification1..End + ApplyTool pipeline, and applies server-authoritative NetId bindings.
    /// </summary>
    public partial class ToolSyncReplaySystem : GameSystemBase
    {
        private readonly Queue<ToolActionCommand> _incomingActions = new();
        private readonly Queue<EntityNetIdBindCommand> _incomingBindings = new();

        private UpdateSystem _updateSystem;
        private ToolSystem _toolSystem;
        private ToolOutputBarrier _toolOutputBarrier;
        private ModificationSystem _modificationSystem;
        private PrepareCleanUpSystem _prepareCleanUpSystem;
        private CleanUpSystem _cleanUpSystem;
        private PrefabTableSystem _prefabTable;
        private NetworkEntityRegistrySystem _registry;
        private EntityQuery _tempOrDefQuery;

        protected override void OnCreate()
        {
            base.OnCreate();
            _updateSystem = World.GetOrCreateSystemManaged<UpdateSystem>();
            _toolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            _toolOutputBarrier = World.GetOrCreateSystemManaged<ToolOutputBarrier>();
            _modificationSystem = World.GetOrCreateSystemManaged<ModificationSystem>();
            _prepareCleanUpSystem = World.GetOrCreateSystemManaged<PrepareCleanUpSystem>();
            _cleanUpSystem = World.GetOrCreateSystemManaged<CleanUpSystem>();
            _prefabTable = World.GetOrCreateSystemManaged<PrefabTableSystem>();
            _registry = World.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();

            _tempOrDefQuery = GetEntityQuery(ComponentType.ReadOnly<Temp>());
        }

        public void EnqueueToolAction(ToolActionCommand cmd)
        {
            if (cmd != null)
            {
                _incomingActions.Enqueue(cmd);
            }
        }

        public void EnqueueBindings(EntityNetIdBindCommand cmd)
        {
            if (cmd != null)
            {
                _incomingBindings.Enqueue(cmd);
            }
        }

        protected override void OnUpdate()
        {
            while (_incomingBindings.Count > 0)
            {
                ApplyBindings(_incomingBindings.Dequeue());
            }

            if (_incomingActions.Count == 0)
            {
                return;
            }

            if (NetworkInterface.Instance.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING)
            {
                return;
            }

            using (IgnoreHelper.Instance.Scope())
            {
                while (_incomingActions.Count > 0)
                {
                    ToolActionCommand cmd = _incomingActions.Dequeue();
                    try
                    {
                        ReplayToolAction(cmd);
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"[ToolSync] Exception replaying remote {cmd.ToolName} (seq={cmd.ActionSeq})", ex);
                    }
                }
            }
        }

        private void ApplyBindings(EntityNetIdBindCommand bindCmd)
        {
            if (!ToolSyncState.PendingClientCreated.TryGetValue(bindCmd.ActionSeq, out List<(Entity entity, string key)> created))
            {
                Log.Debug($"[ToolSync] Received NetId bindings for seq={bindCmd.ActionSeq}, no local pending list.");
                return;
            }

            ToolSyncState.PendingClientCreated.Remove(bindCmd.ActionSeq);
            BindEntitiesToServerIds(created, bindCmd.Bindings);
            Log.Debug($"[ToolSync] Bound {bindCmd.Bindings.Count} client entities for seq={bindCmd.ActionSeq}.");
        }

        private void ReplayToolAction(ToolActionCommand cmd)
        {
            if (cmd.Definitions == null || cmd.Definitions.Count == 0)
            {
                return;
            }

            // 1. Clear any active local hover preview so ApplyTool only commits remote definitions
            if (!_tempOrDefQuery.IsEmpty)
            {
                _toolOutputBarrier.AllowUsage();
                _updateSystem.Update(SystemUpdatePhase.ClearTool);
                _toolOutputBarrier.Update();
                _modificationSystem.Update();
                FlushCleanUp();
            }

            // 2. Spawn remote CreationDefinition entities
            var spawnedDefs = new List<Entity>(cmd.Definitions.Count);
            foreach (SerializedToolDefinition dto in cmd.Definitions)
            {
                Entity e = SpawnDefinition(dto);
                if (e != Entity.Null)
                {
                    spawnedDefs.Add(e);
                }
            }

            if (spawnedDefs.Count == 0)
            {
                return;
            }

            // 3. Generate Temp entities via native Modification1..End and clean up Created/Updated tags
            _modificationSystem.Update();
            FlushCleanUp();

            // 4. Commit Temp entities via native ApplyTool + flush ToolOutputBarrier
            _toolOutputBarrier.AllowUsage();
            _updateSystem.Update(SystemUpdatePhase.ApplyTool);
            _toolOutputBarrier.Update();

            // 5. Destroy our temporary CreationDefinition entities before finalizing
            for (int i = 0; i < spawnedDefs.Count; i++)
            {
                if (EntityManager.Exists(spawnedDefs[i]))
                {
                    EntityManager.DestroyEntity(spawnedDefs[i]);
                }
            }

            // 6. Run Modification1..5 to initialize real entities, capture Created before Cleanup
            _updateSystem.Update(SystemUpdatePhase.Modification1);
            _updateSystem.Update(SystemUpdatePhase.Modification2);
            _updateSystem.Update(SystemUpdatePhase.Modification2B);
            _updateSystem.Update(SystemUpdatePhase.Modification3);
            _updateSystem.Update(SystemUpdatePhase.Modification4);
            _updateSystem.Update(SystemUpdatePhase.Modification4B);
            _updateSystem.Update(SystemUpdatePhase.Modification5);

            _registry.PurgeDestroyed();
            List<Entity> created = _registry.GetCanonicalCreatedEntities();

            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER)
            {
                var bindings = new List<EntityNetIdBinding>(created.Count);
                foreach (Entity e in created)
                {
                    ulong netId = _registry.RegisterEntity(e);
                    bindings.Add(new EntityNetIdBinding
                    {
                        NetId = netId,
                        CanonicalKey = _registry.GetCanonicalKey(e)
                    });
                }

                // Send authoritative NetIds back to the originating client
                RemotePlayer sender = NetworkInterface.Instance.GetPlayerById(cmd.SenderId);
                if (sender != null)
                {
                    CommandInternal.Instance.SendToClient(sender, new EntityNetIdBindCommand
                    {
                        ActionSeq = cmd.ActionSeq,
                        Bindings = bindings
                    });
                }

                // Relay authoritative action + NetIds to all other joined clients
                cmd.AssignedBindings = bindings;
                CommandInternal.Instance.SendToOtherClients(cmd, sender);
                Log.Debug($"[ToolSync] Server replayed client #{cmd.SenderId} {cmd.ToolName} seq={cmd.ActionSeq}, assigned {bindings.Count} NetIds.");
            }
            else if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                var createdWithKeys = new List<(Entity, string)>(created.Count);
                foreach (Entity e in created)
                {
                    createdWithKeys.Add((e, _registry.GetCanonicalKey(e)));
                }

                BindEntitiesToServerIds(createdWithKeys, cmd.AssignedBindings);
                Log.Debug($"[ToolSync] Client replayed {cmd.ToolName} seq={cmd.ActionSeq}, bound {cmd.AssignedBindings?.Count ?? 0} NetIds.");
            }

            // 7. Finish ModificationEnd, flush cleanup so MainLoop ModificationSystem won't re-add Created entities,
            //    and ask local ToolSystem to refresh its hover preview
            _updateSystem.Update(SystemUpdatePhase.ModificationEnd);
            FlushCleanUp();
            _toolSystem?.RequireFullUpdate();
        }

        private void FlushCleanUp()
        {
            _prepareCleanUpSystem.Update();
            _cleanUpSystem.Update();
        }

        private void BindEntitiesToServerIds(List<(Entity entity, string key)> localCreated, List<EntityNetIdBinding> bindings)
        {
            if (bindings == null || bindings.Count == 0 || localCreated == null || localCreated.Count == 0)
            {
                return;
            }

            var usedLocal = new bool[localCreated.Count];
            var unmatchedBindings = new List<EntityNetIdBinding>();

            // First pass: exact canonical key match
            foreach (EntityNetIdBinding b in bindings)
            {
                bool matched = false;
                for (int i = 0; i < localCreated.Count; i++)
                {
                    if (!usedLocal[i] && string.Equals(localCreated[i].key, b.CanonicalKey, StringComparison.Ordinal))
                    {
                        _registry.RegisterWithExplicitId(localCreated[i].entity, b.NetId);
                        usedLocal[i] = true;
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                {
                    unmatchedBindings.Add(b);
                }
            }

            // Second pass: canonical ordinal fallback if minor float rounding differed
            int localIdx = 0;
            foreach (EntityNetIdBinding b in unmatchedBindings)
            {
                while (localIdx < localCreated.Count && usedLocal[localIdx])
                {
                    localIdx++;
                }

                if (localIdx >= localCreated.Count)
                {
                    break;
                }

                _registry.RegisterWithExplicitId(localCreated[localIdx].entity, b.NetId);
                usedLocal[localIdx] = true;
                localIdx++;
            }
        }

        private Entity SpawnDefinition(SerializedToolDefinition dto)
        {
            _prefabTable.TryResolvePrefab(dto.Prefab, out Entity prefab);
            _prefabTable.TryResolvePrefab(dto.SubPrefab, out Entity subPrefab);
            _registry.TryGetEntity(dto.OriginalNetId, out Entity original);
            _registry.TryGetEntity(dto.OwnerNetId, out Entity owner);
            _registry.TryGetEntity(dto.AttachedNetId, out Entity attached);

            Entity e = EntityManager.CreateEntity();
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

            return e;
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
