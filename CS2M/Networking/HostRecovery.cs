using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Colossal;
using CS2M.API.Networking;
using CS2M.Helpers;
using CS2M.Mods;
using CS2M.Systems;
using CS2M.Util;
using Game;
using Game.SceneFlow;
using Game.Serialization;
using Unity.Entities;

namespace CS2M.Networking
{
    // Entrypoints run on the game thread. Only immutable completed snapshots, the
    // compatibility signature and I/O leave it. No network request can start a restore.
    internal static class HostRecovery
    {
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private const long IntervalMs = 5 * 60 * 1000;
        private const long MinimumIntervalMs = 30 * 1000;
        private static HostCheckpointStore _session;
        private static long _nextCapture;
        private static long _nextWrite;
        private static bool _capturing;
        private static bool _writing;
        internal static bool IsRestoring { get; private set; }

        private static HostCheckpointStore CreateStore()
        {
            string directory = Path.Combine(UnityEngine.Application.persistentDataPath, "ModsData", "CS2M",
                "HostRecovery");
            string compatibility = string.Join("\n", VersionUtil.GetGameVersion(), VersionUtil.GetModVersion(),
                string.Join(",", DlcCompat.RequiredDLCsForSync.OrderBy(id => id)),
                string.Join("\n", ModSupport.Instance.RequiredModsForSync.OrderBy(name => name, StringComparer.Ordinal)),
                string.Join("\n", ModInventory.RequiredLoadedMods().OrderBy(name => name, StringComparer.Ordinal)));
            return new HostCheckpointStore(directory, compatibility);
        }

        internal static void Start()
        {
            _session = null;
            try
            {
                _session = CreateStore();
                _nextWrite = 0;
                _nextCapture = Clock.ElapsedMilliseconds + MinimumIntervalMs;
            }
            catch (Exception ex)
            {
                Log.Error("[HostRecovery] Checkpoints unavailable for this session.", ex);
            }
        }

        internal static void Stop() => _session = null;

        private static bool InGame(GameMode mode) => GameManager.instance != null &&
            GameManager.instance.gameMode == mode && !GameManager.instance.isGameLoading &&
            !GameManager.instance.terminationToken.IsCancellationRequested;

        private static bool CanCapture(HostCheckpointStore session)
        {
            var network = NetworkInterface.Instance;
            return session != null && session == _session &&
                network.LocalPlayer.PlayerType == PlayerType.SERVER &&
                network.LocalPlayer.PlayerStatus == PlayerStatus.PLAYING &&
                !network.IsTransferringWorld && InGame(GameMode.Game) &&
                ToolSyncState.CanCompareWorld && ToolSyncState.PendingLocalAction == null;
        }

        internal static void Poll()
        {
            if (_session == null || _capturing || _writing || Clock.ElapsedMilliseconds < _nextCapture) return;
            var session = _session;
            _nextCapture = Clock.ElapsedMilliseconds + 5000;
            if (!CanCapture(session)) return;
            Capture(session);
        }

        private static async void Capture(HostCheckpointStore session)
        {
            _capturing = true;
            try
            {
                await TaskManager.instance.EnqueueTask("CS2M_HostCheckpoint", async () =>
                {
                    // Leave the networking ECS update before scheduling serialization.
                    await Task.Yield();
                    if (!CanCapture(session)) return;
                    var world = World.DefaultGameObjectInjectionWorld;
                    if (world == null || world.GetOrCreateSystemManaged<SaveGameSystem>().Enabled) return;
                    _nextCapture = Clock.ElapsedMilliseconds + IntervalMs;
                    var helper = world.GetOrCreateSystemManaged<SaveLoadHelper>();
                    long revision = -1;
                    var stream = await helper.SaveGame(WorldDownload.BlockSize,
                        () => revision = NetworkInterface.Instance.Journal.Revision);
                    if (_session == session && revision >= 0 && InGame(GameMode.Game))
                        Snapshot(stream, revision);
                    // The disk task already owns its own array of immutable slice references.
                    stream.Clear();
                });
            }
            catch (Exception ex)
            {
                Log.Error("[HostRecovery] Could not capture the host city.", ex);
            }
            finally
            {
                _capturing = false;
            }
        }

        // Also called for normal join/resync saves. Do not retain the mutable stream
        // container or queue multiple city-sized writes if the disk is slow.
        internal static async void Snapshot(SlicedPacketStream stream, long revision)
        {
            var session = _session;
            if (session == null || _writing || Clock.ElapsedMilliseconds < _nextWrite) return;
            _writing = true;
            _nextWrite = Clock.ElapsedMilliseconds + MinimumIntervalMs;
            try
            {
                int length = checked((int)stream.Length);
                var blocks = stream.GetSlices().ToArray();
                await Task.Run(() => session.Save(blocks, length, revision));
                if (session == _session) _nextCapture = Clock.ElapsedMilliseconds + IntervalMs;
                Log.Info($"[HostRecovery] Verified {length} bytes at revision {revision}.");
            }
            catch (Exception ex)
            {
                Log.Error("[HostRecovery] Failed to save checkpoint.", ex);
            }
            finally
            {
                _writing = false;
            }
        }

        internal static List<string> List()
        {
            try
            {
                return CreateStore().List();
            }
            catch (Exception ex)
            {
                Log.Error("[HostRecovery] Failed to list checkpoints.", ex);
                return new List<string>();
            }
        }

        private static bool CanRestore() => _session == null && InGame(GameMode.MainMenu) &&
            !NetworkInterface.Instance.LocalPlayer.LoadingSave &&
            NetworkInterface.Instance.LocalPlayer.PlayerStatus == PlayerStatus.INACTIVE;

        internal static async void Restore(string label, Action<bool> completed)
        {
            if (IsRestoring || !CanRestore())
            {
                completed(false);
                return;
            }
            IsRestoring = true;
            bool loaded = false;
            try
            {
                await TaskManager.instance.EnqueueTask("CS2M_RestoreHostCheckpoint", async () =>
                {
                    if (!CanRestore()) return;
                    var store = CreateStore();
                    using var data = await Task.Run(() => store.Read(label));
                    if (!CanRestore()) return;
                    var network = NetworkInterface.Instance;
                    network.ResetPlayerLists();
                    network.LocalPlayer.Construction.Reset(0);
                    ToolSyncState.Reset();
                    var helper = World.DefaultGameObjectInjectionWorld.GetOrCreateSystemManaged<SaveLoadHelper>();
                    loaded = await helper.LoadGame(data);
                    if (loaded) Log.Info("[HostRecovery] Loaded a checkpoint offline. No commands replayed.");
                });
            }
            catch (Exception ex)
            {
                Log.Error("[HostRecovery] Checkpoint verification or loading failed.", ex);
            }
            finally
            {
                IsRestoring = false;
                completed(loaded);
            }
        }
    }
}
