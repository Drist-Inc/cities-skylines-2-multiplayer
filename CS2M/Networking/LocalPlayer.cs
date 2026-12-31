using System;
using System.Collections.Generic;
using System.Linq;
using Colossal;
using Colossal.PSI.Common;
using Colossal.Serialization.Entities;
using CS2M.API;
using CS2M.API.Commands;
using CS2M.API.Helpers;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Helpers;
using CS2M.Mods;
using CS2M.Systems;
using CS2M.UI;
using CS2M.Util;
using Game;
using LiteNetLib;
using Unity.Entities;

namespace CS2M.Networking
{
    public class LocalPlayer : Player
    {
        private WorldDownloadCache _cache;
        private System.Threading.Tasks.Task<WorldDownload> _opening;
        private WorldDownload _download;
        private int _documentBytes;
        private byte[] _tcpToken;
        private WorldTransferCommand _deltaOffer;
        private WorldTransferCommand _cityOffer;
        private byte[] _downloadCity;
        private TcpWorldReceiver _tcp;
        internal int LocalPort => _networkManager?.LocalPort ?? 0;
        internal bool AllowDifferentModVersions { get; set; }
        private WorldDownload _partial;
        private string _downloadHost;
        private int _transferId;
        internal readonly WorldJoinEdits JoinEdits = new();
        internal bool CanEdit => PlayerType != PlayerType.CLIENT || (PlayerStatus == PlayerStatus.PLAYING && JoinEdits.Ready);
        internal bool WaitingForEdits => PlayerStatus == PlayerStatus.PLAYING && !CanEdit;
        internal long JoinStartRevision => JoinEdits.Start;
        internal long JoinTargetRevision => JoinEdits.Target;
        private readonly System.Diagnostics.Stopwatch _downloadClock = new();
        private long _wireBytes;
        private NetworkManager _networkManager;
        private UISystem _uiSystem;
        private long _lastProgressMs;
        private long _lastProgressLogMs;
        private bool _resyncing;
        internal bool LoadingSave { get; private set; }
        internal bool CanStartSession => PlayerStatus == PlayerStatus.INACTIVE && !LoadingSave && !HostRecovery.IsRestoring;
        internal readonly ConstructionReceiver Construction = new();
        internal readonly ConstructionReview Review = new();
        private long _joinedAt;
        internal readonly ConstructionRecovery Recovery = new();
        internal readonly ManualResync Resync = new();
        private readonly System.Diagnostics.Stopwatch _sessionClock = System.Diagnostics.Stopwatch.StartNew();

        public LocalPlayer()
        {
            PlayerStatusChangedEvent += PlayerStatusChanged;
            PlayerTypeChangedEvent += PlayerTypeChanged;
        }

        internal long NowMs => _sessionClock.ElapsedMilliseconds;
        internal int LastPacketAgeMs => _networkManager?.LastPacketAgeMs ?? -1;
        private ConnectionConfig _clientConfig;
        private HashSet<string> _joinCapabilities;
        private readonly ReconnectSchedule _retry = new();
        private readonly ClientJoinDeadline _joinDeadline = new();
        private readonly BackgroundSession _background = new(
            () => UnityEngine.Application.runInBackground, value => UnityEngine.Application.runInBackground = value);
        private long _lastNetworkFrame;

        internal static bool CanCancelJoin(PlayerStatus status) => status is
            PlayerStatus.GET_SERVER_INFO or PlayerStatus.DIRECT_CONNECT or
            PlayerStatus.CONNECTION_ESTABLISHED or PlayerStatus.WAITING_TO_JOIN or
            PlayerStatus.DOWNLOADING_MAP;

        internal static bool KeepSessionOnPreload(GameMode mode, Purpose purpose, bool loadingSave) =>
            loadingSave && mode == GameMode.Game && purpose == Purpose.LoadGame;

        public bool GetServerInfo(ConnectionConfig connectionConfig)
        {
            if (!CanStartSession) return false;
            _retry.Reset();
            return StartClient(connectionConfig);
        }

        private bool StartClient(ConnectionConfig config)
        {
            if (config == null || !config.TryGetEndPoint(out var endpoint))
            {
                _uiSystem?.SetJoinErrors(config?.HasValidPort == false
                    ? "CS2M.UI.InvalidPort" : "CS2M.UI.JoinError.InvalidIP");
                return false;
            }
            try
            {
                return ConnectClient(config, endpoint.ToString());
            }
            catch (Exception ex)
            {
                Log.Warn($"[Join] Could not start client. {ex}");
                _uiSystem?.SetJoinErrors("CS2M.UI.JoinError.ClientFailed");
                Inactive();
                return false;
            }
        }

        private bool ConnectClient(ConnectionConfig config, string endpoint)
        {
            ModSupport.Instance.EnsureConnections();
            if (_downloadHost != endpoint) _partial = null;
            _downloadHost = endpoint;
            _transferId = 0;
            _clientConfig = config;
            _networkManager = new NetworkManager();
            _networkManager.ClientConnectSuccessfulEvent += ConnectionEstablished;
            _networkManager.ClientConnectFailedEvent += () => Disconnected(DisconnectReason.ConnectionFailed);
            _networkManager.ClientDisconnectEvent += Disconnected;
            if (!_networkManager.InitConnect(config))
            {
                Disconnected(DisconnectReason.ConnectionFailed);
                return false;
            }
            PlayerType = PlayerType.CLIENT;
            PlayerStatus = PlayerStatus.DIRECT_CONNECT;
            if (_networkManager.Connect()) return true;
            Disconnected(DisconnectReason.ConnectionFailed);
            return false;
        }

        internal bool Disconnected(DisconnectReason reason)
        {
            if (_clientConfig == null || _networkManager == null) return false;
            if (!_retry.Schedule(reason, NowMs, PlayerStatus))
            {
                _uiSystem?.SetJoinErrors(PlayerStatus switch
                {
                    PlayerStatus.CONNECTION_ESTABLISHED => "CS2M.UI.JoinError.HandshakeFailed",
                    PlayerStatus.DOWNLOADING_MAP or PlayerStatus.LOADING_MAP => "CS2M.UI.JoinError.DownloadFailed",
                    _ => "CS2M.UI.JoinError.FailedToConnect"
                });
                return Inactive();
            }

            AwaitReconnect(reason.ToString());
            return true;
        }

        private void AwaitReconnect(string reason)
        {
            ResetConnection();
            PlayerStatus = PlayerStatus.GET_SERVER_INFO;
            Log.Info($"[Reconnect] {reason}, retry {_retry.Attempt} scheduled.");
            Chat.Instance?.PrintGameMessage($"Connection lost. Reconnecting ({_retry.Attempt}/4)...");
        }

        public bool ConnectionEstablished()
        {
            if (PlayerStatus != PlayerStatus.DIRECT_CONNECT) return false;

            try
            {
                SendPreconditions();
            }
            catch (Exception ex)
            {
                Log.Warn($"[Preconditions] Could not prepare or send the connection request. {ex}");
                _uiSystem?.SetJoinErrors("CS2M.UI.JoinError.HandshakeFailed");
                Inactive();
                return false;
            }

            PlayerStatus = PlayerStatus.CONNECTION_ESTABLISHED;
            return true;
        }

        private void SendPreconditions()
        {
            // Some playsets finish loading their optional assemblies after menu preload.
            Mod.InstallToolAdapters();
            var capabilities = ModSupport.Instance.RequiredModsForSync;
            _joinCapabilities = new HashSet<string>(capabilities, StringComparer.Ordinal);
            SendToServer(new PreconditionsCheckCommand
            {
                Username = Username,
                Password = GetConnectionPassword(),
                ModVersion = VersionUtil.GetModVersion(),
                GameVersion = VersionUtil.GetGameVersion(),
                Mods = capabilities,
                LoadedMods = PreconditionsUtil.ReadInventory(),
                DlcIds = DlcCompat.RequiredDLCsForSync,
            });
        }

        public void PreconditionsError(PreconditionsErrorCommand command)
        {
            if (PlayerType != PlayerType.CLIENT || PlayerStatus != PlayerStatus.CONNECTION_ESTABLISHED) return;
            if (_retry.RetryBusyName(command.Errors, NowMs))
            {
                AwaitReconnect(command.Errors.ToString());
                return;
            }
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
                List<int> serverDLCs = command.DlcIds ?? new List<int>();

                IEnumerable<string> clientNotServer = clientDLCs.Where(mod => !serverDLCs.Contains(mod))
                    .Select(id => DlcCompat.GetDisplayName(new DlcId(id)));
                IEnumerable<string> serverNotClient = serverDLCs.Where(mod => !clientDLCs.Contains(mod))
                    .Select(id => DlcCompat.GetDisplayName(new DlcId(id)));

                errors.Add("precondition:DLCS_MISMATCH");
                errors.Add(string.Join(", ", serverNotClient));
                errors.Add(string.Join(", ", clientNotServer));
            }

            if (err.HasFlag(PreconditionsUtil.Errors.MOD_LIST_UNAVAILABLE))
                errors.Add("CS2M.UI.JoinError.MOD_LIST_UNAVAILABLE");

            if ((err & (PreconditionsUtil.Errors.SYNC_UNAVAILABLE | PreconditionsUtil.Errors.MODS_MISMATCH)) != 0)
                AppendModErrors(errors, command, ModSupport.Instance.RequiredModsForSync);

            _uiSystem?.SetJoinErrors(errors.ToArray());
        }

        internal static void AppendModErrors(List<string> errors, PreconditionsErrorCommand command, List<string> clientMods)
        {
            var serverMods = command.Mods ?? new List<string>();
            bool unavailable = command.Errors.HasFlag(PreconditionsUtil.Errors.SYNC_UNAVAILABLE) ||
                clientMods.Any(PreconditionsUtil.IsUnavailable) || serverMods.Any(PreconditionsUtil.IsUnavailable);
            if (unavailable)
            {
                errors.Add("precondition:SYNC_UNAVAILABLE");
                errors.Add(UnavailableNames(serverMods));
                errors.Add(UnavailableNames(clientMods));
            }

            if (!command.Errors.HasFlag(PreconditionsUtil.Errors.MODS_MISMATCH)) return;
            // A failed binding also changes the schema list. Do not present its
            // internal keys as mods that need to be installed.
            var missing = (command.MissingMods ?? new List<string>()).Where(s => !ModSupport.IsWire(s)).ToList();
            var builds = missing.Intersect(command.DifferentBuilds ?? new List<string>()).ToList();
            if (builds.Count > 0)
            {
                errors.Add("precondition:MOD_BUILDS");
                errors.Add(string.Join(", ", builds));
                missing = missing.Except(builds).ToList();
            }
            var serverOnly = serverMods.Except(clientMods).ToList();
            var clientOnly = clientMods.Except(serverMods).ToList();
            int wireDifferences = serverOnly.RemoveAll(ModSupport.IsWire) + clientOnly.RemoveAll(ModSupport.IsWire);
            bool incompatible = !unavailable && wireDifferences != 0;
            if (incompatible) errors.Add("CS2M.UI.JoinError.COMMANDS_MISMATCH");
            string required = string.Join(", ", unavailable ? missing : serverOnly.Union(missing));
            string extra = unavailable ? "" : string.Join(", ", clientOnly);
            if ((unavailable || incompatible || builds.Count > 0) && required.Length == 0 && extra.Length == 0) return;
            errors.Add("precondition:MODS_MISMATCH");
            errors.Add(required);
            errors.Add(extra);
        }

        private static string UnavailableNames(IEnumerable<string> mods) =>
            string.Join(", ", mods.Where(PreconditionsUtil.IsUnavailable)
                .Where(s => s.Length <= ModSupport.UnavailablePrefix.Length + 128)
                .Select(s => s.Substring(ModSupport.UnavailablePrefix.Length).Trim())
                .Where(name => name.Length > 0 && name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_'))
                .Distinct(StringComparer.Ordinal).Take(16));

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
                if (cmd.Kind == WorldTransferKind.CityKey)
                {
                    if (cmd.TransferId > _transferId && _download == null && _opening == null &&
                        cmd.Payload?.Length == WorldDownload.HashSize)
                        _cityOffer = new WorldTransferCommand { TransferId = cmd.TransferId, Payload = cmd.Payload };
                    return;
                }
                if (cmd.Kind == WorldTransferKind.DeltaOffer)
                {
                    if (cmd.TransferId > _transferId && _download == null && _opening == null &&
                        cmd.Payload?.Length <= WorldDelta.MaxOfferBytes)
                        _deltaOffer = new WorldTransferCommand { TransferId = cmd.TransferId, Payload = cmd.Payload };
                    return;
                }
                if (cmd.Kind == WorldTransferKind.Manifest)
                {
                    if (_download != null || _opening != null || cmd.TransferId <= _transferId) return;
                    _resyncing = PlayerStatus == PlayerStatus.PLAYING;
                    if (_resyncing) InterruptEdits();
                    if (_resyncing)
                        PlayerStatus = PlayerStatus.DOWNLOADING_MAP; // /resync
                    if (PlayerStatus != PlayerStatus.DOWNLOADING_MAP) return;

                    var manifest = cmd.Manifest ?? throw new System.IO.InvalidDataException("Missing map manifest.");
                    _documentBytes = WorldDownload.ValidateDocumentLength(manifest.TotalBytes, cmd.BlockIndex);
                    // The manifest and construction commands share the ordered gameplay
                    // channel. Preserve edits arriving after the snapshot.
                    TransactionHandler.ClearTransactions();
                    ToolSyncState.Reset(preserveHistory: Review.HasSession);
                    SectorRepair.Reset();
                    SharedCityStats.Reset();
                    Construction.Reset(manifest.SnapshotRevision);
                    JoinEdits.Begin(cmd.TransferId, manifest.SnapshotRevision);
                    Recovery.Snapshot(manifest.SnapshotRevision);
                    _transferId = cmd.TransferId;
                    _cache ??= new WorldDownloadCache(System.IO.Path.Combine(
                        UnityEngine.Application.persistentDataPath, "ModsData", "CS2M"));
                    _uiSystem?.SetDownloadStage("cache");
                    _tcpToken = cmd.TcpToken?.Length == WorldTcp.TokenSize ? cmd.TcpToken : null;
                    var offer = _tcpToken != null && _deltaOffer?.TransferId == _transferId ? _deltaOffer.Payload : null;
                    _deltaOffer = null;
                    var city = _cityOffer?.TransferId == _transferId ? _cityOffer.Payload : null;
                    _cityOffer = null;
                    if (city == null ? _downloadCity != null : _downloadCity == null || !city.SequenceEqual(_downloadCity))
                        _partial = null;
                    _downloadCity = city;
                    // Keep the previous verified blocks until the new cache has
                    // opened. A second disconnect may arrive while it is scanning.
                    _opening = _cache.OpenAsync(manifest.TotalBytes, cmd.Payload, _partial, manifest.Prefixes, offer, city);
                    _joinDeadline.Manifest(NowMs);
                    _wireBytes = 0;
                    _lastProgressMs = 0;
                    _lastProgressLogMs = 0;
                    _downloadClock.Restart();
                    return;
                }
                else if (cmd.Kind == WorldTransferKind.Block && cmd.TransferId == _transferId &&
                         _download != null && _tcp == null && PlayerStatus == PlayerStatus.DOWNLOADING_MAP)
                {
                    var block = WorldBlockCodec.Decode(cmd.Payload, cmd.Compressed);
                    if (!_download.Add(cmd.BlockIndex, block)) return;
                    _wireBytes += cmd.Payload.Length;
                    _joinDeadline.Received(_download.ReceivedBytes, _wireBytes, NowMs);
                    long now = _downloadClock.ElapsedMilliseconds;
                    if (now - _lastProgressLogMs >= 10000)
                    {
                        _lastProgressLogMs = now;
                        Log.Info($"[WorldTransfer] #{_transferId} received {_download.ReceivedBytes}/{_download.TotalBytes} bytes in {now}ms.");
                    }
                    if (_download.Complete || now - _lastProgressMs >= 100)
                    {
                        _lastProgressMs = now;
                        _uiSystem?.SetLoadProgress(_download.ReceivedBytes, _download.TotalBytes - _download.ReceivedBytes,
                            wireBytes: _wireBytes);
                    }
                }
                else return;

                FinishDownloadIfComplete();
            }
            catch (System.IO.InvalidDataException ex)
            {
                Log.Error("Invalid multiplayer save transfer.", ex);
                _uiSystem?.SetJoinErrors("CS2M.UI.JoinError.DownloadFailed");
                Inactive();
            }
        }

        // Only the active manifest can publish its bitmap, always on the game thread.
        private void PollDownloadCache()
        {
            if (PlayerStatus != PlayerStatus.DOWNLOADING_MAP) return;
            try
            {
                if (_tcp != null)
                {
                    long elapsed = _downloadClock.ElapsedMilliseconds;
                    if (!_tcp.Done)
                    {
                        if (elapsed - _lastProgressMs >= 100)
                        {
                            var (have, transferred) = _tcp.Progress;
                            _joinDeadline.Received(have, transferred, NowMs);
                            _lastProgressMs = elapsed;
                            _uiSystem?.SetLoadProgress(have, _download.TotalBytes - have, wireBytes: transferred);
                            if (elapsed - _lastProgressLogMs >= 10000)
                            {
                                _lastProgressLogMs = elapsed;
                                Log.Info($"[WorldTransfer] #{_transferId} TCP received {have}/{_download.TotalBytes} bytes in {elapsed}ms.");
                            }
                        }
                        return;
                    }
                    var completed = _tcp;
                    _tcp = null;
                    completed.Stop();
                    _wireBytes += completed.Transferred;
                    if (completed.PatchPayload > 0 || completed.PatchError != null)
                        Log.Info($"[WorldTransfer] #{_transferId} delta received {completed.PatchPayload} bytes, " +
                                 $"verified {completed.PatchedBytes}, error={completed.PatchError ?? "none"}.");
                    Log.Info($"[WorldTransfer] #{_transferId} TCP connections={completed.Connections}, retries={completed.Retries}, elapsed={elapsed}ms including cache.");
                    if (!_download.Complete)
                        Log.Info($"[WorldTransfer] #{_transferId} TCP stopped after {completed.Transferred} bytes. Resuming via UDP. {completed.Error}");
                    else
                        Log.Info($"[WorldTransfer] #{_transferId} TCP completed, {completed.Transferred} bytes.");
                    _uiSystem?.SetLoadProgress(_download.ReceivedBytes, _download.TotalBytes - _download.ReceivedBytes,
                        wireBytes: _wireBytes);
                }
                else
                {
                    if (_opening == null || !_opening.IsCompleted) return;
                    var opening = _opening;
                    _opening = null;
                    _download = opening.GetAwaiter().GetResult();
                    _partial = null;
                    _uiSystem?.SetDownloadStage("");
                    _uiSystem?.SetLoadProgress(_download.ReceivedBytes, _download.TotalBytes - _download.ReceivedBytes, true);
                    Log.Info($"[WorldTransfer] #{_transferId} reusing {_download.ReceivedBytes}/{_download.TotalBytes} bytes. {_download.CacheSummary}");
                    var server = _networkManager?.ConnectedServer;
                    // A manifest cannot redirect the client to a different address or port.
                    if (_tcpToken != null && !_download.Complete && server != null)
                    {
                        _tcp = new TcpWorldReceiver(server, _tcpToken, _download);
                        _uiSystem?.SetDownloadTransport("TCP");
                        _tcpToken = null;
                        return;
                    }
                }
                // This is both a TCP receipt and the request for any missing UDP blocks.
                _joinDeadline.Received(_download.ReceivedBytes, _wireBytes, NowMs);
                if (!_download.Complete) _uiSystem?.SetDownloadTransport("UDP");
                SendToServer(new WorldTransferCommand
                {
                    Kind = WorldTransferKind.Have,
                    TransferId = _transferId,
                    Payload = _download.GetHaveBitmap()
                });
                FinishDownloadIfComplete();
            }
            catch (Exception ex)
            {
                Log.Error("Failed to prepare multiplayer save transfer.", ex);
                _uiSystem?.SetJoinErrors("CS2M.UI.JoinError.DownloadFailed");
                Inactive();
            }
        }

        private void FinishDownloadIfComplete()
        {
            if (!_download.Complete) return;
            Log.Info($"[WorldTransfer] #{_transferId} verified {_download.TotalBytes} bytes " +
                     $"({_wireBytes} bytes transferred) in {_downloadClock.ElapsedMilliseconds}ms.");
            var stream = _download.ToStream(_documentBytes, out var documents);
            _download = null;
            LoadingMap(stream, _transferId, documents);
        }

        private void LoadingMap(SlicedPacketStream stream, int transferId, byte[] documents)
        {
            PlayerStatus = PlayerStatus.LOADING_MAP;
            var connection = _networkManager;
            TaskManager.instance.EnqueueTask("LoadMap", async () =>
            {
                if (connection != _networkManager)
                {
                    stream.Clear();
                    return;
                }
                bool success = false;
                bool integrationsChanged = false;
                LoadingSave = true;
                try
                {
                    var helper = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<SaveLoadHelper>();
                    using var loading = Injections.ClientMapLoading.Begin();
                    var snapshot = ModDocumentSnapshot.Prepare(documents);
                    if (helper != null && await helper.LoadGame(stream) && connection == _networkManager &&
                        transferId == _transferId && PlayerStatus == PlayerStatus.LOADING_MAP)
                    {
                        var active = ModSupport.Instance.RequiredModsForSync;
                        integrationsChanged = _joinCapabilities == null || !_joinCapabilities.SetEquals(active) ||
                            active.Any(PreconditionsUtil.IsUnavailable);
                        if (!integrationsChanged)
                        {
                            snapshot.Restore();
                            success = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("Error opening multiplayer save game.", ex);
                }
                finally
                {
                    stream.Clear();
                    LoadingSave = false;
                }

                if (connection != _networkManager) return;
                if (success)
                {
                    if (Playing())
                    {
                        SendToServer(new ClientLevelLoadedCommand { TransferId = transferId });
                        if (_resyncing)
                            Chat.Instance?.PrintGameMessage("Host map loaded. Checking city synchronization...");
                        _resyncing = false;
                    }
                }
                else
                {
                    Log.Error("Failed to load transferred multiplayer save game.");
                    _uiSystem?.SetJoinErrors(integrationsChanged
                        ? "CS2M.UI.JoinError.SYNC_UNAVAILABLE" : "CS2M.UI.JoinError.DownloadFailed");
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

            _retry.Reset();
            World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<SimulationSyncSystem>()?.BeginClientJoin();
            _joinedAt = NowMs;
            PlayerStatus = PlayerStatus.PLAYING;
            return true;
        }

        // INACTIVE -> PLAYING (Server)
        public bool Playing(ConnectionConfig connectionConfig)
        {
            if (!CanStartSession)
            {
                return false;
            }

            // Resolve the same set of loaded extensions as the joining peer.
            ModSupport.Instance.EnsureConnections();
            Mod.InstallToolAdapters();
            _retry.Reset();
            _clientConfig = null;
            _networkManager = new NetworkManager();

            bool serverStarted = _networkManager.StartServer(connectionConfig);
            if (!serverStarted)
            {
                _networkManager = null;
                return false;
            }

            PlayerType = PlayerType.SERVER;
            Review.Enter(null, null);
            ToolSyncState.History.Clear();
            PlayerStatus = PlayerStatus.PLAYING;
            return true;
        }

        public void Blocked()
        {
        }

        public bool Inactive()
        {
            _retry.Reset();
            _clientConfig = null;
            ResetConnection();
            (Chat.Instance as ChatPanel)?.EndSession();
            return true;
        }

        internal void EnterCitySession(string session)
        {
            // A retry also passes through INACTIVE. Keep chat and the draft
            // until the host identifies the city, or the user disconnects.
            if (Review.Enter(session, Username)) return;
            ToolSyncState.History.Clear();
            if (_retry.Attempt != 0) (Chat.Instance as ChatPanel)?.EndSession();
        }

        private void InterruptEdits()
        {
            if (!Review.HasSession || PlayerType != PlayerType.CLIENT) return;
            Review.Interrupt(ToolSyncState.Outbox);
            // A second interruption while entering the city must not overwrite
            // the original view with the loading camera.
            if (PlayerStatus == PlayerStatus.PLAYING && CanEdit &&
                (!Review.View.HasValue || NowMs - _joinedAt >= 15000))
            {
                var world = World.DefaultGameObjectInjectionWorld;
                if (world != null && world.IsCreated)
                    Review.View = world.GetExistingSystemManaged<PlayerCursorSystem>()?.RememberView() ?? Review.View;
            }
        }

        private void ResetConnection()
        {
            InterruptEdits();
            if (PlayerType == PlayerType.SERVER) HostRecovery.Stop();
            SharedCityStats.Reset();
            SectorRepair.Reset();
            _resyncing = false;
            _tcp?.Stop();
            _tcp = null;
            _tcpToken = null;
            _deltaOffer = null;
            _cityOffer = null;
            _documentBytes = 0;
            _opening = null;
            Construction.Reset(0);
            JoinEdits.Begin(0, 0);
            Recovery.Disconnect();
            Resync.Reset();
            TransactionHandler.ClearTransactions();
            IgnoreHelper.Instance.ResetIgnore();
            ToolSyncState.Reset(preserveHistory: Review.HasSession);

            // Hold RAM only for automatic retries. Manual rejoins use the persistent cache.
            if (_retry.Attempt == 0) _partial = null;
            else if (_download != null) _partial = _download;
            _download = null;

            _networkManager?.Stop();
            _networkManager = null;

            PlayerStatus = PlayerStatus.INACTIVE;
            PlayerType = PlayerType.NONE;
            PlayerId = -1;
            Command.LocalPlayerId = -1;
        }

        internal void PollGameplay()
        {
            if (PlayerStatus == PlayerStatus.PLAYING) _networkManager?.PollGameplay();
        }

        public void OnUpdate()
        {
            if (_background.Active)
            {
                long now = NowMs;
                if (now - _lastNetworkFrame >= 5000)
                    Log.Info($"[Focus] Network update gap={now - _lastNetworkFrame}ms, focused={UnityEngine.Application.isFocused}.");
                _lastNetworkFrame = now;
            }
            if (_retry.TakeDue(NowMs, LoadingSave)) StartClient(_clientConfig);
            if (_uiSystem == null && World.DefaultGameObjectInjectionWorld != null)
            {
                _uiSystem = World.DefaultGameObjectInjectionWorld.GetOrCreateSystemManaged<UISystem>();
            }

            if (PlayerStatus != PlayerStatus.INACTIVE && _networkManager != null)
            {
                _networkManager.ProcessEvents();
                SectorRepair.Poll(this);
                PollDownloadCache();
                if (_joinDeadline.Expired(NowMs))
                {
                    Log.Warn($"[Join] No progress in {PlayerStatus}.");
                    Disconnected(DisconnectReason.Timeout);
                    return;
                }
                if (PlayerType == PlayerType.SERVER && PlayerStatus == PlayerStatus.PLAYING) HostRecovery.Poll();
                if (PlayerType == PlayerType.CLIENT && PlayerStatus == PlayerStatus.PLAYING)
                {
                    long now = NowMs;
                    if (WaitingForEdits)
                    {
                        var ack = JoinEdits.Poll(Construction, ToolSyncState.Incoming.Count, _networkManager.PendingPanels);
                        if (ack != null) SendToServer(ack);
                    }
                    if (CanEdit && ToolSyncState.Outbox.Count != 0)
                        ToolSyncState.Outbox.Poll(now, SendToServer, OnActionExpired, Review.Remember);
                    if (CanEdit) Review.Poll(now, SendToServer);
                    if (Resync.Checking)
                        Resync.ObserveProcessed(now, Construction.ProcessedThrough);
                    else
                        PollMissingConstruction(now);
                }
                TransactionHandler.FinishSend();
            }
        }

        private void PollMissingConstruction(long now)
        {
            if (Construction.WarnIfStalled(now))
                Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning,
                    "CS2M.UI.Resync.MissingRevision".Translate(Construction.ReceivedThrough + 1));
            if (!Construction.ShouldRequest(now)) return;
            Log.Info($"[ToolSync] Requesting missing construction after revision {Construction.ReceivedThrough}.");
            SendToServer(new ResyncRequestCommand
            {
                MissingOnly = true,
                AfterRevision = Construction.ReceivedThrough
            });
        }

        private static void OnActionExpired(uint seq)
        {
            ToolSyncState.History.Expire(NetworkInterface.Instance.LocalPlayer.PlayerId, seq);
            ToolSyncState.PendingClientCreated.Expire(seq);
            Log.Warn($"[ToolSync] No construction receipt for #{seq}. Checking host decision.");
            if (ToolSyncState.Guard.ShouldWarn())
                Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning, "CS2M.UI.Resync.Unconfirmed".Translate(seq));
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

        private void FocusChanged(bool focused)
        {
            _background.Refresh();
            Log.Info($"[Focus] focused={focused}, background={UnityEngine.Application.runInBackground}, last update={NowMs - _lastNetworkFrame}ms.");
        }

        public void PlayerStatusChanged(PlayerStatus oldPlayerStatus, PlayerStatus newPlayerStatus)
        {
            _joinDeadline.Status(newPlayerStatus, NowMs);
            if (_background.SetActive(newPlayerStatus != PlayerStatus.INACTIVE || _retry.Attempt != 0))
            {
                if (_background.Active)
                {
                    _lastNetworkFrame = NowMs;
                    UnityEngine.Application.focusChanged += FocusChanged;
                }
                else UnityEngine.Application.focusChanged -= FocusChanged;
                Log.Info($"[Focus] session={_background.Active}, background={UnityEngine.Application.runInBackground}.");
            }
            Log.Debug($"LocalPlayer: changed player status from {oldPlayerStatus} to {newPlayerStatus}");
        }

        public void PlayerTypeChanged(PlayerType oldPlayerType, PlayerType newPlayerType)
        {
            if (newPlayerType != PlayerType.SERVER) AllowDifferentModVersions = false;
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
