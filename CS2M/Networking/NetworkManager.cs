using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using CS2M.API;
using CS2M.API.Commands;
using CS2M.API.Helpers;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.ApiServer;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Handler.Internal;
using CS2M.Util;
using LiteNetLib;
using Timer = System.Timers.Timer;

namespace CS2M.Networking
{
    public class NetworkManager
    {
        private const string ConnectionKey = "CSM";
        private const int ChannelCount = 3;
        private const int DefaultDisconnectTimeoutMs = 60000;
        private const int FastUpdateTimeMs = 1;

        private readonly NetManager _netManager;
        private readonly ApiServer _apiServer;
        private ConnectionConfig _connectionConfig;
        private IPEndPoint _connectEndpoint;
        private Timer _timeout;
        private bool _pollNatEvent;

        public event OnNatHolePunchSuccessful NatHolePunchSuccessfulEvent;
        public event OnNatHolePunchFailed NatHolePunchFailedEvent;
        public event OnClientConnectSuccessful ClientConnectSuccessfulEvent;
        public event OnClientConnectFailed ClientConnectFailedEvent;
        public event OnClientDisconnect ClientDisconnectEvent;

        public NetworkManager()
        {
            EventBasedNetListener listener = new EventBasedNetListener();
            _netManager = new NetManager(listener)
            {
                NatPunchEnabled = true,
                UnconnectedMessagesEnabled = true,
                MtuDiscovery = true,
                ChannelsCount = ChannelCount,
                DisconnectTimeout = DefaultDisconnectTimeoutMs,
                UpdateTime = FastUpdateTimeMs,
            };
            _apiServer = new ApiServer(_netManager);

            listener.NetworkReceiveEvent += ListenerOnNetworkReceiveEvent;
            listener.NetworkErrorEvent += ListenerOnNetworkErrorEvent;
            listener.PeerConnectedEvent += ListenerOnPeerConnectedEvent;
            listener.PeerDisconnectedEvent += ListenerOnPeerDisconnectedEvent;
            listener.NetworkLatencyUpdateEvent += ListenerOnNetworkLatencyUpdateEvent;
            listener.ConnectionRequestEvent += ListenerOnConnectionRequestEvent;
        }

        private static bool IsLocalOrLanAddress(IPAddress address)
        {
            if (IPAddress.IsLoopback(address))
            {
                return true;
            }

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                if (b[0] == 10) return true;
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
                if (b[0] == 192 && b[1] == 168) return true;
                if (b[0] == 169 && b[1] == 254) return true;
            }

            return false;
        }

        private void ClearTimeout()
        {
            if (_timeout != null)
            {
                _timeout.Stop();
                _timeout.Dispose();
                _timeout = null;
            }
        }

        public bool InitConnect(ConnectionConfig connectionConfig)
        {
            Log.Trace("NetworkManager: InitConnect");

            if (connectionConfig.IsTokenBased())
            {
                Log.Info($"Initialize connect to server {connectionConfig.Token}...");
            }
            else
            {
                Log.Info($"Initialize connect to server at {connectionConfig.HostAddress}:{connectionConfig.Port}...");
            }

            _connectionConfig = connectionConfig;

            bool result = _netManager.Start();
            if (!result)
            {
                Log.Error("The client failed to start.");
                return false;
            }

            return true;
        }

        public bool SetupNatConnect()
        {
            Log.Trace("NetworkManager: Setting up connect");

            IPEndPoint directEndpoint = null;
            if (!_connectionConfig.IsTokenBased())
            {
                try
                {
                    directEndpoint = IPUtil.CreateIPEndPoint(_connectionConfig.HostAddress, _connectionConfig.Port);
                }
                catch
                {
                    return false;
                }

                // Skip NAT hole-punch wait for loopback and LAN targets
                if (directEndpoint != null && IsLocalOrLanAddress(directEndpoint.Address))
                {
                    Log.Debug($"Local/LAN target {directEndpoint}, using immediate direct connect.");
                    _pollNatEvent = false;
                    _connectEndpoint = directEndpoint;
                    return true;
                }
            }

            _pollNatEvent = true;

            EventBasedNatPunchListener natPunchListener = new EventBasedNatPunchListener();
            ClearTimeout();
            _timeout = new Timer
            {
                Interval = 5000,
                AutoReset = false
            };
            _timeout.Elapsed += (sender, args) =>
            {
                Log.Debug("NAT hole punch failed, trying direct connect");
                _pollNatEvent = false;
                _connectEndpoint = directEndpoint;
                NatHolePunchFailedEvent?.Invoke();
            };

            natPunchListener.NatIntroductionSuccess += (point, type, token) =>
            {
                Log.Debug($"NAT hole punch successful ({point.Address}:{point.Port})");
                _pollNatEvent = false;
                _connectEndpoint = point;
                bool? eventResult = NatHolePunchSuccessfulEvent?.Invoke();
                if (eventResult != null && eventResult.Value)
                {
                    ClearTimeout();
                }
            };

            string connect = "";
            if (_connectionConfig.IsTokenBased())
            {
                connect = "token:" + _connectionConfig.Token;
            }
            else if (directEndpoint != null)
            {
                connect = "ip:" + directEndpoint.Address;
            }

            _netManager.NatPunchModule.Init(natPunchListener);
            try
            {
                Log.Trace("NetworkManager: Start NAT hole punch");
                _netManager.NatPunchModule.SendNatIntroduceRequest(
                    IPUtil.CreateIP4EndPoint(Mod.Instance.Settings.ApiServer, Mod.Instance.Settings.GetApiServerPort()),
                    connect);
                _timeout.Start();
            }
            catch (Exception e)
            {
                Log.Warn(
                    $"Could not send NAT introduction request to API server at {Mod.Instance.Settings.ApiServer}:{Mod.Instance.Settings.ApiServerPort}: {e}");
                _pollNatEvent = false;
                _connectEndpoint = directEndpoint;
                NatHolePunchFailedEvent?.Invoke();
            }

            return true;
        }

        public bool IsDirectEndpointReady => _connectEndpoint != null && !_pollNatEvent;

        public bool Connect()
        {
            if (_connectEndpoint == null)
            {
                Log.Error("No valid endpoint to connect to.");
                return false;
            }

            Log.Debug($"Connect to {_connectEndpoint.Address}:{_connectEndpoint.Port}");

            try
            {
                ClearTimeout();
                _timeout = new Timer
                {
                    Interval = 10000,
                    AutoReset = false
                };
                _timeout.Elapsed += (sender, args) =>
                {
                    Log.Debug($"Connect to {_connectEndpoint.Address}:{_connectEndpoint.Port} timed out");
                    ClientConnectFailedEvent?.Invoke();
                };

                _netManager.Connect(_connectEndpoint, ConnectionKey);
                _timeout.Start();
            }
            catch (Exception ex)
            {
                Log.Error($"Failed to connect to {_connectEndpoint.Address}:{_connectEndpoint.Port}", ex);
                return false;
            }

            return true;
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

                if (command is WorldTransferCommand { NewTransfer: false })
                {
                    Log.Trace($"NetworkManager: OnNetworkReceiveEvent [PeerId: {peer.Id}] {command.GetType().Name}");
                }
                else
                {
                    Log.Debug($"NetworkManager: OnNetworkReceiveEvent [PeerId: {peer.Id}] {command.GetType().Name}");
                }

                if (command is PreconditionsCheckCommand preconditionsCmd)
                {
                    if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER)
                    {
                        ((PreconditionsCheckHandler)handler).HandleOnServer(preconditionsCmd, peer);
                    }
                    return;
                }

                bool isServer = NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER;
                RemotePlayer senderPlayer = null;
                if (isServer)
                {
                    senderPlayer = NetworkInterface.Instance.GetPlayerByPeer(peer);
                    if (senderPlayer == null)
                    {
                        Log.Warn($"Ignoring {command.GetType().Name} from unregistered peer {peer.Id}");
                        return;
                    }

                    if (!handler.AllowBeforeJoined && !NetworkInterface.Instance.IsPeerJoined(peer))
                    {
                        Log.Warn($"Ignoring {command.GetType().Name} from peer {peer.Id} before join completion");
                        return;
                    }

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

                if (isServer && handler.RelayOnServer)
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
            Log.Trace($"NetworkManager: OnPeerConnectedEvent [PeerId: {peer.Id}]");
            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                ClearTimeout();
                ClientConnectSuccessfulEvent?.Invoke();
            }
            else if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER)
            {
                Timer registrationTimeout = new Timer
                {
                    Interval = 10000,
                    AutoReset = false
                };
                registrationTimeout.Elapsed += (sender, args) =>
                {
                    registrationTimeout.Dispose();
                    if (NetworkInterface.Instance.GetPlayerByPeer(peer) == null &&
                        peer.ConnectionState == ConnectionState.Connected)
                    {
                        Log.Warn($"Client peer {peer.Id} did not complete handshake in time. Disconnecting.");
                        peer.Disconnect();
                    }
                };
                registrationTimeout.Start();
            }
        }

        private void ListenerOnPeerDisconnectedEvent(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            Log.Info($"NetworkManager: OnPeerDisconnectedEvent [PeerId: {peer.Id}, Reason: {disconnectInfo.Reason}]");
            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                ClearTimeout();
                ClientDisconnectEvent?.Invoke();
            }
            else if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER)
            {
                RemotePlayer player = NetworkInterface.Instance.GetPlayerByPeer(peer);
                if (player != null)
                {
                    NetworkInterface.Instance.HandlePlayerDisconnected(player, disconnectInfo.Reason.ToString());
                }
            }
        }

        private void ListenerOnNetworkErrorEvent(IPEndPoint endpoint, SocketError socketError)
        {
            string source = endpoint != null ? $"{endpoint.Address}:{endpoint.Port}" : "<Unconnected>";
            Log.Error($"Received an error from {source}. Code: {socketError}");
        }

        private void ListenerOnNetworkLatencyUpdateEvent(NetPeer peer, int latency)
        {
            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER)
            {
                RemotePlayer player = NetworkInterface.Instance.GetPlayerByPeer(peer);
                if (player != null)
                {
                    player.Latency = latency;
                }
            }
            else if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                NetworkInterface.Instance.LocalPlayer.Latency = latency;
            }
        }

        private void ListenerOnConnectionRequestEvent(ConnectionRequest request)
        {
            Log.Trace("NetworkManager: OnConnectionRequestEvent");
            request.AcceptIfKey(ConnectionKey);
        }

        public delegate bool OnNatHolePunchSuccessful();
        public delegate bool OnNatHolePunchFailed();
        public delegate bool OnClientConnectSuccessful();
        public delegate bool OnClientConnectFailed();
        public delegate bool OnClientDisconnect();

        public void ProcessEvents()
        {
            if (_pollNatEvent)
            {
                _netManager.NatPunchModule.PollEvents();
            }

            _netManager.PollEvents();
            _apiServer.KeepAlive(_connectionConfig);
        }

        public void SendToAllClients(CommandBase message)
        {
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

            if (message is WorldTransferCommand { NewTransfer: false })
            {
                Log.Trace($"Sending {message.GetType().Name} to client at {peer.Address}:{peer.Port}");
            }
            else
            {
                Log.Debug($"Sending {message.GetType().Name} to client at {peer.Address}:{peer.Port}");
            }
        }

        public void SendToServer(CommandBase message)
        {
            if (_netManager.ConnectedPeersCount == 0)
            {
                Log.Warn($"Cannot send {message.GetType().Name}: not connected to server");
                return;
            }

            NetPeer server = _netManager.ConnectedPeerList[0];
            DeliveryChannel channel = CommandInternal.Instance.GetDeliveryChannel(message);
            byte[] data = CommandInternal.Instance.Serialize(message);
            server.Send(data, (byte)channel, GetDeliveryMethod(channel));

            Log.Debug($"Sending {message.GetType().Name} to server");
        }

        public void SendToApiServer(ApiCommandBase message)
        {
            _apiServer.SendCommand(message);
            Log.Debug($"Sending {message.GetType().Name} to api server");
        }

        public bool StartServer(ConnectionConfig connectionConfig)
        {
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
            ClearTimeout();
            _pollNatEvent = false;
            _netManager.Stop();
            Log.Info("NetworkManager stopped.");
        }
    }
}
