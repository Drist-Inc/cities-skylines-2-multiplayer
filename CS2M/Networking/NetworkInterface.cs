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
using CS2M.Systems;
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
        }

        public static NetworkInterface Instance => _instance ??= new NetworkInterface();

        public event OnPlayerConnected PlayerConnectedEvent;
        public event OnPlayerDisconnected PlayerDisconnectedEvent;
        public event OnPlayerJoined PlayerJoinedEvent;
        public event OnPlayerLeft PlayerLeftEvent;

        public void ResetPlayerLists()
        {
            _lastSnapshot = null;
            Journal.Clear();
            foreach (var remote in PlayerListConnected.OfType<RemotePlayer>()) remote.Upload?.Cancel();
            PlayerListConnected.Clear();
            PlayerListJoined.Clear();
            PlayerListConnected.Add(LocalPlayer);
            PlayerListJoined.Add(LocalPlayer);
            _nextPlayerId = 1;
        }

        public void OnUpdate()
        {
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

        public void StartServer(ConnectionConfig connectionConfig)
        {
            if (HostRecovery.IsRestoring) return;
            ResetPlayerLists();
            LocalPlayer.PlayerId = 0;
            Command.LocalPlayerId = 0;
            World.DefaultGameObjectInjectionWorld?
                .GetOrCreateSystemManaged<NetworkEntityRegistrySystem>()
                .EnsureAllPersistentEntitiesRegistered();
            if (LocalPlayer.Playing(connectionConfig)) HostRecovery.Start();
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

        public RemotePlayer GetPlayerByPeer(NetPeer peer)
        {
            if (peer == null) return null;
            return PlayerListConnected
                .OfType<RemotePlayer>()
                .FirstOrDefault(p => p.NetPeer != null && p.NetPeer.Id == peer.Id);
        }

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

        public bool IsPeerJoined(NetPeer peer)
        {
            if (peer == null) return false;
            return PlayerListJoined
                .OfType<RemotePlayer>()
                .Any(p => p.NetPeer != null && p.NetPeer.Id == peer.Id);
        }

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
            if (player?.NetPeer == null || player.Upload != null) return;

            var upload = new WorldUpload(++_nextTransferId);
            player.Upload = upload;
            player.SetStatus(PlayerStatus.DOWNLOADING_MAP);
            TaskManager.instance.EnqueueTask("CS2M_WorldTransfer", async () =>
            {
                try
                {
                    var world = World.DefaultGameObjectInjectionWorld;
                    var helper = world.GetOrCreateSystemManaged<SaveLoadHelper>();
                    var stream = await helper.SaveGame(WorldDownload.BlockSize,
                        () => upload.MarkSnapshotWritten(Journal.Revision));
                    if (player.Upload != upload) return;

                    HostRecovery.Snapshot(stream, upload.SnapshotRevision);
                    var blocks = stream.GetSlices();
                    bool patches = WorldUpload.UseFramePatches(player.NetPeer.Address);
                    var previous = _lastSnapshot;
                    var manifest = await Task.Run(() => upload.Prepare(blocks, checked((int)stream.Length),
                        previous, patches));
                    if (player.Upload != upload) return;
                    bool offered = upload.OfferTcp(manifest, player.NetPeer.Address, LocalPlayer.LocalPort, blocks);
                    Log.Info($"[WorldTransfer] #{upload.Id} manifest {manifest.Manifest.TotalBytes} bytes, TCP offered={offered}.");
                    // Older 1.3.2 clients ignore unknown transfer kinds. Keep the manifest
                    // byte-compatible and send optional metadata first on the same ordered lane.
                    if (upload.DeltaOffer != null) LocalPlayer.SendToClient(player.NetPeer, upload.DeltaOffer);
                    LocalPlayer.SendToClient(player.NetPeer, manifest);
                    string summary = await Task.Run(() => upload.SendAsync(player.NetPeer, blocks, CommandInternal.Instance.Serialize));
                    Log.Info(summary);
                    if (player.Upload == upload)
                    {
                        if (patches) _lastSnapshot = upload.Snapshot;
                        player.SetStatus(PlayerStatus.LOADING_MAP);
                    }
                }
                catch (OperationCanceledException) when (player.Upload != upload ||
                                                         player.NetPeer.ConnectionState != ConnectionState.Connected)
                {
                    // A disconnect cancels only this peer's transfer.
                }
                catch (Exception ex)
                {
                    Log.Error($"[WorldTransfer] Failed transferring world to '{player.Username}'", ex);
                    if (player.Upload == upload) player.Disconnect();
                }
            });
        }

        public void HandlePreconditionsSuccess(PreconditionsSuccessCommand cmd)
        {
            ResetPlayerLists();
            LocalPlayer.PlayerId = cmd.AssignedPlayerId;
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

            // Queue the backlog on the same ordered channel as live commands, before
            // advertising the player as joined or releasing the simulation barrier.
            if (!player.FinishWorldTransfer(transferId, out int sent)) return;
            player.JoinedThrough = Journal.Revision;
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
            if (playerId == LocalPlayer.PlayerId) return;
            if (PlayerListJoined.Any(p => p.PlayerId == playerId)) return;

            var remote = new RemotePlayer(playerId, username, PlayerType.CLIENT);
            remote.SetStatus(PlayerStatus.PLAYING);
            PlayerListConnected.Add(remote);
            PlayerListJoined.Add(remote);
            PlayerJoinedEvent?.Invoke(remote);
        }

        public void HandleRemotePlayerLeft(int playerId)
        {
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
            if (player == null) return;

            bool wasJoined = PlayerListJoined.Remove(player);
            PlayerListConnected.Remove(player);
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
