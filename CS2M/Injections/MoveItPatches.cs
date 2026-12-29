using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CS2M.Systems;
using Game.SceneFlow;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;

namespace CS2M.Injections
{
    internal static class MoveItPatches
    {
        private static TransformFields _fields;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var assembly = GameManager.instance.modManager
                    .Where(mod => mod.isLoaded && mod.asset != null)
                    .Select(mod => mod.asset.assembly)
                    .FirstOrDefault(candidate => candidate?.GetName().Name == "MoveIt");
                if (assembly == null) return;

                var action = assembly.GetType("MoveIt.Actions.Transform.TransformBase", true);
                var transform = AccessTools.DeclaredMethod(action, "Transform", Type.EmptyTypes)
                    ?? throw new MissingMethodException(action.FullName, "Transform");
                var commit = action.GetMethod("Finalise", Type.EmptyTypes)
                    ?? throw new MissingMethodException(action.FullName, "Finalise");
                _fields = new TransformFields(action);
                if (Harmony.GetPatchInfo(transform)?.Owners.Contains(harmony.Id) != true)
                    harmony.Patch(transform, prefix: new HarmonyMethod(typeof(MoveItPatches), nameof(BeforeTransform)));
                if (Harmony.GetPatchInfo(commit)?.Owners.Contains(harmony.Id) == true) return;
                harmony.Patch(commit, postfix: new HarmonyMethod(typeof(MoveItPatches), nameof(AfterFinalise)));
                Log.Info($"[MoveIt] Capturing transforms from {assembly.GetName().Version}.");
            }
            catch (Exception ex)
            {
                Log.Warn($"[MoveIt] Transform capture unavailable: {ex.GetBaseException().Message}");
            }
        }

        // MoveIt 0.5.16 calls Transform for every drag update, then once more in
        // Finalise. Snapshot the world before the first write of this gesture.
        private static void BeforeTransform(object __instance)
        {
            try
            {
                if (!CityPatchGuard.ShouldSend() || TransformSync.Continue(__instance)) return;
                TransformSync.Begin(__instance, _fields.Collect(__instance), "Move It");
            }
            catch (Exception ex)
            {
                Log.Warn($"[MoveIt] Could not capture initial transform: {ex.GetBaseException().Message}");
            }
        }

        // Undo and Redo select the old or new state of the same action and
        // schedule Finalise on the next tool update without a drag phase.
        private static void AfterFinalise(object __instance)
        {
            try
            {
                if (!CityPatchGuard.ShouldSend() || !(bool)_fields.HasMoved.GetValue(__instance)) return;
                TransformSync.Capture(__instance);
            }
            catch (Exception ex)
            {
                Log.Warn($"[MoveIt] Could not capture transform: {ex.GetBaseException().Message}");
            }
        }

        private sealed class TransformFields
        {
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

                // NativeList<T>'s explicit IEnumerable implementation throws.
                var neighbours = (IEnumerable)_asArray.Invoke(_neighbours.GetValue(action), null);
                foreach (var neighbour in neighbours)
                    entities.Add((Entity)_neighbourEntity.GetValue(neighbour));
                entities.Remove(Entity.Null);
                return entities;
            }
        }
    }
}
