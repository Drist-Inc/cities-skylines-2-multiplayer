using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CS2M.API.Commands;
using CS2M.Mods;
using HarmonyLib;
using Unity.Entities;

namespace CS2M.Injections
{
    internal sealed class MarkingPatches : IToolAdapter
    {
        private static MarkingAdapter _adapter;
        private static MarkingWorkspace _mod;
        private static bool _loading, _clientCity;

        public string AssemblyName => "JunctionMarkings";

        public void Attach(IToolHooks hooks, Assembly assembly, ICollection<string> capabilities)
        {
            if (_adapter != null && ModDocuments.IsRegistered(MarkingAdapter.Schema)) return;
            _adapter = null;
            _loading = false;
            var mod = new MarkingWorkspace(assembly);
            var adapter = new MarkingAdapter(mod);
            void Hook(MethodInfo method, string prefix = null, string postfix = null)
            {
                hooks.Patch(method, prefix == null ? null : new HarmonyMethod(typeof(MarkingPatches), prefix),
                    postfix == null ? null : new HarmonyMethod(typeof(MarkingPatches), postfix));
            }
            Hook(mod.Preload, nameof(Preload));
            Hook(mod.Load, nameof(BeforeLoad), nameof(AfterLoad));
            Hook(mod.Save, nameof(AllowFile));
            Hook(mod.Dirty, postfix: nameof(Changed));
            Hook(mod.Remove, nameof(Remove));
            Hook(mod.Render, postfix: nameof(Update));
            Hook(mod.ExpandEdges, nameof(AllowExpansion));
            Hook(mod.ExpandHybrid, nameof(AllowExpansion));
            if (!ModDocuments.Register(MarkingAdapter.Schema, adapter))
                throw new InvalidOperationException("Duplicate markings schema");
            _mod = mod;
            _adapter = adapter;
        }

        private static bool Active => _adapter != null && ModDocuments.IsRegistered(MarkingAdapter.Schema);
        private static bool Editing => Active && !_loading && !ModDocuments.Applying && CityPatchGuard.ShouldSend();

        // The native sidecar is local to the host. A guest receives the
        // negotiated snapshot and must not read or replace a same-name save.
        private static void Preload()
        {
            _loading = false;
            _clientCity = Command.CurrentRole == MultiplayerRole.Client;
        }

        private static bool AllowFile() => !Active || !_clientCity && Command.CurrentRole != MultiplayerRole.Client;

        private static bool BeforeLoad(object __instance)
        {
            if (!AllowFile())
            {
                // Load is delayed by eight frames. Retain the guest guard
                // through disconnect until the next city's preload.
                _clientCity = true;
                _mod.Pending.SetValue(__instance, false);
                return false;
            }
            _loading = true;
            return true;
        }

        private static void AfterLoad() => _loading = false;

        // Expanding a selection replaces the old document key. It cannot
        // be split into a deletion and insertion with independent receipts.
        private static bool AllowExpansion()
        {
            if (!Active || !Command.IsMultiplayerActive || _loading) return true;
            Log.Warn("[Markings] Cannot expand a marking group during multiplayer.");
            return false;
        }

        private static void Changed(string __0)
        {
            if (Editing) _adapter.Changed(__0);
        }

        private static bool Remove(ComponentSystemBase __instance, string __0)
        {
            if (!Editing) return true;
            try { return _adapter.RemoveLocal(__instance, __0); }
            catch (Exception ex)
            {
                Log.Warn($"[Markings] Removal cancelled: {ex.GetBaseException().Message}");
                return false;
            }
        }

        private static void Update(ComponentSystemBase __instance)
        {
            if (!Editing) return;
            try { _adapter.Update(__instance); }
            catch (Exception ex)
            {
                Log.Warn($"[Markings] Edit cancelled: {ex.GetBaseException().Message}");
            }
        }
    }
}
