using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CS2M.API.Commands;
using CS2M.Mods;
using Game.Net;
using HarmonyLib;
using Unity.Entities;
using static CS2M.Mods.RoadBuilderApi;

namespace CS2M.Injections
{
    internal sealed class RoadBuilderPatches : IToolAdapter
    {
        private static RoadBuilderApi _api;
        private static RoadBuilderDocument _document;
        internal const string Schema = RoadBuilderDocument.Schema;

        public string AssemblyName => "RoadBuilder";

        public void Attach(IToolHooks hooks, Assembly assembly, ICollection<string> capabilities)
        {
            if (_document != null && ModDocuments.IsRegistered(Schema)) return;
            _document = null;
            var api = new RoadBuilderApi(assembly, hooks);
            void Hook(Type system, string method, string prefix, params Type[] args)
            {
                var target = Method(system, method, args);
                if (target.ReturnType != typeof(void)) throw new MissingMethodException(system.FullName, method);
                hooks.Patch(target, prefix: new HarmonyMethod(typeof(RoadBuilderPatches), prefix));
            }
            Hook(api.Ui, "UpdateRoad", nameof(Edit), typeof(Action<>).MakeGenericType(api.Config));
            Hook(api.Management, "SetRoadName", nameof(Rename), typeof(string));
            Hook(api.GenericFunctions, "ApplyDeleteRoad", nameof(AllowDelete), typeof(string));
            Hook(api.LocalSave, "Save", nameof(AllowLocalSave), api.Config);
            Hook(api.SystemType, "DoUpdatePrefab", nameof(KeepIdentity),
                assembly.GetType("RoadBuilder.Domain.Prefabs.INetworkBuilderPrefab", true), typeof(bool));

            var document = new RoadBuilderDocument(api);
            if (!ModDocuments.Register(Schema, document)) throw new InvalidOperationException("Duplicate schema");
            _api = api;
            _document = document;
        }

        private static bool Active => _document != null && Command.IsMultiplayerActive;

        // Deleting a preset also deletes local files and replaces all its roads.
        // This is not a template edit and cannot be replayed as one.
        private static bool AllowDelete()
        {
            if (!Active) return true;
            Log.Warn("[RoadBuilder] Deleting a template is unavailable during multiplayer.");
            return false;
        }

        private static bool AllowLocalSave(object __0) => !Active && _document?.IsShared(__0) != true;

        // The native toolbar settings also call DoUpdatePrefab(generateId: true).
        private static void KeepIdentity(ref bool __1)
        {
            if (Active) __1 = false;
        }

        // The native callback mutates the selected config in place before
        // RoadBuilderSystem.UpdateRoad. Invoke it once on a detached copy.
        private static bool Edit(ComponentSystemBase __instance, object __0)
        {
            if (!Active) return true;
            if (ModDocuments.Applying || !CityPatchGuard.ShouldSend()) return false;
            try
            {
                int mode = Convert.ToInt32(Get(__instance, "Mode"));
                if (mode is not (4 or 5 or 6)) return false;
                var entity = (Entity)Field(__instance, "workingEntity");
                var source = mode == 6 ? Field(__instance, "workingConfig") :
                    Method(_api.SystemType, "GetOrGenerateConfiguration", typeof(Entity))
                        .Invoke(Field(__instance, "roadBuilderSystem"), new object[] { entity });
                bool create = mode == 5 || mode == 4 && string.IsNullOrEmpty((string)Get(source, "ID"));
                Submit(__instance.World, source, create ? entity : Entity.Null, c => ((Delegate)__0).DynamicInvoke(c));
            }
            catch (Exception ex)
            {
                Log.Warn($"[RoadBuilder] Edit refused: {ex.GetBaseException().Message}");
            }
            return false;
        }

        private static bool Rename(ComponentSystemBase __instance, string __0)
        {
            if (!Active) return true;
            if (ModDocuments.Applying || !CityPatchGuard.ShouldSend()) return false;
            try
            {
                var source = _api.Configuration(Field(__instance, "SelectedRoad"));
                Submit(__instance.World, source, Entity.Null, c => _api.Config.GetProperty("Name").SetValue(c, __0));
            }
            catch (Exception ex)
            {
                Log.Warn($"[RoadBuilder] Rename refused: {ex.GetBaseException().Message}");
            }
            return false;
        }

        private static void Submit(World world, object source, Entity segment, Action<object> change)
        {
            if (world != World.DefaultGameObjectInjectionWorld || source == null) return;
            var data = Data(world.GetExistingSystemManaged(_api.SystemType));
            var original = _api.Capture(source, data);
            var targets = Array.Empty<Entity>();
            string key = (string)Get(source, "ID");
            if (segment != Entity.Null)
            {
                var edge = world.EntityManager.GetComponentData<Edge>(segment);
                targets = new[] { segment, edge.m_Start, edge.m_End };
                key = RoadBuilderTemplate.NewKey(original.Kind, RoadBuilderDocument.Sources(world, targets, original.Kind));
            }
            var draft = _api.Build(key, original, source);
            change(draft);
            var value = _api.Capture(draft, data).Encode(key);
            if (!ModDocuments.TrySubmit(Schema, key, value, targets))
                Log.Warn("[RoadBuilder] Template edit not submitted. Check catalog, city membership and bindings.");
        }
    }
}
