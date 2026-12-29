using System.Collections.Generic;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2M.Systems
{
    // Direct Tree Controller edits change existing trees in place. The command carries
    // the selected result so peers never reroll a random species or age.
    internal static class TreeEditSync
    {
        internal const string Tool = "Tree Controller";
        internal const int Limit = 128;
        internal static ComponentType? Deciduous, Evergreen, Lumber;

        internal static bool ValidAge(float age) => age is 0 or 1 or 2 or 4 or 8 or 16;

        internal static string Validate(ToolActionCommand cmd)
        {
            if (cmd?.EditKind != DirectEditKind.Tree || !cmd.AwaitHost || cmd.Removal != AreaRemoval.None ||
                cmd.Definitions == null || cmd.Definitions.Count is 0 or > Limit ||
                cmd.References?.Count != cmd.Definitions.Count)
                return "Invalid tree edit batch";
            // DirectEdits already enforces distinct IDs and excludes other tools' data.
            for (int i = 0; i < cmd.Definitions.Count; i++)
            {
                var d = cmd.Definitions[i];
                var proof = cmd.References[i];
                if (d == null || d.OriginalNetId == 0 ||
                    proof == null || proof.NetId != d.OriginalNetId || proof.Witness != null ||
                    string.IsNullOrWhiteSpace(proof.CanonicalKey) || string.IsNullOrWhiteSpace(proof.Detail) ||
                    d.Prefab?.IsValid != true || d.ObjectDef is not { } obj || !ValidAge(obj.Age) ||
                    !PlayerMarkerCommand.IsPositionValid(obj.PosX, obj.PosY, obj.PosZ))
                    return "Invalid tree edit";
            }
            return null;
        }

        internal static bool IsTree(EntityManager em, Entity entity) =>
            em.Exists(entity) && em.HasComponent<Tree>(entity) && em.HasComponent<Transform>(entity) &&
            em.HasComponent<PrefabRef>(entity) && !em.HasComponent<Temp>(entity) &&
            !em.HasComponent<Deleted>(entity) && !em.HasComponent<Overridden>(entity);

        private static bool CanDecorate(EntityManager em, Entity entity) =>
            em.HasComponent<Decoration>(entity) && !(Lumber is { } lumber &&
                em.HasComponent(entity, lumber) && em.IsComponentEnabled(entity, lumber));

        private static bool SupportsStump(EntityManager em, Entity prefab) =>
            !em.HasBuffer<SubMesh>(prefab) || em.GetBuffer<SubMesh>(prefab, true).Length > 5;

        internal static string Request(World world, List<Entity> targets, NativeList<Entity> selected,
            NativeList<TreeState> ages, bool decoration)
        {
            var em = world.EntityManager;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var prefabs = world.GetExistingSystemManaged<PrefabTableSystem>();
            var cmd = ToolSyncState.LocalAction(Tool, new List<SerializedToolDefinition>(), awaitHost: true);
            cmd.EditKind = DirectEditKind.Tree;
            var random = new Unity.Mathematics.Random((uint)UnityEngine.Random.Range(1, 100000));
            foreach (var e in targets)
            {
                if (!IsTree(em, e) || !registry.TryGetNetId(e, out ulong id) ||
                    !registry.TryGetEntity(id, out var bound) || bound != e)
                    return "Missing tree binding";
                var previous = em.GetComponentData<PrefabRef>(e).m_Prefab;
                var prefab = !selected.IsCreated || selected.IsEmpty
                    ? previous : selected[random.NextInt(selected.Length)];
                if (!em.HasComponent<TreeData>(prefab) || !prefabs.TryGetPrefabKey(prefab, out var key))
                    return "Select a tree species";
                var tree = em.GetComponentData<Tree>(e);
                var state = !ages.IsCreated || ages.IsEmpty ? tree.m_State : ages[random.NextInt(ages.Length)];
                if (state == TreeState.Stump && !SupportsStump(em, prefab)) state = TreeState.Dead;
                bool oldDecoration = em.HasComponent<Decoration>(e) && em.IsComponentEnabled<Decoration>(e);
                bool enabled = CanDecorate(em, e) ? decoration : oldDecoration;
                if (state == tree.m_State && previous == prefab && oldDecoration == enabled) continue;

                var p = em.GetComponentData<Transform>(e).m_Position;
                cmd.References.Add(new EntityNetIdBinding
                {
                    NetId = id, CanonicalKey = registry.GetCanonicalKey(e), Detail = registry.SelectionDetail(e)
                });
                cmd.Definitions.Add(new SerializedToolDefinition
                {
                    OriginalNetId = id, Prefab = key,
                    ObjectDef = new ObjectDefinitionDto
                    {
                        PosX = p.x, PosY = p.y, PosZ = p.z,
                        Age = (byte)state, ColorVariationNumber = tree.m_Growth, IsDecoration = enabled
                    }
                });
            }
            return cmd.Definitions.Count == 0 ? null : DirectEdits.Submit(cmd);
        }

        // The replay system has already checked the selection identities and journal.
        // Resolve every target before the first write. Positions are evidence only.
        internal static string Apply(ToolActionCommand cmd, NetworkEntityRegistrySystem registry)
        {
            var em = registry.EntityManager;
            var prefabs = registry.World.GetExistingSystemManaged<PrefabTableSystem>();
            var changes = new (Entity entity, Entity prefab, bool replace, bool decorate)[cmd.Definitions.Count];
            for (int i = 0; i < changes.Length; i++)
            {
                var d = cmd.Definitions[i];
                var obj = d.ObjectDef;
                if (!registry.TryGetEntity(d.OriginalNetId, out var e) || !IsTree(em, e) ||
                    !registry.TryGetNetId(e, out var id) || id != d.OriginalNetId ||
                    !prefabs.TryResolvePrefab(d.Prefab, out var prefab) || !em.HasComponent<TreeData>(prefab) ||
                    (obj.Age == (byte)TreeState.Stump && !SupportsStump(em, prefab)) ||
                    math.distancesq(em.GetComponentData<Transform>(e).m_Position,
                        new float3(obj.PosX, obj.PosY, obj.PosZ)) > .02f * .02f)
                    return "Tree or species changed";
                bool decorate = CanDecorate(em, e);
                if (!decorate && obj.IsDecoration != (em.HasComponent<Decoration>(e) && em.IsComponentEnabled<Decoration>(e)))
                    return "Tree decoration unavailable";
                changes[i] = (e, prefab, em.GetComponentData<PrefabRef>(e).m_Prefab != prefab, decorate);
            }
            for (int i = 0; i < changes.Length; i++)
            {
                var (e, prefab, replace, decorate) = changes[i];
                var obj = cmd.Definitions[i].ObjectDef;
                if (replace)
                {
                    if (Deciduous is { } seasonal) em.RemoveComponent(e, seasonal);
                    if (Evergreen is { } evergreen) em.RemoveComponent(e, evergreen);
                    em.SetComponentData(e, new PrefabRef(prefab));
                    em.AddComponent<Updated>(e);
                    registry.MarkMoved(e);
                }
                em.SetComponentData(e, new Tree { m_State = (TreeState)(byte)obj.Age, m_Growth = obj.ColorVariationNumber });
                if (decorate) em.SetComponentEnabled<Decoration>(e, obj.IsDecoration);
                em.AddComponent<BatchesUpdated>(e);
            }
            return null;
        }
    }
}
