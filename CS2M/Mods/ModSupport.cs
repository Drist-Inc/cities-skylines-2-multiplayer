using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Colossal.Serialization.Entities;
using CS2M.Commands;
using CS2M.Helpers;
using CS2M.Systems;
using CS2M.API;
using Game;
using Game.SceneFlow;
using HarmonyLib;
using Unity.Entities;

namespace CS2M.Mods
{
    // Optional integrations translate private formats into common city edits.
    // Standard game definitions and direct selection moves need no integration.
    internal interface IToolAdapter
    {
        string AssemblyName { get; }
        void Attach(IToolHooks hooks, Assembly assembly, ICollection<string> capabilities);
    }

    internal interface IToolHooks
    {
        void Patch(MethodInfo target, HarmonyMethod prefix = null, HarmonyMethod postfix = null,
            HarmonyMethod transpiler = null);
        ComponentType Component(Type type);
    }

    // One installation path for all tools. An unrelated hook owned by CS2M
    // must not be mistaken for the requested prefix, postfix or transpiler.
    internal sealed class ToolHooks : IToolHooks
    {
        private readonly Harmony _harmony;
        internal ToolHooks(Harmony harmony) => _harmony = harmony;
        public ComponentType Component(Type type) => ComponentType.ReadWrite(type);

        public void Patch(MethodInfo target, HarmonyMethod prefix = null, HarmonyMethod postfix = null,
            HarmonyMethod transpiler = null)
        {
            if (target == null) throw new MissingMethodException("Missing tool method");
            bool Has(IEnumerable<Patch> installed, HarmonyMethod requested) =>
                requested == null || installed != null && installed.Any(p =>
                    p.owner == _harmony.Id && p.PatchMethod == requested.method);
            var prior = Harmony.GetPatchInfo(target);
            if (Has(prior?.Prefixes, prefix)) prefix = null;
            if (Has(prior?.Postfixes, postfix)) postfix = null;
            if (Has(prior?.Transpilers, transpiler)) transpiler = null;
            if (prefix == null && postfix == null && transpiler == null) return;
            _harmony.Patch(target, prefix, postfix, transpiler);
            var result = Harmony.GetPatchInfo(target);
            if (!Has(result?.Prefixes, prefix) || !Has(result?.Postfixes, postfix) ||
                !Has(result?.Transpilers, transpiler))
                throw new InvalidOperationException($"Missing hook on {target.DeclaringType?.FullName}.{target.Name}");
        }
    }

    internal class ModSupport
    {
        internal const string UnavailablePrefix = "!unavailable/";
        private static ModSupport _instance;
        public static ModSupport Instance => _instance ??= new ModSupport();

        public List<ModConnection> ConnectedMods { get; } = new();
        internal List<string> ToolAdapters { get; } = new();
        internal HashSet<Guid> BoundModules { get; } = new();
        private IToolAdapter[] _adapters;

        // The game can load CS2M after the first MainMenu preload event.
        // Bind once before showing compatibility in that first menu.
        internal void EnsureTools()
        {
            if (_adapters == null) Mod.InstallToolAdapters();
        }

        internal void InstallTools(Harmony harmony)
        {
            _adapters ??= AssemblyHelper.FindClassesInCSM(typeof(IToolAdapter))
                .Select(t => (IToolAdapter)Activator.CreateInstance(t, true)).ToArray();
            var loaded = ModInventory.Entries().Where(m => m.Loaded && m.Entry != null)
                .Select(m => m.Entry.Assembly).Distinct().ToArray();
            BindTools(_adapters, loaded, new ToolHooks(harmony), ToolAdapters, Log.Warn, BoundModules);
        }

        internal static void BindTools(IEnumerable<IToolAdapter> providers, IEnumerable<Assembly> loaded,
            IToolHooks hooks, List<string> capabilities, Action<string> warn = null,
            ISet<Guid> bound = null)
        {
            capabilities.Clear();
            bound?.Clear();
            var adapters = providers.ToLookup(a => a.AssemblyName, StringComparer.Ordinal);
            foreach (var group in loaded.Where(a => a != typeof(Mod).Assembly)
                         .GroupBy(a => a.GetName().Name, StringComparer.Ordinal)
                         .OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                try
                {
                    if (group.Count() != 1) throw new InvalidOperationException("Ambiguous assembly");
                    var assembly = group.Single();
                    int count = capabilities.Count;
                    foreach (var adapter in adapters[group.Key]) adapter.Attach(hooks, assembly, capabilities);
                    ToolSelection.BindMovements(assembly, hooks, capabilities);
                    if (adapters.Contains(group.Key) || capabilities.Count > count)
                        bound?.Add(assembly.ManifestModule.ModuleVersionId);
                }
                catch (Exception ex)
                {
                    // Set equality alone cannot detect an identical failure on both PCs.
                    capabilities.Add(UnavailablePrefix + group.Key);
                    warn?.Invoke($"[ModSync] Cannot bind {group.Key}: {ex.GetBaseException().Message}");
                }
            }
        }

        // Bidirectional checks stop a peer with a different wire schema before
        // either side can enqueue a construction command.
        public List<string> RequiredModsForSync => ConnectedNonClientModNames
            .Concat(new[] { "CS2M edits v3" })
            .Concat(ToolAdapters)
            .Concat(ModDocuments.RequiredSchemas.Select(key => "document/" + key))
            .Concat(ModChanges.RequiredSchemas.Select(key => "property/" + key)).ToList();

        private IEnumerable<string> ConnectedNonClientModNames
        {
            get
            {
                return ConnectedMods.Where(connection =>
                    connection.ModClass != null
                ).Select(connection => connection.Name).ToList();
            }
        }

        private static IEnumerable<string> AssetNames
        {
            get
            {
                return new List<string>(); /*PackageManager.FilterAssets(UserAssetType.CustomAssetMetaData)
                    .Where(asset => asset.isEnabled)
                    .Select(asset => new EntryData(asset))
                    .Select(entry => entry.entryName.Split('(')[0].Trim());*/
            }
        }

        public void Init()
        {
            LoadModConnections();
            GameManager.instance.onGamePreload += OnGamePreload;
            //Singleton<PluginManager>.instance.eventPluginsChanged += LoadModConnections;
            //Singleton<PluginManager>.instance.eventPluginsStateChanged += LoadModConnections;
        }

        private void LoadModConnections()
        {
            ConnectedMods.Clear();
            IEnumerable<Type> handlers = AssemblyHelper.FindClassesInMods(typeof(ModConnection));

            foreach (Type handler in handlers)
            {
                if (handler.IsAbstract)
                {
                    continue;
                }

                ModConnection connectionInstance = (ModConnection)Activator.CreateInstance(handler);

                if (connectionInstance != null)
                {
                    if (connectionInstance.Enabled)
                    {
                        Log.Info($"Mod connected: {connectionInstance.Name}");
                        ConnectedMods.Add(connectionInstance);
                    }
                    else
                    {
                        Log.Debug($"Mod support for {connectionInstance.Name} found but not enabled.");
                    }
                }
                else
                {
                    Log.Warn($"Mod {handler.Assembly} failed to instantiate.");
                }
            }

            // Refresh data model
            CommandInternal.Instance.RefreshModel();
        }

        private void OnGamePreload(Purpose purpose, GameMode mode)
        {
            // Both the join menu and a loaded host must advertise the same schemas.
            if (mode is GameMode.Game or GameMode.MainMenu) Mod.InstallToolAdapters();
            if (mode == GameMode.Game)
            {
                // TODO: Decide by mode if the function should be called
                foreach (ModConnection mod in ConnectedMods)
                {
                    mod.RegisterHandlers();
                }
            }
            else if (mode == GameMode.MainMenu)
            {
                foreach (ModConnection mod in ConnectedMods)
                {
                    mod.UnregisterHandlers();
                }
            }
        }

        public void DestroyConnections()
        {
            _adapters = null;
            ModChanges.Clear();
            ModDocuments.Clear();
            ToolAdapters.Clear();
            BoundModules.Clear();
            ConnectedMods.Clear();
            ConnectedMods.TrimExcess();

            GameManager.instance.onGamePreload -= OnGamePreload;
            //Singleton<PluginManager>.instance.eventPluginsChanged -= LoadModConnections;
            //Singleton<PluginManager>.instance.eventPluginsStateChanged -= LoadModConnections;
        }
    }
}
