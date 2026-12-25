using System;
using System.Collections.Generic;
using System.Linq;
using Colossal;
using Colossal.PSI.Common;
using CS2M.API.Commands;
using CS2M.API.Helpers;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.ApiServer;
using CS2M.Commands.Data.Internal;
using CS2M.Helpers;
using CS2M.Mods;
using CS2M.Systems;
using CS2M.UI;
using CS2M.Util;
using LiteNetLib;
using Unity.Entities;

namespace CS2M.Networking
{
    public class LocalPlayer : Player
    {
        private WorldDownload _download;
        private WorldDownload _partial;
        private string _downloadHost;
        private DateTime _resumeUntil;
        private int _transferId;
        private readonly System.Diagnostics.Stopwatch _downloadClock = new();
        private long _wireBytes;
        private SaveLoadHelper _saveLoadHelper;
        private NetworkManager _networkManager;
        private UISystem _uiSystem;
        private long _lastProgressMs;

        public LocalPlayer()
        {
            PlayerStatusChangedEvent += PlayerStatusChanged;
            PlayerTypeChangedEvent += PlayerTypeChanged;
        }

        private SaveLoadHelper GetSaveLoadHelper()
        {
            if (_saveLoadHelper == null && World.DefaultGameObjectInjectionWorld != null)
            {
                _saveLoadHelper = World.DefaultGameObjectInjectionWorld.GetOrCreateSystemManaged<SaveLoadHelper>();
            }

            return _saveLoadHelper;
        }

        public bool GetServerInfo(ConnectionConfig connectionConfig)
        {
            if (PlayerStatus != PlayerStatus.INACTIVE)
            {
                return false;
            }

            string host = connectionConfig.IsTokenBased() ? "token:" + connectionConfig.Token :
                $"ip:{connectionConfig.HostAddress}:{connectionConfig.Port}";
            if (_downloadHost != host || DateTime.UtcNow >= _resumeUntil) _partial = null;
            _downloadHost = host;
            _transferId = 0;
            _networkManager = new NetworkManager();

            _networkManager.NatHolePunchSuccessfulEvent += NatConnect;
            _networkManager.NatHolePunchFailedEvent += DirectConnect;
            _networkManager.ClientConnectSuccessfulEvent += ConnectionEstablished;
            _networkManager.ClientConnectFailedEvent += ConnectionFailed;
            _networkManager.ClientDisconnectEvent += Inactive;

            if (!_networkManager.InitConnect(connectionConfig))
            {
                _uiSystem?.SetJoinErrors("CS2M.UI.JoinError.ClientFailed");
                return false;
            }

            if (!_networkManager.SetupNatConnect())
            {
                _uiSystem?.SetJoinErrors("CS2M.UI.JoinError.InvalidIP");
                return false;
            }

            PlayerType = PlayerType.CLIENT;
            PlayerStatus = PlayerStatus.GET_SERVER_INFO;

            // If direct endpoint is immediately ready (loopback / LAN), connect right away
            if (_networkManager.IsDirectEndpointReady)
            {
                return DirectConnect();
            }

            return true;
        }

        public bool NatConnect()
        {
            if (PlayerStatus != PlayerStatus.GET_SERVER_INFO)
            {
                return false;
            }

            if (!_networkManager.Connect())
            {
                _uiSystem?.SetJoinErrors("CS2M.UI.JoinError.FailedToConnect");
                Inactive();
                return false;
            }

            PlayerStatus = PlayerStatus.NAT_CONNECT;
            return true;
        }

        public bool DirectConnect()
        {
            if (PlayerStatus != PlayerStatus.GET_SERVER_INFO &&
                PlayerStatus != PlayerStatus.NAT_CONNECT)
            {
                return false;
            }

            if (!_networkManager.Connect())
            {
                _uiSystem?.SetJoinErrors("CS2M.UI.JoinError.FailedToConnect");
                Inactive();
                return false;
            }

            PlayerStatus = PlayerStatus.DIRECT_CONNECT;
            return true;
        }

        public bool ConnectionFailed()
        {
            _uiSystem?.SetJoinErrors("CS2M.UI.JoinError.FailedToConnect");
            Inactive();
            return true;
        }

        public bool ConnectionEstablished()
        {
            if (PlayerStatus != PlayerStatus.NAT_CONNECT &&
                PlayerStatus != PlayerStatus.DIRECT_CONNECT)
            {
                return false;
            }

            SendToServer(new PreconditionsCheckCommand
            {
                Username = Username,
                Password = GetConnectionPassword(),
                ModVersion = VersionUtil.GetModVersion(),
                GameVersion = VersionUtil.GetGameVersion(),
                Mods = ModSupport.Instance.RequiredModsForSync,
                DlcIds = DlcCompat.RequiredDLCsForSync,
            });

            PlayerStatus = PlayerStatus.CONNECTION_ESTABLISHED;
            return true;
        }

        public void PreconditionsError(PreconditionsErrorCommand command)
        {
            Inactive();
            var errors = new List<string>();
            PreconditionsUtil.Errors err = command.Errors;
            if (err.HasFlag(PreconditionsUtil.Errors.GAME_VERSION_MISMATCH))
            {
                errors.Add("precondition:GAME_VERSION_MISMATCH");
                errors.Add(command.GameVersion.ToString());
                errors.Add(VersionUtil.GetGameVersion().ToString());
            }

            if (err.HasFlag(PreconditionsUtil.Errors.MOD_VERSION_MISMATCH))
            {
                errors.Add("precondition:MOD_VERSION_MISMATCH");
                errors.Add(command.ModVersion.ToString());
                errors.Add(VersionUtil.GetModVersion().ToString());
            }

            if (err.HasFlag(PreconditionsUtil.Errors.USERNAME_NOT_AVAILABLE))
            {
                errors.Add("precondition:USERNAME_NOT_AVAILABLE");
            }

            if (err.HasFlag(PreconditionsUtil.Errors.PASSWORD_INCORRECT))
            {
                errors.Add("precondition:PASSWORD_INCORRECT");
            }

            if (err.HasFlag(PreconditionsUtil.Errors.DLCS_MISMATCH))
            {
                List<int> clientDLCs = DlcCompat.RequiredDLCsForSync;
                List<int> serverDLCs = command.DlcIds;

                IEnumerable<string> clientNotServer = clientDLCs.Where(mod => !serverDLCs.Contains(mod))
                    .Select(id => DlcCompat.GetDisplayName(new DlcId(id)));
                IEnumerable<string> serverNotClient = serverDLCs.Where(mod => !clientDLCs.Contains(mod))
                    .Select(id => DlcCompat.GetDisplayName(new DlcId(id)));

                errors.Add("precondition:DLCS_MISMATCH");
                errors.Add(string.Join(", ", serverNotClient));
                errors.Add(string.Join(", ", clientNotServer));
            }

            if (err.HasFlag(PreconditionsUtil.Errors.MODS_MISMATCH))
            {
                List<string> clientMods = ModSupport.Instance.RequiredModsForSync;
                List<string> serverMods = command.Mods;

                IEnumerable<string> clientNotServer = clientMods.Where(mod => !serverMods.Contains(mod));
                IEnumerable<string> serverNotClient = serverMods.Where(mod => !clientMods.Contains(mod));

                errors.Add("precondition:MODS_MISMATCH");
                errors.Add(string.Join(", ", serverNotClient));
                errors.Add(string.Join(", ", clientNotServer));
            }

            _uiSystem?.SetJoinErrors(errors.ToArray());
        }

        public bool WaitingToJoin()
        {
            if (PlayerStatus != PlayerStatus.CONNECTION_ESTABLISHED)
            {
                return false;
            }

            PlayerStatus = PlayerStatus.WAITING_TO_JOIN;
            return DownloadingMap();
        }

        public bool DownloadingMap()
        {
            if (PlayerStatus != PlayerStatus.WAITING_TO_JOIN)
            {
                return false;
            }

            PlayerStatus = PlayerStatus.DOWNLOADING_MAP;
            _uiSystem?.SetLoadProgress(0, 0);
            return true;
        }

        public void SliceReceived(WorldTransferCommand cmd)
        {
            try
            {
                if (cmd.Kind == WorldTransferKind.Manifest)
                {
                    if (_download != null || cmd.TransferId <= _transferId) return;
                    if (PlayerStatus == PlayerStatus.PLAYING)
                        PlayerStatus = PlayerStatus.DOWNLOADING_MAP; // /resync
                    if (PlayerStatus != PlayerStatus.DOWNLOADING_MAP) return;

                    _transferId = cmd.TransferId;
                    _download = new WorldDownload(cmd.TotalBytes, cmd.Payload, _partial);
                    _partial = null;
                    _wireBytes = 0;
                    _lastProgressMs = 0;
                    _downloadClock.Restart();
                    _uiSystem?.SetLoadProgress(_download.ReceivedBytes, _download.TotalBytes - _download.ReceivedBytes, true);
                    Log.Info($"[WorldTransfer] #{_transferId} reusing {_download.ReceivedBytes}/{_download.TotalBytes} bytes.");
                    SendToServer(new WorldTransferCommand
                    {
                        Kind = WorldTransferKind.Have,
                        TransferId = _transferId,
                        Payload = _download.GetHaveBitmap()
                    });
                }
                else if (cmd.Kind == WorldTransferKind.Block && cmd.TransferId == _transferId &&
                         _download != null && PlayerStatus == PlayerStatus.DOWNLOADING_MAP)
                {
                    var block = WorldBlockCodec.Decode(cmd.Payload, cmd.Compressed);
                    if (!_download.Add(cmd.BlockIndex, block)) return;
                    _wireBytes += cmd.Payload.Length;
                    long now = _downloadClock.ElapsedMilliseconds;
                    if (_download.Complete || now - _lastProgressMs >= 100)
                    {
                        _lastProgressMs = now;
                        _uiSystem?.SetLoadProgress(_download.ReceivedBytes, _download.TotalBytes - _download.ReceivedBytes);
                    }
                }
                else return;

                if (!_download.Complete) return;
                Log.Info($"[WorldTransfer] #{_transferId} verified {_download.TotalBytes} bytes " +
                         $"({_wireBytes} bytes transferred) in {_downloadClock.ElapsedMilliseconds}ms.");
                var stream = _download.ToStream();
                _download = null;
                LoadingMap(stream, _transferId);
            }
            catch (System.IO.InvalidDataException ex)
            {
                Log.Error("Invalid multiplayer save transfer.", ex);
                _uiSystem?.SetJoinErrors("CS2M.UI.JoinError.DownloadFailed");
                Inactive();
            }
        }

        private void LoadingMap(SlicedPacketStream stream, int transferId)
        {
            ToolSyncState.Reset();
            PlayerStatus = PlayerStatus.LOADING_MAP;
            var connection = _networkManager;
            TaskManager.instance.EnqueueTask("LoadMap", async () =>
            {
                bool success = false;
                try
                {
                    if (connection != _networkManager) return;
                    SaveLoadHelper helper = GetSaveLoadHelper();
                    success = helper != null && await helper.LoadGame(stream);
                }
                catch (Exception ex)
                {
                    Log.Error("Error opening multiplayer save game.", ex);
                }
                finally
                {
                    stream.Clear();
                }

                if (connection != _networkManager) return;
                if (success)
                {
                    if (Playing())
                        SendToServer(new ClientLevelLoadedCommand { TransferId = transferId });
                }
                else
                {
                    Log.Error("Failed to load transferred multiplayer save game.");
                    _uiSystem?.SetJoinErrors("CS2M.UI.JoinError.DownloadFailed");
                    Inactive();
                }
            });
        }

        public bool Playing()
        {
            if (PlayerStatus != PlayerStatus.LOADING_MAP)
            {
                return false;
            }

            PlayerStatus = PlayerStatus.PLAYING;
            return true;
        }

        // INACTIVE -> PLAYING (Server)
        public bool Playing(ConnectionConfig connectionConfig)
        {
            if (PlayerStatus != PlayerStatus.INACTIVE)
            {
                return false;
            }

            _networkManager = new NetworkManager();

            bool serverStarted = _networkManager.StartServer(connectionConfig);
            if (!serverStarted)
            {
                return false;
            }

            PlayerType = PlayerType.SERVER;
            PlayerStatus = PlayerStatus.PLAYING;
            return true;
        }

        public void Blocked()
        {
        }

        public bool Inactive()
        {
            TransactionHandler.ClearTransactions();
            IgnoreHelper.Instance.ResetIgnore();
            ToolSyncState.Reset();

            // Retain a single interrupted download in memory, scoped to this server.
            if (_download != null)
            {
                _partial = _download;
                _resumeUntil = DateTime.UtcNow.AddMinutes(5);
                _download = null;
            }

            _networkManager?.Stop();
            _networkManager = null;

            PlayerStatus = PlayerStatus.INACTIVE;
            PlayerType = PlayerType.NONE;
            PlayerId = -1;
            Command.LocalPlayerId = -1;
            return true;
        }

        public void OnUpdate()
        {
            if (_partial != null && DateTime.UtcNow >= _resumeUntil) _partial = null;
            if (_uiSystem == null && World.DefaultGameObjectInjectionWorld != null)
            {
                _uiSystem = World.DefaultGameObjectInjectionWorld.GetOrCreateSystemManaged<UISystem>();
            }

            if (PlayerStatus != PlayerStatus.INACTIVE && _networkManager != null)
            {
                _networkManager.ProcessEvents();
                TransactionHandler.FinishSend();
            }
        }

        public void UpdateUsername(string username)
        {
            if (PlayerStatus != PlayerStatus.INACTIVE)
            {
                return;
            }

            Username = username;
        }

        public void UpdatePlayerType(PlayerType playerType)
        {
            PlayerType = playerType;
        }

        public string GetConnectionPassword()
        {
            return _networkManager?.GetConnectionPassword() ?? string.Empty;
        }

        public void SendToAll(CommandBase message)
        {
            message.SenderId = PlayerId;
            if (PlayerType == PlayerType.SERVER)
            {
                _networkManager?.SendToAllClients(message);
            }
            else if (PlayerType == PlayerType.CLIENT)
            {
                _networkManager?.SendToServer(message);
            }
        }

        public void SendToClient(NetPeer peer, CommandBase message)
        {
            message.SenderId = PlayerId;
            _networkManager?.SendToClient(peer, message);
        }

        public void SendToServer(CommandBase message)
        {
            if (PlayerType == PlayerType.CLIENT)
            {
                message.SenderId = PlayerId;
                _networkManager?.SendToServer(message);
            }
        }

        public void SendToClients(CommandBase message)
        {
            if (PlayerType == PlayerType.SERVER)
            {
                message.SenderId = PlayerId;
                _networkManager?.SendToAllClients(message);
            }
        }

        public void SendToOtherClients(CommandBase message, NetPeer excludePeer)
        {
            if (PlayerType == PlayerType.SERVER)
            {
                DeliveryChannel channel = CommandInternal.Instance.GetDeliveryChannel(message);
                _networkManager?.RelayToOtherJoinedClients(message, excludePeer, channel);
            }
        }

        public void SendToApiServer(ApiCommandBase message)
        {
            _networkManager?.SendToApiServer(message);
        }

        public void PlayerStatusChanged(PlayerStatus oldPlayerStatus, PlayerStatus newPlayerStatus)
        {
            Log.Debug($"LocalPlayer: changed player status from {oldPlayerStatus} to {newPlayerStatus}");
        }

        public void PlayerTypeChanged(PlayerType oldPlayerType, PlayerType newPlayerType)
        {
            Log.Debug($"LocalPlayer: changed player type from {oldPlayerType} to {newPlayerType}");
            Command.CurrentRole = newPlayerType switch
            {
                PlayerType.SERVER => MultiplayerRole.Server,
                PlayerType.CLIENT => MultiplayerRole.Client,
                _ => MultiplayerRole.None
            };
        }
    }
}
