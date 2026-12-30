#if CS2M_TEST_FAULTS
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using CS2M.API.Networking;
using CS2M.Commands.Data.Tools;
using CS2M.Injections;
using CS2M.Mods;
using CS2M.Networking;
using CS2M.Systems;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Curve = Game.Net.Curve;
using LaneFlags = Game.Prefabs.LaneFlags;
using Node = Game.Net.Node;

namespace CS2M.Helpers
{
    internal sealed partial class TestPipeServer
    {
        // Only submit a single fixed override on a previously untouched approach.
        // No ECS writes here. Both endpoints must independently observe the Traffic buffers.
        private static (int Session, ulong Node, ulong Edge, bool Link) _trafficUndo;

        private static string ProbeTraffic(string[] parts, NetworkInterface net)
        {
            if (CheckDisposableEditor(net) is { } denied) return denied;
            if (ToolBusy(net) || ToolSyncState.Outbox.Count != 0) return "{\"ok\":false,\"error\":\"busy\"}";
            var world = World.DefaultGameObjectInjectionWorld;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var table = world.GetExistingSystemManaged<PrefabTableSystem>();
            if (registry == null || table == null) return "{\"ok\":false,\"error\":\"no registry\"}";
            var em = world.EntityManager;
            bool find = parts.Length == 2 && parts[1] == "find";
            ulong nodeId = 0, edgeId = 0;
            if (!find && (parts.Length != 4 ||
                !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out nodeId) || nodeId == 0 ||
                !ulong.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out edgeId) || edgeId == 0 ||
                parts[3] is not ("read" or "yield" or "restore" or "link" or "unlink")))
                return "{\"ok\":false,\"error\":\"test_traffic find or test_traffic <node> <edge> read|yield|restore|link|unlink\"}";

            var candidates = new SortedDictionary<ulong, Entity>();
            if (find)
            {
                using var query = em.CreateEntityQuery(ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<ConnectedEdge>(),
                    ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
                using var nodes = query.ToEntityArray(Allocator.Temp);
                foreach (var e in nodes)
                    if (em.GetBuffer<ConnectedEdge>(e, true).Length >= 3 && registry.TryGetNetId(e, out var id))
                        candidates[id] = e;
            }
            else if (registry.TryGetEntity(nodeId, out var chosen)) candidates[nodeId] = chosen;

            foreach (var pair in candidates)
            {
                var node = pair.Value;
                if (!LiveTrafficEntity(em, node) || !em.HasComponent<Node>(node) || !em.HasBuffer<ConnectedEdge>(node) ||
                    !em.HasComponent<PrefabRef>(node) || !table.TryGetPrefabKey(em.GetComponentData<PrefabRef>(node).m_Prefab, out var key))
                    continue;
                var roads = new SortedDictionary<ulong, Entity>();
                foreach (var adjacent in em.GetBuffer<ConnectedEdge>(node, true))
                {
                    Entity e = adjacent.m_Edge;
                    if (LiveTrafficEntity(em, e) && em.HasComponent<Road>(e) && em.HasComponent<Edge>(e) &&
                        em.HasComponent<Game.Net.Composition>(e) && registry.TryGetNetId(e, out var roadId))
                        roads[roadId] = e;
                }
                if (roads.Count < 3) continue;
                foreach (var road in roads)
                {
                    if (!find && road.Key != edgeId) continue;
                    var source = ProbeTrafficLane(em, node, road.Value, true, out var sign);
                    if (source == null) continue;
                    var signs = new TrafficEdit
                    {
                        NodeNetId = pair.Key, EdgeNetId = road.Key, BeforePriorities = Array.Empty<TrafficPriority>(),
                        Priorities = new[] { sign }
                    };
                    var undoSigns = new TrafficEdit
                    {
                        NodeNetId = pair.Key, EdgeNetId = road.Key, BeforePriorities = signs.Priorities,
                        Priorities = Array.Empty<TrafficPriority>()
                    };
                    TrafficEdit lanes = null, undoLanes = null;
                    foreach (var other in roads)
                    {
                        if (other.Key == road.Key) continue;
                        var target = ProbeTrafficLane(em, node, other.Value, false, out _);
                        if (target == null) continue;
                        lanes = new TrafficEdit
                        {
                            NodeNetId = pair.Key, EdgeNetId = road.Key, Source = source, Flags = TrafficEdit.Create,
                            Links = new[] { new TrafficLink { TargetNetId = other.Key, Target = target, Method = 2 } }
                        };
                        undoLanes = new TrafficEdit
                        {
                            NodeNetId = pair.Key, EdgeNetId = road.Key, Source = source, Flags = TrafficEdit.Remove,
                            BeforeLinks = lanes.Links
                        };
                        break;
                    }
                    string State(TrafficEdit add, TrafficEdit remove) =>
                        add != null && TrafficRuntime.CanResolve(registry, add) ? "clear" :
                        remove != null && TrafficRuntime.CanResolve(registry, remove) ? "applied" : "other";
                    string priority = State(signs, undoSigns), turns = State(lanes, undoLanes);
                    if (find && (priority != "clear" || turns != "clear")) continue;
                    var point = em.GetComponentData<Node>(node).m_Position;
                    string info = FormattableString.Invariant($"\"node\":{pair.Key},\"edge\":{road.Key},\"x\":{point.x},\"z\":{point.z},\"lane\":{source.Index},\"target\":{lanes?.Links[0].TargetNetId ?? 0},\"signs\":\"{priority}\",\"lanes\":\"{turns}\"");
                    if (find || parts[3] == "read") return $"{{\"ok\":true,{info}}}";
                    bool link = parts[3] is "link" or "unlink", restore = parts[3] is "restore" or "unlink";
                    var identity = (ToolSyncState.Session, pair.Key, road.Key, link);
                    if ((restore && _trafficUndo != identity) ||
                        (link ? turns : priority) != (restore ? "applied" : "clear"))
                        return "{\"ok\":false,\"error\":\"unexpected Traffic target or state\"}";
                    var edit = link ? (restore ? undoLanes : lanes) : (restore ? undoSigns : signs);
                    var cmd = ToolSyncState.LocalAction(link ? TrafficTool.Connector : TrafficTool.Priorities, new()
                    {
                        new SerializedToolDefinition
                        {
                            Prefab = key, OriginalNetId = pair.Key, NetCourse = ProbeTrafficCourse(point, pair.Key)
                        },
                        new SerializedToolDefinition
                        {
                            OriginalNetId = link ? pair.Key : road.Key, Extras = new ToolExtras { Traffic = edit }
                        }
                    }, awaitHost: true);
                    var ids = new HashSet<ulong>();
                    void Remember(ulong id)
                    {
                        if (!ids.Add(id) || !registry.TryGetEntity(id, out var e)) return;
                        var witness = RoadWitness.Capture(registry, e);
                        cmd.References.Add(new EntityNetIdBinding
                        {
                            NetId = id, CanonicalKey = registry.GetCanonicalKey(e), Witness = witness,
                            Detail = witness == null ? registry.Describe(e) : null
                        });
                        if (!em.HasComponent<Edge>(e)) return;
                        var edge = em.GetComponentData<Edge>(e);
                        if (registry.TryGetNetId(edge.m_Start, out var start)) Remember(start);
                        if (registry.TryGetNetId(edge.m_End, out var end)) Remember(end);
                    }
                    foreach (var id in edit.References()) Remember(id);
                    var local = net.LocalPlayer;
                    if (ToolSyncState.Guard.GetRejection(cmd, true) is { } error)
                        return $"{{\"ok\":false,\"error\":\"{Escape(error)}\"}}";
                    if (!ToolSyncState.QueueLocalRequest(cmd, local.PlayerType, local.NowMs))
                        return "{\"ok\":false,\"error\":\"queue rejected\"}";
                    if (!restore) _trafficUndo = identity;
                    if (local.PlayerType == PlayerType.CLIENT) ToolSyncState.Outbox.Pump(local.NowMs, local.SendToServer);
                    return $"{{\"ok\":true,\"seq\":{cmd.ActionSeq},{info}}}";
                }
            }
            return "{\"ok\":false,\"error\":\"no eligible Traffic junction\"}";
        }

        private static bool LiveTrafficEntity(EntityManager em, Entity entity) => entity != Entity.Null &&
            em.Exists(entity) && !em.HasComponent<Deleted>(entity) && !em.HasComponent<Temp>(entity) &&
            !em.HasComponent<Owner>(entity);

        private static TrafficLane ProbeTrafficLane(EntityManager em, Entity node, Entity edge, bool incoming, out TrafficPriority sign)
        {
            sign = null;
            var segment = em.GetComponentData<Edge>(edge);
            bool end = segment.m_End == node;
            if (end == (segment.m_Start == node)) return null;
            var prefab = em.GetComponentData<Game.Net.Composition>(edge).m_Edge;
            if (!em.HasBuffer<NetCompositionLane>(prefab)) return null;
            var lanes = em.GetBuffer<NetCompositionLane>(prefab, true);
            const LaneFlags mask = LaneFlags.Road | LaneFlags.Master | LaneFlags.Parking | LaneFlags.Twoway |
                LaneFlags.Virtual | LaneFlags.DisconnectedStart | LaneFlags.DisconnectedEnd | LaneFlags.BicyclesOnly |
                LaneFlags.Track | LaneFlags.PublicOnly;
            for (int i = 0; i < lanes.Length && i <= byte.MaxValue; i++)
            {
                var lane = lanes[i];
                if ((lane.m_Flags & mask) != LaneFlags.Road || lane.m_Index != i ||
                    ((lane.m_Flags & LaneFlags.Invert) != 0) != (end != incoming)) continue;
                var p = lane.m_Position;
                sign = new TrafficPriority
                {
                    Index = lane.m_Index, Group = lane.m_Group, Carriageway = lane.m_Carriageway, IsEnd = end, Priority = 2
                };
                return new TrafficLane
                {
                    Index = (byte)i, Group = lane.m_Group, Carriageway = lane.m_Carriageway,
                    X = TrafficLane.ConnectorX(p.x, end), Y = p.y, Z = p.z
                };
            }
            return null;
        }

        private static NetCourseDto ProbeTrafficCourse(float3 p, ulong node)
        {
            CoursePosDto Endpoint(bool end) => new()
            {
                EntityNetId = node, PosX = p.x, PosY = p.y, PosZ = p.z, RotW = 1,
                CourseDelta = end ? 1f : 0f, Flags = end ? 2u : 1u, ParentMesh = -1
            };
            return new NetCourseDto
            {
                Start = Endpoint(false), End = Endpoint(true), FixedIndex = -1,
                Ax = p.x, Bx = p.x, Cx = p.x, Dx = p.x,
                Ay = p.y, By = p.y, Cy = p.y, Dy = p.y,
                Az = p.z, Bz = p.z, Cz = p.z, Dz = p.z
            };
        }

        private static string ProbeBuilder(string[] parts, NetworkInterface net)
        {
            static string Fail(string message) => $"{{\"ok\":false,\"error\":\"{Escape(message)}\"}}";
            static string Hash(byte[] bytes) => BitConverter.ToString(ModDocuments.Hash(bytes)).Replace("-", "");

            if (CheckDisposableEditor(net) is { } denied) return denied;
            if (parts.Length is not (2 or 3) ||
                !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) || id == 0 ||
                parts.Length == 3 && parts[2] is not ("create" or "rename"))
                return Fail("usage: test_builder <netId> [create|rename]");
            if (net.PlayerListJoined.Count != 2 || !net.PlayerListJoined.Exists(p => p.Username == "TestClient") ||
                !net.PlayerListJoined.Exists(p => p.Username == "TestServer")) return Fail("no test pair");
            if (ModDocuments.Adapter(RoadBuilderDocument.Schema) is not RoadBuilderDocument document)
                return Fail("Road Builder unavailable");

            var world = World.DefaultGameObjectInjectionWorld;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var em = world.EntityManager;
            if (registry == null || !registry.TryGetEntity(id, out var e) || !registry.TryGetNetId(e, out var back) ||
                back != id || !em.Exists(e) || !em.HasComponent<Edge>(e) || !em.HasComponent<Curve>(e) ||
                !em.HasComponent<PrefabRef>(e) || em.HasComponent<Deleted>(e) || em.HasComponent<Game.Tools.Temp>(e))
                return Fail("no bound segment");
            bool End(Entity node)
            {
                if (!em.HasBuffer<ConnectedEdge>(node)) return false;
                var edges = em.GetBuffer<ConnectedEdge>(node, true);
                return edges.Length == 1 && edges[0].m_Edge == e;
            }
            var edge = em.GetComponentData<Edge>(e);
            var targets = new[] { e, edge.m_Start, edge.m_End };
            if (!RoadBuilderDocument.CorrectTargets(targets, edge) || !End(edge.m_Start) || !End(edge.m_End))
                return Fail("expected an isolated road");
            var prefab = em.GetComponentData<PrefabRef>(e).m_Prefab;
            if (!world.GetExistingSystemManaged<PrefabSystem>().TryGetPrefab(prefab, out NetGeometryPrefab asset) ||
                asset == null) return Fail("segment prefab unavailable");
            var api = (RoadBuilderApi)RoadBuilderApi.Field(document, "_api");
            var system = world.GetExistingSystemManaged(api.SystemType);
            if (system == null) return Fail("Road Builder system unavailable");
            var key = asset.name;
            bool same = targets.All(t => em.HasComponent<PrefabRef>(t) && em.GetComponentData<PrefabRef>(t).m_Prefab == prefab);
            bool tagged = targets.All(t => em.HasComponent(t, api.Network));
            bool plain = asset.GetType() == typeof(RoadPrefab) && key == "Alley" && targets.All(t => !em.HasComponent(t, api.Network));
            string initial = $"CS2M Probe {id}", renamed = $"CS2M Renamed {id}";
            object source = null;
            string name = "", hash = "", template = "";
            int lanes = 0;
            if (!plain)
            {
                if (!RoadBuilderTemplate.ValidKey(key) || !key.Substring(38).StartsWith("cs2m_", StringComparison.Ordinal) ||
                    !ReferenceEquals(RoadBuilderApi.Catalog(system)[key], asset)) return Fail("not a test template");
                source = api.Configuration(asset);
                if (!document.IsShared(source) || !RoadBuilderTemplate.TryDecode(key, document.Read(key), out var road) ||
                    road.Name != initial && road.Name != renamed) return Fail("not the shared test template");
                name = road.Name;
                var encoded = road.Encode(key);
                hash = Hash(encoded);
                template = Convert.ToBase64String(encoded);
                lanes = road.Lanes.Count;
            }
            if (parts.Length == 2)
                return $"{{\"ok\":true,\"id\":{id},\"prefab\":\"{key}\",\"samePrefab\":{Bool(same)},\"tagged\":{Bool(tagged)}," +
                    $"\"shared\":{Bool(!plain)},\"name\":\"{name}\",\"hash\":\"{hash}\",\"template\":\"{template}\",\"lanes\":{lanes}}}";

            if (ToolBusy(net) || ToolSyncState.Outbox.Count != 0 || ModDocuments.Applying) return Fail("busy");
            bool create = parts[2] == "create";
            if (!same || (create ? !plain : !tagged || name != initial)) return Fail("unexpected road state");
            if (create)
            {
                var last = ToolSyncState.History.Entries.LastOrDefault();
                var bezier = em.GetComponentData<Curve>(e).m_Bezier;
                bool Matches(float3 a, float3 d) => math.distancesq(a.xz, bezier.a.xz) < 0.01f &&
                    math.distancesq(d.xz, bezier.d.xz) < 0.01f;
                if (last == null || last.Result != "applied" || last.ToolName != "NetTool" || last.Demolition ||
                    !last.Strokes.Exists(s => s.Curved && (Matches(s.A, s.D) || Matches(s.D, s.A))))
                    return Fail("expected the last placed test Alley");
                source = RoadBuilderApi.Method(api.SystemType, "GetOrGenerateConfiguration", typeof(Entity))
                    .Invoke(system, new object[] { e });
                if (source == null || api.Kind(source) != RoadBuilderTemplate.Family.Road)
                    return Fail("cannot generate a road configuration");
            }

            // Exercise the same detached edit and submission path as Edit and Rename.
            uint seq = ToolSyncState.NextActionSeq;
            Action<object> change = draft =>
            {
                if (ReferenceEquals(draft, source)) throw new InvalidOperationException("expected a detached draft");
                api.Config.GetProperty("Name").SetValue(draft, create ? initial : renamed);
                key = (string)RoadBuilderApi.Get(draft, "ID");
                hash = Hash(api.Capture(draft, RoadBuilderApi.Data(system)).Encode(key));
            };
            try
            {
                RoadBuilderApi.Method(typeof(RoadBuilderPatches), "Submit", typeof(World), typeof(object), typeof(Entity),
                    typeof(Action<object>)).Invoke(null, new object[] { world, source, create ? e : Entity.Null, change });
            }
            catch (Exception ex) { return Fail(ex.GetBaseException().Message); }
            var pending = ToolSyncState.History.Entries.LastOrDefault();
            if (pending == null || pending.ActionSeq != seq || pending.Author != net.LocalPlayer.PlayerId ||
                pending.Result != "pending" || pending.ToolName != RoadBuilderDocument.Schema)
                return Fail("not queued");
            return $"{{\"ok\":true,\"queued\":true,\"id\":{id},\"seq\":{seq},\"prefab\":\"{key}\",\"hash\":\"{hash}\"}}";
        }

        private static byte[] PaintSample(string key, ulong id, byte[] geometry, Curve road, bool dashed)
        {
            // Use the same centimetre precision as the document's road proof.
            var b = road.m_Bezier;
            float3 Round(float3 p) => new((float)Math.Round(p.x * 100.0), (float)Math.Round(p.y * 100.0),
                (float)Math.Round(p.z * 100.0));
            MarkingDocument.Anchor Anchor(string name, float t)
            {
                float u = 1 - t;
                var p = (Round(b.a) * (u*u*u) + Round(b.b) * (3*u*u*t) +
                    Round(b.c) * (3*u*t*t) + Round(b.d) * (t*t*t)) / 100f;
                return new MarkingDocument.Anchor { Id = name, Kind = 3, X = p.x, Y = p.y, Z = p.z };
            }
            var doc = new MarkingDocument { Key = key, Targets = { id }, Geometry = geometry };
            doc.Layout.CustomName = "CS2M test " + id.ToString(CultureInfo.InvariantCulture);
            doc.Layout.CustomAnchors.Add(Anchor("cs2m_a", .35f));
            doc.Layout.CustomAnchors.Add(Anchor("cs2m_b", .65f));
            doc.Layout.Curves.Add(new MarkingDocument.Curve
            {
                Id = "cs2m_line", StartAnchorId = "cs2m_a", EndAnchorId = "cs2m_b",
                IsStraight = true, StartHandleScale = 1, EndHandleScale = 1,
                Rules =
                {
                    new()
                    {
                        Id = "cs2m_rule", ToT = 1, FromHitIndex = -1, ToHitIndex = -1,
                        Style =
                        {
                            Kind = dashed ? 2 : 1, Color = dashed ? 1 : 0, Width = .28f,
                            DashLength = 2, GapLength = 1, SharkBase = .5f
                        }
                    }
                }
            });
            return MarkingFormat.Encode(doc);
        }

        private static string ProbePaint(string[] parts, NetworkInterface net)
        {
            if (CheckDisposableEditor(net) is { } denied) return denied;
            if (parts.Length is not (2 or 3) ||
                !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0 ||
                parts.Length == 3 && parts[2] is not ("create" or "change" or "remove"))
                return "{\"ok\":false,\"error\":\"usage: test_paint <edgeId> [create|change|remove]\"}";
            if (net.PlayerListJoined.Count != 2 || !net.PlayerListJoined.Exists(p => p.Username == "TestClient") ||
                !net.PlayerListJoined.Exists(p => p.Username == "TestServer") ||
                ToolBusy(net) || ToolSyncState.Outbox.Count != 0 || ModDocuments.Applying)
                return "{\"ok\":false,\"error\":\"busy or no test pair\"}";
            if (ModDocuments.Adapter(MarkingAdapter.Schema) is not MarkingAdapter adapter)
                return "{\"ok\":false,\"error\":\"marking adapter unavailable\"}";

            var world = World.DefaultGameObjectInjectionWorld;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var em = world.EntityManager;
            if (registry == null || !registry.TryGetEntity(id, out var e) || !em.Exists(e) ||
                !registry.TryGetNetId(e, out var back) || back != id || em.HasComponent<Game.Common.Deleted>(e) ||
                em.HasComponent<Game.Tools.Temp>(e) || !em.HasComponent<Edge>(e) || !em.HasComponent<Curve>(e) ||
                !em.HasComponent<Road>(e) || !em.HasComponent<EdgeGeometry>(e))
                return "{\"ok\":false,\"error\":\"expected a live bound road edge\"}";

            // Extract the renderer's native key without creating a live workspace.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var mod = (MarkingWorkspace)typeof(MarkingAdapter).GetField("_mod", flags).GetValue(adapter);
            var extract = (MethodInfo)typeof(MarkingWorkspace).GetField("_extractEdges", flags).GetValue(mod);
            var targets = new[] { e };
            var args = new object[] { em, targets, null, null };
            if (!(bool)extract.Invoke(null, args) || args[2] == null || !MarkingDocument.ValidKey(mod.Key(args[2])))
                return "{\"ok\":false,\"error\":\"renderer cannot extract this edge\"}";
            string key = mod.Key(args[2]);
            var geometry = MarkingAdapter.Geometry(new[] { id }, 0, new[] { registry.CaptureRoadWitness(e, layout: true) });
            var road = em.GetComponentData<Curve>(e);
            var solid = PaintSample(key, id, geometry, road, false);
            var dashed = PaintSample(key, id, geometry, road, true);
            var entry = mod.Entries(mod.SystemFor(world))[key];
            if (entry != null && (!mod.Targets(entry, out int nodes).SequenceEqual(targets) || nodes != 0 ||
                mod.Key(mod.Workspace(entry)) != key))
                return "{\"ok\":false,\"error\":\"marking belongs to a different group\"}";
            byte[] current = adapter.Read(key);
            if (entry != null)
            {
                var actual = new MarkingDocument { Key = key, Targets = { id }, Geometry = geometry,
                    Layout = mod.Capture(mod.Workspace(entry)) };
                if (!MarkingFormat.Encode(actual).SequenceEqual(current))
                    return "{\"ok\":false,\"error\":\"uncommitted marking draft\"}";
            }
            else if (current.Length != 0)
                return "{\"ok\":false,\"error\":\"missing marking workspace\"}";

            // Never replace or delete an unrelated design.
            string state = current.Length == 0 ? "empty" : current.SequenceEqual(solid) ? "solid" :
                current.SequenceEqual(dashed) ? "dashed" : "other";
            if (parts.Length == 2)
            {
                string hash = BitConverter.ToString(ModDocuments.Hash(current)).Replace("-", "");
                return $"{{\"ok\":true,\"id\":{id},\"key\":\"{key}\",\"state\":\"{state}\",\"hash\":\"{hash}\",\"bytes\":{current.Length}}}";
            }
            byte[] desired = (parts[2], state) switch
            {
                ("create", "empty") when entry == null => solid,
                ("change", "solid") => dashed,
                ("remove", "solid" or "dashed") => Array.Empty<byte>(),
                _ => null
            };
            if (desired == null) return $"{{\"ok\":false,\"error\":\"unexpected marking state: {state}\"}}";
            uint seq = ToolSyncState.NextActionSeq;
            if (!ModDocuments.TrySubmit(MarkingAdapter.Schema, key, desired, targets) || ToolSyncState.NextActionSeq == seq)
                return "{\"ok\":false,\"error\":\"marking submission rejected\"}";
            return $"{{\"ok\":true,\"id\":{id},\"key\":\"{key}\",\"queued\":true,\"seq\":{seq}}}";
        }
    }
}
#endif
