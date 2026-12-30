using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using CS2M.Mods;
using Game.Common;
using Game.Input;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace CS2M.Injections
{
    internal static class AnarchyComponentsPatch
    {
        private static Input _input;
        private static readonly HashSet<Entity> Painted = new();
        private static (int session, bool add, ObjectOption options, int tier) _stroke;
        private static int _frame;
        private static bool _warned;

        internal static bool Install(IToolHooks hooks, Assembly assembly)
        {
            var type = assembly.GetType("Anarchy.Systems.AnarchyComponentsTool.AnarchyComponentsToolSystem", true);
            var update = AccessTools.DeclaredMethod(type, "OnUpdate", new[] { typeof(JobHandle) });
            var locals = update?.GetMethodBody()?.LocalVariables;
            if (assembly.GetName().Version != new Version(1, 8, 1, 0) || !typeof(ToolBaseSystem).IsAssignableFrom(type) ||
                update?.ReturnType != typeof(JobHandle) || locals == null || locals.Count < 4 ||
                locals[1].LocalType != typeof(Entity) || locals[2].LocalType != typeof(RaycastHit) ||
                locals[3].LocalType != typeof(float))
                throw new NotSupportedException("Unsupported Anarchy component tool layout");
            _input = new Input(type);
            hooks.Patch(update, transpiler: new HarmonyMethod(typeof(AnarchyComponentsPatch), nameof(RouteInput)));
            return true;
        }

        private sealed class Input
        {
            internal readonly Func<ToolBaseSystem, IProxyAction> Secondary =
                AccessTools.MethodDelegate<Func<ToolBaseSystem, IProxyAction>>(AccessTools.PropertyGetter(typeof(ToolBaseSystem), "secondaryApplyAction"));
            internal readonly FieldInfo Ui, AddPrevent, RemovePrevent, AddLock, RemoveLock;
            internal readonly MethodInfo Options, Tier, Screen;

            internal Input(Type type)
            {
                FieldInfo Query(string name)
                {
                    var field = AccessTools.Field(type, name);
                    return field?.FieldType == typeof(EntityQuery) ? field : throw new MissingFieldException(type.FullName, name);
                }
                Ui = AccessTools.Field(type, "m_UISystem") ?? throw new MissingFieldException(type.FullName, "m_UISystem");
                Options = AccessTools.PropertyGetter(Ui.FieldType, "CurrentComponentType");
                Tier = AccessTools.PropertyGetter(Ui.FieldType, "CurrentTier");
                Screen = AccessTools.DeclaredMethod(type, "ScreenEntity", new[] { typeof(Entity) });
                if (Screen?.ReturnType != typeof(bool) || Options?.ReturnType.IsEnum != true || Tier?.ReturnType.IsEnum != true)
                    throw new NotSupportedException("Unsupported Anarchy component selection");
                AddPrevent = Query("m_NotPreventOverrideQuery");
                RemovePrevent = Query("m_PreventOverrideQuery");
                AddLock = Query("m_NotTransformRecordQuery");
                RemoveLock = Query("m_TransformLockedQuery");
            }
        }

        // Keep Anarchy's own hit test, hover and overlay jobs running. Its four
        // radius checks and two single checks must not also queue local writes.
        internal static IEnumerable<CodeInstruction> RouteInput(IEnumerable<CodeInstruction> instructions)
        {
            var result = new List<CodeInstruction>();
            int count = 0;
            foreach (var instruction in instructions)
            {
                result.Add(instruction);
                if (instruction.opcode != OpCodes.Callvirt || instruction.operand is not MethodInfo method ||
                    method.DeclaringType != typeof(IProxyAction)) continue;
                string action = count % 2 == 0 ? "get_applyAction" : "get_secondaryApplyAction";
                if (count >= 6 || method.Name != (count < 4 ? "IsPressed" : "WasReleasedThisFrame") ||
                    method.ReturnType != typeof(bool) || method.GetParameters().Length != 0 ||
                    result.Count < 2 || result[result.Count - 2].operand is not MethodInfo getter ||
                    getter.DeclaringType != typeof(ToolBaseSystem) || getter.Name != action)
                    throw new NotSupportedException("Unexpected Anarchy component input");
                if (count == 0 || count == 4)
                {
                    result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                    result.Add(new CodeInstruction(count == 0 ? OpCodes.Ldloc_2 : OpCodes.Ldloc_1));
                    if (count == 0) result.Add(new CodeInstruction(OpCodes.Ldloc_3));
                }
                string handler = count == 0 ? nameof(Radius) : count == 4 ? nameof(Single) : nameof(LocalOnly);
                result.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(AnarchyComponentsPatch), handler)));
                count++;
            }
            if (count != 6) throw new NotSupportedException("Incomplete Anarchy component input");
            return result;
        }

        private static bool LocalOnly(bool pressed) => pressed && !Command.IsMultiplayerActive;

        private static bool Single(bool add, ToolBaseSystem tool, Entity target)
        {
            if (!Command.IsMultiplayerActive) return add;
            try
            {
                if (!CityPatchGuard.ShouldSend() || target == Entity.Null ||
                    _input.Screen.Invoke(tool, new object[] { target }) is not true) return false;
                // Removing a lock leaves the object intact. Use the player's color in both modes.
                ToolPreviewSystem.Hover(tool, target, deleting: false);
                if (!add && !_input.Secondary(tool).WasReleasedThisFrame()) return false;
                var options = (ObjectOption)Convert.ToByte(_input.Options.Invoke(_input.Ui.GetValue(tool), null));
                if (!ObjectOptionSync.RequestSet(tool.World, new Dictionary<Entity, ObjectOption> { [target] = options }, add))
                    Log.Warn("[Anarchy] Could not request component edit.");
            }
            catch (Exception ex)
            {
                Log.Warn($"[Anarchy] Single selection failed: {ex.GetBaseException().Message}");
            }
            return false;
        }

        private static bool Radius(bool add, ToolBaseSystem tool, RaycastHit hit, float radius)
        {
            if (!Command.IsMultiplayerActive) return add;
            try
            {
                bool local = CityPatchGuard.ShouldSend();
                if (local && radius >= 0 && radius <= 256)
                    ToolPreviewSystem.Hover(tool, hit.m_HitPosition, math.max(10f, radius), deleting: false);
                if (!local || !add && !_input.Secondary(tool).IsPressed())
                {
                    Painted.Clear();
                    _warned = false;
                    return false;
                }
                var ui = _input.Ui.GetValue(tool);
                var options = (ObjectOption)Convert.ToByte(_input.Options.Invoke(ui, null));
                int tier = Convert.ToInt32(_input.Tier.Invoke(ui, null));
                var stroke = (ToolSyncState.Session, add, options, tier);
                int frame = UnityEngine.Time.frameCount;
                if (stroke != _stroke || frame - _frame > 1)
                {
                    Painted.Clear();
                    _warned = false;
                    _stroke = stroke;
                }
                _frame = frame;
                var targets = Collect(tool, hit.m_HitPosition.xz, radius, tier, options, add);
                if (targets.Count > 0)
                {
                    if (!ObjectOptionSync.RequestSet(tool.World, targets, add))
                        throw new InvalidOperationException("Could not request brush edit");
                    Painted.UnionWith(targets.Keys);
                }
            }
            catch (Exception ex)
            {
                if (!_warned) Log.Warn($"[Anarchy] Brush selection failed: {ex.GetBaseException().Message}");
                _warned = true;
            }
            return false;
        }

        internal static bool InBrush(float2 offset, float radius, bool owned, int tier) =>
            (tier & (owned ? 2 : 1)) != 0 && math.lengthsq(offset) < radius * radius;

        private static Dictionary<Entity, ObjectOption> Collect(ToolBaseSystem tool, float2 center,
            float radius, int tier, ObjectOption options, bool add)
        {
            if (!(radius >= 0 && radius <= 256)) throw new ArgumentOutOfRangeException(nameof(radius));
            radius = math.max(10f, radius);
            var search = tool.World.GetExistingSystemManaged<Game.Objects.SearchSystem>();
            var index = search.GetStaticSearchTree(true, out var deps);
            deps.Complete();
            using var candidates = new NativeArray<Entity>(TreeControllerPatches.Brush.Limit, Allocator.Temp,
                NativeArrayOptions.UninitializedMemory);
            var brush = new TreeControllerPatches.Brush { Center = center, Radius = radius, Candidates = candidates };
            index.Iterate(ref brush);
            if (brush.Overflowed) throw new InvalidOperationException("Reduce brush radius");
            var prevent = (EntityQuery)(add ? _input.AddPrevent : _input.RemovePrevent).GetValue(tool);
            var transform = (EntityQuery)(add ? _input.AddLock : _input.RemoveLock).GetValue(tool);
            var targets = new Dictionary<Entity, ObjectOption>();
            var em = tool.EntityManager;
            for (int i = 0; i < brush.Count; i++)
            {
                var entity = candidates[i];
                if (Painted.Contains(entity) || !em.HasComponent<Transform>(entity) ||
                    !InBrush(em.GetComponentData<Transform>(entity).m_Position.xz - center, radius, em.HasComponent<Owner>(entity), tier))
                    continue;
                ObjectOption selected = 0;
                if ((options & ObjectOption.PreventOverride) != 0 && prevent.Matches(entity) &&
                    (!add || Overridable(em, entity))) selected |= ObjectOption.PreventOverride;
                if ((options & ObjectOption.TransformLock) != 0 && transform.Matches(entity)) selected |= ObjectOption.TransformLock;
                if (selected == 0) continue;
                targets[entity] = selected;
                if (targets.Count > DirectEdits.Limit) throw new InvalidOperationException("Reduce brush radius");
            }
            return targets;
        }

        private static bool Overridable(EntityManager em, Entity entity)
        {
            if (!em.HasComponent<PrefabRef>(entity)) return false;
            var prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
            return !em.HasComponent<ObjectGeometryData>(prefab) ||
                (em.GetComponentData<ObjectGeometryData>(prefab).m_Flags & GeometryFlags.Overridable) != 0;
        }
    }
}
