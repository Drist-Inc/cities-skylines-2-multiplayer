#if CS2M_TEST_FAULTS
using System;
using System.Collections.Generic;
using System.Globalization;
using CS2M.API.Networking;
using CS2M.Commands.Data.Tools;
using CS2M.Injections;
using CS2M.Mods;
using CS2M.Networking;
using CS2M.Systems;
using Game.Common;
using Game.Net;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2M.Helpers
{
    internal sealed partial class TestPipeServer
    {
        private static string CheckDisposableEditor(NetworkInterface net)
        {
            var local = net.LocalPlayer;
            if (Environment.GetEnvironmentVariable("CS2M_TEST_DISPOSABLE") != "1" ||
                !(local.PlayerType == PlayerType.CLIENT && local.Username == "TestClient" ||
                  local.PlayerType == PlayerType.SERVER && local.Username == "TestServer"))
                return "{\"ok\":false,\"error\":\"requires a disposable test city\"}";
            if (local.PlayerStatus != PlayerStatus.PLAYING || !local.CanEdit)
                return "{\"ok\":false,\"error\":\"no city\"}";
            return null;
        }

        private static bool IsTestTree(EntityManager em, Entity e, NetworkEntityRegistrySystem registry, ulong id) =>
            registry.TryGetNetId(e, out var back) && back == id && TreeEditSync.IsTree(em, e) &&
            !em.HasComponent<Owner>(e) && math.distancesq(em.GetComponentData<Game.Objects.Transform>(e).m_Position.xz,
                new float2(-813, 90)) <= 4f;

        private static string ProbeTreeEdit(string[] parts, NetworkInterface net)
        {
            if (CheckDisposableEditor(net) is { } denied) return denied;
            byte value = 0;
            if (parts.Length is not (2 or 4) ||
                !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0 ||
                parts.Length == 4 && (!byte.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out value) ||
                    !(parts[2] == "age" && value is 0 or 1 or 2 or 4 || parts[2] is "prevent" or "lock" && value <= 1)))
                return "{\"ok\":false,\"error\":\"usage: test_tree_edit <netId> [prevent|lock 0|1 or age 0|1|2|4]\"}";
            var world = World.DefaultGameObjectInjectionWorld;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var em = world.EntityManager;
            if (registry == null || !registry.TryGetEntity(id, out var e) || !IsTestTree(em, e, registry, id))
                return "{\"ok\":false,\"error\":\"no bound test tree near -813 90\"}";

            var tree = em.GetComponentData<Game.Objects.Tree>(e);
            byte age = (byte)tree.m_State;
            var tools = ModSupport.Instance.ToolAdapters;
            bool canAge = age is 0 or 1 or 2 or 4 && tools.Contains("Tree Controller/trees.v1");
            var bridge = tools.Contains("Anarchy/locks.v1") ? AnarchyPatches.Bridge : null;
            bool Has(ObjectOption flag) => bridge?.Has(em, e, flag) == true;
            bool CanSet(ObjectOption flag) => Has(flag) || bridge?.CanAdd(world, e, flag) == true;
            if (parts.Length == 2)
                return $"{{\"ok\":true,\"id\":{id},\"age\":{age},\"growth\":{tree.m_Growth},\"canAge\":{Bool(canAge)}," +
                    $"\"prevent\":{Bool(Has(ObjectOption.PreventOverride))},\"lock\":{Bool(Has(ObjectOption.TransformLock))}," +
                    $"\"canPrevent\":{Bool(CanSet(ObjectOption.PreventOverride))},\"canLock\":{Bool(CanSet(ObjectOption.TransformLock))}}}";

            if (ToolBusy(net) || ToolSyncState.Outbox.Count != 0) return "{\"ok\":false,\"error\":\"busy\"}";
            uint seq = ToolSyncState.NextActionSeq;
            const string unchanged = "{\"ok\":true,\"queued\":false}";
            if (parts[2] == "age")
            {
                if (!canAge) return "{\"ok\":false,\"error\":\"age edit unavailable\"}";
                if (age == value) return unchanged;
                bool decoration = em.HasComponent<Game.Objects.Decoration>(e) && em.IsComponentEnabled<Game.Objects.Decoration>(e);
                using var ages = new NativeList<Game.Objects.TreeState>(1, Allocator.Temp);
                ages.Add((Game.Objects.TreeState)value);
                var error = TreeEditSync.Request(world, new List<Entity> { e }, default, ages, decoration);
                if (error != null) return $"{{\"ok\":false,\"error\":\"{Escape(error)}\"}}";
            }
            else
            {
                var flag = parts[2] == "prevent" ? ObjectOption.PreventOverride : ObjectOption.TransformLock;
                if (bridge == null) return "{\"ok\":false,\"error\":\"Anarchy unavailable\"}";
                if (Has(flag) == (value == 1)) return unchanged;
                if (!CanSet(flag) || !ObjectOptionSync.Request(world, e, flag))
                    return "{\"ok\":false,\"error\":\"Anarchy edit rejected\"}";
            }
            if (seq == ToolSyncState.NextActionSeq) return "{\"ok\":false,\"error\":\"not queued\"}";
            return $"{{\"ok\":true,\"queued\":true,\"id\":{id},\"seq\":{seq}}}";
        }

        // Only the outgoing preview reads the displaced curve. No ECS write,
        // undo, Capture or journal entry, even on cancellation or reload.
        private sealed class DragProbe
        {
            internal readonly int Session = ToolSyncState.Session;
            internal readonly World WorldAtStart = World.DefaultGameObjectInjectionWorld;
            internal int Started;
            internal ulong Id;
            internal Entity Target;
            internal Curve Original;
            internal float Delta;

            internal bool Valid(NetworkInterface net) =>
                Session == ToolSyncState.Session && ReferenceEquals(WorldAtStart, World.DefaultGameObjectInjectionWorld) &&
                WorldAtStart?.IsCreated == true && CheckDisposableEditor(net) == null &&
                net.PlayerListJoined.Count == 2 && net.PlayerListJoined.Exists(p => p.Username == "TestClient") &&
                net.PlayerListJoined.Exists(p => p.Username == "TestServer");
        }

        private static DragProbe _testDrag;
        private const int DragRampMs = 300, DragHoldMs = 900;
        private const int DragDurationMs = 2 * DragRampMs + DragHoldMs;

        private static string ProbeDrag(string[] parts, NetworkInterface net)
        {
            if (CheckDisposableEditor(net) is { } denied) return denied;
            if (parts.Length != 3 || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ||
                id == 0 || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float delta) ||
                !(math.abs(delta) >= 0.05f && math.abs(delta) <= 32f))
                return "{\"ok\":false,\"error\":\"usage: test_drag <netId> <deltaX>, 0.05 to 32 m in either direction\"}";
            var drag = new DragProbe { Id = id, Delta = delta };
            if (!drag.Valid(net) || _testDrag != null || ToolBusy(net) || ToolSyncState.Outbox.Count != 0)
                return "{\"ok\":false,\"error\":\"busy or no test pair\"}";

            var registry = drag.WorldAtStart.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null || !registry.TryGetEntity(id, out drag.Target) || !ReadDragCurve(drag, out drag.Original) ||
                !registry.GetCanonicalKey(drag.Target).EndsWith(":Alley", StringComparison.Ordinal))
                return "{\"ok\":false,\"error\":\"expected a bound Alley\"}";
            var history = ToolSyncState.History.Entries;
            var last = history.Count == 0 ? null : history[history.Count - 1];
            var bezier = drag.Original.m_Bezier;
            bool Matches(float3 a, float3 d) => math.distancesq(a.xz, bezier.a.xz) < 0.01f &&
                math.distancesq(d.xz, bezier.d.xz) < 0.01f;
            if (last == null || last.Result != "applied" || last.ToolName != "NetTool" || last.Demolition ||
                !last.Strokes.Exists(s => s.Curved && (Matches(s.A, s.D) || Matches(s.D, s.A))))
                return "{\"ok\":false,\"error\":\"expected the last placed test Alley\"}";
            TransformSync.Begin(drag, new[] { drag.Target }, "Move It");
            if (!TransformSync.Continue(drag)) return "{\"ok\":false,\"error\":\"cannot start gesture\"}";
            drag.Started = Environment.TickCount;
            _testDrag = drag;
            return $"{{\"ok\":true,\"id\":{id},\"durationMs\":{DragDurationMs},\"seq\":{ToolSyncState.NextActionSeq}}}";
        }

        private static bool ReadDragCurve(DragProbe drag, out Curve curve)
        {
            curve = default;
            var registry = drag.WorldAtStart.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var em = drag.WorldAtStart.EntityManager;
            var e = drag.Target;
            if (registry == null || !em.Exists(e) || !registry.TryGetEntity(drag.Id, out var bound) || bound != e ||
                !registry.TryGetNetId(e, out var back) || back != drag.Id || !em.HasComponent<Edge>(e) ||
                !em.HasComponent<Curve>(e) || !em.HasComponent<Game.Prefabs.PrefabRef>(e) ||
                em.HasComponent<Deleted>(e) || em.HasComponent<Game.Tools.Temp>(e)) return false;
            curve = em.GetComponentData<Curve>(e);
            return true;
        }

        private static void TickDrag()
        {
            var drag = _testDrag;
            if (drag == null) return;
            // Stop refreshing the gesture just as when switching tools without Finalise.
            var ms = unchecked((uint)(Environment.TickCount - drag.Started));
            if (ms >= DragDurationMs ||
                !drag.Valid(NetworkInterface.Instance) || !ReadDragCurve(drag, out var value) ||
                !value.Equals(drag.Original))
                _testDrag = null;
            else if (ms >= DragRampMs && ms < DragRampMs + DragHoldMs)
                MoveItPatches.HoldTransform(drag);
            else if (!TransformSync.Continue(drag))
                _testDrag = null;
        }

        internal static void ApplyTestDrag(Entity entity, ref Curve curve)
        {
            var drag = _testDrag;
            if (drag == null || drag.Target != entity || !drag.Valid(NetworkInterface.Instance) ||
                !curve.Equals(drag.Original)) return;
            var ms = unchecked((uint)(Environment.TickCount - drag.Started));
            if (ms >= DragDurationMs) return;
            float dx = drag.Delta * math.smoothstep(0f, DragRampMs, math.min((int)ms, DragDurationMs - (int)ms));
            curve.m_Bezier.b.x += dx;
            curve.m_Bezier.c.x += dx;
        }

        private static string ProbeMovement(string[] parts, NetworkInterface net)
        {
            if (CheckDisposableEditor(net) is { } denied) return denied;
            if (parts.Length != 3 || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                id == 0 || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float delta) ||
                !(math.abs(delta) >= 0.05f && math.abs(delta) <= 256f))
                return "{\"ok\":false,\"error\":\"usage: test_move_curve <netId> <deltaX>, 0.05 to 256 m in either direction\"}";
            if (ToolBusy(net) || ToolSyncState.Outbox.Count != 0) return "{\"ok\":false,\"error\":\"busy\"}";

            var world = World.DefaultGameObjectInjectionWorld;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var em = world.EntityManager;
            if (registry == null || !registry.TryGetEntity(id, out var e) || !registry.TryGetNetId(e, out var back) ||
                back != id || em.HasComponent<Deleted>(e) || em.HasComponent<Game.Tools.Temp>(e) ||
                !em.HasComponent<Game.Prefabs.PrefabRef>(e) || !em.HasComponent<Edge>(e) || !em.HasComponent<Curve>(e))
                return "{\"ok\":false,\"error\":\"no live bound segment\"}";

            var original = em.GetComponentData<Curve>(e);
            var preview = original;
            var curve = preview.m_Bezier;
            curve.b.x += delta;
            curve.c.x += delta;
            if (!math.all(math.isfinite(curve.a) & math.isfinite(curve.b) & math.isfinite(curve.c) & math.isfinite(curve.d)))
                return "{\"ok\":false,\"error\":\"invalid segment\"}";
            preview.m_Bezier = curve;

            // Model a handle drag. PostTool rolls the preview back and submits
            // the captured edit to the same queue used by the Move It hooks.
            var gesture = new object();
            uint seq = ToolSyncState.NextActionSeq;
            TransformSync.Begin(gesture, new[] { e }, "Move It");
            bool captured = false;
            try
            {
                em.SetComponentData(e, preview);
                TransformSync.Capture(gesture);
                captured = ToolSyncState.NextActionSeq != seq;
            }
            finally
            {
                if (!captured) em.SetComponentData(e, original);
            }
            if (!captured) return "{\"ok\":false,\"error\":\"gesture not captured\"}";

            // This is the expected result, not a receipt. Verify after sync_status
            // advances by one revision, using inspect_net on both endpoints.
            static string Point(float3 p) => FormattableString.Invariant($"{p.x:R},{p.y:R},{p.z:R}");
            return $"{{\"ok\":true,\"id\":{id},\"seq\":{seq}," +
                $"\"curve\":[{Point(curve.a)},{Point(curve.b)},{Point(curve.c)},{Point(curve.d)}]}}";
        }
    }
}
#endif
