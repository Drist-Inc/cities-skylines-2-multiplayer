using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Colossal;
using CS2M.API;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.ApiServer;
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

        private const int WorldTransferChunkSize = 32768;
        private const int WorldTransferMaxQueuedPackets = 36;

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
            ResetPlayerLists();
            LocalPlayer.PlayerId = 0;
            Command.LocalPlayerId = 0;
            World.DefaultGameObjectInjectionWorld?
                .GetOrCreateSystemManaged<NetworkEntityRegistrySystem>()
                .EnsureAllPersistentEntitiesRegistered();
            LocalPlayer.Playing(connectionConfig);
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

        public void SendToApiServer(ApiCommandBase message)
        {
            LocalPlayer.SendToApiServer(message);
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
            if (player == null || player.NetPeer == null)
            {
                return;
            }

            player.SetStatus(PlayerStatus.DOWNLOADING_MAP);
            int chunkSize = WorldTransferChunkSize;

            TaskManager.instance.EnqueueTask("CS2M_WorldTransfer", async () =>
            {
                try
                {
                    World.DefaultGameObjectInjectionWorld
                        .GetOrCreateSystemManaged<NetworkEntityRegistrySystem>()
                        .EnsureAllPersistentEntitiesRegistered();
                    SaveLoadHelper saveLoadHelper =
                        World.DefaultGameObjectInjectionWorld.GetOrCreateSystemManaged<SaveLoadHelper>();
                    SlicedPacketStream stream = await saveLoadHelper.SaveGame(chunkSize);

                    int remainingBytes = (int)stream.Length;
                    bool newTransfer = true;
                    var watch = Stopwatch.StartNew();

                    Log.Info($"Sending world ({stream.Length} bytes, chunk={chunkSize}, chunks={stream.GetSlices().Count}) to '{player.Username}'...");
                    await Task.Run(async () =>
                    {
                        foreach (byte[] slice in stream.GetSlices())
                        {
                            if (player.NetPeer == null || player.NetPeer.ConnectionState != ConnectionState.Connected)
                            {
                                Log.Warn($"World transfer to '{player.Username}' aborted: peer disconnected.");
                                return;
                            }

                            // Keep reliable queue below LiteNetLib's 64-packet window to avoid retransmits
                            while (player.NetPeer.ConnectionState == ConnectionState.Connected &&
                                   player.NetPeer.GetPacketsCountInReliableQueue((byte)DeliveryChannel.WorldTransfer, true)
                                   >= WorldTransferMaxQueuedPackets)
                            {
                                await Task.Delay(1).ConfigureAwait(false);
                            }

                            if (player.NetPeer.ConnectionState != ConnectionState.Connected)
                            {
                                Log.Warn($"World transfer to '{player.Username}' aborted during backpressure.");
                                return;
                            }

                            remainingBytes -= slice.Length;
                            var cmd = new WorldTransferCommand
                            {
                                WorldSlice = slice,
                                RemainingBytes = Math.Max(0, remainingBytes),
                                NewTransfer = newTransfer,
                            };

                            LocalPlayer.SendToClient(player.NetPeer, cmd);
                            newTransfer = false;
                        }
                    }).ConfigureAwait(true);

                    if (player.NetPeer == null || player.NetPeer.ConnectionState != ConnectionState.Connected)
                    {
                        return;
                    }

                    player.SetStatus(PlayerStatus.LOADING_MAP);
                    Log.Info($"[WorldTransfer] Sent {stream.Length} bytes to '{player.Username}' in {watch.ElapsedMilliseconds}ms");
                }
                catch (Exception ex)
                {
                    Log.Error($"[WorldTransfer] Failed transferring world to '{player.Username}'", ex);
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

        public void HandleClientLevelLoaded(int playerId)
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

            if (!PlayerListJoined.Contains(player))
            {
                PlayerListJoined.Add(player);
            }

            player.SetStatus(PlayerStatus.PLAYING);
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
