using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Game.Modding;
using Game.Prefabs;
using Game.SceneFlow;
using HarmonyLib;

namespace CS2M.Injections
{
    // EAI 1.8.1 creates a ScriptableObject, prepares its textures on a worker
    // and only then registers the prefab. Unity can unload objects referenced
    // solely by a worker's stack during the initial main menu cleanup.
    internal static class AssetImportPatches
    {
        private const string Namespace = "ExtraAssetsImporter.AssetImporter.";
        private static Harmony _harmony;
        private static readonly List<Import> Pending = new();

        private sealed class Import
        {
            internal readonly int Worker = Thread.CurrentThread.ManagedThreadId;
            internal PrefabBase Prefab;
        }

        internal static void Install(Harmony harmony)
        {
            _harmony = harmony;
            try
            {
                // CS2M.OnLoad may run before EAI's assembly has even loaded.
                // InitializeMods calls this after loading all active assemblies.
                var ready = AccessTools.DeclaredMethod(typeof(ModManager), "InitializeUIModules", Type.EmptyTypes);
                if (ready != null && !Patched(ready))
                    harmony.Patch(ready, prefix: Hook(nameof(Attach)));
                Attach();
            }
            catch (Exception ex)
            {
                Log.Warn($"[AssetImport] Setup unavailable: {ex.GetBaseException().Message}");
            }
        }

        private static bool Patched(MethodInfo method) =>
            Harmony.GetPatchInfo(method)?.Owners.Contains(_harmony.Id) == true;

        private static HarmonyMethod Hook(string name) => new(typeof(AssetImportPatches), name);

        private static void Attach()
        {
            try
            {
                var assembly = GameManager.instance.modManager.Where(m => m.isLoaded && m.asset != null)
                    .Select(m => m.asset.assembly).FirstOrDefault(a => a?.GetName().Name == "ExtraAssetsImporter");
                if (assembly == null || _harmony == null) return;
                var data = assembly.GetType(Namespace + "PrefabImportData", true);
                var owner = assembly.GetType(Namespace + "PrefabImporterBase", true);
                var prepare = AccessTools.DeclaredMethod(owner, "ImportPreparedAsset");
                if (prepare?.ReturnType != typeof(void) || prepare.GetParameters().FirstOrDefault()?.ParameterType != data)
                    throw new MissingMethodException(owner.FullName, "ImportPreparedAsset");
                if (!Patched(prepare))
                    _harmony.Patch(prepare, prefix: Hook(nameof(Begin)), finalizer: Hook(nameof(Release)));

                foreach (string name in new[] { "DecalsImporterNew", "SurfacesImporterNew" })
                {
                    var type = assembly.GetType(Namespace + "Importers." + name, true);
                    var method = AccessTools.DeclaredMethod(type, "Import", new[] { data });
                    if (method?.ReturnType != typeof(PrefabBase))
                        throw new MissingMethodException(type.FullName, "Import");
                    if (Patched(method)) continue;
                    _harmony.Patch(method, transpiler: Hook(nameof(ProtectPrefab)));
                    Log.Info($"[AssetImport] Retaining {name} prefabs during import.");
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[AssetImport] Optional prefab retention unavailable: {ex.GetBaseException().Message}");
            }
        }

        // Keep the factory and its generic instantiations untouched. Duplicate
        // only the returned reference before the first blocking texture import.
        private static IEnumerable<CodeInstruction> ProtectPrefab(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = code.Single(i => i.opcode == OpCodes.Call && i.operand is MethodInfo m &&
                m.DeclaringType?.FullName == Namespace + "ImportersUtils" &&
                m.Name == "GetOrCreatePrefabInstance" && m.IsGenericMethod &&
                typeof(PrefabBase).IsAssignableFrom(m.ReturnType));
            int after = code.IndexOf(call) + 1;
            code.Insert(after, new CodeInstruction(OpCodes.Dup));
            code.Insert(after + 1, new CodeInstruction(OpCodes.Call,
                AccessTools.DeclaredMethod(typeof(AssetImportPatches), nameof(Hold))));
            return code;
        }

        private static void Begin(out Import __state)
        {
            lock (Pending)
            {
                __state = _harmony == null ? null : new Import();
                if (__state != null) Pending.Add(__state);
            }
        }

        // ImportPreparedAsset and Import run synchronously on the same worker.
        // Do not call Unity APIs or Unity's equality operator on these threads.
        private static void Hold(PrefabBase prefab)
        {
            int worker = Thread.CurrentThread.ManagedThreadId;
            lock (Pending)
            {
                for (int i = Pending.Count - 1; i >= 0; i--)
                {
                    if (Pending[i].Worker != worker) continue;
                    Pending[i].Prefab = prefab;
                    return;
                }
            }
        }

        private static void Release(Import __state)
        {
            if (__state == null) return;
            lock (Pending)
            {
                __state.Prefab = null;
                Pending.Remove(__state);
            }
        }

        internal static void Uninstall()
        {
            lock (Pending)
            {
                _harmony = null;
                foreach (var import in Pending) import.Prefab = null;
                Pending.Clear();
            }
        }
    }
}
