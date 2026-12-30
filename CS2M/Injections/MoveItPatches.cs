using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CS2M.Mods;
using CS2M.Systems;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;

namespace CS2M.Injections
{
    internal sealed class MoveItPatches : IToolAdapter
    {
        private static TransformFields _fields;
        private static Action _refreshHandles;
        private static WeakReference<object> _awaitingCleanup;
        private static int _cleanupSession;

        public string AssemblyName => "MoveIt";

        public void Attach(IToolHooks hooks, Assembly assembly, ICollection<string> capabilities)
        {
            var action = assembly.GetType("MoveIt.Actions.Transform.TransformBase", true);
            var transform = AccessTools.DeclaredMethod(action, "Transform", Type.EmptyTypes)
                ?? throw new MissingMethodException(action.FullName, "Transform");
            var commit = action.GetMethod("Finalise", Type.EmptyTypes)
                ?? throw new MissingMethodException(action.FullName, "Finalise");
            _fields = new TransformFields(action);
            var manager = assembly.GetType("MoveIt.Managers.ControlPointManager");
            var tool = assembly.GetType("MoveIt.Tool.MIT");
            var refresh = manager == null ? null : AccessTools.DeclaredMethod(manager, "UpdateAllExisting", Type.EmptyTypes);
            _refreshHandles = null;
            if (tool != null && refresh != null && refresh.IsStatic && refresh.ReturnType == typeof(void))
            {
                _refreshHandles = (Action)refresh.CreateDelegate(typeof(Action));
                foreach (var name in new[] { "MoveStart", "RotationStart" })
                {
                    var start = AccessTools.DeclaredMethod(tool, name, Type.EmptyTypes);
                    if (start != null) hooks.Patch(start, prefix: new HarmonyMethod(typeof(MoveItPatches), nameof(RefreshHandles)));
                }
            }
            var neighbours = AccessTools.DeclaredMethod(action, "TransformNeighbours", Type.EmptyTypes);
            // Staging must cover both the drag and the tool's final rebuild.
            var terrain = AccessTools.DeclaredMethod(action, "UpdateTerrain", new[] { typeof(Colossal.Mathematics.Bounds3) });
            var buildings = AccessTools.DeclaredMethod(action, "UpdateNearbyBuildingConnections",
                new[] { typeof(EntityManager), typeof(Colossal.Mathematics.Bounds3) });
            var cleanup = AccessTools.DeclaredMethod(action, "Cleanup", Type.EmptyTypes);
            var accessor = assembly.GetType("MoveIt.QAccessor.QEntity.QEntity");
            var dirty = accessor == null ? null : AccessTools.DeclaredMethod(accessor, "TryAddUpdate", new[] { typeof(Entity) });
            if (terrain != null && dirty != null && buildings != null && cleanup != null &&
                !terrain.IsStatic && !buildings.IsStatic && !cleanup.IsStatic)
            {
                hooks.Patch(terrain, prefix: new HarmonyMethod(typeof(MoveItPatches), nameof(AllowRebuild)));
                hooks.Patch(buildings, prefix: new HarmonyMethod(typeof(MoveItPatches), nameof(AllowRebuild)));
                hooks.Patch(cleanup, postfix: new HarmonyMethod(typeof(MoveItPatches), nameof(AfterCleanup)));
                hooks.Patch(dirty, prefix: new HarmonyMethod(typeof(MoveItPatches), nameof(AllowUpdate)));
                _fields.StageRoads = true;
            }
            hooks.Patch(transform, prefix: new HarmonyMethod(typeof(MoveItPatches), nameof(BeforeTransform)),
                postfix: new HarmonyMethod(typeof(MoveItPatches), nameof(AfterTransform)));
            if (neighbours != null)
                hooks.Patch(neighbours, postfix: new HarmonyMethod(typeof(MoveItPatches), nameof(AfterNeighbours)));
            var tick = AccessTools.DeclaredMethod(action, "Do", Type.EmptyTypes);
            if (tick != null && !tick.IsStatic && !tick.IsAbstract)
                hooks.Patch(tick, prefix: new HarmonyMethod(typeof(MoveItPatches), nameof(HoldTransform)));
            hooks.Patch(commit, postfix: new HarmonyMethod(typeof(MoveItPatches), nameof(AfterFinalise)));
            capabilities.Add("Move It/transform.v2");
        }

        // The other peer can move a segment while Move It still holds handles
        // from the previous local action. Read the committed curve before the
        // tool constructs its initial states, never in the middle of a drag.
        private static void RefreshHandles()
        {
            if (_refreshHandles == null || !CityPatchGuard.ShouldSend() || TransformSync.Previewing) return;
            try { _refreshHandles(); }
            catch (Exception ex) { Log.Warn($"[MoveIt] Cannot refresh control points: {ex.GetBaseException().Message}"); }
        }

        // Correct neighbour curves before the game regenerates their geometry,
        // including intermediate frames of a drag.
        private static void AfterNeighbours(object __instance)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            try { TransformSync.StabilizeNeighbours(__instance, _fields.Neighbours(__instance)); }
            catch (Exception ex) { Log.Warn($"[MoveIt] Cannot check adjacent curves: {ex.GetBaseException().Message}"); }
        }

        // Do runs while the button is held. When snapped to the same point,
        // Move It skips Transform. Only extend a gesture that already moved.
        internal static void HoldTransform(object __instance)
        {
#if CS2M_TEST_FAULTS
            CS2M.Helpers.TestPipeServer.GesturePointer(__instance);
#endif
            if (CityPatchGuard.ShouldSend()) TransformSync.Continue(__instance);
        }

        // Snapshot the world before the first write of this gesture.
        private static void BeforeTransform(object __instance)
        {
            try
            {
                if (!CityPatchGuard.ShouldSend()) return;
                if (!TransformSync.Continue(__instance))
                    TransformSync.Begin(__instance, _fields.Collect(__instance), "Move It");
                if (_fields.StageRoads) TransformSync.BeginNetworkFrame(__instance);
            }
            catch (Exception ex)
            {
                Log.Warn($"[MoveIt] Could not capture initial transform: {ex.GetBaseException().Message}");
            }
        }

        // Cleanup still advances the phase. Only suppress its local side effects
        // for the staged action. The shared write refreshes the network on both peers.
        private static bool PendingCleanup(object action) =>
            _awaitingCleanup != null && _cleanupSession == ToolSyncState.Session &&
            _awaitingCleanup.TryGetTarget(out var target) && ReferenceEquals(target, action);

        private static bool AllowRebuild(object __instance) =>
            !TransformSync.InNetworkFrame(__instance) && !PendingCleanup(__instance);

        private static void AfterCleanup(object __instance)
        {
            if (PendingCleanup(__instance)) _awaitingCleanup = null;
        }

        private static bool AllowUpdate(Entity __0) => !TransformSync.Drafting(__0);
        private static void AfterTransform(object __instance) => TransformSync.EndNetworkFrame(__instance);

        // Undo and Redo select the old or new state of the same action and
        // schedule Finalise on the next tool update without a drag phase.
        private static void AfterFinalise(object __instance)
        {
            try
            {
                if (!CityPatchGuard.ShouldSend() || !(bool)_fields.HasMoved.GetValue(__instance)) return;
                if (TransformSync.Capture(__instance))
                {
                    _awaitingCleanup = new WeakReference<object>(__instance);
                    _cleanupSession = ToolSyncState.Session;
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[MoveIt] Could not capture transform: {ex.GetBaseException().Message}");
            }
        }

        private sealed class TransformFields
        {
            internal bool StageRoads;
            internal readonly FieldInfo HasMoved;
            private readonly FieldInfo _allEntities;
            private readonly FieldInfo _active;
            private readonly FieldInfo _states;
            private readonly FieldInfo _identity;
            private readonly FieldInfo _entity;
            private readonly FieldInfo _parent;
            private readonly object _controlPoint;
            private readonly FieldInfo _neighbours;
            private readonly MethodInfo _asArray;
            private readonly FieldInfo _neighbourEntity;

            internal TransformFields(Type action)
            {
                HasMoved = Field(action, "m_HasMovedAction");
                _allEntities = Field(action, "m_AllEntities");
                _active = Field(action, "m_Active");
                _states = Field(_active.FieldType, "m_States");
                var state = _states.FieldType.GetGenericArguments().Single();
                _identity = Field(state, "m_Identity");
                _entity = Field(state, "m_Entity");
                _parent = Field(state, "m_Parent");
                _controlPoint = Enum.Parse(_identity.FieldType, "ControlPoint");
                _neighbours = Field(action, "m_Neighbours");
                _asArray = _neighbours.FieldType.GetMethod("AsArray", Type.EmptyTypes)
                    ?? throw new MissingMethodException(_neighbours.FieldType.FullName, "AsArray");
                _neighbourEntity = Field(_neighbours.FieldType.GetGenericArguments().Single(), "m_Entity");
            }

            private static FieldInfo Field(Type type, string name) =>
                type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new MissingFieldException(type.FullName, name);

            internal HashSet<Entity> Collect(object action)
            {
                // All containers belong to MoveIt. Copy the identifiers while they
                // are valid, including the subobjects collected by its accessors.
                var entities = new HashSet<Entity>();
                foreach (var entity in (NativeArray<Entity>)_allEntities.GetValue(action))
                    entities.Add(entity);

                // Editing a handle changes the parent road's Bezier. Handles are
                // local to the tool and may be recreated by undo or redo.
                foreach (var state in (IEnumerable)_states.GetValue(_active.GetValue(action)))
                {
                    var entity = (Entity)_entity.GetValue(state);
                    if (_controlPoint.Equals(_identity.GetValue(state)))
                    {
                        entities.Remove(entity);
                        entities.Add((Entity)_parent.GetValue(state));
                    }
                    else entities.Add(entity);
                }

                entities.UnionWith(Neighbours(action));
                entities.Remove(Entity.Null);
                return entities;
            }

            internal IEnumerable<Entity> Neighbours(object action)
            {
                // NativeList<T>'s explicit IEnumerable implementation throws.
                var neighbours = (IEnumerable)_asArray.Invoke(_neighbours.GetValue(action), null);
                foreach (var neighbour in neighbours)
                    yield return (Entity)_neighbourEntity.GetValue(neighbour);
            }
        }
    }
}
