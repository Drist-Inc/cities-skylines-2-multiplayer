using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Colossal.UI.Binding;
using CS2M.Helpers;
using CS2M.Networking;
using CS2M.Util;

namespace CS2M.UI
{
    public partial class UISystem
    {
        private const string UpdaterName = "CS2M.Updater.exe";
        private ValueBinding<string> _updateState;
        private ValueBinding<string> _availableVersion;
        private ValueBinding<bool> _updaterMissing;
        private Task<UpdateRelease> _checking;
        private Task _staging;
        private UpdateRelease _release;
        private long _nextCheck;
        private bool _queued;
        private readonly CancellationTokenSource _updateLifetime = new();

        private static bool UpdaterMissing() => Environment.OSVersion.Platform == PlatformID.Win32NT &&
            !File.Exists(Path.Combine(UnityEngine.Application.persistentDataPath, "Mods", Mod.Name, UpdaterName));

        private void RegisterUpdates()
        {
            AddBinding(_updateState = new ValueBinding<string>(Mod.Name, "UpdateState", GitHubUpdates.Configured ? "idle" : "disabled"));
            AddBinding(_availableVersion = new ValueBinding<string>(Mod.Name, "AvailableVersion", ""));
            AddBinding(_updaterMissing = new ValueBinding<bool>(Mod.Name, "UpdaterMissing", UpdaterMissing()));
            AddBinding(new TriggerBinding(Mod.Name, "CheckUpdate", () => CheckUpdates(true)));
            AddBinding(new TriggerBinding(Mod.Name, "StageUpdate", StageUpdate));
        }

        private void CheckUpdates(bool manual)
        {
            if (!GitHubUpdates.Configured || _queued || _checking != null || _staging != null) return;
            long now = Stopwatch.GetTimestamp();
            if (now < _nextCheck || (!manual && _nextCheck != 0)) return;
            _nextCheck = now + 15 * Stopwatch.Frequency;
            _release = null;
            _availableVersion.Update("");
            _updateState.Update("checking");
            var token = _updateLifetime.Token;
            var version = VersionUtil.GetModVersion();
            _checking = Task.Run(() => GitHubUpdates.CheckAsync(version, token), token);
        }

        private void StageUpdate()
        {
            if (_queued || _checking != null || _staging != null || _release == null) return;
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            {
                _updateState.Update("unsupported");
                return;
            }
            // A helper added to an incomplete install requires restarting the game.
            if (_updaterMissing.value || UpdaterMissing())
            {
                _updaterMissing.Update(true);
                return;
            }
            var release = _release;
            string profile = UnityEngine.Application.persistentDataPath;
            int pid;
            using (var game = Process.GetCurrentProcess()) pid = game.Id;
            var token = _updateLifetime.Token;
            _updateState.Update("preparing");
            _staging = Task.Run(() => PrepareInstalledUpdate(profile, pid, release, token), token);
        }

        private static async Task PrepareInstalledUpdate(string profile, int pid, UpdateRelease release, CancellationToken token)
        {
            // Use the helper shipped with the running version. Never run a file from the download.
            string installed = Path.Combine(profile, "Mods", Mod.Name);
            string source = Path.Combine(installed, UpdaterName);
            if (!File.Exists(source) || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0 ||
                FileVersionInfo.GetVersionInfo(Path.Combine(installed, "CS2M.dll")).FileVersion != VersionUtil.GetModVersion().ToString())
                throw new InvalidDataException("This is not the active local CS2M installation.");
            string workspace = UpdatePackage.CreateWorkspace(profile);
            string zip = Path.Combine(workspace, "update.zip");
            try
            {
                await GitHubUpdates.DownloadAsync(release, zip, token).ConfigureAwait(false);
                UpdatePackage.Validate(zip, release.Version, release.Sha256);
                token.ThrowIfCancellationRequested();
                string path = Path.Combine(workspace, UpdaterName);
                File.Copy(source, path);
                var options = new ProcessStartInfo
                {
                    FileName = path,
                    WorkingDirectory = workspace,
                    Arguments = FormattableString.Invariant($"{pid} {release.Version} {release.Sha256}"),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using var helper = Process.Start(options) ?? throw new IOException("Updater did not start.");
                for (int i = 0; i < 80; i++)
                {
                    if (helper.HasExited) throw new IOException("Updater stopped before accepting the package.");
                    string status = Path.Combine(workspace, "status.txt");
                    if (File.Exists(status))
                    {
                        using var stream = new FileStream(status, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var reader = new StreamReader(stream);
                        if (reader.ReadLine()?.Trim() == "waiting") return;
                    }
                    await Task.Delay(125).ConfigureAwait(false);
                }
                throw new TimeoutException("No acknowledgement from updater.");
            }
            catch
            {
                if (!File.Exists(Path.Combine(workspace, UpdaterName)) && File.Exists(zip)) File.Delete(zip);
                throw;
            }
        }

        private void TickUpdates()
        {
            if (_checking?.IsCompleted == true)
            {
                var job = _checking;
                _checking = null;
                if (job.Status == TaskStatus.RanToCompletion)
                {
                    _release = job.Result;
                    _availableVersion.Update(_release?.Version ?? "");
                    _updateState.Update(_release == null ? "current" : "available");
                }
                else
                {
                    Log.Warn($"[Updates] Check failed: {job.Exception?.GetBaseException().Message}");
                    _updateState.Update("unavailable");
                }
            }
            if (_staging?.IsCompleted == true)
            {
                _queued = _staging.Status == TaskStatus.RanToCompletion;
                if (!_queued) Log.Warn($"[Updates] Preparation failed: {_staging.Exception?.GetBaseException().Message}");
                _updateState.Update(_queued ? "queued" : "failed");
                _staging = null;
            }
        }

        protected override void OnDestroy()
        {
            if (_nameEdited.IsRunning) _playerNames?.Save(_username.value);
            _updateLifetime.Cancel();
            _updateLifetime.Dispose();
            base.OnDestroy();
        }
    }
}
