using System;
using System.Collections.Generic;
using CS2M.API;
using CS2M.API.Helpers;
using CS2M.API.Networking;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using Game.Common;
using Game.Net;
using Game.Objects;
using Unity.Entities;

namespace CS2M.Systems
{
    // One gesture becomes one journal entry. Only the local hook sees transient
    // selections and handles. The wire contains persistent targets only.
    internal static partial class TransformSync
    {
        private sealed class Gesture
        {
            internal WeakReference<object> Action;
            internal string Tool;
            internal int Frame;
            internal long Revision;
            internal readonly Dictionary<Entity, SerializedToolDefinition> Before = new();
            internal readonly Dictionary<ulong, EntityNetIdBinding> References = new();
        }

        private static Gesture _active;
        private static int _toolFrame;
        private static readonly Queue<(Gesture gesture, ToolActionCommand command)> Finished = new();

        // A gesture may be cancelled by changing tools without a final callback.
        // Do not block the remote queue indefinitely in that case.
        internal static bool Previewing => _active != null && _toolFrame - _active.Frame <= 1;

        internal static bool Continue(object action)
        {
            if (_active == null || !_active.Action.TryGetTarget(out var old) || !ReferenceEquals(action, old)) return false;
            _active.Frame = _toolFrame;
            return true;
        }

        internal static void Reset()
        {
            _active = null;
            Finished.Clear();
        }

        private static bool Live(EntityManager em, Entity entity) => entity != Entity.Null && em.Exists(entity) &&
            !em.HasComponent<Deleted>(entity) && !em.HasComponent<Game.Tools.Temp>(entity) &&
            em.HasComponent<Game.Prefabs.PrefabRef>(entity);

        private static ulong Id(NetworkEntityRegistrySystem registry, Entity entity) =>
            registry.TryGetNetId(entity, out ulong id) && registry.TryGetEntity(id, out var back) && back == entity
                ? id : 0;

        private static void Remember(Gesture gesture, NetworkEntityRegistrySystem registry, Entity entity)
        {
            if (!Live(registry.EntityManager, entity)) return;
            ulong id = Id(registry, entity);
            if (id == 0 || gesture.References.ContainsKey(id)) return;
            var em = registry.EntityManager;
            bool network = em.HasComponent<Edge>(entity) || em.HasComponent<Node>(entity);
            var witness = network ? RoadWitness.Capture(registry, entity) : null;
            gesture.References.Add(id, new EntityNetIdBinding
            {
                NetId = id, CanonicalKey = registry.GetCanonicalKey(entity), Witness = witness,
                Detail = witness == null ? registry.SelectionDetail(entity) : null
            });
        }

        internal static void Begin(object action, IEnumerable<Entity> entities, string tool)
        {
            _active = null;
            var network = NetworkInterface.Instance;
            var local = network.LocalPlayer;
            var registry = World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null) return;
            var gesture = new Gesture
            {
                Action = new WeakReference<object>(action),
                Tool = tool,
                Frame = _toolFrame,
                Revision = local.PlayerType == PlayerType.CLIENT ? local.Construction.AppliedThrough : network.Journal.Revision
            };
            var em = registry.EntityManager;
            var targets = new HashSet<Entity>();
            foreach (var e in entities)
            {
                if (!Live(em, e)) continue;
                targets.Add(e);
                if (em.HasComponent<Node>(e) && em.HasBuffer<ConnectedEdge>(e))
                {
                    var edges = em.GetBuffer<ConnectedEdge>(e, true);
                    for (int i = 0; i < edges.Length; i++) targets.Add(edges[i].m_Edge);
                }
                if (targets.Count > DirectEdits.Limit)
                {
                    Warn("Selection exceeds the multiplayer limit");
                    return;
                }
            }

            foreach (var e in targets)
            {
                var old = Read(registry, e);
                if (old == null) continue;
                gesture.Before.Add(e, old);
                Remember(gesture, registry, e);
                if (old.NetCourse != null)
                {
                    var edge = em.GetComponentData<Edge>(e);
                    Remember(gesture, registry, edge.m_Start);
                    Remember(gesture, registry, edge.m_End);
                }
                if (old.AttachedNetId != 0) Remember(gesture, registry, em.GetComponentData<Attached>(e).m_Parent);
            }
            _active = gesture;
        }

        internal static void Capture(object action)
        {
            var gesture = _active;
            _active = null;
            if (gesture == null || !gesture.Action.TryGetTarget(out var original) || !ReferenceEquals(action, original)) return;
            var registry = World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var changed = new List<SerializedToolDefinition>();
            var refs = new HashSet<ulong>();
            foreach (var pair in gesture.Before)
            {
                var old = pair.Value;
                var current = Read(registry, pair.Key);
                if (current == null || current.OriginalNetId != old.OriginalNetId || current.Move.Kind != old.Move.Kind)
                {
                    Warn("Selection changed during movement");
                    return;
                }
                if (Same(old, current)) continue;
                changed.Add(current);
                refs.Add(old.OriginalNetId);
                if (old.NetCourse != null)
                {
                    refs.Add(old.NetCourse.Start.EntityNetId);
                    refs.Add(old.NetCourse.End.EntityNetId);
                }
                if (old.AttachedNetId != 0) refs.Add(old.AttachedNetId);
            }
            if (changed.Count == 0) return;
            var cmd = ToolSyncState.LocalAction(gesture.Tool, changed, true);
            cmd.EditKind = DirectEditKind.Transform;
            cmd.BaseRevision = gesture.Revision;
            foreach (ulong id in refs)
                if (gesture.References.TryGetValue(id, out var reference)) cmd.References.Add(reference);

            // Move It still holds component lookups. Defer structural changes until PostTool.
            Finished.Enqueue((gesture, cmd));
        }

        internal static void Flush()
        {
            _toolFrame++;
            while (Finished.Count > 0)
            {
                var (gesture, cmd) = Finished.Dequeue();
                try
                {
                    var registry = World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
                    var local = NetworkInterface.Instance.LocalPlayer;
                    // Finish the preview on either peer, then use the same host
                    // queue as edits that were deferred before execution.
                    var restore = new List<SerializedToolDefinition>();
                    foreach (var d in cmd.Definitions)
                    {
                        if (!registry.TryGetEntity(d.OriginalNetId, out var e) ||
                            !gesture.Before.TryGetValue(e, out var old) || !Same(Read(registry, e), d))
                        {
                            Warn("Target changed before confirmation");
                            return;
                        }
                        restore.Add(old);
                    }
                    using (IgnoreHelper.Instance.Scope()) Write(registry, restore);
                    string error = DirectEdits.Submit(cmd);
                    if (error != null)
                    {
                        Warn(error);
                        continue;
                    }
                    Log.Info($"[ToolSync] {cmd.ToolName} {local.PlayerType} seq={cmd.ActionSeq}, targets={cmd.Definitions.Count}.");
                }
                catch (Exception ex)
                {
                    Warn(ex.GetBaseException().Message);
                }
            }
        }

        private static void Warn(string message)
        {
            Log.Warn($"[ToolSync] {message}.");
            if (ToolSyncState.Guard.ShouldWarn()) Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning, message);
        }

        private static bool Coordinate(float value) => Math.Abs(value) <= 100000f;
        private static bool Point(float x, float y, float z) => Coordinate(x) && Coordinate(y) && Coordinate(z);

        internal static string Validate(ToolActionCommand cmd)
        {
            var ids = new HashSet<ulong>();
            foreach (var d in cmd.Definitions)
            {
                var m = d.Move;
                if (m == null || d.Prefab != null || !Coordinate(m.ElevationX) || !Coordinate(m.ElevationY) ||
                    (m.ElevationFlags & ~15) != 0 || m.Kind != MovedKind.Object && d.AttachedNetId != 0)
                    return "Invalid movement data";
                ids.Add(d.OriginalNetId);
                if (d.AttachedNetId != 0) ids.Add(d.AttachedNetId);
                if (m.Kind == MovedKind.Edge)
                {
                    var c = d.NetCourse;
                    if (c == null || d.ObjectDef != null || d.AreaNodes != null ||
                        c.Start.EntityNetId == 0 || c.End.EntityNetId == 0 ||
                        c.Start.EntityNetId == c.End.EntityNetId || c.Start.EntityNetId == d.OriginalNetId ||
                        c.End.EntityNetId == d.OriginalNetId ||
                        !Point(c.Ax, c.Ay, c.Az) || !Point(c.Bx, c.By, c.Bz) ||
                        !Point(c.Cx, c.Cy, c.Cz) || !Point(c.Dx, c.Dy, c.Dz))
                        return "Invalid moved edge";
                    ids.Add(c.Start.EntityNetId);
                    ids.Add(c.End.EntityNetId);
                    continue;
                }
                var p = d.ObjectDef;
                if (m.Kind is not (MovedKind.Object or MovedKind.Node or MovedKind.Surface) ||
                    p == null || d.NetCourse != null || !Point(p.PosX, p.PosY, p.PosZ) ||
                    Math.Abs(p.RotX*p.RotX + p.RotY*p.RotY + p.RotZ*p.RotZ + p.RotW*p.RotW - 1f) > 0.01f)
                    return "Invalid moved object";
                if (m.Kind == MovedKind.Surface ? d.AreaNodes == null || d.AreaNodes.Count < 3 ||
                    d.AreaNodes.Count > 1024 || d.AreaNodes.Exists(n => !Point(n.X, n.Y, n.Z)) : d.AreaNodes != null)
                    return "Invalid moved surface";
            }
            foreach (var reference in cmd.References)
            {
                if (string.IsNullOrEmpty(reference.Detail) && reference.Witness == null)
                    return "Missing movement identity";
                ids.Remove(reference.NetId);
            }
            return ids.Count == 0 ? null : "Unbound movement";
        }
    }
}
