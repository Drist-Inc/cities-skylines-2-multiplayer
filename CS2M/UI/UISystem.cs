using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using CS2M.API;
using CS2M.API.Networking;
using CS2M.Mods;
using CS2M.Networking;
using CS2M.Settings;
using Game;
using Game.UI;
using Game.UI.InGame;

namespace CS2M.UI
{
    public partial class UISystem : UISystemBase
    {
        private ValueBinding<GameScreenUISystem.GameScreen> _activeGameScreenBinding;
        private ValueBinding<int> _activeMenuScreenBinding;
        private ValueBinding<int> _downloadDone;
        private ValueBinding<int> _downloadRemaining;
        private ValueBinding<int> _downloadSpeed;
        private ValueBinding<string> _downloadTransport;
        private ValueBinding<string> _downloadStage;

        private GameMode _gameMode = GameMode.Other;
        private ValueBinding<bool> _hostMenuVisible;
        private ValueBinding<int> _hostPort;
        private ValueBinding<string> _hostError;
        private ValueBinding<bool> _sessionLost;
        private ValueBinding<bool> _allowVersions;

        private ValueBinding<string> _joinIPAddress;
        private ValueBinding<bool> _joinMenuVisible;
        private ValueBinding<int> _joinPort;
        private ValueBinding<string> _password;
        private ValueBinding<List<string>> _joinErrorMessage;
        private ValueBinding<List<string>> _connectedPlayers;

        private ValueBinding<List<ModSupportStatus>> _modSupportStatus;
        private ValueBinding<string> _playerStatus;

        private ValueBinding<string> _username;
        private PlayerNameStore _playerNames;
        private readonly Stopwatch _nameEdited = new();

        private ChatPanel ChatPanel { get; } = new();

        protected override void OnStartRunning()
        {
            base.OnStartRunning();
            _activeMenuScreenBinding = BindingsHelper.GetValueBinding<int>("menu", "activeScreen");
            _activeGameScreenBinding =
                BindingsHelper.GetValueBinding<GameScreenUISystem.GameScreen>("game", "activeScreen");

            GamePanelUISystem gameChatPanel = World.GetOrCreateSystemManaged<GamePanelUISystem>();
            gameChatPanel.SetDefaultArgs(ChatPanel);
            ChatPanel.WelcomeChatMessage();
        }

        protected override void OnCreate()
        {
            base.OnCreate();

            AddBinding(new TriggerBinding(Mod.Name, "ShowMultiplayerMenu", ShowMultiplayerMenu));
            AddBinding(new TriggerBinding(Mod.Name, "HideJoinGameMenu", HideJoinGameMenu));
            AddBinding(new TriggerBinding(Mod.Name, "HideHostGameMenu", HideHostGameMenu));

            AddBinding(new TriggerBinding<string>(Mod.Name, "SetJoinIpAddress", ip => { _joinIPAddress.Update(ip); }));
            AddBinding(new TriggerBinding<int>(Mod.Name, "SetJoinPort", port => { _joinPort.Update(port); }));
            AddBinding(new TriggerBinding<int>(Mod.Name, "SetHostPort", port =>
            {
                _hostPort.Update(port);
                _hostError.Update("");
            }));
            AddBinding(new TriggerBinding(Mod.Name, "DismissSessionLost", () => _sessionLost.Update(false)));
            AddBinding(new TriggerBinding<string>(Mod.Name, "SetPassword", password => { _password.Update(password); }));
            AddBinding(new TriggerBinding<string>(Mod.Name, "SetUsername", username =>
            {
                _username.Update(username ?? "");
                _nameEdited.Restart();
            }));

            AddBinding(new TriggerBinding(Mod.Name, "JoinGame", JoinGame));
            AddBinding(new TriggerBinding(Mod.Name, "HostGame", HostGame));
            AddBinding(new TriggerBinding(Mod.Name, "StopServer", StopServer));

            AddBinding(_joinMenuVisible = new ValueBinding<bool>(Mod.Name, "JoinMenuVisible", false));
            AddBinding(_hostMenuVisible = new ValueBinding<bool>(Mod.Name, "HostMenuVisible", false));
            AddBinding(_modSupportStatus = new ValueBinding<List<ModSupportStatus>>(Mod.Name, "modSupport",
                new List<ModSupportStatus>(), new ListWriter<ModSupportStatus>(new ValueWriter<ModSupportStatus>())));

            AddBinding(_joinIPAddress = new ValueBinding<string>(Mod.Name, "JoinIpAddress", "127.0.0.1"));
            AddBinding(_joinPort = new ValueBinding<int>(Mod.Name, "JoinPort", 4230));
            AddBinding(_hostPort = new ValueBinding<int>(Mod.Name, "HostPort", 4230));
            AddBinding(_hostError = new ValueBinding<string>(Mod.Name, "HostError", ""));
            AddBinding(_sessionLost = new ValueBinding<bool>(Mod.Name, "SessionLost", false));
            AddBinding(_password = new ValueBinding<string>(Mod.Name, "Password", ""));
            _playerNames = new PlayerNameStore(UnityEngine.Application.persistentDataPath);
            AddBinding(_username = new ValueBinding<string>(Mod.Name, "Username", _playerNames.Load()));

            var player = NetworkInterface.Instance.LocalPlayer;
            AddBinding(_allowVersions = new ValueBinding<bool>(Mod.Name, "allowDifferentModVersions", player.AllowDifferentModVersions));
            AddBinding(new TriggerBinding<bool>(Mod.Name, "setAllowDifferentModVersions", SetAllowDifferentModVersions));
            AddBinding(_playerStatus = new ValueBinding<string>(Mod.Name, "PlayerStatus", player.PlayerStatus.ToString()));
            var isClient = new ValueBinding<bool>(Mod.Name, "IsClient", player.PlayerType == PlayerType.CLIENT);
            AddBinding(isClient);
            AddBinding(_downloadDone = new ValueBinding<int>(Mod.Name, "DownloadDone", 0));
            AddBinding(_downloadRemaining = new ValueBinding<int>(Mod.Name, "DownloadRemaining", 0));
            AddBinding(_downloadSpeed = new ValueBinding<int>(Mod.Name, "DownloadSpeed", 0));
            AddBinding(_downloadTransport = new ValueBinding<string>(Mod.Name, "DownloadTransport", ""));
            AddBinding(_downloadStage = new ValueBinding<string>(Mod.Name, "DownloadStage", ""));
            RegisterTransferDetails();
            AddBinding(_joinErrorMessage = new ValueBinding<List<string>>(Mod.Name, "JoinErrorMessage",
                new List<string>(), new ListWriter<string>()));
            AddBinding(_connectedPlayers = new ValueBinding<List<string>>(Mod.Name, "ConnectedPlayers",
                new List<string>(), new ListWriter<string>()));

            RegisterChatPanelBindings();
            RegisterSavedServers();
            RegisterCoopBindings();
            RegisterMarkerBindings();
            RegisterLogExport();
            RegisterUpdates();

            player.PlayerTypeChangedEvent += (_, type) =>
            {
                _allowVersions.Update(player.AllowDifferentModVersions);
                isClient.Update(type == PlayerType.CLIENT);
                if (type != PlayerType.CLIENT) ChatPanel.ResetResyncWait();
            };
            player.PlayerStatusChangedEvent += (_, status) =>
            {
                _timings.Status(status, player.NowMs);
                PublishTransferDetails(player.NowMs);
                if (status != PlayerStatus.PLAYING)
                {
                    ChatPanel.ResetResyncWait();
                    SetCoopVisible(false);
                }
                else ChatPanel.CurrentUsername.Update(player.Username ?? string.Empty);
                // A resync enters DOWNLOADING_MAP before the cache has supplied a new byte count.
                if (status == PlayerStatus.DOWNLOADING_MAP || status == PlayerStatus.INACTIVE)
                {
                    SetLoadProgress(0, 0);
                    SetDownloadTransport("");
                }
                SetDownloadStage(status == PlayerStatus.DOWNLOADING_MAP ? "prepare" : "");
                _playerStatus.Update(status.ToString());
                RefreshConnectedPlayers();
                if (status == PlayerStatus.LOADING_MAP)
                {
                    _joinMenuVisible.Update(false);
                }
            };
            NetworkInterface.Instance.PlayerJoinedEvent += _ => RefreshConnectedPlayers();
            NetworkInterface.Instance.PlayerLeftEvent += _ => RefreshConnectedPlayers();
            NetworkInterface.Instance.PlayerDisconnectedEvent += _ => RefreshConnectedPlayers();
        }

        private void RefreshModSupport()
        {
            _modSupportStatus.Update(DlcCompat.GetDlcSupport().Concat(ModCompat.GetModSupport()).ToList());
        }

        private void ShowMultiplayerMenu()
        {
            CheckUpdates(false);
            RefreshModSupport();
            if (_gameMode == GameMode.MainMenu)
            {
                var network = NetworkInterface.Instance;
                // This screen may be reopened after the city was unloaded. A live
                // game cannot be resumed from here. Keep a real join in progress.
                if (network.LocalPlayer.PlayerStatus is PlayerStatus.PLAYING or PlayerStatus.BLOCKED)
                    LeaveCitySession();
                _playerStatus.Update(network.LocalPlayer.PlayerStatus.ToString());
                if (!HostRecovery.IsRestoring)
                {
                    _restoreStatus.Update("");
                    _checkpoints.Update(HostRecovery.List());
                }
                _hostMenuVisible.Update(false);
                _joinMenuVisible.Update(true);
                WithServers(() => _savedServers.Update(_serverStore.Labels()));
            }
            else if (_gameMode == GameMode.Game)
            {
                _joinMenuVisible.Update(false);
                _hostMenuVisible.Update(true);
            }
        }

        private void HideJoinGameMenu()
        {
            if (HostRecovery.IsRestoring) return;
            // Back cancels an unfinished join, including a scheduled retry. Loading
            // a received save hides this form too and must keep the socket alive.
            if (_joinMenuVisible.value && _gameMode == GameMode.MainMenu &&
                LocalPlayer.CanCancelJoin(NetworkInterface.Instance.LocalPlayer.PlayerStatus))
                LeaveCitySession();
            RememberUsername();
            _joinMenuVisible.Update(false);
        }

        private void LeaveCitySession()
        {
            _sessionLost.Update(false);
            _hostError.Update("");
            var network = NetworkInterface.Instance;
            var player = network.LocalPlayer;
            if (player.PlayerStatus == PlayerStatus.INACTIVE && player.PlayerType == PlayerType.NONE) return;
            Log.Info($"[Menu] Closing {player.PlayerType} session in {player.PlayerStatus}.");
            network.StopServer();
            SetJoinErrors();
            RefreshConnectedPlayers();
        }

        private void HideHostGameMenu()
        {
            RememberUsername();
            _hostMenuVisible.Update(false);
        }

        // The game owns activeScreen. Escape may leave the menu via its global
        // input action without calling the mod's Back button.
        private void CheckMenuVisibility()
        {
            if (_hostMenuVisible.value && (_gameMode != GameMode.Game ||
                _activeGameScreenBinding.value != GameScreenUISystem.GameScreen.PauseMenu))
                HideHostGameMenu();
            if (_joinMenuVisible.value && (_gameMode != GameMode.MainMenu || _activeMenuScreenBinding.value != 0))
                HideJoinGameMenu();
        }

        private void RefreshConnectedPlayers()
        {
            _connectedPlayers?.Update(
                NetworkInterface.Instance.PlayerListJoined
                    .Select(p => $"{p.Username} (#{p.PlayerId})")
                    .ToList());
        }

        private void RememberUsername()
        {
            SaveMarkerSettings();
            _nameEdited.Reset();
            _username.Update(_playerNames.Save(_username.value));
        }

        private void JoinGame()
        {
            if (HostRecovery.IsRestoring) return;
            SetJoinErrors();
            RememberUsername();
            NetworkInterface.Instance.UpdateLocalPlayerUsername(_username.value);
            NetworkInterface.Instance.Connect(new ConnectionConfig(_joinIPAddress.value, _joinPort.value, _password.value));
        }

        internal void SetAllowDifferentModVersions(bool allow)
        {
            var player = NetworkInterface.Instance.LocalPlayer;
            if (player.PlayerType == PlayerType.CLIENT) return;
            player.AllowDifferentModVersions = allow;
            _allowVersions.Update(allow);
        }

        private void HostGame()
        {
            var network = NetworkInterface.Instance;
            if (!network.LocalPlayer.CanStartSession) return;
            if (!NetworkInterface.CityReady)
            {
                _hostError.Update("CS2M.UI.HostCityLoading");
                return;
            }
            var config = new ConnectionConfig(_hostPort.value, _password.value);
            if (!config.HasValidPort)
            {
                _hostError.Update("CS2M.UI.InvalidPort");
                return;
            }
            RememberUsername();
            network.UpdateLocalPlayerUsername(_username.value);
            network.StartServer(config);
            bool started = network.LocalPlayer.PlayerType == PlayerType.SERVER;
            _hostError.Update(started ? "" : "CS2M.UI.HostStartFailed");
            if (started) SetJoinErrors();
        }

        private void StopServer()
        {
            NetworkInterface.Instance.StopServer();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            // New Game and Load Game can go directly from city to city. Only
            // the client's own snapshot load (including resync) keeps the socket.
            if (!LocalPlayer.KeepSessionOnPreload(mode, purpose, NetworkInterface.Instance.LocalPlayer.LoadingSave))
                LeaveCitySession();
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            _gameMode = mode;
            if (mode != GameMode.Game) _sessionLost.Update(false);
            _hostMenuVisible.Update(false);
            _joinMenuVisible.Update(false);
        }

        private void RegisterChatPanelBindings()
        {
            AddBinding(ChatPanel.ChatMessages);
            AddBinding(ChatPanel.CurrentUsername);
            AddBinding(ChatPanel.LocalChatMessage);
            AddBinding(ChatPanel.SendChatMessage);
            AddBinding(ChatPanel.SetLocalChatMessage);
            AddBinding(ChatPanel.ResyncWaitSeconds);
            AddBinding(ChatPanel.RepairDone);
            AddBinding(ChatPanel.RepairTotal);
            ChatPanel.DownloadStage = _downloadStage;
            AddBinding(new TriggerBinding(Mod.Name, "RequestResync", ChatPanel.RequestResync));
        }

        public void SetDownloadStage(string value)
        {
            if (value == "cache")
            {
                long now = NetworkInterface.Instance.LocalPlayer.NowMs;
                _timings.BeginCache(now);
                PublishTransferDetails(now);
            }
            _downloadStage.Update(value);
        }

        public void SetDownloadTransport(string value) => _downloadTransport.Update(value);

        public void SetLoadProgress(int downloadDone, int downloadRemaining, bool reset = false, long wireBytes = 0)
        {
            if (reset)
            {
                long now = NetworkInterface.Instance.LocalPlayer.NowMs;
                _timings.EndCache(downloadDone, now);
                PublishTransferDetails(now);
            }
            _timings.Received(downloadDone, wireBytes);
            if (reset || downloadDone == 0) _downloadSpeed.Update(0);
            _downloadDone.Update(downloadDone);
            _downloadRemaining.Update(downloadRemaining);
        }

        public void SetJoinErrors(params string[] errorMessageKey)
        {
            _joinErrorMessage.Update(errorMessageKey.ToList());
            var local = NetworkInterface.Instance.LocalPlayer;
            if (errorMessageKey.Length > 0 && _gameMode == GameMode.MainMenu &&
                local.PlayerStatus == PlayerStatus.LOADING_MAP && !local.LoadingSave)
                _joinMenuVisible.Update(true);
            // The join form is already hidden when the game opens a received save.
            // Keep a visible warning if the session ends during that load or in play.
            _sessionLost.Update(errorMessageKey.Length > 0 &&
                (_gameMode == GameMode.Game || local.LoadingSave));
        }
    }
}
