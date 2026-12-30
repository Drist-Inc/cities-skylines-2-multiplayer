using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CS2M.Commands.Data.Tools;
using CS2M.Helpers;
using CS2M.Injections;
using CS2M.Networking;
using CS2M.Mods;
using Game.Areas;
using Game.Tools;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Transform = Game.Objects.Transform;

namespace CS2M.Systems
{
    internal sealed class ServiceDistrictSelection
    {
        internal readonly Entity Owner;
        internal readonly HashSet<(Entity district, bool overlay)> Districts = new();

        internal ServiceDistrictSelection(Entity owner) => Owner = owner;

        internal bool ChangedTo(ServiceDistrictSelection next) =>
            next != null && Owner == next.Owner && !Districts.SetEquals(next.Districts);

        internal static ServiceDistrictSelection Capture(EntityManager em, Entity owner)
        {
            if (owner == Entity.Null || !em.Exists(owner) || em.HasComponent<Game.Common.Deleted>(owner) ||
                em.HasComponent<Temp>(owner)) return null;
            var selection = new ServiceDistrictSelection(owner);
            if (em.HasBuffer<ServiceDistrict>(owner))
            {
                var districts = em.GetBuffer<ServiceDistrict>(owner, true);
                for (int i = 0; i < districts.Length; i++)
                    selection.Districts.Add((districts[i].m_District, false));
            }
            if (em.HasBuffer<ServiceOverlayDistrict>(owner))
            {
                var overlays = em.GetBuffer<ServiceOverlayDistrict>(owner, true);
                for (int i = 0; i < overlays.Length; i++)
                    selection.Districts.Add((overlays[i].m_District, true));
            }
            return selection;
        }
    }

    // Only exists on the capturing client. The wire format still uses the
    // ordinary NetId, canonical key, geometry witness and detail fields.
    internal readonly struct SelectionTarget
    {
        internal enum Kind { Missing, Node, Edge, Object }
        internal readonly Kind Type;
        internal readonly ulong Start, End;
        internal readonly string Detail;

        private SelectionTarget(Kind type, ulong start = 0, ulong end = 0, string detail = null) =>
            (Type, Start, End, Detail) = (type, start, end, detail);

        internal static SelectionTarget Node => new(Kind.Node);
        internal static SelectionTarget Edge(ulong start, ulong end) => new(Kind.Edge, start, end);
        internal static SelectionTarget Object(string detail) => new(Kind.Object, detail: detail);
    }

    internal static class ToolSelection
    {
        // Optional read-only selectors. Keep them out of the edit capabilities:
        // a changed UI field must not disable synchronisation or reject a join.
        internal sealed class PreviewSelection
        {
            internal enum Source { Unknown, Traffic, Marking, Road, Gizmo }
            internal static Source Identify(string assembly, string name) => (assembly, name) switch
            {
                ("Traffic", "Traffic.Tools.LaneConnectorToolSystem" or "Traffic.Tools.PriorityToolSystem") => Source.Traffic,
                ("JunctionMarkings", "JunctionMarkings.JunctionMarkingTool") => Source.Marking,
                ("RoadBuilder", "RoadBuilder.Systems.RoadBuilderToolSystem") => Source.Road,
                ("ExtraDetailingTools", "ExtraDetailingTools.Systems.Tools.TransformGizmoTool") => Source.Gizmo,
                _ => Source.Unknown
            };

            private const int Limit = ToolPreviewBatch.MaxPages * ToolPreviewBatch.PageSize / ToolPreviewBatch.Stride;
            private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public |
                                               BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            private readonly Func<object, bool> _read;
            internal readonly List<Entity> Targets = new();

            private void Add(Entity e)
            {
                if (e.Index > 0 && Targets.Count < Limit && !Targets.Contains(e)) Targets.Add(e);
            }

            private void Add(List<Entity> selection)
            {
                if (selection == null) return;
                for (int i = 0; i < selection.Count && i < Limit && Targets.Count < Limit; i++) Add(selection[i]);
            }

            internal bool Read(object tool)
            {
                Targets.Clear();
                return _read(tool);
            }

            internal PreviewSelection(Type type, Source source)
            {
                static FieldInfo Field(Type owner, string name, Type expected)
                {
                    var field = owner.GetField(name, Flags);
                    return field != null && field.FieldType == expected ? field : throw new MissingFieldException(owner.FullName, name);
                }

                switch (source)
                {
                    case Source.Traffic:
                        var node = Field(type, "_selectedNode", typeof(Entity));
                        _read = tool =>
                        {
                            var e = (Entity)node.GetValue(tool);
                            Add(e);
                            return e != Entity.Null;
                        };
                        break;
                    case Source.Marking:
                        var active = type.GetMethod("get_ActiveEntry", Flags, null, Type.EmptyTypes, null);
                        if (active == null || active.ReturnType.Assembly != type.Assembly)
                            throw new MissingMethodException(type.FullName, "get_ActiveEntry");
                        var nodes = Field(active.ReturnType, "Nodes", typeof(List<Entity>));
                        var edges = Field(active.ReturnType, "Edges", typeof(List<Entity>));
                        _read = tool =>
                        {
                            var entry = active.Invoke(tool, null);
                            if (entry == null) return false;
                            Add((List<Entity>)nodes.GetValue(entry));
                            Add((List<Entity>)edges.GetValue(entry));
                            return true;
                        };
                        break;
                    case Source.Road:
                        var ui = type.GetField("roadBuilderUISystem", Flags);
                        var mode = ui?.FieldType.GetMethod("get_Mode", Flags, null, Type.EmptyTypes, null);
                        if (mode == null || !mode.ReturnType.IsEnum || ui.FieldType.Assembly != type.Assembly)
                            throw new MissingMethodException(type.FullName, "get_Mode");
                        var target = Field(ui.FieldType, "workingEntity", typeof(Entity));
                        _read = tool =>
                        {
                            var panel = ui.GetValue(tool);
                            if (panel == null) return true;
                            var current = mode.Invoke(panel, null)?.ToString();
                            if (current == "Picker") return false;
                            if (current is "ActionSelection" or "Editing" or "EditingSingle")
                                Add((Entity)target.GetValue(panel));
                            return true;
                        };
                        break;
                    case Source.Gizmo:
                        var primary = Field(type, "m_SelectedEntity", typeof(Entity));
                        var selection = Field(type, "m_SelectedEntities", typeof(List<Entity>));
                        _read = tool =>
                        {
                            Add((Entity)primary.GetValue(tool));
                            Add((List<Entity>)selection.GetValue(tool));
                            return Targets.Count != 0;
                        };
                        break;
                    default: throw new ArgumentOutOfRangeException(nameof(source));
                }
            }
        }

        private static readonly Dictionary<Type, PreviewSelection> Previews = new();

        private static void BindPreview(Type type)
        {
            var source = PreviewSelection.Identify(type.Assembly.GetName().Name, type.FullName);
            if (source == PreviewSelection.Source.Unknown) return;
            try { Previews[type] = new PreviewSelection(type, source); }
            catch (Exception ex)
            {
                Previews[type] = null;
                Log.Warn($"[Preview] Skipping {type.Name}: {ex.GetBaseException().Message}");
            }
        }

        // A selected but stale entity still owns the gesture. Do not silently
        // replace it with an unrelated road under the pointer.
        internal static bool TryPreview(ToolBaseSystem tool, EntityManager em, ToolPreviewBatch preview)
        {
            if (tool == null || !Previews.TryGetValue(tool.GetType(), out var reader)) return false;
            if (reader == null || !tool.Enabled || tool.World != em.World || preview.Full) return true;
            try
            {
                if (!reader.Read(tool)) return false;
                foreach (var e in reader.Targets)
                {
                    if (preview.Full) break;
                    if (em.Exists(e) && !em.HasComponent<Game.Common.Deleted>(e) &&
                        !em.HasComponent<Temp>(e) && !em.HasComponent<Game.Tools.Hidden>(e))
                        preview.AddTarget(em, e, false);
                }
                return true;
            }
            catch (Exception ex)
            {
                Previews[tool.GetType()] = null;
                Log.Warn($"[Preview] Skipping {tool.GetType().Name}: {ex.GetBaseException().Message}");
                return true;
            }
            finally { reader.Targets.Clear(); }
        }

        // Match operation arguments, never the active tool's hover state. In
        // particular a tool can keep both a selection and the last raycast hit.
        internal static string MovementPrefix(MethodInfo method)
        {
            if (method.IsStatic || method.IsAbstract || method.IsSpecialName || method.ContainsGenericParameters)
                return null;
            var p = method.GetParameters();
            if (method.ReturnType == typeof(JobHandle) && p.Length >= 3 &&
                p[0].ParameterType == typeof(JobHandle) && p[1].ParameterType == typeof(NativeArray<Entity>) &&
                p[2].ParameterType == typeof(NativeArray<Transform>)) return nameof(BeforeJob);
            if (method.ReturnType != typeof(void) || p.Length != 2) return null;
            if (p[0].ParameterType == typeof(Entity) && p[1].ParameterType == typeof(Transform))
                return nameof(BeforeSingle);
            if (p[0].ParameterType == typeof(Entity[]) && p[1].ParameterType == typeof(Transform[]))
                return nameof(BeforeBatch);
            return null;
        }

        internal static void BindMovements(Assembly assembly, IToolHooks hooks, ICollection<string> capabilities)
        {
            foreach (Type type in AssemblyHelper.FindImplementationsInAssembly(assembly, typeof(ToolBaseSystem)))
            {
                BindPreview(type);
                foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public |
                             BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    string prefix = MovementPrefix(method);
                    if (prefix == null) continue;
                    hooks.Patch(method, prefix: new HarmonyMethod(typeof(ToolSelection), prefix));
                    capabilities.Add(MovementCapability(method, prefix));
                }
            }
        }

        // Metadata tokens are local to a build. Keep the callable signature
        // stable across rebuilds without weakening the inventory check.
        internal static string MovementCapability(MethodInfo method, string prefix)
        {
            static string Shape(Type type)
            {
                if (type.HasElementType)
                    return Shape(type.GetElementType()) + (type.IsByRef ? "&" : type.IsPointer ? "*" : "[" + type.GetArrayRank() + "]");
                string name = type.Assembly.GetName().Name + "/" +
                              (type.IsGenericType ? type.GetGenericTypeDefinition() : type).FullName;
                return type.IsGenericType ? name + "<" + string.Join(",", type.GetGenericArguments().Select(Shape)) + ">" : name;
            }
            string signature = string.Join("\n", new[] { Shape(method.DeclaringType), method.Name, prefix,
                Shape(method.ReturnType) }.Concat(method.GetParameters().Select(p => Shape(p.ParameterType))));
            using var sha = SHA256.Create();
            return "transform/v1/" + Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(signature)));
        }

        private static bool Recording(ToolBaseSystem tool) =>
            CityPatchGuard.ShouldSend() && NetworkInterface.Instance.LocalPlayer.CanEdit &&
            !ToolSyncState.RemoteFrame && ToolSyncState.RemotePreview == null &&
            ToolSyncState.PendingRemoteAction == null && ToolSyncState.PendingLocalAction == null &&
            tool.World == World.DefaultGameObjectInjectionWorld &&
            ReferenceEquals(tool.World.GetExistingSystemManaged<ToolSystem>()?.activeTool, tool);

        private static void BeforeSingle(ToolBaseSystem __instance, Entity __0, Transform __1)
        {
            if (Recording(__instance) && __0 != Entity.Null)
                TransformSync.Observe(__instance, new Dictionary<Entity, Transform> { [__0] = __1 });
        }

        private static void BeforeBatch(ToolBaseSystem __instance, Entity[] __0, Transform[] __1)
        {
            if (Recording(__instance) && __0 != null && __1 != null)
                TransformSync.Observe(__instance, Pair(__0, __1));
        }

        private static void BeforeJob(ToolBaseSystem __instance, JobHandle __0,
            NativeArray<Entity> __1, NativeArray<Transform> __2)
        {
            if (!Recording(__instance) || !__1.IsCreated || !__2.IsCreated ||
                __1.Length is < 1 or > DirectEdits.Limit || __1.Length != __2.Length) return;
            try
            {
                // A producer can still be filling the transform array. Read only
                // after its fence and keep no native handles beyond this call.
                __0.Complete();
                var targets = new Dictionary<Entity, Transform>(__1.Length);
                for (int i = 0; i < __1.Length; i++)
                {
                    if (__1[i] == Entity.Null || targets.ContainsKey(__1[i])) return;
                    targets.Add(__1[i], __2[i]);
                }
                TransformSync.Observe(__instance, targets);
            }
            catch (Exception ex)
            {
                if (ToolSyncState.Guard.ShouldWarn()) Log.Warn($"[ToolSync] Movement unavailable: {ex.Message}");
            }
        }

        internal static Dictionary<Entity, Transform> Pair(Entity[] entities, Transform[] poses)
        {
            if (entities.Length is < 1 or > DirectEdits.Limit || entities.Length != poses.Length) return null;
            var targets = new Dictionary<Entity, Transform>(entities.Length);
            for (int i = 0; i < entities.Length; i++)
            {
                if (entities[i] == Entity.Null || targets.ContainsKey(entities[i])) return null;
                targets.Add(entities[i], poses[i]);
            }
            return targets;
        }

        // A failed binding can hold the global ACK at 32 while the player is
        // looking at revision 61. Freeze the conflict boundary at capture only.
        // The outbox and replay path must never advance an existing request.
        private static bool CanCheck(ToolActionCommand cmd, ConstructionReceiver stream) =>
            stream.FailedRevision != 0 && !stream.HasGap && stream.ProcessedThrough == stream.ReceivedThrough &&
            (stream.ProcessedThrough > stream.FailedRevision || stream.FailureReason == ConstructionReceiver.IncompleteBindings) &&
            cmd.Revision == 0 && cmd.BaseRevision == stream.AppliedThrough && cmd.References?.Count > 0;

        internal static bool TryUsePanelRevision(ToolActionCommand cmd, ConstructionReceiver stream)
        {
            // ApplyPanelRemoval recomputes the district, park, upgrade or line
            // proof immediately before submitting the deletion.
            if (!CanCheck(cmd, stream) || !DistrictDeletePatch.Valid(cmd)) return false;
            cmd.BaseRevision = stream.ProcessedThrough;
            return true;
        }

        internal static bool TryUseSelectionRevision(ToolActionCommand cmd, ConstructionReceiver stream,
            Func<ulong, SelectionTarget> resolve)
        {
            if (!CanCheck(cmd, stream) || cmd.Removal != AreaRemoval.None ||
                ToolSyncState.Guard.GetRejection(cmd, true) != null) return false;

            var targets = new Dictionary<ulong, SelectionTarget>(cmd.References.Count);
            foreach (var r in cmd.References)
            {
                var target = resolve(r.NetId);
                if (target.Type == SelectionTarget.Kind.Missing) return false;
                if (target.Type == SelectionTarget.Kind.Object)
                {
                    if (string.IsNullOrWhiteSpace(target.Detail) || r.Witness != null ||
                        r.Detail != null && r.Detail != target.Detail) return false;
                }
                else if (r.Witness == null && string.IsNullOrWhiteSpace(r.Detail)) return false;
                targets.Add(r.NetId, target);
            }

            // An edge may be a split point, an attachment, or the selected
            // segment. The two junctions are implicit dependencies in all cases.
            bool Node(ulong id) => id != 0 && targets.TryGetValue(id, out var item) &&
                item.Type == SelectionTarget.Kind.Node;
            foreach (var t in targets.Values)
                if (t.Type == SelectionTarget.Kind.Edge && (t.Start == t.End || !Node(t.Start) || !Node(t.End)))
                    return false;

            const uint delete = (uint)CreationFlags.Delete;
            bool bulldozer = cmd.ToolName is "Bulldoze Tool" or "BulldozeTool";
            foreach (var d in cmd.Definitions)
            {
                if (!cmd.AwaitHost && (d.NetCourse != null || d.ObjectDef != null || d.Upgraded != null ||
                    d.RouteWaypoints != null || (d.Flags & delete) != 0)) return false;
                if (bulldozer && d.Flags != delete) return false;
                if ((d.Flags & delete) == 0 || targets[d.OriginalNetId].Type != SelectionTarget.Kind.Edge) continue;
                var edge = targets[d.OriginalNetId];
                if (!bulldozer || d.OwnerNetId != 0 || d.AttachedNetId != 0 || d.AttachedPrefab != null ||
                    d.Upgraded != null || d.AreaNodes != null || d.ObjectDef != null || d.OwnerDef != null ||
                    d.BrushDef != null || d.Zoning != null || d.RouteWaypoints != null || d.RouteColor != null)
                    return false;
                if (d.NetCourse != null && (d.NetCourse.Start.EntityNetId != edge.Start ||
                                             d.NetCourse.End.EntityNetId != edge.End)) return false;
            }

            // Commit the new evidence only when the entire batch was proven.
            foreach (var r in cmd.References)
                if (targets[r.NetId].Type == SelectionTarget.Kind.Object) r.Detail = targets[r.NetId].Detail;
            cmd.BaseRevision = stream.ProcessedThrough;
            return true;
        }
    }
}
