using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Colossal.Collections;
using CS2M.API;
using CS2M.API.Commands;
using CS2M.API.Helpers;
using CS2M.Networking;
using CS2M.Mods;
using CS2M.Systems;
using Game.Common;
using Game.Input;
using Game.Objects;
using Game.Tools;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace CS2M.Injections
{
    // Tree Controller 1.7.6 directly schedules Tree and PrefabRef writes. Intercept
    // only those clicks. Ordinary planting uses ObjectToolSystem and its own replay.
    internal sealed class TreeControllerPatches : IToolAdapter
    {
        private enum Selection { Single, BuildingOrNet, Radius, Map }
        private delegate bool Raycast(ToolBaseSystem tool, out Entity entity, out RaycastHit hit);
        private static Input _input;
        private static readonly HashSet<Entity> Painted = new();
        private static int _session;
        private static bool _warned;

        public string AssemblyName => "Tree_Controller";

        public void Attach(IToolHooks hooks, Assembly assembly, ICollection<string> capabilities)
        {
            var type = assembly.GetType("Tree_Controller.Tools.TreeControllerTool", true);
            var update = AccessTools.DeclaredMethod(type, "OnUpdate", new[] { typeof(JobHandle) });
            if (update?.ReturnType != typeof(JobHandle)) throw new MissingMethodException(type.FullName, "OnUpdate");
            _input = new Input(type);
            ComponentType Component(string name) => hooks.Component(assembly.GetType("Tree_Controller." + name, true));
            TreeEditSync.Deciduous = Component("DeciduousData");
            TreeEditSync.Evergreen = Component("Evergreen");
            TreeEditSync.Lumber = Component("Components.LumberResource");
            hooks.Patch(update, prefix: new HarmonyMethod(typeof(TreeControllerPatches), nameof(BeforeUpdate)));
            capabilities.Add("Tree Controller/trees.v1");
        }

        private sealed class Input
        {
            internal readonly Func<ToolBaseSystem, IProxyAction> Apply =
                AccessTools.MethodDelegate<Func<ToolBaseSystem, IProxyAction>>(AccessTools.PropertyGetter(typeof(ToolBaseSystem), "applyAction"));
            internal readonly Func<ToolBaseSystem, IProxyAction> Secondary =
                AccessTools.MethodDelegate<Func<ToolBaseSystem, IProxyAction>>(AccessTools.PropertyGetter(typeof(ToolBaseSystem), "secondaryApplyAction"));
            internal readonly Raycast Hit = AccessTools.MethodDelegate<Raycast>(AccessTools.Method(typeof(ToolBaseSystem),
                "GetRaycastResult", new[] { typeof(Entity).MakeByRefType(), typeof(RaycastHit).MakeByRefType() }));
            internal readonly FieldInfo Ui, Selected;
            internal readonly MethodInfo Mode, Radius, HasAges, Ages;

            internal Input(Type type)
            {
                Ui = AccessTools.Field(type, "m_TreeControllerUISystem") ?? throw new MissingFieldException("TreeControllerUISystem");
                Selected = AccessTools.Field(type, "m_SelectedTreePrefabEntities") ?? throw new MissingFieldException("SelectedTreePrefabEntities");
                MethodInfo Method(string name) => AccessTools.Method(Ui.FieldType, name, Type.EmptyTypes)
                    ?? throw new MissingMethodException(Ui.FieldType.FullName, name);
                Mode = Method("get_SelectionMode");
                Radius = Method("get_Radius");
                HasAges = Method("get_AtLeastOneAgeSelected");
                Ages = Method("GetSelectedAges");
                if (Selected.FieldType != typeof(NativeList<Entity>) || Ages.ReturnType != typeof(NativeList<TreeState>) ||
                    !Enum.GetNames(Mode.ReturnType).SequenceEqual(Enum.GetNames(typeof(Selection))))
                    throw new NotSupportedException("Unsupported Tree Controller selection format");
            }
        }

        private static void Warn(string message)
        {
            if (_warned) return;
            _warned = true;
            Log.Warn("[TreeController] " + message);
            Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning, "[Tree Controller] " + message);
        }

        private static bool BeforeUpdate(ToolBaseSystem __instance, JobHandle __0, ref JobHandle __result)
        {
            if (!Command.IsMultiplayerActive || IgnoreHelper.Instance.IsIgnored()) return true;
            __result = __0;
            try
            {
                var primary = _input.Apply(__instance);
                bool pressed = primary.WasPressedThisFrame();
                bool secondary = _input.Secondary(__instance).WasPressedThisFrame();
                bool held = primary.IsPressed();
                if (pressed || secondary || !held || _session != ToolSyncState.Session)
                {
                    Painted.Clear();
                    _session = ToolSyncState.Session;
                    _warned = false;
                }
                var ui = _input.Ui.GetValue(__instance);
                var mode = (Selection)Convert.ToInt32(_input.Mode.Invoke(ui, null));
                bool editing = mode switch
                {
                    Selection.Map => secondary,
                    Selection.Radius => held,
                    _ => pressed
                };
                if (!editing && mode == Selection.Map) return true;
                if (!NetworkInterface.Instance.LocalPlayer.CanEdit || !CityPatchGuard.ShouldSend()) return !editing;
                if (!_input.Hit(__instance, out var target, out var hit)) return true;
                if (mode == Selection.Map)
                {
                    Warn("Whole map editing cannot be synchronized.");
                    return false;
                }
                var em = __instance.EntityManager;
                // Reuse the game's raycast. Do not query the spatial index or enumerate
                // the owner's trees merely to show the cursor before a click.
                float radius = 0;
                if (mode == Selection.Radius)
                {
                    radius = (float)_input.Radius.Invoke(ui, null);
                    if (radius > 0 && radius <= 256)
                        ToolPreviewSystem.Hover(__instance, hit.m_HitPosition, radius, deleting: false);
                }
                else if (TreeEditSync.IsTree(em, target))
                    ToolPreviewSystem.Hover(__instance, target, deleting: false);
                else if (em.Exists(target) && em.HasBuffer<SubObject>(target))
                {
                    if (mode == Selection.BuildingOrNet) ToolPreviewSystem.Hover(__instance, target, deleting: false);
                    else ToolPreviewSystem.Hover(__instance, hit.m_HitPosition, 2f, deleting: false);
                }
                if (!editing) return true;

                var trees = new List<Entity>();
                if (mode == Selection.Radius)
                {
                    if (!CollectRadius(__instance.World, hit.m_HitPosition, radius, trees))
                    {
                        Warn("Reduce the brush radius.");
                        return false;
                    }
                }
                else if (TreeEditSync.IsTree(em, target)) trees.Add(target);
                else if (em.Exists(target) && em.HasBuffer<SubObject>(target))
                {
                    var children = em.GetBuffer<SubObject>(target, true);
                    for (int i = 0; i < children.Length && trees.Count <= TreeEditSync.Limit; i++)
                    {
                        var child = children[i].m_SubObject;
                        if (TreeEditSync.IsTree(em, child) && (mode == Selection.BuildingOrNet ||
                            math.distancesq(em.GetComponentData<Transform>(child).m_Position.xz, hit.m_HitPosition.xz) < 4))
                            trees.Add(child);
                    }
                }
                if (trees.Count == 0 && mode != Selection.Radius && em.Exists(target) && em.HasComponent<Plant>(target))
                    Warn("Select an existing tree.");
                else if (trees.Count > TreeEditSync.Limit) Warn("Select fewer trees.");
                else if (trees.Count > 0)
                {
                    // The native subobject tool never replaces a road's own species.
                    var selected = mode != Selection.Radius && em.Exists(target) && em.HasComponent<Game.Net.Road>(target)
                        ? default : (NativeList<Entity>)_input.Selected.GetValue(__instance);
                    using var ages = (bool)_input.HasAges.Invoke(ui, null)
                        ? (NativeList<TreeState>)_input.Ages.Invoke(ui, null) : default;
                    bool decoration = __instance.World.GetExistingSystemManaged<ObjectToolSystem>().decorationMode;
                    string error = TreeEditSync.Request(__instance.World, trees, selected, ages, decoration);
                    if (error != null) Warn(error);
                    else if (mode == Selection.Radius) Painted.UnionWith(trees);
                }
            }
            catch (Exception ex)
            {
                Warn(ex.GetBaseException().Message);
            }
            return false;
        }

        // Restrict work to static objects intersecting the brush. Never fall back
        // to the mod's city-wide vegetation query or submit a partial selection.
        internal struct Brush : INativeQuadTreeIterator<Entity, QuadTreeBoundsXZ>
        {
            internal const int Limit = 2048;
            internal float2 Center;
            internal float Radius;
            // A NativeList field pulls Unity's IAllocator into the struct layout.
            // Desktop .NET Framework cannot load its default interface methods.
            internal NativeArray<Entity> Candidates;
            internal int Count { get; private set; }
            internal bool Overflowed { get; private set; }

            public bool Intersect(QuadTreeBoundsXZ bounds) => !Overflowed &&
                math.all(bounds.m_Bounds.min.xz <= Center + Radius) && math.all(bounds.m_Bounds.max.xz >= Center - Radius);

            public void Iterate(QuadTreeBoundsXZ bounds, Entity item)
            {
                if (!Intersect(bounds)) return;
                if (Count == Candidates.Length)
                {
                    Overflowed = true;
                    return;
                }
                Candidates[Count++] = item;
            }
        }

        private static bool CollectRadius(World world, float3 center, float radius, List<Entity> targets)
        {
            if (!(radius > 0 && radius <= 256)) return false;
            var search = world.GetExistingSystemManaged<Game.Objects.SearchSystem>();
            var index = search.GetStaticSearchTree(true, out var deps);
            deps.Complete();
            using var candidates = new NativeArray<Entity>(Brush.Limit, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            var brush = new Brush { Center = center.xz, Radius = radius, Candidates = candidates };
            index.Iterate(ref brush);
            if (brush.Overflowed) return false;
            var em = world.EntityManager;
            for (int i = 0; i < brush.Count; i++)
            {
                var e = candidates[i];
                if (Painted.Contains(e) || !TreeEditSync.IsTree(em, e) ||
                    math.distancesq(em.GetComponentData<Transform>(e).m_Position, center) >= radius * radius) continue;
                targets.Add(e);
                if (targets.Count > TreeEditSync.Limit) return false;
            }
            return true;
        }
    }
}
