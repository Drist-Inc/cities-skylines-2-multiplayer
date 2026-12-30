using System;
using System.Collections.Generic;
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
        internal const ObjectOption Both = ObjectOption.PreventOverride | ObjectOption.TransformLock;
        private static readonly ObjectOption[] Flags = { ObjectOption.TransformLock, ObjectOption.PreventOverride };

        private static bool IsObject(EntityManager em, Entity entity) =>
            entity != Entity.Null && em.Exists(entity) && !em.HasComponent<Deleted>(entity) &&
            !em.HasComponent<Temp>(entity) && em.HasComponent<PrefabRef>(entity) &&
            em.HasComponent<Transform>(entity) && !em.HasComponent<Game.Net.Edge>(entity) &&
            !em.HasComponent<Game.Net.Node>(entity);

        internal static bool Request(World world, Entity entity, ObjectOption option)
        {
            var bridge = AnarchyPatches.Bridge;
            return bridge != null && IsObject(world.EntityManager, entity) &&
                RequestSet(world, new Dictionary<Entity, ObjectOption> { [entity] = option },
                    !bridge.Has(world.EntityManager, entity, option));
        }

        // A stroke adds or removes, it never toggles. Keep both flags in the
        // same definition when they change together so they share a revision.
        internal static ObjectOption Changes(ObjectOption selected, ObjectOption present, bool add) =>
            selected & (add ? ~present : present);

        internal static bool RequestSet(World world, Dictionary<Entity, ObjectOption> targets, bool add)
        {
            var bridge = AnarchyPatches.Bridge;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (bridge == null || registry == null || !NetworkInterface.Instance.LocalPlayer.CanEdit ||
                targets.Count > DirectEdits.Limit) return false;
            var definitions = new List<SerializedToolDefinition>(targets.Count);
            var proofs = new List<EntityNetIdBinding>(targets.Count);
            foreach (var target in targets)
            {
                var entity = target.Key;
                if (!IsObject(world.EntityManager, entity)) return false;
                ObjectOption present = 0;
                foreach (var flag in Flags)
                    if ((target.Value & flag) != 0 && bridge.Has(world.EntityManager, entity, flag))
                        present |= flag;
                var change = Changes(target.Value, present, add);
                if (add)
                    foreach (var flag in Flags)
                        if ((change & flag) != 0 && !bridge.CanAdd(world, entity, flag))
                            change &= ~flag;
                if (change == 0) continue;
                if (!registry.TryGetNetId(entity, out ulong id) || !registry.TryGetEntity(id, out var bound) ||
                    entity != bound) return false;
                definitions.Add(new SerializedToolDefinition
                {
                    OriginalNetId = id,
                    OptionChange = new ObjectOptionEdit { Option = change, Previous = !add, Desired = add }
                });
                proofs.Add(new EntityNetIdBinding
                {
                    NetId = id, CanonicalKey = registry.GetCanonicalKey(entity), Detail = registry.SelectionDetail(entity)
                });
            }
            if (definitions.Count == 0) return true;
            var cmd = ToolSyncState.LocalAction("Anarchy", definitions, awaitHost: true);
            cmd.EditKind = DirectEditKind.ObjectOption;
            cmd.References.AddRange(proofs);
            return DirectEdits.Submit(cmd) == null;
        }

        internal static string Validate(ToolActionCommand cmd)
        {
            if (cmd?.EditKind != DirectEditKind.ObjectOption || !cmd.AwaitHost || cmd.Definitions == null ||
                cmd.Definitions.Count is 0 or > DirectEdits.Limit || cmd.References?.Count != cmd.Definitions.Count)
                return "Invalid Anarchy object";
            var ids = new HashSet<ulong>();
            for (int i = 0; i < cmd.Definitions.Count; i++)
            {
                var def = cmd.Definitions[i];
                var proof = cmd.References[i];
                if (def == null || def.OriginalNetId == 0 || !ids.Add(def.OriginalNetId) || def.Move != null ||
                    def.Prefab != null || def.ObjectDef != null || def.RandomSeed != 0 || proof == null ||
                    proof.NetId != def.OriginalNetId || proof.Witness != null ||
                    string.IsNullOrWhiteSpace(proof.CanonicalKey) || string.IsNullOrWhiteSpace(proof.Detail))
                    return "Invalid Anarchy object";
                var edit = def.OptionChange;
                if (edit == null || edit.Option == 0 || (edit.Option & ~Both) != 0 ||
                    !edit.Previous.HasValue || !edit.Desired.HasValue || edit.Desired == edit.Previous ||
                    edit.Desired != cmd.Definitions[0].OptionChange.Desired)
                    return "Invalid Anarchy lock change";
            }
            return null;
        }

        internal static string Apply(ToolActionCommand cmd, NetworkEntityRegistrySystem registry)
        {
            string error = Validate(cmd);
            if (error != null) return error;
            var bridge = AnarchyPatches.Bridge;
            if (bridge == null || registry == null || registry.World != World.DefaultGameObjectInjectionWorld)
                return "Anarchy bridge unavailable";
            var plan = new List<(Entity target, ObjectOptionEdit edit)>();
            int applied = 0;
            try
            {
                // Check the whole brush before the first structural change.
                for (int i = 0; i < cmd.References.Count; i++)
                {
                    var proof = cmd.References[i];
                    if (!registry.TryGetEntity(proof.NetId, out var target) || !IsObject(registry.EntityManager, target) ||
                        !registry.TryGetNetId(target, out ulong id) || id != proof.NetId ||
                        !ToolBindingMatcher.Equivalent(proof.CanonicalKey, registry.GetCanonicalKey(target)) ||
                        proof.Detail != registry.SelectionDetail(target))
                        return $"Changed Anarchy object #{proof.NetId}";
                    var edit = cmd.Definitions[i].OptionChange;
                    foreach (var flag in Flags)
                    {
                        if ((edit.Option & flag) == 0) continue;
                        if (bridge.Has(registry.EntityManager, target, flag) != edit.Previous ||
                            edit.Desired == true && !bridge.CanAdd(registry.World, target, flag))
                            return $"Changed or unsupported Anarchy lock #{id}";
                        plan.Add((target, new ObjectOptionEdit { Option = flag, Previous = edit.Previous, Desired = edit.Desired }));
                    }
                }
                for (; applied < plan.Count; applied++)
                    if (!bridge.Set(registry.World, plan[applied].target, plan[applied].edit))
                        throw new InvalidOperationException("Anarchy rejected a validated component change");
                return null;
            }
            catch (Exception ex)
            {
                Log.Warn($"[Anarchy] Lock change failed: {ex.GetBaseException().Message}");
                while (applied > 0)
                {
                    var (target, edit) = plan[--applied];
                    (edit.Previous, edit.Desired) = (edit.Desired, edit.Previous);
                    try
                    {
                        if (!bridge.Set(registry.World, target, edit)) Log.Warn("[Anarchy] Could not restore lock.");
                    }
                    catch (Exception undo)
                    {
                        Log.Warn($"[Anarchy] Could not restore lock: {undo.GetBaseException().Message}");
                    }
                }
                return "Anarchy lock change failed";
            }
        }
    }
}
