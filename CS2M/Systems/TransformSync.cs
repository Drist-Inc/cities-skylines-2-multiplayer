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
            internal TerrainSweep Sweep;
            internal readonly HashSet<Entity> Roads = new();
            internal NetworkPreview Draft;
            internal Dictionary<Entity, Transform> Expected;
            internal readonly Dictionary<Entity, SerializedToolDefinition> Before = new();
            internal readonly Dictionary<ulong, EntityNetIdBinding> References = new();
        }

        private static Gesture _active;
        private static int _toolFrame;
        private static readonly Queue<(Gesture gesture, ToolActionCommand command)> Finished = new();
        private static readonly Queue<(int session, TerrainSweep sweep, HashSet<Entity> roads)> TerrainUpdates = new();

        // A gesture may be cancelled by changing tools without a final callback.
        // Do not block the remote queue indefinitely in that case.
        internal static bool Previewing => _active != null && _toolFrame - _active.Frame <= 1;
        internal static bool DrawingNetwork => Previewing && _active.Draft != null;

        internal static bool InNetworkFrame(object action) =>
            _active?.Draft?.Open == true && _active.Action.TryGetTarget(out var source) && ReferenceEquals(source, action);

        internal static bool Drafting(Entity item) => _active?.Draft?.Open == true &&
            (_active.Roads.Contains(item) || _active.Before.ContainsKey(item));

        internal static void BeginNetworkFrame(object action)
        {
            var g = _active;
            if (g == null || !g.Action.TryGetTarget(out var source) || !ReferenceEquals(source, action)) return;
            if (g.Draft == null && NetworkPreview.Eligible(g.Before.Values))
                g.Draft = new NetworkPreview(World.DefaultGameObjectInjectionWorld.EntityManager, g.Before.Keys);
            g.Draft?.Enter();
        }

        internal static void EndNetworkFrame(object action)
        {
            if (InNetworkFrame(action)) _active.Draft.Leave();
        }

        // The tool changes live entities during a drag. Render the current
        // poses after its jobs have run, without collecting a journal entry.
        internal static void Preview(EntityManager manager, ToolPreviewBatch preview)
        {
            var gesture = _active;
            if (!Previewing || !gesture.Action.TryGetTarget(out _)) return;
            foreach (var pair in gesture.Before)
            {
                if (preview.Full) break;
                var entity = pair.Key;
                if (!Live(manager, entity)) continue;
                var original = pair.Value;
                if (original.Move.Kind == MovedKind.Edge)
                {
                    if (!manager.HasComponent<Curve>(entity)) continue;
                    var curve = manager.GetComponentData<Curve>(entity);
                    if (gesture.Draft != null) curve = gesture.Draft.Curves[entity];
#if CS2M_TEST_FAULTS
                    CS2M.Helpers.TestPipeServer.ApplyTestDrag(entity, ref curve);
#endif
                    if (CurveChanged(Bezier(original.NetCourse), curve.m_Bezier))
                        preview.MovingCurve(manager, entity, curve.m_Bezier);
                }
                else if (original.Move.Kind == MovedKind.Node && gesture.Draft != null)
                    preview.Point(gesture.Draft.Nodes[entity].m_Position, 4f, false);
                else if (original.Move.Kind == MovedKind.Object)
                {
                    if (!manager.HasComponent<Transform>(entity)) continue;
                    var pose = gesture.Expected != null && gesture.Expected.TryGetValue(entity, out var expected)
                        ? expected : manager.GetComponentData<Transform>(entity);
                    if (!pose.m_Position.Equals(Position(original.ObjectDef)) ||
                        !pose.m_Rotation.value.Equals(Rotation(original.ObjectDef).value))
                        preview.MovingObject(manager, entity, pose);
                }
                else preview.AddTarget(manager, entity, false);
            }
        }

        internal static bool CurveChanged(Colossal.Mathematics.Bezier4x3 a, Colossal.Mathematics.Bezier4x3 b) =>
            !a.a.Equals(b.a) || !a.b.Equals(b.b) || !a.c.Equals(b.c) || !a.d.Equals(b.d);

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
            TerrainUpdates.Clear();
        }

        // Only a call that supplies both identities and final poses starts a
        // gesture. Idle input cannot reserve the remote queue. A keyboard edit
        // and a drag use the same path and settle on the first quiet PostTool.
        internal static void Observe(object tool, Dictionary<Entity, Transform> targets)
        {
            if (targets == null || targets.Count == 0) return;
            try
            {
                if (_active?.Expected != null)
                {
                    if (!_active.Action.TryGetTarget(out var previous) || !ReferenceEquals(previous, tool))
                        FinishObserved();
                    else
                    {
                        bool extend = false;
                        foreach (var target in targets.Keys)
                            if (!_active.Before.ContainsKey(target)) { extend = true; break; }
                        if (extend)
                        {
                            var registry = World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
                            if (!AddTargets(_active, registry, targets.Keys, true)) return;
                        }
                        if (UpdateExpected(_active.Expected, targets)) _active.Frame = _toolFrame;
                        return;
                    }
                }
                if (Previewing) return;
                Begin(tool, targets.Keys, "Transform", includeChildren: true);
                if (_active == null) return;
                foreach (var e in targets.Keys)
                    if (!_active.Before.ContainsKey(e)) { _active = null; return; }
                _active.Expected = targets;
            }
            catch (Exception ex) { Warn(ex.GetBaseException().Message); }
        }

        internal static bool UpdateExpected(Dictionary<Entity, Transform> expected,
            Dictionary<Entity, Transform> next)
        {
            bool changed = false;
            foreach (var pair in next)
            {
                if (expected.TryGetValue(pair.Key, out var previous) &&
                    previous.m_Position.Equals(pair.Value.m_Position) &&
                    previous.m_Rotation.value.Equals(pair.Value.m_Rotation.value)) continue;
                expected[pair.Key] = pair.Value;
                changed = true;
            }
            return changed;
        }

        private static void FinishObserved()
        {
            var gesture = _active;
            _active = null;
            if (gesture?.Expected == null) return;
            try { Finish(gesture); }
            catch (Exception ex) { Warn(ex.GetBaseException().Message); }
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
            var witness = network ? registry.CaptureRoadWitness(entity, movement: true) : null;
            gesture.References.Add(id, new EntityNetIdBinding
            {
                NetId = id, CanonicalKey = registry.GetCanonicalKey(entity), Witness = witness,
                Detail = network ? null : registry.SelectionDetail(entity)
            });
        }

        // Freeze the conflict boundary before the first preview write. A prior
        // failed replay still holds the ACK. The host checks every fresh proof.
        internal static long CaptureRevision(ConstructionReceiver stream) =>
            stream.FailedRevision != 0 && stream.CanCompare(stream.ProcessedThrough)
                ? stream.ProcessedThrough : stream.AppliedThrough;

        // Only a committed host action carries the absolute replacement pose.
        // Endpoints and other dependencies outside its write set stay strict.
        internal static bool MatchesRoad(ToolActionCommand cmd, EntityNetIdBinding reference, string actualKey,
            RoadWitness actual, bool clientReplay, out RoadWitness.Difference difference)
        {
            difference = RoadWitness.Compare(reference.Witness, actual);
            if (difference is RoadWitness.Difference.Invalid or RoadWitness.Difference.Context) return false;
            if (difference == RoadWitness.Difference.None)
                return ToolBindingMatcher.Equivalent(reference.CanonicalKey, actualKey);
            // The canonical key also contains position and direction. The movement
            // digest independently proves the binding, prefab and topology.
            return !string.IsNullOrWhiteSpace(actualKey) && !string.IsNullOrWhiteSpace(reference.CanonicalKey) &&
                clientReplay && cmd.Revision > 0 &&
                cmd.AwaitHost && cmd.EditKind == DirectEditKind.Transform &&
                cmd.Definitions.Exists(d => d.OriginalNetId == reference.NetId &&
                    d.Move?.Kind is MovedKind.Edge or MovedKind.Node);
        }

        internal static void Begin(object action, IEnumerable<Entity> entities, string tool, bool includeChildren = false)
        {
            if (_active?.Expected != null) FinishObserved();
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
                Revision = local.PlayerType == PlayerType.CLIENT ? CaptureRevision(local.Construction) : network.Journal.Revision
            };
            if (AddTargets(gesture, registry, entities, includeChildren)) _active = gesture;
        }

        private static bool AddTargets(Gesture gesture, NetworkEntityRegistrySystem registry,
            IEnumerable<Entity> entities, bool includeChildren)
        {
            var em = registry.EntityManager;
            var targets = new HashSet<Entity>();
            var pending = new Queue<Entity>(entities);
            while (pending.Count != 0)
            {
                var e = pending.Dequeue();
                if (gesture.Before.ContainsKey(e) || !Live(em, e) || !targets.Add(e)) continue;
                if (includeChildren)
                {
                    if (em.HasBuffer<SubObject>(e))
                        foreach (var item in em.GetBuffer<SubObject>(e, true)) pending.Enqueue(item.m_SubObject);
                    if (em.HasBuffer<SubNet>(e))
                        foreach (var item in em.GetBuffer<SubNet>(e, true)) pending.Enqueue(item.m_SubNet);
                    if (em.HasBuffer<Game.Areas.SubArea>(e))
                        foreach (var item in em.GetBuffer<Game.Areas.SubArea>(e, true)) pending.Enqueue(item.m_Area);
                    if (em.HasBuffer<Game.Buildings.InstalledUpgrade>(e))
                        foreach (var item in em.GetBuffer<Game.Buildings.InstalledUpgrade>(e, true)) pending.Enqueue(item.m_Upgrade);
                }
                if (em.HasComponent<Node>(e) && em.HasBuffer<ConnectedEdge>(e))
                {
                    var edges = em.GetBuffer<ConnectedEdge>(e, true);
                    for (int i = 0; i < edges.Length; i++) targets.Add(edges[i].m_Edge);
                }
                if (gesture.Before.Count + targets.Count > DirectEdits.Limit || pending.Count > DirectEdits.Limit)
                {
                    Warn("Selection exceeds the multiplayer limit");
                    return false;
                }
            }

            foreach (var e in targets)
            {
                if (gesture.Before.ContainsKey(e)) continue;
                var old = Read(registry, e);
                if (old == null) continue;
                gesture.Before.Add(e, old);
                Remember(gesture, registry, e);
                if (old.NetCourse != null)
                {
                    var edge = em.GetComponentData<Edge>(e);
                    Remember(gesture, registry, edge.m_Start);
                    Remember(gesture, registry, edge.m_End);
                    gesture.Roads.Add(e);
                    MarkIncidentEdges(em, edge.m_Start, gesture.Roads);
                    MarkIncidentEdges(em, edge.m_End, gesture.Roads);
                }
                else if (old.Move.Kind == MovedKind.Node) gesture.Roads.Add(e);
                if (old.AttachedNetId != 0) Remember(gesture, registry, em.GetComponentData<Attached>(e).m_Parent);
            }
            foreach (var road in gesture.Roads) gesture.Sweep.IncludeGeometry(em, road);
            return true;
        }

        internal static bool Capture(object action)
        {
            var gesture = _active;
            if (gesture == null || !gesture.Action.TryGetTarget(out var original) || !ReferenceEquals(action, original)) return false;
            _active = null;
            // Read the tool's final values without publishing them to simulation.
            gesture.Draft?.Enter();
            try { Finish(gesture); }
            finally { gesture.Draft?.Leave(); }
            return gesture.Draft != null;
        }

        private static void Finish(Gesture gesture)
        {
            var registry = World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (!TryCollect(gesture.Before, e => Read(registry, e), out var changed, out var refs, gesture.Expected))
            {
                if (gesture.Draft == null) gesture.Sweep.Refresh(registry.World);
                Warn("Selection changed during movement");
                return;
            }
            if (changed.Count == 0)
            {
                // Returning to the original pose can still leave preview heights.
                if (gesture.Draft == null) gesture.Sweep.Refresh(registry.World);
                return;
            }
            var cmd = ToolSyncState.LocalAction(gesture.Tool, changed, true);
            cmd.EditKind = DirectEditKind.Transform;
            cmd.BaseRevision = gesture.Revision;
            foreach (ulong id in refs)
                if (gesture.References.TryGetValue(id, out var reference)) cmd.References.Add(reference);

            // The tool may still hold component lookups until PostTool.
            Finished.Enqueue((gesture, cmd));
        }

        internal static bool TryCollect(Dictionary<Entity, SerializedToolDefinition> before,
            Func<Entity, SerializedToolDefinition> read, out List<SerializedToolDefinition> changed,
            out HashSet<ulong> refs, IReadOnlyDictionary<Entity, Transform> expected = null)
        {
            changed = new();
            refs = new();
            int matched = 0;
            bool movedRoot = false;
            foreach (var pair in before)
            {
                var old = pair.Value;
                var current = read(pair.Key);
                if (current == null || current.OriginalNetId != old.OriginalNetId || current.Move.Kind != old.Move.Kind ||
                    current.NetCourse?.Start.EntityNetId != old.NetCourse?.Start.EntityNetId ||
                    current.NetCourse?.End.EntityNetId != old.NetCourse?.End.EntityNetId ||
                    current.AreaNodes?.Count != old.AreaNodes?.Count ||
                    current.AttachedNetId != 0 && current.AttachedNetId != old.AttachedNetId) return false;
                bool unchanged = Same(old, current);
                if (expected != null && expected.TryGetValue(pair.Key, out var pose))
                {
                    if (current.ObjectDef == null || !Position(current.ObjectDef).Equals(pose.m_Position) ||
                        !Rotation(current.ObjectDef).value.Equals(pose.m_Rotation.value)) return false;
                    matched++;
                    movedRoot |= !unchanged;
                }
                if (unchanged) continue;
                current.Move.PreviousAttachedNetId = current.AttachedNetId == 0 ? old.AttachedNetId : 0;
                if (!MatchesAttachment(current, old.AttachedNetId)) return false;
                changed.Add(current);
                refs.Add(old.OriginalNetId);
                if (old.NetCourse != null)
                {
                    refs.Add(old.NetCourse.Start.EntityNetId);
                    refs.Add(old.NetCourse.End.EntityNetId);
                }
                if (old.AttachedNetId != 0) refs.Add(old.AttachedNetId);
            }
            // A no-op on a root cannot authorize unrelated changes on its children.
            return expected == null || matched == expected.Count && (changed.Count == 0 || movedRoot);
        }

        internal static void Flush()
        {
            // An exception in a patched tool can skip its postfix. Discard
            // the unfinished preview before the modification systems run.
            if (_active?.Draft?.Open == true)
            {
                _active.Draft.Leave();
                _active = null;
            }
            // GeometrySystem finishes the new road cuts after PostTool. On the
            // next pass redraw the complete footprint against those final cuts,
            // without issuing another network edit or marking the roads dirty.
            while (TerrainUpdates.Count != 0)
            {
                var (session, sweep, roads) = TerrainUpdates.Dequeue();
                var world = World.DefaultGameObjectInjectionWorld;
                if (session != ToolSyncState.Session || world == null || !world.IsCreated) continue;
                var em = world.EntityManager;
                foreach (var road in roads) sweep.IncludeGeometry(em, road);
                sweep.Refresh(world);
            }
            if (_active?.Expected != null && _active.Frame != _toolFrame) FinishObserved();
            if (Previewing && _active.Expected == null && _active.Draft == null)
            {
                var em = World.DefaultGameObjectInjectionWorld.EntityManager;
                foreach (var road in _active.Roads) _active.Sweep.IncludeGeometry(em, road);
                foreach (var pair in _active.Before)
                    if (pair.Value.NetCourse != null && em.HasComponent<Curve>(pair.Key))
                        _active.Sweep.Include(em.GetComponentData<Curve>(pair.Key).m_Bezier);
            }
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
                            !gesture.Before.TryGetValue(e, out var old) ||
                            !Same(Read(registry, e), gesture.Draft == null ? d : old))
                        {
                            Warn("Target changed before confirmation");
                            return;
                        }
                        restore.Add(old);
                    }
                    if (gesture.Draft == null)
                        using (IgnoreHelper.Instance.Scope()) Write(registry, restore, gesture.Sweep);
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
                    (m.ElevationFlags & ~15) != 0)
                    return "Invalid movement data";
                ulong parent = m.PreviousAttachedNetId != 0 ? m.PreviousAttachedNetId : d.AttachedNetId;
                if (!MatchesAttachment(d, parent)) return "Invalid movement attachment";
                ids.Add(d.OriginalNetId);
                if (parent != 0) ids.Add(parent);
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
                if (!ids.Remove(reference.NetId)) return "Unexpected movement dependency";
            }
            return ids.Count == 0 ? null : "Unbound movement";
        }
    }
}
