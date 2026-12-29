using System;
using CS2M.Commands.Data.Tools;
using CS2M.Injections;
using CS2M.Networking;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;

namespace CS2M.Systems
{
    internal static class ObjectOptionSync
    {
        private static bool IsObject(EntityManager em, Entity entity) =>
            entity != Entity.Null && em.Exists(entity) && !em.HasComponent<Deleted>(entity) &&
            !em.HasComponent<Temp>(entity) && em.HasComponent<PrefabRef>(entity) &&
            em.HasComponent<Transform>(entity) && !em.HasComponent<Game.Net.Edge>(entity) &&
            !em.HasComponent<Game.Net.Node>(entity);

        internal static bool Request(World world, Entity entity, ObjectOption option)
        {
            var local = NetworkInterface.Instance.LocalPlayer;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var bridge = AnarchyPatches.Bridge;
            if (!local.CanEdit || bridge == null || registry == null || !IsObject(world.EntityManager, entity) ||
                !registry.TryGetNetId(entity, out ulong id) || !registry.TryGetEntity(id, out var bound) ||
                entity != bound) return false;
            bool previous = bridge.Has(world.EntityManager, entity, option);
            var cmd = ToolSyncState.LocalAction("Anarchy", new()
            {
                new SerializedToolDefinition
                {
                    OriginalNetId = id,
                    OptionChange = new ObjectOptionEdit { Option = option, Previous = previous, Desired = !previous }
                }
            }, awaitHost: true);
            cmd.EditKind = DirectEditKind.ObjectOption;
            cmd.References.Add(new EntityNetIdBinding
            {
                NetId = id, CanonicalKey = registry.GetCanonicalKey(entity), Detail = registry.SelectionDetail(entity)
            });
            return DirectEdits.Submit(cmd) == null;
        }

        // A button edits exactly one setting on one registered object. No
        // multi-selection or brush targets can slip into the same transaction.
        internal static string Validate(ToolActionCommand cmd)
        {
            if (cmd?.EditKind != DirectEditKind.ObjectOption || !cmd.AwaitHost || cmd.Definitions?.Count != 1 ||
                cmd.References?.Count != 1 || cmd.Definitions[0] is not { } def ||
                def.OriginalNetId == 0 || def.Move != null || def.Prefab != null || def.ObjectDef != null ||
                def.RandomSeed != 0 || cmd.References[0] is not { } proof ||
                proof.NetId != def.OriginalNetId || proof.Witness != null ||
                string.IsNullOrWhiteSpace(proof.CanonicalKey) || string.IsNullOrWhiteSpace(proof.Detail))
                return "Invalid Anarchy object";
            var edit = def.OptionChange;
            if (edit == null || edit.Option is not (ObjectOption.PreventOverride or ObjectOption.TransformLock) ||
                !edit.Previous.HasValue || !edit.Desired.HasValue || edit.Desired == edit.Previous)
                return "Invalid Anarchy lock change";
            return null;
        }

        internal static string Apply(ToolActionCommand cmd, NetworkEntityRegistrySystem registry)
        {
            string error = Validate(cmd);
            if (error != null) return error;
            var bridge = AnarchyPatches.Bridge;
            if (bridge == null || registry == null || registry.World != World.DefaultGameObjectInjectionWorld)
                return "Anarchy bridge unavailable";
            var proof = cmd.References[0];
            if (!registry.TryGetEntity(proof.NetId, out var target) || !IsObject(registry.EntityManager, target) ||
                !registry.TryGetNetId(target, out ulong id) || id != proof.NetId ||
                !ToolBindingMatcher.Equivalent(proof.CanonicalKey, registry.GetCanonicalKey(target)) ||
                proof.Detail != registry.SelectionDetail(target))
                return $"Changed Anarchy object #{proof.NetId}";
            try
            {
                return bridge.Set(registry.World, target, cmd.Definitions[0].OptionChange)
                    ? null : $"Changed or unsupported Anarchy lock #{id}";
            }
            catch (Exception ex)
            {
                Log.Warn($"[Anarchy] Lock change failed: {ex.GetBaseException().Message}");
                return "Anarchy lock change failed";
            }
        }
    }
}
