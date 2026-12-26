using System;
using System.Globalization;
using System.Threading.Tasks;
using Colossal;
using Colossal.IO.AssetDatabase;
using CS2M.API.Networking;
using CS2M.Networking;
using CS2M.Systems;
using Game;
using Game.Assets;
using Game.SceneFlow;
using Game.Serialization;
using Game.UI;
using Game.UI.Menu;
using Unity.Entities;
using UnityEngine;

namespace CS2M.UI
{
    internal static class ClientCitySave
    {
        private static bool _saving;
        private static int _session = -1;
        private static string _status = "";
        internal static string Status => _session == ToolSyncState.Session ? _status : "";

        private static bool CanSave()
        {
            var net = NetworkInterface.Instance;
            var stream = net.LocalPlayer.Construction;
            return _session == ToolSyncState.Session && net.LocalPlayer.PlayerType == PlayerType.CLIENT &&
                SectorRepair.CanInspect(net) && !SectorRepair.NeedsAttention && !stream.HasGap &&
                stream.FailedRevision == 0 && stream.AppliedThrough == stream.ReceivedThrough &&
                GameManager.instance.gameMode == GameMode.Game && !GameManager.instance.isGameLoading;
        }

        // Local UI only. Use the same serialized task queue and metadata as a native
        // manual save. Never reuse the host's filename, quicksave slot or cloud target.
        internal static async void Request()
        {
            if (_saving || NetworkInterface.Instance.LocalPlayer.PlayerType != PlayerType.CLIENT) return;
            _session = ToolSyncState.Session;
            _saving = true;
            _status = "savingLocal";
            try
            {
                if (!CanSave()) { _status = "busyLocal"; return; }
                await TaskManager.instance.EnqueueTask("SaveLoadGame", Save, 1);
                if (_status == "savingLocal") _status = "busyLocal";
            }
            catch (Exception ex)
            {
                Log.Error("[ClientSave] Failed to save local city.", ex);
                _status = "failedLocal";
            }
            finally { _saving = false; }
        }

        private static async Task Save()
        {
            // Leave the UI or test command callback before capturing the city.
            await Task.Yield();
            var world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !CanSave() || world.GetExistingSystemManaged<SaveGameSystem>()?.Enabled == true)
                return;
            var menu = world.GetExistingSystemManaged<MenuUISystem>();
            var (target, database) = MenuHelpers.GetSanitizedCloudTarget("Local");
            if (target != "Local" || database == null || menu == null || Camera.main == null)
            {
                _status = "failedLocal";
                return;
            }

            string name = "CS2M-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var path = SaveHelpers.GetAssetDataPath<SaveGameMetadata>(database, name);
            if (database.Exists<PackageAsset>(path, out _))
            {
                _status = "failedLocal";
                return;
            }

            var preview = ScreenCaptureHelper.CreateRenderTarget("CS2M-LocalSave",
                MenuHelpers.kPreviewWidth, MenuHelpers.kPreviewHeight);
            try
            {
                ScreenCaptureHelper.CaptureScreenshot(Camera.main, preview, new MenuHelpers.SaveGamePreviewSettings());
                bool saved = await GameManager.instance.Save(name, menu.GetSaveInfo(false), database, preview);
                _status = saved ? name : "failedLocal";
                if (saved) Log.Info($"[ClientSave] Saved local copy {name}.");
            }
            finally
            {
                if (preview != null) UnityEngine.Object.Destroy(preview);
            }
        }
    }
}
