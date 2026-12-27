using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using CS2M.API;
using CS2M.API.Commands;
using CS2M.API.Helpers;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Commands.Handler.Internal;
using CS2M.Systems;
using CS2M.Util;
using LiteNetLib;

namespace CS2M.Networking
{
    public class NetworkManager
    {
        // MessagePack subtype IDs can change when a command is added. Reject a different
        // protocol before either side tries to deserialize the first handshake command.
        private static readonly string ConnectionKey = "CSM/" + VersionUtil.GetModVersion();
        // Gameplay (0), first map lane (1), transient updates (2), additional map lanes from 3.
        private const int ChannelCount = 2 + WorldTransferPacer.MaxLanes;
        // Leave room for a long OS stall on either end. Handshake deadlines remain independent.
        private const int DefaultDisconnectTimeoutMs = 120000;
        private const int FastUpdateTimeMs = 1;

        private const int HandshakeTimeoutMs = 10000;
        private readonly NetManager _netManager;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<(NetPeer Peer, long Deadline)> _pendingHandshakes = new();
        private ConnectionConfig _connectionConfig;
        private IPEndPoint _connectEndpoint;
        private NetPeer _serverPeer;
        internal int LocalPort => _netManager.LocalPort;
        internal IPEndPoint ConnectedServer => _serverPeer?.ConnectionState == ConnectionState.Connected
            ? new IPEndPoint(_serverPeer.Address, _serverPeer.Port) : null;
        internal int LastPacketAgeMs => _serverPeer == null ? -1 : (int)Math.Min(int.MaxValue, _serverPeer.TimeSinceLastPacket);
        private long _connectDeadline;
        private bool _isServer;
        private bool _stopped;

        public event OnClientConnectSuccessful ClientConnectSuccessfulEvent;
        public event OnClientConnectFailed ClientConnectFailedEvent;
        public event OnClientDisconnect ClientDisconnectEvent;

        public NetworkManager()
        {
            EventBasedNetListener listener = new EventBasedNetListener();
            _netManager = new NetManager(listener)
            {
                MtuDiscovery = true,
                AutoRecycle = true,
                EnableStatistics = true,
                PingInterval = 400,
                ChannelsCount = ChannelCount,
                DisconnectTimeout = DefaultDisconnectTimeoutMs,
                UpdateTime = FastUpdateTimeMs,
            };

            listener.NetworkReceiveEvent += ListenerOnNetworkReceiveEvent;
            listener.NetworkErrorEvent += ListenerOnNetworkErrorEvent;
            listener.PeerConnectedEvent += ListenerOnPeerConnectedEvent;
            listener.PeerDisconnectedEvent += ListenerOnPeerDisconnectedEvent;
            listener.NetworkLatencyUpdateEvent += ListenerOnNetworkLatencyUpdateEvent;
            listener.ConnectionRequestEvent += ListenerOnConnectionRequestEvent;
        }

        public bool InitConnect(ConnectionConfig connectionConfig)
        {
            if (_stopped || _connectionConfig != null || connectionConfig == null ||
                !connectionConfig.TryGetEndPoint(out _connectEndpoint))
                return false;

            _connectionConfig = connectionConfig;
            if (_netManager.Start()) return true;
            Log.Error("The client failed to start.");
            Stop();
            return false;
        }

        public bool Connect()
        {
            if (_stopped || _connectEndpoint == null || _serverPeer != null) return false;

            Log.Debug($"Connecting directly to {_connectEndpoint}");
            try
            {
                _serverPeer = _netManager.Connect(_connectEndpoint, ConnectionKey);
                if (_serverPeer == null) return false;

                _connectDeadline = _clock.ElapsedMilliseconds + HandshakeTimeoutMs;
                return true;
            }
            catch (Exception ex)
            {
                Log.Error($"Failed to connect to {_connectEndpoint}", ex);
                return false;
            }
        }

        public string GetConnectionPassword()
        {
            return _connectionConfig?.Password ?? string.Empty;
        }

        private static DeliveryMethod GetDeliveryMethod(DeliveryChannel channel)
        {
            return channel switch
            {
                DeliveryChannel.Transient => DeliveryMethod.Sequenced,
                _ => DeliveryMethod.ReliableOrdered,
            };
        }

        private void ListenerOnNetworkReceiveEvent(NetPeer peer, NetPacketReader reader, byte channel,
            DeliveryMethod deliveryMethod)
        {
            if (_stopped || (!_isServer && !ReferenceEquals(peer, _serverPeer))) return;

            try
            {
                byte[] payload = reader.GetRemainingBytes();
                CommandBase command = CommandInternal.Instance.Deserialize(payload);
                if (command == null)
                {
                    Log.Warn($"Received null command from peer {peer.Id}");
                    return;
                }

                CommandHandler handler = CommandInternal.Instance.GetCommandHandler(command.GetType());
                if (handler == null)
                {
                    Log.Error($"No handler registered for command {command.GetType().Name}");
                    return;
                }

                if (command is WorldTransferCommand { Kind: WorldTransferKind.Block })
                {
                    Log.Trace($"NetworkManager: OnNetworkReceiveEvent [PeerId: {peer.Id}] {command.GetType().Name}");
                }
                else
                {
                    Log.Debug($"NetworkManager: OnNetworkReceiveEvent [PeerId: {peer.Id}] {command.GetType().Name}");
                }

                if (command is PreconditionsCheckCommand preconditionsCmd)
                {
                    if (_isServer)
                    {
                        ((PreconditionsCheckHandler)handler).HandleOnServer(preconditionsCmd, peer);
                    }
                    return;
                }

                if (_isServer)
                {
                    RemotePlayer senderPlayer = NetworkInterface.Instance.GetPlayerByPeer(peer);
                    if (senderPlayer == null)
                    {
                        Log.Warn($"Ignoring {command.GetType().Name} from unregistered peer {peer.Id}");
                        return;
                    }

                    if (!handler.AllowBeforeJoined &&
                        (senderPlayer.Upload != null || !NetworkInterface.Instance.IsPeerJoined(peer)))
                    {
                        // In-flight cursor and preview packets can arrive just after a resync request.
                        if (handler.Channel != DeliveryChannel.Transient)
                            Log.Warn($"Ignoring {command.GetType().Name} from peer {peer.Id} before join completion");
                        return;
                    }

                    if (command is SpeedPauseCommand speed)
                    {
                        var sync = Unity.Entities.World.DefaultGameObjectInjectionWorld?
                            .GetExistingSystemManaged<SimulationSyncSystem>();
                        if (!SimulationPacing.AllowClientSpeed(NetworkInterface.Instance.IsTransferringWorld,
                            sync?.JoinPaused == true, speed.IsJoinBarrier)) return;
                    }

                    if (command is PlayerCursorCommand cursor)
                        cursor.Username = IndicatorMath.Clean(cursor.Username);

                    // Always enforce authoritative sender id on server
                    command.SenderId = senderPlayer.PlayerId;
                }

                bool queuedInTransaction = TransactionHandler.CheckReceived(handler, command);
                if (!queuedInTransaction)
                {
                    using (IgnoreHelper.Instance.Scope())
                    {
                        handler.Parse(command);
                    }
                }

                if (!_stopped && _isServer && handler.RelayOnServer)
                {
                    RelayToOtherJoinedClients(command, peer, handler.Channel);
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Error processing packet from peer {peer.Id}", ex);
            }
        }

        public void RelayToOtherJoinedClients(CommandBase command, NetPeer excludePeer, DeliveryChannel channel)
        {
            if (command is ToolActionCommand action)
            {
                SendConstruction(action);
                return;
            }

            List<Player> joined = NetworkInterface.Instance.PlayerListJoined;
            bool hasRecipient = false;
            for (int i = 0; i < joined.Count; i++)
            {
                if (joined[i] is RemotePlayer rp &&
                    rp.NetPeer != null &&
                    rp.NetPeer.ConnectionState == ConnectionState.Connected &&
                    (excludePeer == null || rp.NetPeer.Id != excludePeer.Id))
                {
                    hasRecipient = true;
                    break;
                }
            }

            if (!hasRecipient)
            {
                return;
            }

            byte[] serialized = CommandInternal.Instance.Serialize(command);
            DeliveryMethod method = GetDeliveryMethod(channel);
            byte channelByte = (byte)channel;

            for (int i = 0; i < joined.Count; i++)
            {
                if (joined[i] is not RemotePlayer remotePlayer || remotePlayer.NetPeer == null)
                {
                    continue;
                }

                if (excludePeer != null && remotePlayer.NetPeer.Id == excludePeer.Id)
                {
                    continue;
                }

                if (remotePlayer.NetPeer.ConnectionState == ConnectionState.Connected)
                {
                    remotePlayer.NetPeer.Send(serialized, channelByte, method);
                }
            }
        }

        private void ListenerOnPeerConnectedEvent(NetPeer peer)
        {
            if (_stopped) return;

            Log.Trace($"NetworkManager: OnPeerConnectedEvent [PeerId: {peer.Id}]");
            if (_isServer)
            {
                _pendingHandshakes.Add((peer, _clock.ElapsedMilliseconds + HandshakeTimeoutMs));
            }
            else if (_connectDeadline != 0 && ReferenceEquals(peer, _serverPeer))
            {
                _connectDeadline = 0;
                ClientConnectSuccessfulEvent?.Invoke();
            }
        }

        private void ListenerOnPeerDisconnectedEvent(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            if (_stopped) return;

            Log.Info($"NetworkManager: OnPeerDisconnectedEvent [PeerId: {peer.Id}, Reason: {disconnectInfo.Reason}]");
            if (_isServer)
            {
                _pendingHandshakes.RemoveAll(entry => ReferenceEquals(entry.Peer, peer));
                RemotePlayer player = NetworkInterface.Instance.GetPlayerByPeer(peer);
                if (player != null)
                {
                    NetworkInterface.Instance.HandlePlayerDisconnected(player, disconnectInfo.Reason.ToString());
                }
            }
            else if (ReferenceEquals(peer, _serverPeer))
            {
                _connectDeadline = 0;
                _serverPeer = null;
                ClientDisconnectEvent?.Invoke(disconnectInfo.Reason);
            }
        }

        private void ListenerOnNetworkErrorEvent(IPEndPoint endpoint, SocketError socketError)
        {
            if (_stopped) return;
            string source = endpoint != null ? $"{endpoint.Address}:{endpoint.Port}" : "<Unconnected>";
            Log.Error($"Received an error from {source}. Code: {socketError}");
        }

        private void ListenerOnNetworkLatencyUpdateEvent(NetPeer peer, int latency)
        {
            if (_stopped) return;

            if (_isServer)
            {
                RemotePlayer player = NetworkInterface.Instance.GetPlayerByPeer(peer);
                if (player != null) player.Latency = latency;
            }
            else if (ReferenceEquals(peer, _serverPeer))
            {
                NetworkInterface.Instance.LocalPlayer.Latency = latency;
            }
        }

        private void ListenerOnConnectionRequestEvent(ConnectionRequest request)
        {
            if (_stopped) return;
            if (_isServer) request.AcceptIfKey(ConnectionKey);
            else request.Reject();
        }

        public delegate bool OnClientConnectSuccessful();
        public delegate bool OnClientConnectFailed();
        public delegate bool OnClientDisconnect(DisconnectReason reason);

        internal void PollGameplay()
        {
            if (!_stopped) _netManager.PollEvents();
        }

        public void ProcessEvents()
        {
            // Dispatch queued results before checking the clock, including after a long loading frame.
            PollGameplay();
            if (_stopped) return;

            long now = _clock.ElapsedMilliseconds;
            if (_connectDeadline != 0 && now >= _connectDeadline)
            {
                Log.Debug($"Connect to {_connectEndpoint} timed out");
                Stop();
                ClientConnectFailedEvent?.Invoke();
                return;
            }

            for (int i = _pendingHandshakes.Count - 1; i >= 0; i--)
            {
                var (peer, deadline) = _pendingHandshakes[i];
                if (now < deadline) continue;
                _pendingHandshakes.RemoveAt(i);

                if (peer.ConnectionState == ConnectionState.Connected &&
                    NetworkInterface.Instance.GetPlayerByPeer(peer) == null)
                {
                    Log.Warn($"Client peer {peer.Id} did not complete handshake in time. Disconnecting.");
                    peer.Disconnect();
                }
            }
        }

        // Both host builds and accepted client builds must reach players still loading.
        private static void SendConstruction(ToolActionCommand command)
        {
            var entry = NetworkInterface.Instance.Journal.Append(command, CommandInternal.Instance.Serialize);
            foreach (var target in NetworkInterface.Instance.PlayerListConnected)
            {
                if (target is not RemotePlayer player || player.NetPeer?.ConnectionState != ConnectionState.Connected)
                    continue;

                var data = player.Upload != null ? entry.Action : entry.ForPlayer(player.PlayerId, player.JoinedThrough);
                if (!player.DeliverConstruction(data, null))
                {
                    Log.Warn($"[WorldTransfer] #{player.Upload.Id} too many pending construction edits. Reconnect for a fresh map.");
                    player.Disconnect();
                }
            }
        }

        public void SendToAllClients(CommandBase message)
        {
            if (message is ToolActionCommand action)
            {
                SendConstruction(action);
                return;
            }

            CommandHandler handler = CommandInternal.Instance.GetCommandHandler(message.GetType());
            bool allowBeforeJoined = handler != null && handler.AllowBeforeJoined;
            List<Player> targets = allowBeforeJoined
                ? NetworkInterface.Instance.PlayerListConnected
                : NetworkInterface.Instance.PlayerListJoined;

            bool hasRecipient = false;
            for (int i = 0; i < targets.Count; i++)
            {
                if (targets[i] is RemotePlayer rp &&
                    rp.NetPeer != null &&
                    rp.NetPeer.ConnectionState == ConnectionState.Connected)
                {
                    hasRecipient = true;
                    break;
                }
            }

            if (!hasRecipient)
            {
                return;
            }

            DeliveryChannel channel = handler?.Channel ?? DeliveryChannel.Gameplay;
            byte[] data = CommandInternal.Instance.Serialize(message);
            DeliveryMethod method = GetDeliveryMethod(channel);
            byte channelByte = (byte)channel;

            int sentCount = 0;
            for (int i = 0; i < targets.Count; i++)
            {
                if (targets[i] is RemotePlayer rp &&
                    rp.NetPeer != null &&
                    rp.NetPeer.ConnectionState == ConnectionState.Connected)
                {
                    rp.NetPeer.Send(data, channelByte, method);
                    sentCount++;
                }
            }

            Log.Debug($"Sending {message.GetType().Name} to {sentCount} clients");
        }

        public void SendToClient(NetPeer peer, CommandBase message)
        {
            if (peer == null || peer.ConnectionState != ConnectionState.Connected)
            {
                return;
            }

            DeliveryChannel channel = CommandInternal.Instance.GetDeliveryChannel(message);
            byte[] data = CommandInternal.Instance.Serialize(message);
            peer.Send(data, (byte)channel, GetDeliveryMethod(channel));

            Log.Debug($"Sending {message.GetType().Name} to client at {peer.Address}:{peer.Port}");
        }

        public void SendToServer(CommandBase message)
        {
            NetPeer server = _serverPeer;
            if (_stopped || server?.ConnectionState != ConnectionState.Connected)
            {
                Log.Warn($"Cannot send {message.GetType().Name}: not connected to server");
                return;
            }

            DeliveryChannel channel = CommandInternal.Instance.GetDeliveryChannel(message);
            byte[] data = CommandInternal.Instance.Serialize(message);
            server.Send(data, (byte)channel, GetDeliveryMethod(channel));

            Log.Debug($"Sending {message.GetType().Name} to server");
        }

        public bool StartServer(ConnectionConfig connectionConfig)
        {
            if (_stopped || _connectionConfig != null || connectionConfig == null || !connectionConfig.HasValidPort)
                return false;

            _isServer = true;
            _connectionConfig = connectionConfig;

            Log.Info($"Attempting to start server on port {_connectionConfig.Port}...");

            bool result = _netManager.Start(_connectionConfig.Port);
            if (!result)
            {
                Log.Error("The server failed to start.");
                Stop();
                return false;
            }

            Log.Info($"Server started on UDP port {_connectionConfig.Port}.");
            Chat.Instance?.PrintGameMessage("CS2M.NetworkManager.ServerStarted".Translate());

            return true;
        }

        public void Stop()
        {
            if (_stopped) return;

            // LiteNetLib can still dispatch queued events after a handler stops this session.
            _stopped = true;
            _connectDeadline = 0;
            _serverPeer = null;
            _pendingHandshakes.Clear();
            _netManager.Stop();
            Log.Info("NetworkManager stopped.");
        }
    }
}
