using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CS2M.API;
using CS2M.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using CS2M.Systems;
using Game.SceneFlow;
using Game.Simulation;
using Unity.Entities;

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
                    WorldChecksumReport r = reg.ComputeWorldChecksum();
                    return $"{{\"ok\":true,\"registered\":{r.RegisteredCount},\"roadNodes\":{r.RoadNodeCount},\"roadEdges\":{r.RoadEdgeCount},\"buildings\":{r.BuildingCount},\"zoneBlocks\":{r.ZoneBlockCount},\"areas\":{r.AreaCount},\"routes\":{r.RouteCount},\"trees\":{r.TreeCount},\"money\":{r.Money},\"frameIndex\":{r.FrameIndex},\"hash\":\"{r.Hash:x16}\"}}";
                }

                case "resync":
                {
                    CommandInternal.Instance.SendToServer(new ResyncRequestCommand());
                    return "{\"ok\":true}";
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
