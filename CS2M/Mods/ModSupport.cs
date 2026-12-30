using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Colossal.Serialization.Entities;
using CS2M.Commands;
using CS2M.Helpers;
using CS2M.Systems;
using CS2M.API;
using CS2M.API.Commands;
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
        internal const string EditProtocol = "CS2M edits v4";
        internal const string WirePrefix = "wire/v1/";
        internal static bool IsWire(string entry) => entry?.StartsWith(WirePrefix, StringComparison.Ordinal) == true;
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
            EnsureConnections();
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

        private readonly List<EcsRegistry> _registries = new();
        private readonly List<string> _errors = new();
        private readonly HashSet<string> _cleanupErrors = new(StringComparer.Ordinal);
        private readonly HashSet<ModConnection> _active = new();
        private HashSet<Assembly> _loaded;
        private bool _inGame;

        // Only protocol identities are compared. Display names can be localized.
        public List<string> RequiredModsForSync => ConnectedMods
            .Where(c => c.ModClass != null)
            .Select(c => ModInventory.Identifier(c.ModClass.Assembly.GetName().Name, c.ModClass.FullName))
            .Concat(new[] { EditProtocol })
            .Concat(_errors)
            .Concat(_cleanupErrors)
            .Concat(ToolAdapters)
            .Concat(ModDocuments.RequiredSchemas.Select(key => "document/" + key))
            .Concat(ModChanges.RequiredSchemas.Select(key => "property/" + key))
            .Concat(CommandInternal.Instance?.WireCapabilities ?? Array.Empty<string>()).ToList();

        public void Init()
        {
            EcsEdits.Submit = ModChanges.TrySubmit;
            EcsEdits.Capture = ModChanges.TryCapture;
            EnsureConnections();
            GameManager.instance.onGamePreload += OnGamePreload;
        }

        // CS2M can load before a partner mod. Refresh before opening the
        // socket, never while a peer or a map transfer uses the live model.
        internal void EnsureConnections()
        {
            if (Command.IsMultiplayerActive) return;
            var loaded = new HashSet<Assembly>(ModInventory.Entries()
                .Where(m => m.Loaded && m.Entry != null).Select(m => m.Entry.Assembly)) { typeof(Mod).Assembly };
            if (loaded.SetEquals(_loaded ?? Enumerable.Empty<Assembly>())) return;
            BindConnections(loaded, CommandInternal.Instance, Log.Warn);
        }

        internal void BindConnections(HashSet<Assembly> loaded, CommandInternal commands, Action<string> warn)
        {
            ReleaseConnections(warn);
            _loaded = loaded;
            foreach (var assembly in loaded.OrderBy(a => a.GetName().Name, StringComparer.Ordinal))
            {
                foreach (var type in AssemblyHelper.FindImplementationsInAssembly(assembly, typeof(ModConnection))
                             .OrderBy(t => t.FullName, StringComparer.Ordinal))
                {
                    try
                    {
                        var connection = (ModConnection)Activator.CreateInstance(type);
                        if (!connection.Enabled) continue;
                        _registries.Add(EcsRegistry.Bind(connection));
                        ConnectedMods.Add(connection);
                    }
                    catch (Exception ex) { Failed(type, ex, warn); }
                }
            }

            try { commands.RefreshModel(ConnectedMods); }
            catch (Exception ex)
            {
                // Both peers must be able to exchange the built-in rejection.
                ReleaseConnections(warn);
                _loaded = loaded;
                Failed(typeof(CommandInternal), ex, warn);
                commands.RefreshModel(Array.Empty<ModConnection>());
            }
            if (_inGame) SetHandlers(true, warn);
        }

        private void Failed(Type type, Exception ex, Action<string> warn)
        {
            _errors.Add(UnavailablePrefix + type.Assembly.GetName().Name);
            warn?.Invoke($"[ModSync] Cannot bind {type.FullName}: {ex.GetBaseException().Message}");
        }

        internal void SetHandlers(bool enabled, Action<string> warn)
        {
            _inGame = enabled;
            foreach (var mod in ConnectedMods)
            {
                if (enabled ? !_active.Add(mod) : !_active.Remove(mod)) continue;
                try
                {
                    if (enabled) mod.RegisterHandlers();
                    else mod.UnregisterHandlers();
                }
                catch (Exception ex)
                {
                    if (!enabled) _cleanupErrors.Add(UnavailablePrefix + mod.GetType().Assembly.GetName().Name);
                    Failed(mod.GetType(), ex, warn);
                }
            }
        }

        private void OnGamePreload(Purpose purpose, GameMode mode)
        {
            if (mode is not (GameMode.Game or GameMode.MainMenu)) return;
            if (mode == GameMode.MainMenu) SetHandlers(false, Log.Warn);
            EnsureConnections();
            Mod.InstallToolAdapters();
            if (mode == GameMode.Game) SetHandlers(true, Log.Warn);
        }

        internal void ReleaseConnections(Action<string> warn)
        {
            bool inGame = _inGame;
            SetHandlers(false, warn);
            _inGame = inGame;
            foreach (var registry in _registries) registry.Dispose();
            _registries.Clear();
            _errors.Clear();
            ConnectedMods.Clear();
            _loaded = null;
        }

        public void DestroyConnections()
        {
            GameManager.instance.onGamePreload -= OnGamePreload;
            _inGame = false;
            ReleaseConnections(Log.Warn);
            _cleanupErrors.Clear();
            EcsEdits.Submit = null;
            EcsEdits.Capture = null;
            _adapters = null;
            ModChanges.Clear();
            ModDocuments.Clear();
            ToolAdapters.Clear();
            BoundModules.Clear();
        }
    }
}
