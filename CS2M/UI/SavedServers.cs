using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using Colossal.UI.Binding;
using CS2M.API.Networking;
using CS2M.Networking;
using CS2M.Settings;
using Game;

namespace CS2M.UI
{
    public partial class UISystem
    {
        private SavedServers _serverStore;
        private ValueBinding<List<string>> _savedServers;
        private ValueBinding<string> _serverStatus;

        private void RegisterSavedServers()
        {
            _serverStore = new SavedServers(UnityEngine.Application.persistentDataPath);
            AddBinding(_savedServers = new ValueBinding<List<string>>(Mod.Name, "SavedServers",
                new List<string>(), new ListWriter<string>()));
            AddBinding(_serverStatus = new ValueBinding<string>(Mod.Name, "SavedServerStatus", ""));
            AddBinding(new TriggerBinding(Mod.Name, "SaveServer", () => WithServers(SaveServer)));
            AddBinding(new TriggerBinding<string>(Mod.Name, "ForgetServer", label => WithServers(() =>
            {
                if (!_savedServers.value.Contains(label)) return;
                _savedServers.Update(_serverStore.Forget(label));
            })));
            AddBinding(new TriggerBinding<string>(Mod.Name, "JoinSavedServer", label => WithServers(() =>
            {
                if (!_savedServers.value.Contains(label)) return;
                var server = _serverStore.Find(label);
                if (server == null)
                {
                    _savedServers.Update(_serverStore.Labels());
                    return;
                }
                // Keep the manual form separate. Never copy a stored secret into a UI binding.
                SetJoinErrors();
                NetworkInterface.Instance.UpdateLocalPlayerUsername(server.Username);
                NetworkInterface.Instance.Connect(server.Connection);
            })));
        }

        private void SaveServer()
        {
            var config = new ConnectionConfig(_joinIPAddress.value, _joinPort.value, _password.value);
            var server = new SavedServer(config, _username.value);
            List<string> labels;
            try { labels = _serverStore.Save(server); }
            catch (InvalidOperationException)
            {
                _serverStatus.Update("full");
                return;
            }
            _savedServers.Update(labels);
            _serverStatus.Update("saved");
        }

        private void WithServers(Action action)
        {
            if (_gameMode != GameMode.MainMenu || !_joinMenuVisible.value || HostRecovery.IsRestoring ||
                NetworkInterface.Instance.LocalPlayer.PlayerStatus != PlayerStatus.INACTIVE) return;
            _serverStatus.Update("");
            try { action(); }
            catch (Exception ex) when (ex is CryptographicException or DllNotFoundException or
                EntryPointNotFoundException or PlatformNotSupportedException)
            {
                _serverStatus.Update("unavailable");
            }
            catch (ArgumentException) { _serverStatus.Update("invalid"); }
            catch (Exception) { _serverStatus.Update("failed"); }
        }
    }
}
