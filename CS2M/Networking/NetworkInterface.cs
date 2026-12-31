using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Colossal;
using CS2M.API;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Helpers;
using CS2M.Mods;
using CS2M.Systems;
using Game;
using Game.SceneFlow;
using LiteNetLib;
using Unity.Entities;

namespace CS2M.Networking
{
    public class NetworkInterface
    {
        public delegate void OnPlayerConnected(Player player);
        public delegate void OnPlayerDisconnected(Player player);
        public delegate void OnPlayerJoined(Player player);
        public delegate void OnPlayerLeft(Player player);

        private int _nextTransferId;
        private WorldSnapshot _lastSnapshot;
        private byte[] _lastSnapshotKey;
        internal ConstructionJournal Journal { get; } = new();

        private static NetworkInterface _instance;
        private int _nextPlayerId = 1;

        public readonly LocalPlayer LocalPlayer = new();

        /// <summary>
        ///     Players connected on the network level (handshake passed, possibly still downloading map).
        /// </summary>
        public List<Player> PlayerListConnected = new();

        /// <summary>
        ///     Players actively joined in gameplay.
        /// </summary>
        public List<Player> PlayerListJoined = new();
        internal bool IsTransferringWorld => PlayerListConnected.Any(p => p is RemotePlayer { Upload: not null });

        public NetworkInterface()
        {
            ResetPlayerLists();
            LocalPlayer.PlayerStatusChangedEvent += (_, current) =>
            {
                if (current == PlayerStatus.INACTIVE && LocalPlayer.PlayerType == PlayerType.CLIENT)
                    ResetPlayerLists();
            };
        }

        public static NetworkInterface Instance => _instance ??= new NetworkInterface();

        public event OnPlayerConnected PlayerConnectedEvent;
        public event OnPlayerDisconnected PlayerDisconnectedEvent;
        public event OnPlayerJoined PlayerJoinedEvent;
        public event OnPlayerLeft PlayerLeftEvent;

        public void ResetPlayerLists()
        {
            _lastSnapshot = null;
            _lastSnapshotKey = null;
            Journal.Clear();
            foreach (var remote in PlayerListConnected.OfType<RemotePlayer>()) remote.CancelTransfer();
            PlayerListConnected.Clear();
            PlayerListJoined.Clear();
            PlayerListConnected.Add(LocalPlayer);
            PlayerListJoined.Add(LocalPlayer);
            _nextPlayerId = 1;
        }

        public void OnUpdate()
        {
            if (LocalPlayer.PlayerType == PlayerType.SERVER)
            {
                for (int i = 0; i < PlayerListConnected.Count; i++)
                {
                    if (PlayerListConnected[i] is RemotePlayer { Upload: { Draining: true, AwaitingAck: false } upload } player &&
                        player.NetPeer?.ConnectionState == ConnectionState.Connected)
                        FinishLoading(player, upload.Id);
                }
            }
            LocalPlayer.OnUpdate();
        }

        public void Connect(ConnectionConfig connectionConfig)
        {
            LocalPlayer.GetServerInfo(connectionConfig);
        }

        public void UpdateLocalPlayerUsername(string username)
        {
            LocalPlayer.UpdateUsername(username);
        }

        // The game switches to Game mode before its initial simulation warmup
        // completes. A save taken then misses the remaining host-only frames.
        internal static bool CanHostCity(GameMode mode, bool loading) => mode == GameMode.Game && !loading;

        internal static bool CityReady => GameManager.instance is { } game &&
            CanHostCity(game.gameMode, game.isGameLoading) && !game.terminationToken.IsCancellationRequested;

        public void StartServer(ConnectionConfig connectionConfig)
        {
            if (!LocalPlayer.CanStartSession || connectionConfig?.HasValidPort != true || !CityReady) return;
            ResetPlayerLists();
            LocalPlayer.PlayerId = 0;
            Command.LocalPlayerId = 0;
            try
            {
                World.DefaultGameObjectInjectionWorld?
                    .GetOrCreateSystemManaged<NetworkEntityRegistrySystem>()
                    .EnsureAllPersistentEntitiesRegistered();
                if (LocalPlayer.Playing(connectionConfig)) HostRecovery.Start();
                else LocalPlayer.PlayerId = Command.LocalPlayerId = -1;
            }
            catch (Exception ex)
            {
                Log.Warn($"[Host] Could not start server on UDP port {connectionConfig.Port}. {ex}");
                StopServer();
            }
        }

        public void StopServer()
        {
            LocalPlayer.Inactive();
            ResetPlayerLists();
        }

        public void SendToAll(CommandBase message)
        {
            LocalPlayer.SendToAll(message);
        }

        public void SendToClient(Player player, CommandBase message)
        {
            if (player is RemotePlayer remotePlayer)
            {
                LocalPlayer.SendToClient(remotePlayer.NetPeer, message);
            }
            else
            {
                Log.Warn("Trying to send packet to non-remote player, ignoring.");
            }
        }

        public void SendToServer(CommandBase message)
        {
            LocalPlayer.SendToServer(message);
        }

        public void SendToClients(CommandBase message)
        {
            LocalPlayer.SendToClients(message);
        }

        public void SendToOtherClients(CommandBase message, Player exclude)
        {
            NetPeer excludePeer = (exclude as RemotePlayer)?.NetPeer;
            LocalPlayer.SendToOtherClients(message, excludePeer);
        }

        // LiteNetLib recycles numeric peer IDs. A delayed event from the
        // previous connection must not match the new occupant of the slot.
        private static RemotePlayer FindPeer(List<Player> players, NetPeer peer)
        {
            if (peer == null) return null;
            for (int i = 0; i < players.Count; i++)
                if (players[i] is RemotePlayer remote && ReferenceEquals(remote.NetPeer, peer)) return remote;
            return null;
        }

        public RemotePlayer GetPlayerByPeer(NetPeer peer) => FindPeer(PlayerListConnected, peer);

        public RemotePlayer GetPlayerById(int playerId)
        {
            return PlayerListConnected
                .OfType<RemotePlayer>()
                .FirstOrDefault(p => p.PlayerId == playerId);
        }

        public bool IsPeerConnected(NetPeer peer)
        {
            return GetPlayerByPeer(peer) != null;
        }

        public bool IsPeerJoined(NetPeer peer) => FindPeer(PlayerListJoined, peer) != null;

        public RemotePlayer CreateConnectedPlayer(NetPeer peer, string username)
        {
            int assignedId = _nextPlayerId++;
            return new RemotePlayer(peer, assignedId, username, PlayerType.CLIENT);
        }

        public void PlayerConnected(RemotePlayer player)
        {
            Log.Info($"RemotePlayer '{player.Username}' (PlayerId={player.PlayerId}) connected.");
            PlayerListConnected.Add(player);
            PlayerConnectedEvent?.Invoke(player);
            SendWorldToPlayer(player);
        }

        public void SendWorldToPlayer(RemotePlayer player)
        {
            if (player?.NetPeer == null || player.Upload != null || !PlayerListConnected.Contains(player) ||
                LocalPlayer.PlayerType != PlayerType.SERVER || player.NetPeer.ConnectionState != ConnectionState.Connected) return;

            var upload = new WorldUpload(++_nextTransferId);
            bool Active() => player.Upload == upload && !upload.Stopped.IsCancellationRequested &&
                player.NetPeer.ConnectionState == ConnectionState.Connected;
            player.Upload = upload;
            player.SetStatus(PlayerStatus.DOWNLOADING_MAP);
            TaskManager.instance.EnqueueTask("CS2M_WorldTransfer", async () =>
            {
                try
                {
                    if (!Active()) return;
                    var world = World.DefaultGameObjectInjectionWorld;
                    var helper = world.GetOrCreateSystemManaged<SaveLoadHelper>();
                    // Capture on the game thread while road geometry is in its
                    // normal form. Inside the serializer it can be transient.
                    byte[] documents = null;
                    long? documentRevision = null;
                    void Prepare()
                    {
                        documentRevision = ModDocuments.RequiredSchemas.Any() ? Journal.Revision : (long?)null;
                        documents = ModDocumentSnapshot.Capture();
                    }
                    SlicedPacketStream stream;
                    for (int attempt = 0; ; attempt++)
                    {
                        bool captured = false;
                        stream = await helper.SaveGame(WorldDownload.BlockSize, () =>
                        {
                            captured = upload.MarkSnapshotWritten(Journal.Revision, documentRevision);
                        }, upload.Stopped, Prepare);
                        if (!Active())
                        {
                            stream.Clear();
                            return;
                        }
                        if (captured) break;
                        stream.Clear();
                        if (attempt >= 2) throw new InvalidOperationException("City changed during document capture");
                    }

                    HostRecovery.Snapshot(stream, upload.SnapshotRevision);
                    var blocks = WorldDownload.WithDocuments(stream.GetSlices(), documents);
                    int transferBytes = checked((int)stream.Length + documents.Length);
                    bool patches = WorldUpload.UseFramePatches(player.NetPeer.Address);
                    var city = WorldCacheFiles.CityKey(Game.PSI.Telemetry.GetCurrentSession());
                    var key = WorldCacheFiles.HostKey(city, player.Username);
                    var store = new WorldSnapshotStore(System.IO.Path.Combine(
                        UnityEngine.Application.persistentDataPath, "ModsData", "CS2M"));
                    var previous = patches && (key == null ? _lastSnapshotKey == null :
                        _lastSnapshotKey != null && key.SequenceEqual(_lastSnapshotKey)) ? _lastSnapshot : null;
                    string source = previous == null ? "none" : "memory";
                    var manifest = await Task.Run(() =>
                    {
                        if (patches && key != null && previous == null && transferBytes <= WorldSnapshot.Limit)
                        {
                            previous = store.Load(key);
                            if (previous != null) source = "disk";
                        }
                        return upload.Prepare(blocks, transferBytes, previous, patches, documents.Length);
                    });
                    if (!Active()) return;
                    bool offered = upload.OfferTcp(manifest, player.NetPeer.Address, LocalPlayer.LocalPort, blocks);
                    Log.Info($"[WorldTransfer] #{upload.Id} manifest {manifest.Manifest.TotalBytes} bytes, TCP offered={offered}, city cache={city != null}, patch base={source}, delta offered={upload.DeltaOffer != null}.");
                    // Older 1.3.2 clients ignore unknown transfer kinds. Keep the manifest
                    // byte-compatible and send optional metadata first on the same ordered lane.
                    if (city != null) LocalPlayer.SendToClient(player.NetPeer, new WorldTransferCommand
                    {
                        Kind = WorldTransferKind.CityKey, TransferId = upload.Id, Payload = city
                    });
                    if (upload.DeltaOffer != null) LocalPlayer.SendToClient(player.NetPeer, upload.DeltaOffer);
                    LocalPlayer.SendToClient(player.NetPeer, manifest);
                    string summary = await Task.Run(() => upload.SendAsync(player.NetPeer, blocks, CommandInternal.Instance.Serialize));
                    Log.Info(summary);
                    if (Active())
                    {
                        player.SetStatus(PlayerStatus.LOADING_MAP);
                        if (upload.Snapshot != null)
                        {
                            _lastSnapshotKey = key;
                            _lastSnapshot = upload.Snapshot;
                            if (key != null) await Task.Run(() => store.Save(key, upload.Snapshot));
                        }
                    }
                }
                catch (OperationCanceledException) when (!Active())
                {
                    // A disconnect cancels only this peer's transfer.
                }
                catch (Exception ex)
                {
                    Log.Error($"[WorldTransfer] Failed transferring world to '{player.Username}'", ex);
                    if (Active()) player.Disconnect();
                }
            });
        }

        public void HandlePreconditionsSuccess(PreconditionsSuccessCommand cmd)
        {
            if (LocalPlayer.PlayerType != PlayerType.CLIENT ||
                LocalPlayer.PlayerStatus != PlayerStatus.CONNECTION_ESTABLISHED) return;
            ResetPlayerLists();
            LocalPlayer.PlayerId = cmd.AssignedPlayerId;
            LocalPlayer.EnterCitySession(cmd.CitySession);
            Command.LocalPlayerId = cmd.AssignedPlayerId;

            if (cmd.JoinedPlayerIds != null && cmd.JoinedPlayerNames != null)
            {
                int count = Math.Min(cmd.JoinedPlayerIds.Count, cmd.JoinedPlayerNames.Count);
                for (int i = 0; i < count; i++)
                {
                    int pid = cmd.JoinedPlayerIds[i];
                    if (pid == LocalPlayer.PlayerId) continue;

                    var remote = new RemotePlayer(pid, cmd.JoinedPlayerNames[i],
                        pid == 0 ? PlayerType.SERVER : PlayerType.CLIENT);
                    remote.SetStatus(PlayerStatus.PLAYING);
                    PlayerListConnected.Add(remote);
                    PlayerListJoined.Add(remote);
                }
            }

            LocalPlayer.WaitingToJoin();
        }

        public void HandleClientLevelLoaded(int playerId, int transferId)
        {
            if (LocalPlayer.PlayerType != PlayerType.SERVER)
            {
                return;
            }

            RemotePlayer player = GetPlayerById(playerId);
            if (player == null)
            {
                Log.Warn($"HandleClientLevelLoaded: unknown playerId {playerId}");
                return;
            }

            if (player.Upload?.Draining != true) FinishLoading(player, transferId);
        }

        private void FinishLoading(RemotePlayer player, int transferId)
        {
            // Queue the backlog on the same ordered channel as live commands, before
            // advertising the player as joined or releasing the simulation barrier.
            if (!player.FinishWorldTransfer(transferId, out int sent))
            {
                var upload = player.Upload;
                if (upload == null || upload.Id != transferId || !upload.Draining) return;
                if (upload.RefreshReason != null)
                {
                    Log.Warn($"[WorldTransfer] #{transferId} failed retaining edits ({upload.RefreshReason}). Preparing a fresh snapshot.");
                    player.CancelTransfer();
                    SendWorldToPlayer(player);
                }
                else if (upload.AwaitingAck && sent > 0)
                    SendToClient(player, new WorldEditsCommand
                    {
                        TransferId = transferId, Revision = Journal.Revision, Sent = sent
                    });
                return;
            }
            player.JoinedThrough = Journal.Revision;
            SendToClient(player, new WorldEditsCommand
            {
                TransferId = transferId, Revision = player.JoinedThrough, Sent = sent, Final = true
            });
            player.ReplayCooldown.Reset();
            // This also applies to an existing player completing a full resync.
            World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<SimulationSyncSystem>()?.SendJoinSpeed(player);
            Log.Info($"[WorldTransfer] #{transferId} sent {sent} construction actions after map load.");
            if (PlayerListJoined.Contains(player)) return;
            PlayerListJoined.Add(player);

            Log.Info($"Player '{player.Username}' (PlayerId={player.PlayerId}) finished loading and joined gameplay.");
            Chat.Instance?.PrintGameMessage($"{player.Username} joined the game.");

            PlayerJoinedEvent?.Invoke(player);
            CommandInternal.Instance.HandleClientConnect(player);

            CommandInternal.Instance.SendToOtherClients(new PlayerJoinedCommand
            {
                PlayerId = player.PlayerId,
                Username = player.Username
            }, player);
        }

        public void HandleRemotePlayerJoined(int playerId, string username)
        {
            if (LocalPlayer.PlayerType != PlayerType.CLIENT || playerId == LocalPlayer.PlayerId) return;
            if (PlayerListJoined.Any(p => p.PlayerId == playerId)) return;

            var remote = new RemotePlayer(playerId, username, PlayerType.CLIENT);
            remote.SetStatus(PlayerStatus.PLAYING);
            PlayerListConnected.Add(remote);
            PlayerListJoined.Add(remote);
            PlayerJoinedEvent?.Invoke(remote);
        }

        public void HandleRemotePlayerLeft(int playerId)
        {
            if (LocalPlayer.PlayerType != PlayerType.CLIENT) return;
            RemotePlayer remote = GetPlayerById(playerId);
            if (remote == null) return;

            PlayerListConnected.Remove(remote);
            PlayerListJoined.Remove(remote);
            TransactionHandler.ClearTransactions(playerId);
            PlayerLeftEvent?.Invoke(remote);
            PlayerDisconnectedEvent?.Invoke(remote);
        }

        public void HandlePlayerDisconnected(RemotePlayer player, string reason)
        {
            if (player == null || !PlayerListConnected.Remove(player)) return;

            bool wasJoined = PlayerListJoined.Remove(player);
            if (LocalPlayer.PlayerType == PlayerType.SERVER)
                Journal.Depart(player.PlayerId, player.Username, player.LastAcceptedAction);
            player.HandleDisconnect();
            TransactionHandler.ClearTransactions(player.PlayerId);

            Log.Info($"Player '{player.Username}' (PlayerId={player.PlayerId}) disconnected ({reason}).");

            if (wasJoined)
            {
                Chat.Instance?.PrintGameMessage($"{player.Username} left the game ({reason}).");
                PlayerLeftEvent?.Invoke(player);
                CommandInternal.Instance.HandleClientDisconnect(player);

                CommandInternal.Instance.SendToClients(new PlayerLeftCommand
                {
                    PlayerId = player.PlayerId,
                    Username = player.Username,
                    Reason = reason
                });
            }

            PlayerDisconnectedEvent?.Invoke(player);
        }
    }
}
