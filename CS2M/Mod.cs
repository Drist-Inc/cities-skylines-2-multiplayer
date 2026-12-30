using System.Reflection;
using Colossal.IO.AssetDatabase;
using CS2M.Commands;
using CS2M.Helpers;
using CS2M.Mods;
using CS2M.Networking;
using CS2M.Settings;
using CS2M.Systems;
using CS2M.UI;
using CS2M.Util;
using Game;
using Game.Modding;
using Game.Serialization;
using HarmonyLib;
using LiteNetLib;
using Unity.Entities;

namespace CS2M
{
    /// <summary>
    ///     The base mod class for instantiation by the game.
    /// </summary>
    public class Mod : IMod
    {
        private const string HarmonyPatchID = "com.citiesskylinesmultiplayer";

        internal static void InstallToolAdapters()
        {
            // Report only adapters that bound their local methods successfully.
            // The same plugin can load with different patch results on two peers.
            ModSupport.Instance.InstallTools(new Harmony(HarmonyPatchID));
            Log.Info("[ModSync] Active adapters: " + string.Join(", ", ModSupport.Instance.RequiredModsForSync));
        }

        /// <summary>
        ///     The mod's default name.
        /// </summary>
        public const string Name = nameof(CS2M);

        /// <summary>
        ///     Gets the active instance reference.
        /// </summary>
        public static Mod Instance { get; private set; }

        /// <summary>
        ///     Gets the mod's active settings configuration.
        /// </summary>
        internal ModSettings Settings { get; private set; }

        /// <summary>
        ///     Called by the game when the mod is loaded.
        /// </summary>
        /// <param name="updateSystem">Game update system.</param>
        public void OnLoad(UpdateSystem updateSystem)
        {
            // Set instance reference.
            Instance = this;
            var assembly = Assembly.GetExecutingAssembly();
            Log.Info($"Loading {Name} version {assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version} (protocol {assembly.GetName().Version})");

            // Load built-in localization files without requiring external localization mods
            LocaleLoader.LoadLocales();

            // Register mod settings to game options UI.
            Log.Info("Loading Mod Settings");
            Settings = new ModSettings(this);
            Settings.RegisterInOptionsUI();

            // Load saved settings.
            AssetDatabase.global.LoadSettings(Name, Settings, new ModSettings(this));
            Settings.OnSetLoggingLevel(Settings.LoggingLevel);
            Log.Info("Configured and initialised mod settings");

            CommandInternal.Instance = new CommandInternal();

            NetDebug.Logger = new NetLogWrapper();

            ModSupport.Instance.Init();

            // Patch methods
            var harmony = new Harmony(HarmonyPatchID);
            harmony.PatchAll(Assembly.GetExecutingAssembly());
            Injections.AssetImportPatches.Install(harmony);

            // Set up systems
            World world = World.DefaultGameObjectInjectionWorld;
            world.GetOrCreateSystemManaged<PrefabTableSystem>();
            world.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            world.GetOrCreateSystemManaged<SerializerSystem>().SetDirty();

            updateSystem.UpdateBefore<NetworkingSystem>(SystemUpdatePhase.PreSimulation);
            updateSystem.UpdateAfter<SimulationSyncSystem>(SystemUpdatePhase.PreSimulation);
            updateSystem.UpdateBefore<PreToolNetworkSystem>(SystemUpdatePhase.PreTool);
            updateSystem.UpdateAfter<ToolSyncReplaySystem>(SystemUpdatePhase.PostTool);
            updateSystem.UpdateAfter<PanelRemovalSystem>(SystemUpdatePhase.MainLoop);
            updateSystem.UpdateBefore<ToolSyncCaptureSystem>(SystemUpdatePhase.ApplyTool);
            updateSystem.UpdateBefore<ToolSyncCommitSystem>(SystemUpdatePhase.ModificationEnd);
            updateSystem.UpdateAt<PlayerCursorSystem>(SystemUpdatePhase.Rendering);
            updateSystem.UpdateAt<RoadPreviewSystem>(SystemUpdatePhase.Rendering);
            updateSystem.UpdateAt<BuildingPreviewSystem>(SystemUpdatePhase.Rendering);
            updateSystem.UpdateAt<ToolPreviewSystem>(SystemUpdatePhase.Rendering);
            updateSystem.UpdateAt<UISystem>(SystemUpdatePhase.UIUpdate);

            // Optional opt-in local E2E test pipe (active only when CS2M_TEST_PIPE env var is set)
            TestPipeServer.TryStartFromEnvironment();

            Log.Info("Loading complete");
        }

        public void OnDispose()
        {
            TestPipeServer.StopIfRunning();
            NetworkInterface.Instance.StopServer();
            Injections.AssetImportPatches.Uninstall();
            new Harmony(HarmonyPatchID).UnpatchAll(HarmonyPatchID);

            ModSupport.Instance.DestroyConnections();

            if (Settings != null)
            {
                Settings.UnregisterInOptionsUI();
                Settings = null;
            }
        }
    }
}
