#if CS2M_TEST_FAULTS
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using CS2M.API;
using CS2M.API.Helpers;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Injections;
using CS2M.Mods;
using CS2M.Networking;
using CS2M.Systems;
using CS2M.Util;
using Game;
using Game.Common;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using HarmonyLib;

namespace CS2M.Helpers
{
    internal sealed partial class TestPipeServer
    {
        private sealed class PlaysetScan
        {
            public int Session, Version, Index, Missing, Unattributed;
            public string Filter;
            public PrefabData[] Data;
            public readonly List<(string Source, string Type, string Key)> Rows = new();
            public readonly List<string> Unresolved = new();
            public int Checked;
            public Task<string> Report;
        }

        private static PlaysetScan _playset;

        private static (int Session, ulong FirstId) _propertyWindow;
        private static (ulong Id, Entity Target, string Schema, byte[] Before, byte[] After) _propertyUndo;

        // Only the pointer is synthetic. Move It owns selection, transforms and
        // finalisation. The production hooks must generate the journal entry.
        private sealed class MoveGesture
        {
            internal readonly int Session = ToolSyncState.Session;
            internal readonly World World = Unity.Entities.World.DefaultGameObjectInjectionWorld;
            internal readonly uint Seq = ToolSyncState.NextActionSeq;
            internal readonly int Started = Environment.TickCount;
            internal ulong Id;
            internal Entity Target;
            internal ToolBaseSystem Tool;
            internal object Selection, Normal, Press, Previous, Action;
            internal float3 Click;
            internal float Delta, DeltaZ;
            internal bool Network, Junction;
            internal int Frames, Held, Since;
            internal string Stage = "enable";
            internal bool Activated;

            internal static object Read(object o, string name) => AccessTools.Property(o.GetType(), name).GetValue(o);
            internal static object Field(object o, string name) => AccessTools.Field(o.GetType(), name).GetValue(o);
            internal static void Call(object o, string name) => AccessTools.Method(o.GetType(), name, Type.EmptyTypes).Invoke(o, null);
            internal int State => Convert.ToInt32(Read(Tool, "MITState"));
            internal int Phase => Convert.ToInt32(AccessTools.Property(Tool.GetType().Assembly.GetType("MoveIt.Actions.Action"),
                "Phase").GetValue(null));
            internal object Current => Read(Field(Tool, "Queue"), "Current");
            internal bool Selected => ((HashSet<Entity>)Read(Tool, "SelectedEntities")).SetEquals(new[] { Target });
            internal bool Active => World.GetExistingSystemManaged<ToolSystem>().activeTool == Tool;
            internal bool SameCity => Session == ToolSyncState.Session && World.IsCreated &&
                ReferenceEquals(World, Unity.Entities.World.DefaultGameObjectInjectionWorld);
            internal bool Valid(NetworkInterface net)
            {
                if (!SameCity || CheckDisposableEditor(net) != null || net.PlayerListJoined.Count != 2 ||
                    !net.PlayerListJoined.Exists(p => p.Username == "TestClient") ||
                    !net.PlayerListJoined.Exists(p => p.Username == "TestServer")) return false;
                var registry = World.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
                if (!registry.TryGetEntity(Id, out var bound) || bound != Target) return false;
                if (!Network) return IsTestTree(World.EntityManager, Target, registry, Id);
                // Only the two original adjoining Plains segments in the repro.
                var em = World.EntityManager;
                if (Junction)
                {
                    if (!em.HasComponent<Game.Net.Node>(Target) || em.HasComponent<Deleted>(Target) ||
                        em.HasComponent<Temp>(Target)) return false;
                    var position = em.GetComponentData<Game.Net.Node>(Target).m_Position;
                    return position.x >= -510 && position.x <= -120 && position.z >= -1400 && position.z <= -1060 &&
                        registry.GetCanonicalKey(Target).EndsWith("|RoadPrefab:Medium Road", StringComparison.Ordinal);
                }
                return em.HasComponent<Game.Net.Edge>(Target) && em.HasComponent<Game.Net.Curve>(Target) &&
                    !em.HasComponent<Deleted>(Target) && !em.HasComponent<Temp>(Target) &&
                    registry.GetCanonicalKey(Target) is
                        "cm1|-28401|44244|-136491|2|e0,112|RoadPrefab:Medium Road" or
                        "cm1|-28453|44431|-123291|2|e-1,152|RoadPrefab:Medium Road" or
                        "cm1|-38212|44431|-120018|2|e-196,217|RoadPrefab:Medium Road";
            }

            internal void Start()
            {
                var asm = Tool.GetType().Assembly;
                Selection = Read(Tool, "Selection");
                if (State != 0 || Phase != 0 || Selection.GetType().FullName != "MoveIt.Selection.SelectionNormal" ||
                    ((HashSet<Entity>)Read(Tool, "SelectedEntities")).Count != 0 ||
                    (bool)Read(Tool, "UsingPrecisionMode") || (bool)AccessTools.Property(asm.GetType("QCommonLib.QKeyboard"),
                        "Alt").GetValue(null)) throw new InvalidOperationException("expected idle normal selection without modifiers");
                var hover = Field(Tool, "Hover");
                Normal = Read(hover, "Normal");
                Previous = Read(Normal, "OnPress");
                if (!(bool)Read(Previous, "IsNull") || !(bool)Read(Read(Read(hover, "Child"), "OnPress"), "IsNull"))
                    throw new InvalidOperationException("another press is active");
                var identity = AccessTools.Method(asm.GetType("MoveIt.QTypes"), "GetEntityIdentity",
                    new[] { typeof(EntityManager), typeof(Entity) }).Invoke(null, new object[] { World.EntityManager, Target });
                if (Network ? identity.ToString() != (Junction ? "Node" : "Segment") : Convert.ToInt32(identity) != 5)
                    throw new InvalidOperationException("unexpected Move It identity " + identity);
                var type = asm.GetType("MoveIt.Moveables.MVDefinition", true);
                var definition = Activator.CreateInstance(type, identity, Target, false);
                AccessTools.Method(Selection.GetType(), "ProcessAdd", new[] { type, typeof(bool) })
                    .Invoke(Selection, new[] { definition, false });
                Call(Selection, "CalculateCenter");
                Press = ((System.Collections.IEnumerable)Read(Selection, "Definitions")).Cast<object>().Single();
                if (!Selected || (Entity)Field(Press, "m_Entity") != Target)
                    throw new InvalidOperationException("unexpected Move It selection");
                Click = (float3)Read(Selection, "Center");
                if (!math.all(math.isfinite(Click))) throw new InvalidOperationException("invalid center");
                AccessTools.Property(Normal.GetType(), "OnPress").SetValue(Normal, Press);
                AccessTools.Field(Tool.GetType(), "m_ClickPositionAbs").SetValue(Tool, Click);
                AccessTools.Field(Tool.GetType(), "m_PointerPos").SetValue(Tool, Click);
                Call(Tool, "MoveStart");
                Action = Current;
                if (State != 1 || Action?.GetType().FullName != "MoveIt.Actions.Transform.TransformAction")
                    throw new InvalidOperationException("MoveStart failed");
                Stage = "held";
            }

            internal void Release()
            {
                if (Action != null && ReferenceEquals(Current, Action) && State == 1) Call(Tool, "EndMove");
                if (Press != null && Equals(Read(Normal, "OnPress"), Press))
                    AccessTools.Property(Normal.GetType(), "OnPress").SetValue(Normal, Previous);
                Stage = "finalise";
            }

            internal string Status(string error = null) =>
                $"{{\"ok\":{Bool(error == null)},\"id\":{Id},\"seq\":{Seq},\"state\":\"{Stage}\",\"held\":{Held}," +
                $"\"queued\":{Bool(Stage == "queued")},\"error\":\"{Escape(error ?? "")}\"}}";
        }

        private static bool _gestureArmed;
        private static MoveGesture _gesture;
        private static string _gestureResult;

        private static string ProbeGesture(string[] parts, NetworkInterface net)
        {
            if (CheckDisposableEditor(net) is { } denied) return denied;
            if (parts.Length == 1) return _gesture?.Status() ?? _gestureResult ?? "{\"ok\":true,\"state\":\"idle\"}";
            bool junction = parts.Length == 5 && parts[4] == "node";
            bool network = parts.Length == 4 || junction;
            float limit = junction ? 320f : network ? 3200f : 2f;
            float dz = 0;
            if (parts.Length != 3 && !network || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ||
                !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float delta) ||
                !(Math.Abs(delta) >= .1f && Math.Abs(delta) <= limit) ||
                network && (!float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out dz) || !(Math.Abs(dz) <= limit)))
                return "{\"ok\":false,\"error\":\"test_gesture <new tree> <dx> or <Plains target> <dx> <dz> [node]\"}";
            if (!_gestureArmed || _propertyWindow.Session != ToolSyncState.Session || _propertyWindow.FirstId == 0 ||
                !network && id < _propertyWindow.FirstId || _gesture != null || _testDrag != null || ToolBusy(net) || ToolSyncState.Outbox.Count != 0)
                return "{\"ok\":false,\"error\":\"busy or arm before placing the tree\"}";
            var g = new MoveGesture { Id = id, Delta = delta, DeltaZ = dz, Network = network, Junction = junction };
            var registry = g.World.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null || id >= registry.NextNetId || !registry.TryGetEntity(id, out g.Target) || !g.Valid(net) ||
                !ModSupport.Instance.ToolAdapters.Contains("Move It/transform.v2"))
                return "{\"ok\":false,\"error\":\"expected new test tree or Plains segment and Move It\"}";
            var asm = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(a => a.GetName().Name == "MoveIt" &&
                a.ManifestModule.ModuleVersionId == new Guid("fd61d311-8135-44ba-ab79-97e7f56f07d5"));
            var type = asm?.GetType("MoveIt.Tool.MIT");
            if (type == null || AccessTools.Field(type, "m_Instance").GetValue(null) is not ToolBaseSystem tool ||
                tool.World != g.World) return "{\"ok\":false,\"error\":\"no Move It instance\"}";
            g.Tool = tool;
            g.Activated = !g.Active;
            if (g.Activated && g.World.GetExistingSystemManaged<ToolSystem>().activeTool is not DefaultToolSystem)
                return "{\"ok\":false,\"error\":\"switch to default tool\"}";
            if (g.Activated) MoveGesture.Call(tool, "RequestEnable");
            _gestureArmed = false;
            _gesture = g;
            return g.Status();
        }

        internal static void GesturePointer(object action)
        {
            var g = _gesture;
            if (g == null || g.Stage != "held" || !ReferenceEquals(g.Action, action)) return;
            if (g.Held++ == 0) g.Since = Environment.TickCount;
            // Exercise the sequence of intermediate geometry rebuilds as well as release.
            float t = g.Network ? math.min(1f, g.Held / 24f) : 1f;
            AccessTools.Field(g.Tool.GetType(), "m_PointerPos").SetValue(g.Tool, g.Click + t * new float3(g.Delta, 0, g.DeltaZ));
        }

        private static void TickGesture()
        {
            var g = _gesture;
            if (g == null) return;
            var net = NetworkInterface.Instance;
            try
            {
                if (!g.Valid(net)) throw new InvalidOperationException("test target or session changed");
                if (unchecked((uint)(Environment.TickCount - g.Started)) > 8000) throw new TimeoutException("gesture timeout");
                if (g.Stage == "enable")
                {
                    if (!g.Active || ++g.Frames < 3) return;
                    if (ToolBusy(net) || ToolSyncState.NextActionSeq != g.Seq) throw new InvalidOperationException("busy");
                    g.Start();
                    return;
                }
                if (!g.Active || !g.Selected || !ReferenceEquals(g.Current, g.Action))
                    throw new InvalidOperationException("Move It selection changed");
                if (g.Stage == "held")
                {
                    if (g.State != 1) throw new InvalidOperationException("drag interrupted");
                    if (g.Held >= (g.Network ? 26 : 4) && unchecked((uint)(Environment.TickCount - g.Since)) >= 1000) g.Release();
                    return;
                }
                var row = ToolSyncState.History.Entries.LastOrDefault(r => r.Author == net.LocalPlayer.PlayerId && r.ActionSeq == g.Seq);
                // Finalise schedules native Cleanup and Complete on later updates.
                if (row == null || g.Phase != 0) return;
                if (row.ToolName != "Move It" || row.Result is not ("pending" or "applied"))
                    throw new InvalidOperationException("unexpected action " + row.ToolName + " " + row.Result);
                g.Stage = "queued";
                _gestureResult = g.Status();
            }
            catch (Exception ex) { _gestureResult = g.Status(ex.GetBaseException().Message); }
            _gesture = null;
            try
            {
                if (!g.SameCity || !g.Active) return;
                if (g.Stage != "queued") g.Release();
                if (g.Selection != null && g.Selected && g.State == 0 && ReferenceEquals(g.Selection, MoveGesture.Read(g.Tool, "Selection")))
                    MoveGesture.Call(g.Selection, "Clear");
                if (g.Activated && g.State == 0) MoveGesture.Call(g.Tool, "RequestDisable");
            }
            catch (Exception ex) { _gestureResult = g.Status(ex.GetBaseException().Message); }
        }

        // A newly placed building or network is the boundary for destructive
        // tests. Return the children actually present after simulation updates,
        // including unbound ones, so the harness can detect a lost binding.
        private static string ProbeChildren(string[] parts, NetworkInterface net)
        {
            if (CheckDisposableEditor(net) is { } denied) return denied;
            if (parts.Length is < 2 or > 3 || !ulong.TryParse(parts[1], out ulong id) || id == 0 ||
                _propertyWindow.Session != ToolSyncState.Session || _propertyWindow.FirstId == 0 ||
                id < _propertyWindow.FirstId || SubElementPatches.Records == null)
                return "{\"ok\":false,\"error\":\"arm both peers before placing the owner\"}";
            var world = World.DefaultGameObjectInjectionWorld;
            var em = world.EntityManager;
            var ids = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (!ids.TryGetEntity(id, out var owner) || !ids.TryGetNetId(owner, out var back) || back != id ||
                !em.Exists(owner) || em.HasComponent<Deleted>(owner) || em.HasComponent<Owner>(owner))
                return "{\"ok\":false,\"error\":\"unbound or nested owner\"}";
            var table = world.GetExistingSystemManaged<PrefabTableSystem>();
            var records = SubElementPatches.Records.Read(em, owner);
            var children = new List<(Entity Target, Entity Prefab, ulong Id, string Name, bool Eligible)>();
            if (em.HasBuffer<Game.Objects.SubObject>(owner))
            {
                var buffer = em.GetBuffer<Game.Objects.SubObject>(owner, true);
                foreach (var item in buffer)
                {
                    var target = item.m_SubObject;
                    if (!em.Exists(target) || em.HasComponent<Deleted>(target) || !em.HasComponent<PrefabRef>(target)) continue;
                    var prefab = em.GetComponentData<PrefabRef>(target).m_Prefab;
                    if (!ids.TryGetNetId(target, out ulong child) || !ids.TryGetEntity(child, out var found) ||
                        found != target) child = 0;
                    bool safe = child != 0 && em.HasComponent<Owner>(target) &&
                        em.GetComponentData<Owner>(target).m_Owner == owner &&
                        em.HasComponent<Game.Objects.Transform>(target) && !em.HasComponent<Game.Buildings.Building>(target) &&
                        !em.HasComponent<Overridden>(target) &&
                        (em.HasComponent<Game.Objects.Static>(target) || em.HasComponent<Game.Objects.Tree>(target));
                    children.Add((target, prefab, child, table.GetPrefabDebugName(prefab), safe));
                }
            }
            if (parts.Length == 2)
            {
                var items = children.OrderBy(c => c.Id).ThenBy(c => c.Name, StringComparer.Ordinal).Select(c =>
                    $"{{\"id\":{c.Id},\"name\":\"{Escape(c.Name)}\",\"eligible\":{Bool(c.Eligible)}}}");
                return $"{{\"ok\":true,\"owner\":{id},\"records\":{records?.Length ?? 0},\"items\":[{string.Join(",", items)}]}}";
            }
            if (ToolBusy(net) || ToolSyncState.Outbox.Count != 0) return "{\"ok\":false,\"error\":\"busy\"}";
            bool reset = parts[2] == "reset";
            Entity[] targets = Array.Empty<Entity>(), prefabs = Array.Empty<Entity>();
            if (reset)
            {
                if (records?.Length != 1) return "{\"ok\":false,\"error\":\"expected one removal record\"}";
            }
            else
            {
                if (records != null || !ulong.TryParse(parts[2], out var selected) || selected == 0)
                    return "{\"ok\":false,\"error\":\"expected first removal with one child ID\"}";
                var hit = children.SingleOrDefault(c => c.Id == selected);
                if (!hit.Eligible || children.Count(c => c.Prefab == hit.Prefab) != 1)
                    return "{\"ok\":false,\"error\":\"expected unique removable prefab\"}";
                targets = new[] { hit.Target };
                prefabs = new[] { hit.Prefab };
            }
            string error = SubElementSync.Request(world, owner, reset, targets, prefabs);
            return error == null ? "{\"ok\":true}" : $"{{\"ok\":false,\"error\":\"{Escape(error)}\"}}";
        }

        // Arm before creating the test target. No coordinates, raw bytes or
        // arbitrary values from the pipe reach the adapters.
        private static string ProbeProperty(string[] parts, NetworkInterface net)
        {
            var local = net.LocalPlayer;
            if (Environment.GetEnvironmentVariable("CS2M_TEST_DISPOSABLE") != "1" ||
                !(local.PlayerType == PlayerType.CLIENT && local.Username == "TestClient" ||
                  local.PlayerType == PlayerType.SERVER && local.Username == "TestServer"))
                return "{\"ok\":false,\"error\":\"requires a disposable test city\"}";
            if (local.PlayerStatus != PlayerStatus.PLAYING || !local.CanEdit ||
                ToolBusy(net) || ToolSyncState.Outbox.Count != 0) return "{\"ok\":false,\"error\":\"busy\"}";
            var registry = World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null || registry.RegisteredCount == 0) return "{\"ok\":false,\"error\":\"no registry\"}";
            if (parts.Length == 2 && parts[1] == "arm")
            {
                if (_gesture != null) return "{\"ok\":false,\"error\":\"gesture active\"}";
                _gestureArmed = true;
                _gestureResult = null;
                _propertyWindow = (ToolSyncState.Session, registry.NextNetId);
                _propertyUndo = default;
                return $"{{\"ok\":true,\"firstId\":{registry.NextNetId}}}";
            }
            if (parts.Length != 4 || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ||
                id == 0 || parts[2] is not (DistrictColorPatches.Schema or DetailScalePatches.Schema or PathStylePatches.Schema) ||
                parts[3] is not ("read" or "apply" or "restore"))
                return "{\"ok\":false,\"error\":\"test_property arm or test_property <id> <schema> read|apply|restore\"}";
            string schema = parts[2];
            if (!registry.TryGetEntity(id, out var e) || !registry.TryGetNetId(e, out var back) || back != id)
                return "{\"ok\":false,\"error\":\"unbound target\"}";
            var value = ModChanges.ReadForProbe(registry.EntityManager, schema, e);
            if (value == null) return "{\"ok\":false,\"error\":\"unsupported target or unavailable handler\"}";
            if (parts[3] == "read")
                return $"{{\"ok\":true,\"id\":{id},\"value\":\"{BitConverter.ToString(value)}\"}}";
            if (_propertyWindow.Session != ToolSyncState.Session || _propertyWindow.FirstId == 0 ||
                id < _propertyWindow.FirstId || id >= registry.NextNetId)
                return "{\"ok\":false,\"error\":\"arm before creating the target\"}";

            var desired = value.ToArray();
            bool restore = parts[3] == "restore";
            if (restore)
            {
                var undo = _propertyUndo;
                if (undo.Id != id || undo.Target != e || undo.Schema != schema || !value.SequenceEqual(undo.After))
                    return "{\"ok\":false,\"error\":\"no matching applied edit\"}";
                desired = undo.Before;
            }
            else if (schema == DistrictColorPatches.Schema)
            {
                // Opaque cyan fill. Keep the existing district name color.
                desired[0] = 24;
                desired[1] = 174;
                desired[2] = 224;
                desired[3] = 255;
            }
            else if (schema == DetailScalePatches.Schema)
                desired = DetailScalePatches.Encode(new Unity.Mathematics.float3(1.25f));
            else
                desired[4] = desired[4] == 1 ? (byte)0 : (byte)1; // First finish only, preserve group.

            if (value.SequenceEqual(desired)) return "{\"ok\":false,\"error\":\"already equal\"}";
            uint seq = ToolSyncState.NextActionSeq;
            var em = registry.EntityManager;
            bool queued = restore
                ? EcsEdits.TrySubmit(schema, e, desired)
                : EcsEdits.TryCapture(schema, new[] { e }, () => ModChanges.WriteForProbe(em, schema, e, desired));
            if (ModChanges.ReadForProbe(em, schema, e) is not { } current || !current.SequenceEqual(value))
                return "{\"ok\":false,\"error\":\"property changed before host replay\"}";
            if (!queued) return "{\"ok\":false,\"error\":\"queue rejected\"}";
            if (ToolSyncState.NextActionSeq != unchecked(seq + 1))
                return "{\"ok\":false,\"error\":\"expected exactly one queued property edit\"}";
            _propertyUndo = restore ? default : (id, e, schema, value, desired);
            return $"{{\"ok\":true,\"queued\":true,\"seq\":{seq},\"before\":\"{BitConverter.ToString(value)}\"," +
                   $"\"after\":\"{BitConverter.ToString(desired)}\"}}";
        }

        // Exercise the real inventory on the game thread. Mutate only copies
        // of the request, never the active playset or server permissions.
        private static string ProbeModVersions()
        {
            if (Environment.GetEnvironmentVariable("CS2M_TEST_DISPOSABLE") != "1")
                return "{\"ok\":false,\"error\":\"requires disposable profiles\"}";
            var support = ModSupport.Instance;
            var rows = ModCompat.GetModSupport().ToList();
            var schema = support.RequiredModsForSync;
            var inventory = ModInventory.RequiredLoadedMods();
            var request = new PreconditionsCheckCommand { LoadedMods = inventory.ToList(), Mods = schema.ToList() };
            PreconditionsUtil.Result Try(bool allow)
            {
                var result = new PreconditionsUtil.Result();
                PreconditionsUtil.CheckMods(result, schema, inventory, request, allow);
                return result;
            }
            int strict = 0, relaxed = 0, absent = 0;
            bool identical = Try(false).Errors == PreconditionsUtil.Errors.NONE;
            for (int i = 0; i < inventory.Count; i++)
            {
                string key = inventory[i];
                request.LoadedMods[i] = key.Substring(0, key.Length - 1) + (key.EndsWith("0", StringComparison.Ordinal) ? "1" : "0");
                if (Try(false).Errors == PreconditionsUtil.Errors.MODS_MISMATCH) strict++;
                if (Try(true).Errors == PreconditionsUtil.Errors.NONE) relaxed++;
                request.LoadedMods.RemoveAt(i);
                if (Try(true).Errors == PreconditionsUtil.Errors.MODS_MISMATCH) absent++;
                request.LoadedMods.Insert(i, key);
            }
            string Names(IEnumerable<ModSupportStatus> items) =>
                "[" + string.Join(",", items.Select(r => "\"" + Escape(r.Name) + "\"")) + "]";
            return $"{{\"ok\":true,\"required\":{inventory.Count},\"identical\":{Bool(identical)}," +
                   $"\"strictRejected\":{strict},\"relaxedAccepted\":{relaxed},\"absentRejected\":{absent}," +
                   $"\"installed\":{rows.Count(r => r.Installed)},\"synced\":{Names(rows.Where(r => r.Installed && r.Type == ModSupportType.Synced))}," +
                   $"\"issues\":{Names(rows.Where(r => !r.Installed || r.Type is ModSupportType.Unknown or ModSupportType.Unsupported))}}}";
        }

        // Poll the same command until done. Only the main thread touches ECS
        // and Unity assets. Sorting and hashing run on copied strings.
        private static string ProbePlayset(string[] parts, NetworkInterface net)
        {
            var local = net.LocalPlayer;
            if (Environment.GetEnvironmentVariable("CS2M_TEST_DISPOSABLE") != "1" ||
                !(local.PlayerType == PlayerType.CLIENT && local.Username == "TestClient" ||
                  local.PlayerType == PlayerType.SERVER && local.Username == "TestServer"))
                return "{\"ok\":false,\"error\":\"requires a disposable test city\"}";
            var world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !world.IsCreated || local.PlayerStatus != PlayerStatus.PLAYING ||
                GameManager.instance?.gameMode != GameMode.Game || GameManager.instance.isGameLoading)
                return "{\"ok\":false,\"error\":\"no city\"}";
            var prefabs = world.GetExistingSystemManaged<PrefabSystem>();
            if (prefabs == null) return "{\"ok\":false,\"error\":\"no prefab system\"}";
            string filter = string.Join(" ", parts.Skip(1));
            if (filter.Length > 128) return "{\"ok\":false,\"error\":\"filter too long\"}";
            var em = world.EntityManager;
            int version = em.GetComponentOrderVersion<PrefabData>();
            var scan = _playset;
            if (scan == null || scan.Session != ToolSyncState.Session || scan.Filter != filter)
            {
                using var query = em.CreateEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<PrefabData>() },
                    None = new[] { ComponentType.ReadOnly<Deleted>() },
                    Options = EntityQueryOptions.IncludePrefab | EntityQueryOptions.IgnoreComponentEnabledState
                });
                using var list = query.ToComponentDataArray<PrefabData>(Allocator.Temp);
                _playset = scan = new PlaysetScan
                {
                    Session = ToolSyncState.Session, Version = version, Filter = filter, Data = list.ToArray()
                };
            }
            if (scan.Version != version)
            {
                _playset = null;
                return "{\"ok\":false,\"error\":\"prefabs changed during scan\"}";
            }

            var table = world.GetExistingSystemManaged<PrefabTableSystem>();
            int end = Math.Min(scan.Data.Length, scan.Index + 1024);
            for (; scan.Index < end; scan.Index++)
            {
                if (!prefabs.TryGetPrefab(scan.Data[scan.Index], out PrefabBase prefab) || prefab == null)
                {
                    scan.Missing++;
                    continue;
                }
                string type = prefab.GetType().Name;
                string name = prefab.name;
                if (string.IsNullOrEmpty(name)) { scan.Missing++; continue; }
                if (filter.Length != 0 && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    type.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                string source;
                try { source = PlaysetSource(prefab); }
                catch { source = "metadata unavailable"; }
                if (source == "metadata unavailable") scan.Unattributed++;
                scan.Rows.Add((source, type, type + "\0" + name));
                // Use the same key and resolver as tool replay, including the
                // hashed asset fallback. A matching inventory alone can pass
                // when both installations fail to resolve the same object.
                if (prefab is ObjectPrefab or NetPrefab or AreaPrefab)
                {
                    scan.Checked++;
                    if (!prefabs.TryGetEntity(prefab, out var e) || !table.TryGetPrefabKey(e, out var key) ||
                        key.Name != name || key.TypeName != type ||
                        !table.TryResolvePrefab(key, out var resolved) || resolved != e)
                        scan.Unresolved.Add(source + "/" + type + "/" + name);
                }
            }
            if (scan.Index == scan.Data.Length && scan.Report == null)
            {
                var code = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var (loaded, entry) in ModInventory.Entries())
                {
                    if (!loaded || entry == null) continue;
                    var assembly = entry.Assembly.GetName();
                    string name = ModInventory.Identifier(assembly.Name, entry.FullName);
                    code.Add($"{{\"name\":\"{Escape(name)}\",\"version\":\"{assembly.Version}\"}}");
                }
                string[] packages = PlaysetInventory.RequiredPackages().OrderBy(x => x, StringComparer.Ordinal).ToArray();
                scan.Report = Task.Run(() => FormatPlayset(scan, code, packages));
            }
            if (scan.Report?.IsCompleted != true)
                return $"{{\"ok\":true,\"done\":false,\"processed\":{scan.Index},\"total\":{scan.Data.Length}}}";
            _playset = null;
            return scan.Report.GetAwaiter().GetResult();
        }

        private static string PlaysetSource(PrefabBase prefab)
        {
            var asset = prefab.asset;
            if (asset == null) return "no asset";
            if (asset.isBuiltin) return "builtin";
            if (asset.database == null) return "metadata unavailable";
            var meta = asset.GetMeta();
            if (ulong.TryParse(meta.platformID, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id != 0)
                return "pdx:" + id.ToString(CultureInfo.InvariantCulture);
            // Only return a package basename. Never emit paths, URIs or GUIDs.
            string package = Path.GetFileName(meta.packageName);
            return !string.IsNullOrEmpty(package) && package.EndsWith(".cok", StringComparison.OrdinalIgnoreCase) &&
                !package.Any(char.IsControl) ? package : "metadata unavailable";
        }

        private static string FormatPlayset(PlaysetScan scan, IEnumerable<string> code, string[] packages)
        {
            // Frame each key so duplicate names and arbitrary delimiters survive.
            static string Digest(IEnumerable<string> keys)
            {
                using var stream = new MemoryStream();
                using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
                foreach (var key in keys.OrderBy(k => k, StringComparer.Ordinal)) writer.Write(key);
                writer.Flush();
                stream.Position = 0;
                using var sha = SHA256.Create();
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
            }
            string Groups(Func<(string Source, string Type, string Key), string> select) =>
                string.Join(",", scan.Rows.GroupBy(select, StringComparer.Ordinal)
                    .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g =>
                        $"{{\"name\":\"{Escape(g.Key)}\",\"count\":{g.Count()},\"hash\":\"{Digest(g.Select(r => r.Key))}\"}}"));
            string unresolved = string.Join(",", scan.Unresolved.OrderBy(s => s, StringComparer.Ordinal)
                .Take(30).Select(s => $"\"{Escape(s)}\""));
            return $"{{\"ok\":true,\"done\":true,\"total\":{scan.Data.Length},\"count\":{scan.Rows.Count}," +
                $"\"checked\":{scan.Checked},\"unresolved\":{scan.Unresolved.Count},\"examples\":[{unresolved}]," +
                $"\"missing\":{scan.Missing},\"unattributed\":{scan.Unattributed}," +
                $"\"packages\":[{string.Join(",", packages.Select(p => $"\"{Escape(p)}\""))}]," +
                $"\"hash\":\"{Digest(scan.Rows.Select(r => r.Key))}\",\"sources\":[{Groups(r => r.Source)}]," +
                $"\"types\":[{Groups(r => r.Type)}],\"code\":[{string.Join(",", code)}]}}";
        }
    }
}

namespace CS2M.Mods
{
    public static partial class ModChanges
    {
        // Exercise the installed codec inside the public capture callback.
        // The script checks the committed result independently on both peers.
        internal static void WriteForProbe(EntityManager em, string schema, Entity target, byte[] desired)
        {
            if (!Applying || !IgnoreHelper.Instance.IsIgnored() || !Handlers.TryGetValue(schema, out var handler) ||
                !Bounded(desired) || !handler.Codec.IsValid(desired) || !Supported(em, target, handler.Kind))
                throw new InvalidOperationException("Invalid property capture probe");
            handler.Codec.Write(em, target, desired.ToArray());
            if (ReadForProbe(em, schema, target) is not { } actual || !actual.SequenceEqual(desired))
                throw new InvalidOperationException("Property codec did not apply the requested value");
        }
    }
}
#endif
