using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
    internal sealed class TestPipeServer : IDisposable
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
                    string reply = completed == req.Response.Task
                        ? await req.Response.Task
                        : "{\"ok\":false,\"error\":\"timeout\"}";
                    await writer.WriteLineAsync(reply);
                }
            }
        }

        /// <summary>
        ///     Must be called on Unity's main thread (from NetworkingSystem.OnUpdate).
        /// </summary>
        public void Poll()
        {
            while (_queue.TryDequeue(out PendingRequest req))
            {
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

            switch (verb)
            {
                case "ping":
                    return "{\"ok\":true,\"pong\":true}";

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
                    CommandInternal.Instance.SendToServer(new ResyncRequestCommand());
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
                    var city = w?.GetOrCreateSystemManaged<CitySystem>();
                    var names = w?.GetOrCreateSystemManaged<NameSystem>();
                    if (city == null || names == null || city.City == Entity.Null) return "{\"ok\":false,\"error\":\"no City/NameSystem\"}";
                    names.SetCustomName(city.City, cityName);
                    return $"{{\"ok\":true,\"name\":\"{Escape(names.GetRenderedLabelName(city.City))}\"}}";
                }

                case "get_city_name":
                {
                    World w = World.DefaultGameObjectInjectionWorld;
                    var city = w?.GetOrCreateSystemManaged<CitySystem>();
                    var names = w?.GetOrCreateSystemManaged<NameSystem>();
                    if (city == null || names == null || city.City == Entity.Null) return "{\"ok\":false,\"error\":\"no City/NameSystem\"}";
                    return $"{{\"ok\":true,\"name\":\"{Escape(names.GetRenderedLabelName(city.City))}\"}}";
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

                case "place_road":
                {
                    // place_road <x1> <z1> <x2> <z2> [prefabFilter]
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    if (parts.Length < 5 ||
                        !float.TryParse(parts[1], System.Globalization.NumberStyles.Float, inv, out float x1) ||
                        !float.TryParse(parts[2], System.Globalization.NumberStyles.Float, inv, out float z1) ||
                        !float.TryParse(parts[3], System.Globalization.NumberStyles.Float, inv, out float x2) ||
                        !float.TryParse(parts[4], System.Globalization.NumberStyles.Float, inv, out float z2))
                    {
                        return "{\"ok\":false,\"error\":\"usage: place_road <x1> <z1> <x2> <z2> [prefabFilter]\"}";
                    }

                    string filter = parts.Length > 5 ? parts[5] : "Alley";
                    World world = World.DefaultGameObjectInjectionWorld;
                    var em = world.EntityManager;
                    var prefabSys = world.GetOrCreateSystemManaged<PrefabSystem>();
                    var updateSys = world.GetOrCreateSystemManaged<UpdateSystem>();
                    var modSys = world.GetOrCreateSystemManaged<ModificationSystem>();
                    var barrier = world.GetOrCreateSystemManaged<ToolOutputBarrier>();
                    var capture = world.GetOrCreateSystemManaged<ToolSyncCaptureSystem>();
                    var terrain = world.GetOrCreateSystemManaged<TerrainSystem>();
                    var reg = world.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();

                    // Find matching RoadPrefab entity
                    Entity roadPrefabEntity = Entity.Null;
                    string chosenName = "";
                    using (EntityQuery q = em.CreateEntityQuery(ComponentType.ReadOnly<RoadData>(), ComponentType.ReadOnly<PrefabData>()))
                    using (NativeArray<Entity> prefabs = q.ToEntityArray(Allocator.Temp))
                    {
                        foreach (Entity pe in prefabs)
                        {
                            string pname = prefabSys.GetPrefabName(pe);
                            if (roadPrefabEntity == Entity.Null)
                            {
                                roadPrefabEntity = pe;
                                chosenName = pname;
                            }
                            if (!string.IsNullOrEmpty(filter) && pname != null &&
                                pname.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                roadPrefabEntity = pe;
                                chosenName = pname;
                                break;
                            }
                        }
                    }

                    if (roadPrefabEntity == Entity.Null)
                    {
                        return "{\"ok\":false,\"error\":\"no RoadData prefab found\"}";
                    }

                    TerrainHeightData hData = terrain.GetHeightData();
                    float y1 = TerrainUtils.SampleHeight(ref hData, new float3(x1, 0f, z1));
                    float y2 = TerrainUtils.SampleHeight(ref hData, new float3(x2, 0f, z2));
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
                        m_Elevation = float2.zero,
                        m_Length = len,
                        m_FixedIndex = -1
                    });
                    em.AddComponentData(def, default(Updated));

                    // Run exact native Temp -> CleanUp -> Capture -> ApplyTool -> Modification -> CleanUp pipeline
                    var prepClean = world.GetOrCreateSystemManaged<PrepareCleanUpSystem>();
                    var clean = world.GetOrCreateSystemManaged<CleanUpSystem>();

                    modSys.Update();
                    prepClean.Update();
                    clean.Update();

                    int tempCount;
                    int errorCount;
                    using (EntityQuery tq = em.CreateEntityQuery(ComponentType.ReadOnly<Temp>()))
                    {
                        tempCount = tq.CalculateEntityCount();
                    }
                    using (EntityQuery eq = em.CreateEntityQuery(ComponentType.ReadOnly<Error>()))
                    {
                        errorCount = eq.CalculateEntityCount();
                    }

                    int captured = capture.CaptureDefinitionsNow("NetTool");
                    barrier.AllowUsage();
                    updateSys.Update(SystemUpdatePhase.ApplyTool);
                    barrier.Update();
                    if (em.Exists(def)) em.DestroyEntity(def);
                    modSys.Update();
                    prepClean.Update();
                    clean.Update();

                    return $"{{\"ok\":true,\"prefab\":\"{Escape(chosenName)}\",\"tempCount\":{tempCount},\"errorCount\":{errorCount},\"captured\":{captured},\"registered\":{reg.RegisteredCount}}}";
                }

                case "bulldoze_net":
                {
                    if (parts.Length < 2 || !ulong.TryParse(parts[1], out ulong netId))
                    {
                        return "{\"ok\":false,\"error\":\"usage: bulldoze_net <netId>\"}";
                    }

                    World world = World.DefaultGameObjectInjectionWorld;
                    var em = world.EntityManager;
                    var updateSys = world.GetOrCreateSystemManaged<UpdateSystem>();
                    var modSys = world.GetOrCreateSystemManaged<ModificationSystem>();
                    var barrier = world.GetOrCreateSystemManaged<ToolOutputBarrier>();
                    var capture = world.GetOrCreateSystemManaged<ToolSyncCaptureSystem>();
                    var reg = world.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();

                    if (!reg.TryGetEntity(netId, out Entity target) || !em.Exists(target))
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
                            m_FixedIndex = -1,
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
                    em.AddComponentData(def, default(Updated));

                    var prepClean = world.GetOrCreateSystemManaged<PrepareCleanUpSystem>();
                    var clean = world.GetOrCreateSystemManaged<CleanUpSystem>();

                    modSys.Update();
                    prepClean.Update();
                    clean.Update();

                    int captured = capture.CaptureDefinitionsNow("BulldozeTool");
                    barrier.AllowUsage();
                    updateSys.Update(SystemUpdatePhase.ApplyTool);
                    barrier.Update();
                    if (em.Exists(def)) em.DestroyEntity(def);
                    modSys.Update();
                    prepClean.Update();
                    clean.Update();

                    return $"{{\"ok\":true,\"deletedNetId\":{netId},\"captured\":{captured},\"registered\":{reg.RegisteredCount}}}";
                }

                case "recent_edges":
                {
                    var reg = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
                    if (reg == null) return "{\"ok\":false,\"error\":\"no NetworkEntityRegistrySystem\"}";
                    List<ulong> ids = reg.GetRecentEdgeNetIds(10);
                    return $"{{\"ok\":true,\"edges\":[{string.Join(",", ids)}]}}";
                }

                case "place_object":
                {
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    if (parts.Length < 3 ||
                        !float.TryParse(parts[1], System.Globalization.NumberStyles.Float, inv, out float x) ||
                        !float.TryParse(parts[2], System.Globalization.NumberStyles.Float, inv, out float z))
                    {
                        return "{\"ok\":false,\"error\":\"usage: place_object <x> <z>\"}";
                    }

                    World world = World.DefaultGameObjectInjectionWorld;
                    var em = world.EntityManager;
                    var prefabSys = world.GetOrCreateSystemManaged<PrefabSystem>();
                    var updateSys = world.GetOrCreateSystemManaged<UpdateSystem>();
                    var modSys = world.GetOrCreateSystemManaged<ModificationSystem>();
                    var barrier = world.GetOrCreateSystemManaged<ToolOutputBarrier>();
                    var capture = world.GetOrCreateSystemManaged<ToolSyncCaptureSystem>();
                    var terrain = world.GetOrCreateSystemManaged<TerrainSystem>();
                    var reg = world.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
                    var prepClean = world.GetOrCreateSystemManaged<PrepareCleanUpSystem>();
                    var clean = world.GetOrCreateSystemManaged<CleanUpSystem>();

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
                        m_Probability = 100
                    });
                    em.AddComponentData(def, default(Updated));

                    modSys.Update();
                    prepClean.Update();
                    clean.Update();

                    int captured = capture.CaptureDefinitionsNow("ObjectTool");
                    barrier.AllowUsage();
                    updateSys.Update(SystemUpdatePhase.ApplyTool);
                    barrier.Update();
                    if (em.Exists(def)) em.DestroyEntity(def);
                    modSys.Update();
                    prepClean.Update();
                    clean.Update();

                    return $"{{\"ok\":true,\"prefab\":\"{Escape(chosen)}\",\"captured\":{captured},\"registered\":{reg.RegisteredCount}}}";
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
