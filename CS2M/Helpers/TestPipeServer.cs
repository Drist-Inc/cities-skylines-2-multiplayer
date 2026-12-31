using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Colossal;
using Colossal.IO.AssetDatabase;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using CS2M.API;
using CS2M.API.Helpers;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using CS2M.Systems;
using Game;
using Game.Assets;
using Game.Areas;
using Game.City;
using Game.Common;
using Game.Net;
using Game.Policies;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Simulation;
using Game.Tools;
using Game.UI;
using Game.UI.InGame;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2M.Helpers
{
    /// <summary>
    ///     Optional localhost automation bridge for automated E2E multiplayer testing.
    ///     Completely inactive unless the CS2M_TEST_PIPE environment variable specifies a TCP port.
    /// </summary>
    internal sealed partial class TestPipeServer : IDisposable
    {
        private sealed class PendingRequest
        {
            public readonly string CommandLine;
            public readonly TaskCompletionSource<string> Response = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public PendingRequest(string commandLine)
            {
                CommandLine = commandLine;
            }
        }

        private readonly ConcurrentQueue<PendingRequest> _queue = new();
        private TcpListener _listener;
        private CancellationTokenSource _cts;

        public static TestPipeServer Instance { get; private set; }

#if CS2M_TEST_FAULTS
        private int _skipSession;
        private int _dropRequestSession = -1;
        internal bool DropRequest()
        {
            if (_dropRequestSession != ToolSyncState.Session) return false;
            _dropRequestSession = -1;
            return true;
        }
        private long _skipRevision;
        internal bool DropOnce(long revision)
        {
            if (revision <= 0 || _skipSession != ToolSyncState.Session || _skipRevision != revision) return false;
            _skipRevision = 0;
            Log.Info($"[TestPipe] Skipped incoming revision {revision}.");
            return true;
        }
#endif

        public static void TryStartFromEnvironment()
        {
            string portStr = Environment.GetEnvironmentVariable("CS2M_TEST_PIPE");
            if (string.IsNullOrWhiteSpace(portStr) || !int.TryParse(portStr.Trim(), out int port) || port <= 0 || port > 65535)
            {
                return;
            }

            try
            {
                Instance = new TestPipeServer();
                Instance.Start(port);
            }
            catch (Exception ex)
            {
                Log.Error($"[TestPipe] Failed to start on port {port}", ex);
                Instance = null;
            }
        }

        public static void StopIfRunning()
        {
            Instance?.Dispose();
            Instance = null;
        }

        private void Start(int port)
        {
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            Log.Info($"[TestPipe] Listening on 127.0.0.1:{port}");
            Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync();
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            using (NetworkStream stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
            {
                while (!ct.IsCancellationRequested)
                {
                    string line;
                    try
                    {
                        line = await reader.ReadLineAsync();
                    }
                    catch
                    {
                        break;
                    }

                    if (line == null)
                    {
                        break;
                    }

                    var req = new PendingRequest(line.Trim());
                    _queue.Enqueue(req);

                    Task completed = await Task.WhenAny(req.Response.Task, Task.Delay(30000, ct));
                    if (completed != req.Response.Task)
                        req.Response.TrySetResult("{\"ok\":false,\"error\":\"timeout\"}");
                    await writer.WriteLineAsync(await req.Response.Task);
                }
            }
        }

        /// <summary>
        ///     Must be called on Unity's main thread (from NetworkingSystem.OnUpdate).
        /// </summary>
        public void Poll()
        {
#if CS2M_TEST_FAULTS
            TickDrag();
            TickGesture();
#endif
            while (_queue.TryDequeue(out PendingRequest req))
            {
                // A request which timed out while the game was loading must not
                // suddenly place an object after the caller has retried it.
                if (req.Response.Task.IsCompleted) continue;
                try
                {
                    string result = ExecuteOnMainThread(req.CommandLine);
                    req.Response.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    req.Response.TrySetResult($"{{\"ok\":false,\"error\":\"{Escape(ex.Message)}\"}}");
                }
            }
        }

        private static string ExecuteOnMainThread(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return "{\"ok\":false,\"error\":\"empty command\"}";
            }

            string[] parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string verb = parts[0].ToLowerInvariant();
            NetworkInterface net = NetworkInterface.Instance;

            if (verb is "place_tree" or "place_object" or "place_road" or "place_area" or "bulldoze_net"
                or "test_networks" or "test_areas" or "test_tax" or "test_speed")
            {
                if (GameManager.instance?.gameMode != GameMode.Game)
                    return "{\"ok\":false,\"error\":\"no city\"}";
                if (ToolBusy(net)) return "{\"ok\":false,\"error\":\"busy\"}";
            }

            switch (verb)
            {
                case "ping":
                    return "{\"ok\":true,\"pong\":true}";
#if CS2M_TEST_FAULTS
                case "test_chat":
                {
                    if (Environment.GetEnvironmentVariable("CS2M_TEST_DISPOSABLE") != "1" ||
                        Chat.Instance is not UI.ChatPanel chat) return "{\"ok\":false}";
                    var entries = chat.ChatMessages.value;
                    var last = entries.Count == 0 ? default : entries[entries.Count - 1];
                    return $"{{\"ok\":true,\"count\":{entries.Count},\"id\":{last.Id},\"probe\":{Bool(last.Text == "CS2M-test")},\"fromHost\":{Bool(last.User == "TestServer")}}}";
                }
                case "test_mod_versions":
                    return ProbeModVersions();
                case "test_traffic":
                    return ProbeTraffic(parts, net);
                case "test_builder":
                    return ProbeBuilder(parts, net);
                case "test_paint":
                    return ProbePaint(parts, net);
                case "test_children":
                    return ProbeChildren(parts, net);
                case "test_drag":
                    return ProbeDrag(parts, net);
                case "test_gesture":
                    return ProbeGesture(parts, net);
                case "test_hover":
                {
                    if (CheckDisposableEditor(net) is { } denied) return denied;
                    if (parts.Length != 3 || parts[2] is not ("target" or "brush" or "delete") ||
                        !ulong.TryParse(parts[1], out ulong treeId) || net.PlayerListJoined.Count != 2 ||
                        !net.PlayerListJoined.Exists(p => p.Username == "TestClient") ||
                        !net.PlayerListJoined.Exists(p => p.Username == "TestServer"))
                        return "{\"ok\":false,\"error\":\"expected a test pair and a tree\"}";
                    var scene = World.DefaultGameObjectInjectionWorld;
                    var ids = scene.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
                    var previewSystem = scene.GetExistingSystemManaged<ToolPreviewSystem>();
                    if (ids == null || previewSystem == null || !ids.TryGetEntity(treeId, out var tree) ||
                        !IsTestTree(scene.EntityManager, tree, ids, treeId))
                        return "{\"ok\":false,\"error\":\"unbound test tree\"}";
                    previewSystem.TestHover(tree, parts[2] == "brush" ? 10f : 0f, parts[2] == "delete");
                    return "{\"ok\":true}";
                }
                case "test_seen_preview":
                {
                    if (CheckDisposableEditor(net) is { } denied) return denied;
                    if (net.PlayerListJoined.Count != 2) return "{\"ok\":false,\"error\":\"expected a pair\"}";
                    var previews = World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<ToolPreviewSystem>();
                    int sender = net.PlayerListJoined.First(p => p.PlayerId != net.LocalPlayer.PlayerId).PlayerId;
                    var values = previews?.VisiblePage(sender) ?? Array.Empty<float>();
                    var encoded = string.Join(",", values.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
                    return $"{{\"ok\":true,\"data\":[{encoded}]}}";
                }
                case "test_property":
                    return ProbeProperty(parts, net);
                case "test_tree_edit":
                    return ProbeTreeEdit(parts, net);
                case "test_allow_versions":
                {
                    if (Environment.GetEnvironmentVariable("CS2M_TEST_DISPOSABLE") != "1" ||
                        net.LocalPlayer.PlayerType != PlayerType.SERVER || net.LocalPlayer.Username != "TestServer" ||
                        parts.Length != 2 || !bool.TryParse(parts[1], out var allow))
                        return "{\"ok\":false,\"error\":\"requires disposable server and a boolean\"}";
                    World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<CS2M.UI.UISystem>()
                        .SetAllowDifferentModVersions(allow);
                    return $"{{\"ok\":true,\"allow\":{Bool(net.LocalPlayer.AllowDifferentModVersions)}}}";
                }
                case "test_playset":
                    return ProbePlayset(parts, net);
                case "test_move_curve":
                    return ProbeMovement(parts, net);
                case "test_tiles":
                case "test_historical":
                    return ProbeCity(parts, net);
                case "test_surface":
                    return ProbeSurface(parts, net);
                case "test_buildings":
                case "test_child_drift":
                case "test_ground":
                case "test_zones":
                case "place_building":
                case "nearby_buildings":
                    return ProbeBuildings(parts, net);
                case "test_skip":
                case "test_drop_request":
                case "test_review":
                case "test_retry":
                case "test_restore_view":
                case "test_focus_view":
                case "test_timeout":
                case "test_swap_trees":
                {
                    if (Environment.GetEnvironmentVariable("CS2M_TEST_DISPOSABLE") != "1" ||
                        net.LocalPlayer.PlayerType != PlayerType.CLIENT ||
                        net.LocalPlayer.Username != "TestClient")
                        return "{\"ok\":false,\"error\":\"requires disposable client\"}";
                    if (verb is "test_review" or "test_retry" or "test_restore_view" or "test_drop_request" or "test_focus_view")
                    {
                        var local = net.LocalPlayer;
                        if (local.PlayerStatus != PlayerStatus.PLAYING) return "{\"ok\":false}";
                        var review = local.Review;
                        var game = World.DefaultGameObjectInjectionWorld;
                        var cursors = game.GetExistingSystemManaged<PlayerCursorSystem>();
                        if (verb == "test_focus_view") cursors?.Focus(new float3(-640, 505, -140));
                        if (verb == "test_drop_request" && local.CanEdit) Instance._dropRequestSession = ToolSyncState.Session;
                        if (verb == "test_retry") review.Retry(local, game.GetExistingSystemManaged<ToolSyncReplaySystem>());
                        if (verb == "test_restore_view" && review.View is { } view && cursors?.RestoreView(view) == true)
                            review.View = null;
                        var pos = cursors?.RememberView();
                        var mouse = Game.Input.InputManager.instance.mousePosition;
                        var camera = game.GetExistingSystemManaged<Game.Rendering.CameraUpdateSystem>()?.gamePlayController;
                        string edge = $"\"edge\":{Bool(camera != null && camera.edgeScrolling)},\"inside\":{Bool(PlayerCursorSystem.InsideMap(mouse.x, mouse.y, UnityEngine.Screen.width, UnityEngine.Screen.height))}";
                        string Point(CameraBookmark? p) => p is { } v ? FormattableString.Invariant(
                            $"[{v.Pivot.x:F2},{v.Pivot.y:F2},{v.Pivot.z:F2},{v.Zoom:F2},{v.Rotation.x:F2},{v.Rotation.y:F2}]") : "null";
                        return $"{{\"ok\":true,{edge},\"canEdit\":{Bool(local.CanEdit)},\"state\":\"{review.State}\"," +
                            $"\"count\":{review.Count},\"seq\":{review.First?.ActionSeq ?? 0},\"current\":{Point(pos)},\"saved\":{Point(review.View)}}}";
                    }
                    if (verb == "test_timeout" && net.LocalPlayer.PlayerStatus is
                        PlayerStatus.PLAYING or PlayerStatus.DOWNLOADING_MAP or PlayerStatus.LOADING_MAP)
                        return $"{{\"ok\":{Bool(net.LocalPlayer.Disconnected(LiteNetLib.DisconnectReason.Timeout))}}}";
                    if (ToolBusy(net) || net.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING)
                        return "{\"ok\":false,\"error\":\"busy\"}";
                    if (verb == "test_skip")
                    {
                        Instance._skipSession = ToolSyncState.Session;
                        Instance._skipRevision = net.LocalPlayer.Construction.ReceivedThrough + 1;
                        return $"{{\"ok\":true,\"skip\":{Instance._skipRevision}}}";
                    }
                    var world = World.DefaultGameObjectInjectionWorld;
                    var reg = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
                    if (verb != "test_swap_trees" || parts.Length != 3 ||
                        !ulong.TryParse(parts[1], out ulong a) || !ulong.TryParse(parts[2], out ulong b) ||
                        a == b || !reg.TryGetEntity(a, out var first) || !reg.TryGetEntity(b, out var second) ||
                        !world.EntityManager.HasComponent<Game.Objects.Tree>(first) ||
                        !world.EntityManager.HasComponent<Game.Objects.Tree>(second))
                        return "{\"ok\":false,\"error\":\"requires two different trees\"}";
                    reg.RegisterWithExplicitId(first, b);
                    reg.RegisterWithExplicitId(second, a);
                    return "{\"ok\":true}";
                }
#endif

                case "test_view":
                {
                    bool focus = UnityEngine.Application.isFocused;
                    bool background = UnityEngine.Application.runInBackground;
                    return $"{{\"ok\":true,\"focus\":{(focus ? 1 : 0)},\"background\":{(background ? 1 : 0)},\"frame\":{UnityEngine.Time.frameCount}}}";
                }
                case "test_marker":
                {
                    var camera = UnityEngine.Camera.main;
                    var player = net.LocalPlayer;
                    if (camera == null || player.PlayerStatus != PlayerStatus.PLAYING)
                        return "{\"ok\":false,\"error\":\"no active city\"}";
                    var point = camera.ViewportToWorldPoint(new UnityEngine.Vector3(
                        parts.Length > 1 && parts[1] == "outside" ? 1.6f : .45f, .55f, 600));
                    var pin = new PlayerMarkerCommand { SenderId = player.PlayerId, X = point.x, Y = point.y, Z = point.z };
                    var cursors = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<PlayerCursorSystem>();
                    if (cursors?.TryPlaceMarker(pin) != true) return "{\"ok\":false,\"error\":\"marker rejected\"}";
                    CommandInternal.Instance.SendToAll(pin);
                    CommandInternal.Instance.SendToAll(new PlayerCursorCommand
                    {
                        SenderId = player.PlayerId, PosX = point.x, PosY = point.y, PosZ = point.z,
                        Username = Mod.Instance.Settings.CursorLabel, ToolName = ""
                    });
                    return "{\"ok\":true}";
                }

                case "remove_area":
                {
                    var world = World.DefaultGameObjectInjectionWorld;
                    var reg = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
                    if (parts.Length < 2 || !ulong.TryParse(parts[1], out ulong id) ||
                        reg == null || !reg.TryGetEntity(id, out var entity) || ToolBusy(net))
                        return "{\"ok\":false,\"error\":\"missing area or busy\"}";
                    var mode = world.EntityManager.HasComponent<Game.Areas.LeisureDistrict>(entity)
                        ? Commands.Data.Tools.AreaRemoval.Park : Commands.Data.Tools.AreaRemoval.District;
                    return DistrictDeletePatch.Request(world, entity, mode) ? "{\"ok\":true}" : "{\"ok\":false}";
                }

                case "inspect_net":
                {
                    if (GameManager.instance.gameMode != GameMode.Game || GameManager.instance.isGameLoading)
                        return "{\"ok\":false,\"error\":\"no city\"}";
                    var world = World.DefaultGameObjectInjectionWorld;
                    var reg = world.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
                    var em = world.EntityManager;
                    var rows = new List<string>();
                    foreach (var s in parts.Skip(1).Take(100))
                    {
                        if (!ulong.TryParse(s, out var id) || !reg.TryGetEntity(id, out var e)) continue;
                        var r = reg.ReadSectorRecord(id, 1);
                        if (r == null) continue;
                        string links = r.Links == null ? "?" : string.Join(",", r.Links);
                        string geometry = r.Curve == null ? "" : string.Join(",", r.Curve.Select(p => p.ToString("R", CultureInfo.InvariantCulture)));
                        var proof = em.HasComponent<Edge>(e) || em.HasComponent<Game.Net.Node>(e) ? RoadWitness.Capture(reg, e) : null;
                        string witness = proof == null ? "" : Convert.ToBase64String(proof.Context);
                        var cuts = new List<float>();
                        void Include(Bezier4x3 curve)
                        {
                            foreach (var p in new[] { curve.a, curve.b, curve.c, curve.d })
                            {
                                cuts.Add(p.x);
                                cuts.Add(p.y);
                                cuts.Add(p.z);
                            }
                        }
                        if (em.HasComponent<EdgeGeometry>(e))
                        {
                            var g = em.GetComponentData<EdgeGeometry>(e);
                            Include(g.m_Start.m_Left);
                            Include(g.m_Start.m_Right);
                            Include(g.m_End.m_Left);
                            Include(g.m_End.m_Right);
                            cuts.Add(g.m_Bounds.min.z);
                            cuts.Add(g.m_Bounds.max.z);
                        }
                        if (em.HasComponent<NodeGeometry>(e))
                        {
                            var g = em.GetComponentData<NodeGeometry>(e);
                            cuts.Add(g.m_Position);
                            cuts.Add(g.m_Flatness);
                            cuts.Add(g.m_Offset);
                        }
                        string surface = string.Join(",", cuts.Select(p => p.ToString("R", CultureInfo.InvariantCulture)));
                        using var componentTypes = em.GetComponentTypes(e, Allocator.Temp);
                        var types = new List<string>();
                        foreach (var type in componentTypes) types.Add(type.GetManagedType()?.Name);
                        rows.Add($"{{\"id\":{id},\"key\":\"{Escape(r.Key)}\",\"detail\":\"{Escape(r.Detail)}\",\"links\":\"{links}\",\"witness\":\"{witness}\",\"curve\":[{geometry}],\"surface\":[{surface}],\"types\":\"{Escape(string.Join(",",types))}\"}}");
                    }
                    return $"{{\"ok\":true,\"items\":[{string.Join(",",rows)}]}}";
                }

                case "nearby":
                    return Nearby(parts);

                case "sync_status":
                {
                    var stream = net.LocalPlayer.Construction;
                    var sync = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<SimulationSyncSystem>();
                    bool host = net.LocalPlayer.PlayerType == PlayerType.SERVER;
                    long received = host ? net.Journal.Revision : stream.ReceivedThrough;
                    long applied = host ? net.Journal.Revision : stream.AppliedThrough;
                    return $"{{\"ok\":true,\"busy\":{Bool(ToolBusy(net))},\"incoming\":{ToolSyncState.Incoming.Count}," +
                        $"\"throttles\":{sync?.ThrottleCount ?? 0},\"outbox\":{ToolSyncState.Outbox.Count},\"received\":{received},\"applied\":{applied},\"revision\":{received}," +
                        $"\"failedRevision\":{stream.FailedRevision},\"hasGap\":{Bool(stream.HasGap)},\"failure\":\"{Escape(stream.FailureReason)}\"}}";
                }

                case "status":
                {
                    var players = new List<string>();
                    foreach (var p in net.PlayerListJoined)
                    {
                        players.Add($"{{\"id\":{p.PlayerId},\"name\":\"{Escape(p.Username)}\",\"type\":\"{p.PlayerType}\",\"status\":\"{p.PlayerStatus}\"}}");
                    }

                    string gameMode = GameManager.instance != null ? GameManager.instance.gameMode.ToString() : "Unknown";
                    return $"{{\"ok\":true,\"role\":\"{net.LocalPlayer.PlayerType}\",\"status\":\"{net.LocalPlayer.PlayerStatus}\",\"playerId\":{net.LocalPlayer.PlayerId},\"username\":\"{Escape(net.LocalPlayer.Username)}\",\"gameMode\":\"{Escape(gameMode)}\",\"connectedCount\":{net.PlayerListConnected.Count},\"joinedCount\":{net.PlayerListJoined.Count},\"players\":[{string.Join(",", players)}]}}";
                }

                case "host":
                {
                    if (!NetworkInterface.CityReady) return "{\"ok\":false,\"error\":\"city not ready\"}";
                    int port = parts.Length > 1 && int.TryParse(parts[1], out int p) ? p : 4230;
                    string user = parts.Length > 2 ? parts[2] : "Host";
                    string pass = parts.Length > 3 ? parts[3] : "";
                    net.UpdateLocalPlayerUsername(user);
                    net.StartServer(new ConnectionConfig(port, pass));
                    return $"{{\"ok\":true,\"status\":\"{net.LocalPlayer.PlayerStatus}\",\"port\":{port}}}";
                }

                case "join":
                {
                    string ip = parts.Length > 1 ? parts[1] : "127.0.0.1";
                    int port = parts.Length > 2 && int.TryParse(parts[2], out int p) ? p : 4230;
                    string user = parts.Length > 3 ? parts[3] : "Client";
                    string pass = parts.Length > 4 ? parts[4] : "";
                    net.UpdateLocalPlayerUsername(user);
                    net.Connect(new ConnectionConfig(ip, port, pass));
                    return $"{{\"ok\":true,\"status\":\"{net.LocalPlayer.PlayerStatus}\"}}";
                }

                case "stop":
                    net.StopServer();
                    return "{\"ok\":true}";

                case "test_main_menu":
                    if (Environment.GetEnvironmentVariable("CS2M_TEST_DISPOSABLE") != "1" ||
                        GameManager.instance.gameMode != GameMode.Game || GameManager.instance.isGameLoading)
                        return "{\"ok\":false,\"error\":\"requires a disposable test city\"}";
                    TaskManager.instance.EnqueueTask("CS2M_TestMainMenu", async () =>
                    {
                        await GameManager.instance.MainMenu();
                    });
                    return "{\"ok\":true}";

                case "chat":
                {
                    string msg = line.Length > 5 ? line.Substring(5) : "";
                    string user = net.LocalPlayer.Username ?? "Player";
                    Chat.Instance?.PrintChatMessage(user, msg);
                    CommandInternal.Instance.SendToAll(new ChatMessageCommand
                    {
                        Username = user,
                        Message = msg
                    });
                    return "{\"ok\":true}";
                }

                case "test_speed":
                {
                    var sim = World.DefaultGameObjectInjectionWorld.GetOrCreateSystemManaged<SimulationSystem>();
                    return FormattableString.Invariant($"{{\"ok\":true,\"speed\":{sim.selectedSpeed}}}");
                }

                case "speed":
                {
                    if (parts.Length < 2 || !float.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out float spd))
                    {
                        return "{\"ok\":false,\"error\":\"usage: speed <float>\"}";
                    }

                    var sim = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<SimulationSystem>();
                    if (sim == null) return "{\"ok\":false,\"error\":\"no SimulationSystem\"}";
                    sim.selectedSpeed = spd;
                    return $"{{\"ok\":true,\"selectedSpeed\":{sim.selectedSpeed.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"frameIndex\":{sim.frameIndex}}}";
                }

                case "register_entities":
                {
                    var reg = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
                    if (reg == null) return "{\"ok\":false,\"error\":\"no NetworkEntityRegistrySystem\"}";
                    int added = reg.EnsureAllPersistentEntitiesRegistered();
                    return $"{{\"ok\":true,\"added\":{added},\"total\":{reg.RegisteredCount}}}";
                }

                case "checksum":
                {
                    var reg = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
                    if (reg == null) return "{\"ok\":false,\"error\":\"no NetworkEntityRegistrySystem\"}";
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    WorldChecksumReport r = reg.ComputeWorldChecksum();
                    sw.Stop();
                    return $"{{\"ok\":true,\"registered\":{r.RegisteredCount},\"roadNodes\":{r.RoadNodeCount},\"roadEdges\":{r.RoadEdgeCount},\"buildings\":{r.BuildingCount},\"zoneBlocks\":{r.ZoneBlockCount},\"areas\":{r.AreaCount},\"routes\":{r.RouteCount},\"trees\":{r.TreeCount},\"money\":{r.Money},\"frameIndex\":{r.FrameIndex},\"hash\":\"{r.Hash:x16}\",\"elapsedMs\":{sw.ElapsedMilliseconds}}}";
                }

                case "resync":
                {
                    if (Chat.Instance is not UI.ChatPanel panel) return "{\"ok\":false}";
                    panel.RequestResync();
                    return "{\"ok\":true}";
                }

                case "save_client":
                    UI.ClientCitySave.Request();
                    goto case "client_save_status";
                case "client_save_status":
                    return $"{{\"ok\":true,\"save\":\"{Escape(UI.ClientCitySave.Status)}\"}}";

                case "test_save":
                {
                    // Only the operator starting this local test process can choose
                    // the profile save. The pipe accepts no path or remote data.
                    string file = Environment.GetEnvironmentVariable("CS2M_TEST_SAVE");
                    if (GameManager.instance.gameMode != GameMode.MainMenu || GameManager.instance.isGameLoading ||
                        net.LocalPlayer.PlayerStatus != PlayerStatus.INACTIVE || string.IsNullOrEmpty(file) ||
                        Path.GetFileName(file) != file || !file.EndsWith(".cok", StringComparison.OrdinalIgnoreCase))
                        return "{\"ok\":false,\"error\":\"no test save enabled\"}";
                    string label = Path.GetFileNameWithoutExtension(file);
                    var candidates = AssetDatabase.global.GetAssets(default(SearchFilter<SaveGameMetadata>))
                        .Where(s => s != null && (string.Equals(s.name, label, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(Path.GetFileName(s.path), file, StringComparison.OrdinalIgnoreCase))).ToArray();
                    if (candidates.Length != 1)
                        return $"{{\"ok\":false,\"error\":\"expected one matching save, got {candidates.Length}\"}}";
                    TaskManager.instance.EnqueueTask("CS2M_TestSave", async () =>
                    {
                        await GameManager.instance.Load(GameMode.Game, Purpose.LoadGame, candidates[0]);
                    });
                    return "{\"ok\":true}";
                }

                case "new_game":
                {
                    string filter = parts.Length > 1 ? parts[1] : "Plains";
                    MapMetadata map = AssetDatabase.global.GetAssets(default(SearchFilter<MapMetadata>))
                        .FirstOrDefault(m => m != null && (string.IsNullOrEmpty(filter) ||
                            (m.name != null && m.name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)));
                    if (map == null)
                    {
                        map = AssetDatabase.global.GetAssets(default(SearchFilter<MapMetadata>))
                            .FirstOrDefault(m => m != null);
                    }
                    if (map == null)
                    {
                        return "{\"ok\":false,\"error\":\"no map metadata found\"}";
                    }

                    World w = World.DefaultGameObjectInjectionWorld;
                    var timeSys = w?.GetOrCreateSystemManaged<TimeSystem>();
                    if (timeSys != null)
                    {
                        timeSys.startingYear = DateTime.Now.Year;
                    }

                    string mapName = map.name ?? "Map";
                    TaskManager.instance.EnqueueTask("CS2M_NewGame", async () =>
                    {
                        await GameManager.instance.Load(GameMode.Game, Purpose.NewGame, map);
                    });
                    return $"{{\"ok\":true,\"loadingMap\":\"{Escape(mapName)}\"}}";
                }

                case "find_tile":
                {
                    World w = World.DefaultGameObjectInjectionWorld;
                    var em = w.EntityManager;
                    var terrain = w.GetOrCreateSystemManaged<TerrainSystem>();
                    TerrainHeightData hData = terrain.GetHeightData();
                    using EntityQuery q = em.CreateEntityQuery(new EntityQueryDesc
                    {
                        All = new[] { ComponentType.ReadOnly<MapTile>(), ComponentType.ReadOnly<Geometry>() },
                        None = new[] { ComponentType.ReadOnly<Native>(), ComponentType.ReadOnly<Deleted>() }
                    });
                    using NativeArray<Geometry> geoms = q.ToComponentDataArray<Geometry>(Allocator.Temp);
                    if (geoms.Length == 0)
                    {
                        return "{\"ok\":false,\"error\":\"no owned map tiles\"}";
                    }

                    // Pick owned tile with highest terrain elevation at center (dry land)
                    float3 best = geoms[0].m_CenterPosition;
                    float bestH = float.MinValue;
                    for (int i = 0; i < geoms.Length; i++)
                    {
                        float3 c = geoms[i].m_CenterPosition;
                        float h = TerrainUtils.SampleHeight(ref hData, c);
                        if (h > bestH)
                        {
                            bestH = h;
                            best = c;
                        }
                    }
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    return $"{{\"ok\":true,\"ownedTiles\":{geoms.Length},\"x\":{best.x.ToString("F2", inv)},\"y\":{bestH.ToString("F2", inv)},\"z\":{best.z.ToString("F2", inv)}}}";
                }

                case "fee":
                {
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    if (parts.Length < 3 || !int.TryParse(parts[1], out int res) ||
                        !float.TryParse(parts[2], System.Globalization.NumberStyles.Float, inv, out float val))
                    {
                        return "{\"ok\":false,\"error\":\"usage: fee <resourceInt> <value>\"}";
                    }

                    World w = World.DefaultGameObjectInjectionWorld;
                    var city = w?.GetOrCreateSystemManaged<CitySystem>();
                    if (city == null || city.City == Entity.Null) return "{\"ok\":false,\"error\":\"no City\"}";
                    DynamicBuffer<ServiceFee> fees = w.EntityManager.GetBuffer<ServiceFee>(city.City);
                    ServiceFeeSystem.SetFee((PlayerResource)res, fees, val);
                    return $"{{\"ok\":true,\"resource\":{res},\"value\":{ServiceFeeSystem.GetFee((PlayerResource)res, fees).ToString("F3", inv)}}}";
                }

                case "get_fee":
                {
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    if (parts.Length < 2 || !int.TryParse(parts[1], out int res))
                    {
                        return "{\"ok\":false,\"error\":\"usage: get_fee <resourceInt>\"}";
                    }

                    World w = World.DefaultGameObjectInjectionWorld;
                    var city = w?.GetOrCreateSystemManaged<CitySystem>();
                    if (city == null || city.City == Entity.Null) return "{\"ok\":false,\"error\":\"no City\"}";
                    DynamicBuffer<ServiceFee> fees = w.EntityManager.GetBuffer<ServiceFee>(city.City);
                    return $"{{\"ok\":true,\"resource\":{res},\"value\":{ServiceFeeSystem.GetFee((PlayerResource)res, fees).ToString("F3", inv)}}}";
                }

                case "name_city":
                {
                    string cityName = line.Length > 10 ? line.Substring(10) : "CS2M City";
                    World w = World.DefaultGameObjectInjectionWorld;
                    var toolbar = w?.GetExistingSystemManaged<ToolbarBottomUISystem>();
                    if (toolbar == null || ToolBusy(net)) return "{\"ok\":false,\"error\":\"no active city\"}";
                    HarmonyLib.AccessTools.DeclaredMethod(typeof(ToolbarBottomUISystem), "SetCityName")
                        .Invoke(toolbar, new object[] { cityName });
                    goto case "get_city_name";
                }

                case "get_city_name":
                {
                    World w = World.DefaultGameObjectInjectionWorld;
                    var config = w?.GetExistingSystemManaged<CityConfigurationSystem>();
                    if (config == null) return "{\"ok\":false,\"error\":\"no active city\"}";
                    return $"{{\"ok\":true,\"name\":\"{Escape(config.cityName)}\"}}";
                }

                case "test_tax":
                {
                    var tax = World.DefaultGameObjectInjectionWorld.GetOrCreateSystemManaged<TaxSystem>();
                    if (parts.Length == 2 && int.TryParse(parts[1], out int rate) && rate >= 0 && rate <= 20)
                    {
                        if (net.LocalPlayer.WaitingForEdits) return "{\"ok\":false,\"error\":\"busy\"}";
                        tax.Readers.Complete();
                        tax.TaxRate = rate;
                    }
                    return $"{{\"ok\":true,\"rate\":{tax.TaxRate}}}";
                }

                case "tax":
                {
                    if (parts.Length < 3 || !int.TryParse(parts[1], out int area) || !int.TryParse(parts[2], out int rate))
                    {
                        return "{\"ok\":false,\"error\":\"usage: tax <areaTypeInt> <rate>\"}";
                    }

                    var tax = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<TaxSystem>();
                    if (tax == null) return "{\"ok\":false,\"error\":\"no TaxSystem\"}";
                    tax.SetTaxRate((TaxAreaType)area, rate);
                    return $"{{\"ok\":true,\"area\":{area},\"rate\":{tax.GetTaxRate((TaxAreaType)area)}}}";
                }

                case "get_tax":
                {
                    if (parts.Length < 2 || !int.TryParse(parts[1], out int area))
                    {
                        return "{\"ok\":false,\"error\":\"usage: get_tax <areaTypeInt>\"}";
                    }

                    var tax = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<TaxSystem>();
                    if (tax == null) return "{\"ok\":false,\"error\":\"no TaxSystem\"}";
                    return $"{{\"ok\":true,\"area\":{area},\"rate\":{tax.GetTaxRate((TaxAreaType)area)}}}";
                }

                case "loan":
                {
                    if (parts.Length < 2 || !int.TryParse(parts[1], out int amount))
                    {
                        return "{\"ok\":false,\"error\":\"usage: loan <amount>\"}";
                    }

                    var loan = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<LoanSystem>();
                    if (loan == null) return "{\"ok\":false,\"error\":\"no LoanSystem\"}";
                    loan.ChangeLoan(amount);
                    return $"{{\"ok\":true,\"loan\":{loan.CurrentLoan.m_Amount}}}";
                }

                case "get_loan":
                {
                    var loan = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<LoanSystem>();
                    if (loan == null) return "{\"ok\":false,\"error\":\"no LoanSystem\"}";
                    return $"{{\"ok\":true,\"loan\":{loan.CurrentLoan.m_Amount}}}";
                }

                case "test_areas":
                {
                    var world = World.DefaultGameObjectInjectionWorld;
                    var reg = world.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
                    var em = world.EntityManager;
                    var rows = new List<string>();
                    using var query = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Areas.Node>(),
                        ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
                    using var all = query.ToEntityArray(Allocator.Temp);
                    foreach (var e in all)
                    {
                        if (!(em.HasComponent<Game.Areas.District>(e) || em.HasComponent<LeisureDistrict>(e))) continue;
                        var nodes = em.GetBuffer<Game.Areas.Node>(e, true);
                        reg.TryGetNetId(e, out var id);
                        string kind = em.HasComponent<LeisureDistrict>(e) ? "park" : "district";
                        rows.Add($"{{\"kind\":\"{kind}\",\"id\":{id},\"nodes\":{nodes.Length},\"key\":\"{Escape(reg.GetCanonicalKey(e))}\"}}");
                    }
                    return $"{{\"ok\":true,\"items\":[{string.Join(",", rows)}]}}";
                }

                case "test_networks":
                case "place_road":
                {
                    // place_road <x1> <z1> <x2> <z2> [exact prefab name]
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    float x1 = 0, z1 = 0, x2 = 0, z2 = 0;
                    if (verb == "place_road" && (parts.Length < 5 ||
                        !float.TryParse(parts[1], System.Globalization.NumberStyles.Float, inv, out x1) ||
                        !float.TryParse(parts[2], System.Globalization.NumberStyles.Float, inv, out z1) ||
                        !float.TryParse(parts[3], System.Globalization.NumberStyles.Float, inv, out x2) ||
                        !float.TryParse(parts[4], System.Globalization.NumberStyles.Float, inv, out z2)))
                    {
                        return "{\"ok\":false,\"error\":\"usage: place_road <x1> <z1> <x2> <z2> [prefab name]\"}";
                    }

                    if (verb == "place_road" && (!math.all(math.isfinite(new float4(x1, z1, x2, z2))) ||
                        math.distancesq(new float2(x1, z1), new float2(x2, z2)) < 0.01f))
                        return "{\"ok\":false,\"error\":\"invalid endpoints\"}";
                    string filter = parts.Length > 5 ? string.Join(" ", parts.Skip(5)) : "Alley";
                    World world = World.DefaultGameObjectInjectionWorld;
                    var em = world.EntityManager;
                    var prefabSys = world.GetOrCreateSystemManaged<PrefabSystem>();
                    var terrain = world.GetOrCreateSystemManaged<TerrainSystem>();

                    // Never substitute an arbitrary road when a test requests a specific network.
                    var choices = new List<string>();
                    Entity roadPrefabEntity = Entity.Null;
                    string chosenName = "";
                    using (EntityQuery q = em.CreateEntityQuery(ComponentType.ReadOnly<NetData>(), ComponentType.ReadOnly<PrefabData>()))
                    using (NativeArray<Entity> prefabs = q.ToEntityArray(Allocator.Temp))
                    {
                        foreach (Entity pe in prefabs)
                        {
                            if (!(prefabSys.GetPrefab<PrefabBase>(pe) is RoadPrefab or TrackPrefab or
                                PathwayPrefab or PowerLinePrefab or PipelinePrefab)) continue;
                            string pname = prefabSys.GetPrefabName(pe);
                            if (verb == "test_networks") choices.Add($"\"{Escape(pname)}\"");
                            if (string.Equals(pname, filter, StringComparison.OrdinalIgnoreCase))
                            {
                                roadPrefabEntity = pe;
                                chosenName = pname;
                                if (verb != "test_networks") break;
                            }
                        }
                    }

                    if (verb == "test_networks")
                        return $"{{\"ok\":true,\"names\":[{string.Join(",", choices)}]}}";
                    if (roadPrefabEntity == Entity.Null)
                    {
                        return "{\"ok\":false,\"error\":\"no matching network prefab\"}";
                    }

                    TerrainHeightData hData = terrain.GetHeightData();
                    float y1 = TerrainUtils.SampleHeight(ref hData, new float3(x1, 0f, z1));
                    float y2 = TerrainUtils.SampleHeight(ref hData, new float3(x2, 0f, z2));
                    float height = em.HasComponent<PipelineData>(roadPrefabEntity) ||
                        filter.IndexOf("Cable", StringComparison.OrdinalIgnoreCase) >= 0 ? -10f : 0f;
                    y1 += height;
                    y2 += height;
                    float3 p1 = new float3(x1, y1, z1);
                    float3 p2 = new float3(x2, y2, z2);
                    float3 dir = math.normalizesafe(p2 - p1, new float3(0f, 0f, 1f));
                    quaternion rot = quaternion.LookRotationSafe(dir, new float3(0f, 1f, 0f));
                    float len = math.distance(p1, p2);

                    Entity def = em.CreateEntity();
                    em.AddComponentData(def, new CreationDefinition
                    {
                        m_Prefab = roadPrefabEntity,
                        m_RandomSeed = 12345
                    });
                    em.AddComponentData(def, new NetCourse
                    {
                        m_StartPosition = new CoursePos
                        {
                            m_Position = p1,
                            m_Rotation = rot,
                            m_CourseDelta = 0f,
                            m_Flags = CoursePosFlags.IsFirst | CoursePosFlags.FreeHeight
                        },
                        m_EndPosition = new CoursePos
                        {
                            m_Position = p2,
                            m_Rotation = rot,
                            m_CourseDelta = 1f,
                            m_Flags = CoursePosFlags.IsLast | CoursePosFlags.FreeHeight
                        },
                        m_Curve = NetUtils.StraightCurve(p1, p2),
                        m_Elevation = new float2(height),
                        m_Length = len,
                        m_FixedIndex = -1
                    });
                    return RunTestTool(world, def, "NetTool", chosenName);
                }

                case "bulldoze_net":
                {
                    if (parts.Length < 2 || !ulong.TryParse(parts[1], out ulong netId))
                    {
                        return "{\"ok\":false,\"error\":\"usage: bulldoze_net <netId>\"}";
                    }

                    World world = World.DefaultGameObjectInjectionWorld;
                    var em = world.EntityManager;

                    var reg = world.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
                    if (!reg.TryGetEntity(netId, out Entity target) || em.HasComponent<Temp>(target) ||
                        em.HasComponent<Deleted>(target) || !reg.TryGetNetId(target, out ulong back) || back != netId)
                    {
                        return $"{{\"ok\":false,\"error\":\"netId {netId} not found\"}}";
                    }

                    Entity def = em.CreateEntity();
                    em.AddComponentData(def, new CreationDefinition
                    {
                        m_Original = target,
                        m_Flags = CreationFlags.Delete
                    });
                    if (em.HasComponent<Edge>(target) && em.HasComponent<Curve>(target))
                    {
                        Edge edge = em.GetComponentData<Edge>(target);
                        Bezier4x3 bez = em.GetComponentData<Curve>(target).m_Bezier;
                        NetCourse nc = new NetCourse
                        {
                            m_Curve = bez,
                            m_Length = MathUtils.Length(bez),
                            m_FixedIndex = em.HasComponent<Game.Net.Fixed>(target)
                                ? em.GetComponentData<Game.Net.Fixed>(target).m_Index : -1,
                            m_StartPosition = new CoursePos
                            {
                                m_Entity = edge.m_Start,
                                m_Position = bez.a,
                                m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(bez)),
                                m_CourseDelta = 0f
                            },
                            m_EndPosition = new CoursePos
                            {
                                m_Entity = edge.m_End,
                                m_Position = bez.d,
                                m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(bez)),
                                m_CourseDelta = 1f
                            }
                        };
                        em.AddComponentData(def, nc);
                    }
                    else if (em.HasComponent<Game.Objects.Transform>(target))
                    {
                        // GenerateObjectsSystem requires the same component as the native bulldozer.
                        var t = em.GetComponentData<Game.Objects.Transform>(target);
                        var obj = new ObjectDefinition
                        {
                            m_Position = t.m_Position, m_LocalPosition = t.m_Position,
                            m_Rotation = t.m_Rotation, m_LocalRotation = t.m_Rotation,
                            m_ParentMesh = -1, m_Probability = 100, m_PrefabSubIndex = -1
                        };
                        if (em.HasComponent<Game.Objects.Elevation>(target))
                        {
                            var elevation = em.GetComponentData<Game.Objects.Elevation>(target);
                            obj.m_Elevation = elevation.m_Elevation;
                            obj.m_ParentMesh = Game.Objects.ObjectUtils.GetSubParentMesh(elevation.m_Flags);
                        }
                        em.AddComponentData(def, obj);
                    }
                    return RunTestTool(world, def, "BulldozeTool", null, netId);
                }

                case "recent_edges":
                {
                    var reg = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
                    if (reg == null) return "{\"ok\":false,\"error\":\"no NetworkEntityRegistrySystem\"}";
                    List<ulong> ids = reg.GetRecentEdgeNetIds(10);
                    return $"{{\"ok\":true,\"edges\":[{string.Join(",", ids)}]}}";
                }

                case "place_tree":
                case "place_object":
                {
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    if (parts.Length < 3 ||
                        !float.TryParse(parts[1], System.Globalization.NumberStyles.Float, inv, out float x) ||
                        !float.TryParse(parts[2], System.Globalization.NumberStyles.Float, inv, out float z))
                    {
                        return "{\"ok\":false,\"error\":\"usage: place_tree <x> <z>\"}";
                    }

                    World world = World.DefaultGameObjectInjectionWorld;
                    var em = world.EntityManager;
                    var prefabSys = world.GetOrCreateSystemManaged<PrefabSystem>();
                    var terrain = world.GetOrCreateSystemManaged<TerrainSystem>();

                    if (!math.isfinite(x) || !math.isfinite(z)) return "{\"ok\":false,\"error\":\"invalid coordinates\"}";
                    Entity treePrefab = Entity.Null;
                    string chosen = "";
                    using (EntityQuery q = em.CreateEntityQuery(ComponentType.ReadOnly<TreeData>(), ComponentType.ReadOnly<PrefabData>()))
                    using (NativeArray<Entity> prefabs = q.ToEntityArray(Allocator.Temp))
                    {
                        if (prefabs.Length > 0)
                        {
                            treePrefab = prefabs[0];
                            chosen = prefabSys.GetPrefabName(treePrefab);
                        }
                    }

                    if (treePrefab == Entity.Null) return "{\"ok\":false,\"error\":\"no TreeData prefab\"}";

                    TerrainHeightData hData = terrain.GetHeightData();
                    float y = TerrainUtils.SampleHeight(ref hData, new float3(x, 0f, z));
                    float3 pos = new float3(x, y, z);

                    Entity def = em.CreateEntity();
                    em.AddComponentData(def, new CreationDefinition
                    {
                        m_Prefab = treePrefab,
                        m_RandomSeed = 4242
                    });
                    em.AddComponentData(def, new ObjectDefinition
                    {
                        m_Position = pos,
                        m_LocalPosition = pos,
                        m_Scale = new float3(1f, 1f, 1f),
                        m_Rotation = quaternion.identity,
                        m_LocalRotation = quaternion.identity,
                        m_Elevation = 0f,
                        m_Intensity = 1f,
                        m_Age = 0.5f,
                        m_ParentMesh = -1,
                        m_PrefabSubIndex = -1,
                        m_Probability = 100
                    });
                    return RunTestTool(world, def, "ObjectTool", chosen);
                }

                case "place_area":
                {
                    if (parts.Length != 4 || !(parts[1] is "district" or "park") ||
                        !int.TryParse(parts[2], out int x) || !int.TryParse(parts[3], out int z) ||
                        x < -8000 || x > 8000 || z < -8000 || z > 8000)
                        return "{\"ok\":false,\"error\":\"usage: place_area district|park <x> <z>\"}";
                    string name = parts[1] == "park" ? "ParkArea" : "District Area";
                    var world = World.DefaultGameObjectInjectionWorld;
                    var em = world.EntityManager;
                    var prefabs = world.GetOrCreateSystemManaged<PrefabSystem>();
                    Entity prefab = Entity.Null;
                    using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PrefabData>()))
                    using (var all = query.ToEntityArray(Allocator.Temp))
                    {
                        foreach (var e in all)
                            if (prefabs.GetPrefabName(e) == name && prefabs.GetPrefab<PrefabBase>(e) is AreaPrefab)
                            {
                                prefab = e;
                                break;
                            }
                    }
                    if (prefab == Entity.Null) return "{\"ok\":false,\"error\":\"area prefab unavailable\"}";
                    var heights = world.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData();
                    var def = em.CreateEntity();
                    em.AddComponentData(def, new CreationDefinition { m_Prefab = prefab, m_RandomSeed = 42 });
                    var nodes = em.AddBuffer<Game.Areas.Node>(def);
                    foreach (var delta in new[] { new int2(0,0), new int2(0,100), new int2(100,100), new int2(100,0) })
                    {
                        float3 p = new float3(x + delta.x, 0, z + delta.y);
                        p.y = TerrainUtils.SampleHeight(ref heights, p);
                        nodes.Add(new Game.Areas.Node(p, 0));
                    }
                    em.AddComponent<Updated>(def);
                    return RunTestTool(world, def, "Area Tool", name);
                }

                case "city_policy":
                {
                    if (parts.Length < 3)
                    {
                        return "{\"ok\":false,\"error\":\"usage: city_policy <nameFilter> <0|1>\"}";
                    }

                    string filter = parts[1];
                    bool active = parts[2] == "1" || parts[2].Equals("true", StringComparison.OrdinalIgnoreCase);
                    World w = World.DefaultGameObjectInjectionWorld;
                    var em = w.EntityManager;
                    var prefabSys = w.GetOrCreateSystemManaged<PrefabSystem>();
                    var policies = w.GetOrCreateSystemManaged<PoliciesUISystem>();

                    Entity policyEntity = Entity.Null;
                    string chosen = "";
                    using (EntityQuery q = em.CreateEntityQuery(ComponentType.ReadOnly<PolicyData>(), ComponentType.ReadOnly<PrefabData>()))
                    using (NativeArray<Entity> prefabs = q.ToEntityArray(Allocator.Temp))
                    {
                        foreach (Entity pe in prefabs)
                        {
                            string pn = prefabSys.GetPrefabName(pe);
                            if (pn != null && pn.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                policyEntity = pe;
                                chosen = pn;
                                break;
                            }
                        }
                    }

                    if (policyEntity == Entity.Null) return "{\"ok\":false,\"error\":\"policy not found\"}";
                    policies.SetCityPolicy(policyEntity, active, 0f);
                    return $"{{\"ok\":true,\"policy\":\"{Escape(chosen)}\",\"active\":{(active ? "true" : "false")}}}";
                }

                case "has_city_policy":
                {
                    if (parts.Length < 2) return "{\"ok\":false,\"error\":\"usage: has_city_policy <nameFilter>\"}";
                    string filter = parts[1];
                    World w = World.DefaultGameObjectInjectionWorld;
                    var em = w.EntityManager;
                    var city = w.GetOrCreateSystemManaged<CitySystem>();
                    var prefabSys = w.GetOrCreateSystemManaged<PrefabSystem>();
                    bool found = false;
                    if (city != null && city.City != Entity.Null && em.HasBuffer<Policy>(city.City))
                    {
                        DynamicBuffer<Policy> buf = em.GetBuffer<Policy>(city.City, true);
                        for (int i = 0; i < buf.Length; i++)
                        {
                            string pn = prefabSys.GetPrefabName(buf[i].m_Policy);
                            if (pn != null && pn.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 &&
                                (buf[i].m_Flags & PolicyFlags.Active) != 0)
                            {
                                found = true;
                                break;
                            }
                        }
                    }
                    return $"{{\"ok\":true,\"active\":{(found ? "true" : "false")}}}";
                }

                default:
                    return $"{{\"ok\":false,\"error\":\"unknown command: {Escape(verb)}\"}}";
            }
        }

        private static string Bool(bool value) => value ? "true" : "false";

        private static bool ToolBusy(NetworkInterface net)
        {
            if (!ToolSyncState.CanCompareWorld || ToolSyncState.RemoteFrame || ToolSyncState.PendingLocalAction != null ||
                IgnoreHelper.Instance.IsIgnored() ||
                (net.LocalPlayer.PlayerType != PlayerType.NONE && net.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING))
                return true;
            World world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !world.IsCreated || GameManager.instance?.gameMode != GameMode.Game ||
                GameManager.instance.isGameLoading) return true;
            var em = world.EntityManager;
            // ApplyTool and ClearTool act on the shared preview. Never consume a human's
            // uncommitted placement or mix a synthetic action with a replay.
            using var temps = em.CreateEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.Exclude<Deleted>());
            if (!temps.IsEmptyIgnoreFilter) return true;
            using var defs = em.CreateEntityQuery(ComponentType.ReadOnly<CreationDefinition>(), ComponentType.Exclude<Deleted>());
            using var active = defs.ToComponentDataArray<CreationDefinition>(Allocator.Temp);
            foreach (var def in active)
                if ((def.m_Flags & CreationFlags.Permanent) == 0) return true;
            return false;
        }

        private static string RunTestTool(World world, Entity def, string tool, string prefab, ulong netId = 0)
        {
            // This hook runs in PreSimulation. Do not nest the game's Modification,
            // ApplyTool and cleanup systems inside it. Let PostTool consume the
            // serialized batch and validate the generated preview on the next frame.
            var em = world.EntityManager;
            int captured;
            uint seq = ToolSyncState.NextActionSeq;
            try
            {
                var capture = world.GetOrCreateSystemManaged<ToolSyncCaptureSystem>();
                captured = capture.RequestAuthoritative(tool);
            }
            finally
            {
                if (em.Exists(def)) em.DestroyEntity(def);
            }
            var detail = netId == 0 ? $"\"prefab\":\"{Escape(prefab)}\"" : $"\"requestedNetId\":{netId}";
            if (captured <= 0) return "{\"ok\":false,\"error\":\"capture rejected\"}";
            return $"{{\"ok\":true,{detail},\"deferred\":true,\"seq\":{seq},\"captured\":{captured}}}";
        }

        private static string Nearby(string[] parts)
        {
            string kind = parts.Length > 4 ? parts[4].ToLowerInvariant() : "all";
            if (parts.Length < 4 || parts.Length > 5 || kind is not ("tree" or "road" or "all") ||
                !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
                !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z) ||
                !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float radius) ||
                !math.all(math.isfinite(new float3(x, z, radius))) || radius < 0)
                return "{\"ok\":false,\"error\":\"usage: nearby <x> <z> <radius> [tree|road|all]\"}";
            World world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !world.IsCreated || GameManager.instance?.gameMode != GameMode.Game)
                return "{\"ok\":false,\"error\":\"no city\"}";
            var em = world.EntityManager;
            var reg = world.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            var center = new float2(x, z);
            var results = new List<(float distance, ulong id, Entity entity, string type, float2 position)>();

            // Scan component chunks, including unbound objects. Registering them for
            // this query would hide the very mismatch the test is trying to detect.
            if (kind != "road")
            {
                using var trees = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Objects.Tree>(),
                    ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.Exclude<Temp>(),
                    ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Owner>());
                trees.CompleteDependency();
                var ids = em.GetEntityTypeHandle();
                var type = em.GetComponentTypeHandle<Game.Objects.Transform>(true);
                using var chunks = trees.ToArchetypeChunkArray(Allocator.Temp);
                foreach (var chunk in chunks)
                {
                    var entities = chunk.GetNativeArray(ids);
                    var transforms = chunk.GetNativeArray(ref type);
                    for (int i = 0; i < entities.Length; ++i)
                    {
                        float2 p = transforms[i].m_Position.xz;
                        float d = math.distancesq(p, center);
                        if (d > radius * radius) continue;
                        reg.TryGetNetId(entities[i], out ulong id);
                        results.Add((d, id, entities[i], "tree", p));
                    }
                }
            }
            if (kind != "tree")
            {
                using var roads = em.CreateEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Road>(),
                    ComponentType.ReadOnly<Curve>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>(),
                    ComponentType.Exclude<Owner>());
                roads.CompleteDependency();
                var ids = em.GetEntityTypeHandle();
                var type = em.GetComponentTypeHandle<Curve>(true);
                using var chunks = roads.ToArchetypeChunkArray(Allocator.Temp);
                foreach (var chunk in chunks)
                {
                    var entities = chunk.GetNativeArray(ids);
                    var curves = chunk.GetNativeArray(ref type);
                    for (int i = 0; i < entities.Length; ++i)
                    {
                        var curve = curves[i].m_Bezier.xz;
                        float d = MathUtils.Distance(curve, center, out float t);
                        if (d > radius) continue;
                        reg.TryGetNetId(entities[i], out ulong id);
                        results.Add((d * d, id, entities[i], "road", MathUtils.Position(curve, t)));
                    }
                }
            }

            const int limit = 512;
            var items = results.OrderBy(item => item.distance).ThenBy(item => item.id).Take(limit).Select(item =>
                FormattableString.Invariant($"{{\"netId\":{item.id},\"type\":\"{item.type}\",\"x\":{item.position.x:R},\"z\":{item.position.y:R},\"key\":\"{Escape(reg.GetCanonicalKey(item.entity))}\"}}"));
            return $"{{\"ok\":true,\"count\":{results.Count},\"truncated\":{Bool(results.Count > limit)},\"items\":[{string.Join(",", items)}]}}";
        }

        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
        }

        public void Dispose()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _cts?.Dispose();
            _cts = null;
            _listener = null;
        }
    }
}
