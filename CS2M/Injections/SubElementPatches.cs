using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using CS2M.API;
using CS2M.API.Commands;
using CS2M.Mods;
using CS2M.Systems;
using Game.Common;
using Game.Input;
using Game.Tools;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace CS2M.Injections
{
    // Better Bulldozer 1.3.19 uses its own ToolOutputBarrier and permanent
    // removal records. Keep the mod's selection, filters and hover jobs intact.
    internal sealed class SubElementPatches : IToolAdapter
    {
        private static readonly Guid Module = new("e495c09f-3f08-45e7-b677-86438ffec533");
        private static FieldInfo _targets, _prefabs;
        internal static IRemovalRecords Records { get; private set; }

        public string AssemblyName => "BetterBulldozer";

        public void Attach(IToolHooks hooks, Assembly assembly, ICollection<string> capabilities)
        {
            Records = null;
            if (assembly.ManifestModule.ModuleVersionId != Module || assembly.GetName().Version != new Version(1, 3, 19, 0))
                throw new NotSupportedException("Unreviewed Better Bulldozer build");
            var type = assembly.GetType("Better_Bulldozer.Tools.SubElementBulldozerTool", true);
            var update = AccessTools.DeclaredMethod(type, "OnUpdate", new[] { typeof(JobHandle) });
            var locals = update?.GetMethodBody()?.LocalVariables;
            _targets = AccessTools.DeclaredField(type, "m_MainEntities");
            _prefabs = AccessTools.DeclaredField(type, "m_PrefabEntities");
            if (!typeof(ToolBaseSystem).IsAssignableFrom(type) || update?.ReturnType != typeof(JobHandle) ||
                locals == null || locals.Count < 5 || locals[1].LocalType != typeof(Entity) ||
                locals[4].LocalType != typeof(Owner) || _targets?.FieldType != typeof(NativeList<Entity>) ||
                _prefabs?.FieldType != typeof(NativeList<Entity>))
                throw new NotSupportedException("Unexpected sub-element tool layout");

            Type Component(string name) => assembly.GetType("Better_Bulldozer.Components." + name, true);
            var adapter = typeof(RemovalRecords<,>).MakeGenericType(Component("OwnerRecord"),
                Component("PermanentlyRemovedSubElementPrefab"));
            var records = (IRemovalRecords)Activator.CreateInstance(adapter, true);
            hooks.Patch(update, transpiler: new HarmonyMethod(typeof(SubElementPatches), nameof(RouteInput)));
            Records = records;
            capabilities.Add("Better Bulldozer/subelements.v1");
        }

        // The two button checks guard reset (IL_0297) and removal (IL_1062).
        // Both must be intercepted before the first local structural write.
        internal static IEnumerable<CodeInstruction> RouteInput(IEnumerable<CodeInstruction> instructions)
        {
            var result = new List<CodeInstruction>();
            int count = 0;
            foreach (var instruction in instructions)
            {
                result.Add(instruction);
                if (instruction.operand is not MethodInfo call || call.DeclaringType != typeof(IProxyAction)) continue;
                if (instruction.opcode != OpCodes.Callvirt || call.Name != "WasPressedThisFrame" ||
                    call.ReturnType != typeof(bool) || call.GetParameters().Length != 0 ||
                    result.Count < 2 || result[result.Count - 2].operand is not MethodInfo getter ||
                    getter.DeclaringType != typeof(ToolBaseSystem) || getter.Name != "get_applyAction" || count >= 2)
                    throw new NotSupportedException("Unexpected sub-element input");
                result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                result.Add(new CodeInstruction(OpCodes.Ldloc_1));
                if (count == 1) result.Add(new CodeInstruction(OpCodes.Ldloc_S, (byte)4));
                result.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SubElementPatches),
                    count++ == 0 ? nameof(Reset) : nameof(Remove))));
            }
            if (count != 2) throw new NotSupportedException("Incomplete sub-element input");
            return result;
        }

        private static bool Reset(bool pressed, ToolBaseSystem tool, Entity hit) =>
            Dispatch(pressed, tool, hit, hit, true);

        private static bool Remove(bool pressed, ToolBaseSystem tool, Entity hit, Owner owner) =>
            Dispatch(pressed, tool, hit, owner.m_Owner, false);

        private static Entity[] Copy(FieldInfo field, ToolBaseSystem tool, int limit)
        {
            var list = (NativeList<Entity>)field.GetValue(tool);
            if (!list.IsCreated || list.Length > limit) throw new InvalidOperationException("Invalid selection size");
            var result = new Entity[list.Length];
            for (int i = 0; i < result.Length; i++) result[i] = list[i];
            return result;
        }

        private static bool Dispatch(bool pressed, ToolBaseSystem tool, Entity hit, Entity owner, bool reset)
        {
            if (!Command.IsMultiplayerActive) return pressed;
            string error;
            try
            {
                if (!CityPatchGuard.ShouldSend()) return false;
                if (!pressed)
                {
                    // The sub-tool can have a ray hit without a removable selection.
                    // Never mark the owner for demolition when only its prop is selected.
                    if (reset) ToolPreviewSystem.Hover(tool, hit, deleting: false);
                    else if (hit != Entity.Null && owner != Entity.Null)
                    {
                        var selected = (NativeList<Entity>)_targets.GetValue(tool);
                        if (selected.IsCreated && selected.Length <= DirectEdits.Limit * 2 && selected.Contains(hit))
                            ToolPreviewSystem.Hover(tool, hit, deleting: true);
                    }
                    return false;
                }
                var targets = reset ? Array.Empty<Entity>() : Copy(_targets, tool, DirectEdits.Limit * 2);
                if (!reset && !targets.Contains(hit)) throw new InvalidOperationException("Selection changed");
                var prefabs = reset ? Array.Empty<Entity>() : Copy(_prefabs, tool, SubElementSync.MaxRecords);
                error = SubElementSync.Request(tool.World, owner, reset, targets, prefabs);
            }
            catch (Exception ex)
            {
                if (!pressed) return false;
                error = ex.GetBaseException().Message;
            }
            if (error != null)
            {
                Log.Warn("[Better Bulldozer] " + error);
                Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning, "[Better Bulldozer] " + error);
            }
            return false;
        }
    }
}
