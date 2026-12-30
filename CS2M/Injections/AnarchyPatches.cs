using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Mods;
using CS2M.Systems;
using Game.Common;
using Game.Objects;
using Game.UI.InGame;
using HarmonyLib;
using Unity.Entities;

namespace CS2M.Injections
{
    internal sealed class AnarchyPatches : IToolAdapter
    {
        internal static AnarchyBridge Bridge { get; private set; }
        internal static bool ComponentsReady { get; private set; }

        public string AssemblyName => "Anarchy";

        public void Attach(IToolHooks hooks, Assembly assembly, ICollection<string> capabilities)
        {
            Bridge = null;
            ComponentsReady = false;
            TransformSync.CanMove = null;
            TransformSync.Moved = null;
            var panel = assembly.GetType("Anarchy.Systems.Common.SelectedInfoPanelTogglesSystem", true);
            var bridge = new AnarchyBridge(assembly.GetType("Anarchy.Bridge.AnarchyBridge", true), panel);
            var prevent = AccessTools.DeclaredMethod(panel, "PreventOverrideButtonToggled", Type.EmptyTypes)
                ?? throw new MissingMethodException(panel.FullName, "PreventOverrideButtonToggled");
            var transform = AccessTools.DeclaredMethod(panel, "TransformRecordButtonToggled", Type.EmptyTypes)
                ?? throw new MissingMethodException(panel.FullName, "TransformRecordButtonToggled");
            foreach (var method in new[] { prevent, transform })
            {
                hooks.Patch(method, prefix: new HarmonyMethod(typeof(AnarchyPatches), nameof(BeforeToggle)));
            }
            Bridge = bridge;
            TransformSync.CanMove = CanMove;
            TransformSync.Moved = Moved;
            capabilities.Add("Anarchy/locks.v1");
            ComponentsReady = AnarchyComponentsPatch.Install(hooks, assembly);
            if (ComponentsReady) capabilities.Add("Anarchy/brush.v1");
        }

        // The original button queues a local EntityCommandBuffer. Defer that change
        // on both peers until the host has checked the object and previous state.
        private static bool BeforeToggle(InfoSectionBase __instance, MethodBase __originalMethod)
        {
            if (!Command.IsMultiplayerActive) return true;
            if (Bridge == null || !CityPatchGuard.ShouldSend()) return false;
            try
            {
                var option = __originalMethod.Name == "PreventOverrideButtonToggled"
                    ? ObjectOption.PreventOverride : ObjectOption.TransformLock;
                if (!ObjectOptionSync.Request(__instance.World, Bridge.Selected(__instance), option))
                    Log.Warn($"[Anarchy] Could not request {option} on the selected object.");
            }
            catch (Exception ex)
            {
                Log.Warn($"[Anarchy] Could not request a lock: {ex.GetBaseException().Message}");
            }
            return false;
        }

        internal static bool CanMove(World world, Entity entity) => Bridge == null ||
            !Bridge.Has(world.EntityManager, entity, ObjectOption.TransformLock) || Bridge.CanUpdateLock(world, entity);

        // The owner must already be in its final position, including on rollback.
        internal static void Moved(Entity entity, Transform transform)
        {
            if (Bridge == null) return;
            try
            {
                var world = World.DefaultGameObjectInjectionWorld;
                Bridge.ResetSelection(world, entity);
                var em = world.EntityManager;
                if (Bridge.Has(em, entity, ObjectOption.TransformLock) &&
                    !Bridge.UpdateLock(entity, Record(em, entity, transform)))
                    Log.Warn("[Anarchy] Transform lock changed while moving the object.");
            }
            catch (Exception ex)
            {
                Log.Warn($"[Anarchy] Could not update transform lock: {ex.GetBaseException().Message}");
            }
        }

        // Anarchy's ResetTransformSystem interprets child records relative to
        // the owner. Its bridge stores the supplied coordinates as-is.
        internal static Transform Record(EntityManager em, Entity entity, Transform transform)
        {
            if (!em.HasComponent<Owner>(entity)) return transform;
            var owner = em.GetComponentData<Owner>(entity).m_Owner;
            if (!em.Exists(owner)) return transform;
            Transform parent;
            if (em.HasComponent<Transform>(owner)) parent = em.GetComponentData<Transform>(owner);
            else if (em.HasComponent<Game.Net.Node>(owner))
            {
                var node = em.GetComponentData<Game.Net.Node>(owner);
                parent = new Transform(node.m_Position, node.m_Rotation);
            }
            else return transform;
            return ObjectUtils.WorldToLocal(ObjectUtils.InverseTransform(parent), transform);
        }
    }

    // Bind only the loaded mod's typed API. None of its ECS TypeIndex values
    // or raw components are serialized or accepted from a remote player.
    internal sealed class AnarchyBridge
    {
        private readonly Type _panel;
        private readonly MethodInfo _disturbable;
        private readonly MethodInfo _overridable;
        private readonly FieldInfo _previous;
        internal readonly Func<InfoSectionBase, Entity> Selected;
        private readonly Func<ComponentType> _preventType;
        private readonly Func<ComponentType> _lockType;
        private readonly Func<Entity, bool> _addPrevent;
        private readonly Func<Entity, Transform, bool> _addLock;
        internal readonly Func<Entity, Transform, bool> UpdateLock;
        private readonly Action<Entity> _removePrevent;
        private readonly Action<Entity> _removeLock;

        internal AnarchyBridge(Type api, Type panel)
        {
            _panel = panel;
            _disturbable = panel.GetMethod("CheckDisturbable", new[] { typeof(Entity) });
            _overridable = panel.GetMethod("CheckOverridable", new[] { typeof(Entity) });
            _previous = AccessTools.Field(panel, "m_PreviouslySelectedEntity");
            if (_previous?.FieldType != typeof(Entity))
                throw new MissingFieldException(panel.FullName, "m_PreviouslySelectedEntity");
            Selected = (Func<InfoSectionBase, Entity>)Delegate.CreateDelegate(typeof(Func<InfoSectionBase, Entity>),
                AccessTools.PropertyGetter(typeof(InfoSectionBase), "selectedEntity"));
            T Bind<T>(string name) where T : Delegate => (T)Delegate.CreateDelegate(typeof(T), api, name);
            _preventType = Bind<Func<ComponentType>>("GetAnarchyComponentType");
            _lockType = Bind<Func<ComponentType>>("GetTransformLockComponentType");
            _addPrevent = Bind<Func<Entity, bool>>("TryAddAnarchyComponent");
            _addLock = Bind<Func<Entity, Transform, bool>>("TryAddTransformLockComponent");
            UpdateLock = Bind<Func<Entity, Transform, bool>>("TryUpdateTransformLockComponent");
            _removePrevent = Bind<Action<Entity>>("RemoveAnarchyComponent");
            _removeLock = Bind<Action<Entity>>("RemoveTransformLockComponent");
        }

        // A movement while selected otherwise causes the panel to auto-create
        // locks locally. Reset the same field as its original unlock button.
        internal void ResetSelection(World world, Entity entity)
        {
            var panel = world.GetExistingSystemManaged(_panel);
            if (panel != null && (Entity)_previous.GetValue(panel) == entity)
                _previous.SetValue(panel, Entity.Null);
        }

        internal bool CanUpdateLock(World world, Entity entity) => CanAdd(world, entity, ObjectOption.TransformLock);

        internal bool CanAdd(World world, Entity entity, ObjectOption option)
        {
            var panel = world.GetExistingSystemManaged(_panel);
            var check = option == ObjectOption.PreventOverride ? _overridable : _disturbable;
            return panel != null && check?.Invoke(panel, new object[] { entity }) is true;
        }

        internal bool Has(EntityManager em, Entity entity, ObjectOption option) =>
            em.HasComponent(entity, option == ObjectOption.PreventOverride ? _preventType() : _lockType());

        internal bool Set(World world, Entity entity, ObjectOptionEdit edit)
        {
            var em = world.EntityManager;
            if (Has(em, entity, edit.Option) != edit.Previous) return false;
            bool prevent = edit.Option == ObjectOption.PreventOverride;
            Action<Entity> remove = prevent ? _removePrevent : _removeLock;
            ResetSelection(world, entity);
            if (edit.Desired == false) remove(entity);
            else
            {
                // TryAdd performs Anarchy's own prefab eligibility checks. A lock
                // is added before its transform is populated, so undo a partial add.
                try
                {
                    if (prevent) _addPrevent(entity);
                    else _addLock(entity, AnarchyPatches.Record(em, entity, em.GetComponentData<Transform>(entity)));
                }
                catch
                {
                    if (Has(em, entity, edit.Option)) remove(entity);
                    throw;
                }
            }
            return Has(em, entity, edit.Option) == edit.Desired;
        }
    }
}
