using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CS2M.Injections;
using CS2M.Networking;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Mods
{
    internal sealed class MarkingAdapter : IModDocument
    {
        internal const string Schema = "junctionmarkings.layout.v2";
        private readonly MarkingWorkspace _mod;
        private readonly Dictionary<string, byte[]> _known = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _drafts = new(StringComparer.Ordinal);
        private readonly HashSet<string> _unsupported = new(StringComparer.Ordinal);
        private int _session = -1;
        private bool _initialized, _writing;

        internal MarkingAdapter(MarkingWorkspace mod) => _mod = mod;

        private void Session()
        {
            if (_session == ToolSyncState.Session) return;
            _session = ToolSyncState.Session;
            _known.Clear();
            _drafts.Clear();
            _unsupported.Clear();
            _initialized = false;
        }

        // Include ordered network identities, directed curves, endpoints,
        // adjacent arms, prefabs and their positions. Never serialize Entity.
        internal static byte[] Geometry(IReadOnlyList<ulong> ids, int nodes, IReadOnlyList<RoadWitness> roads)
        {
            if (nodes < 0 || nodes > ids.Count || ids.Count is < 1 or > ModDocuments.MaxTargets ||
                roads.Count != ids.Count || ids.Distinct().Count() != ids.Count) throw new InvalidDataException();
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(nodes);
            writer.Write(ids.Count);
            for (int i = 0; i < ids.Count; i++)
            {
                var proof = roads[i];
                if (ids[i] == 0 || !RoadWitness.IsValid(proof)) throw new InvalidDataException("Unbound marking road");
                writer.Write(ids[i]);
                writer.Write(proof.Context);
                writer.Write(proof.Points.Length);
                foreach (float coordinate in proof.Points) writer.Write((int)Math.Round(coordinate * 100.0));
            }
            writer.Flush();
            return ModDocuments.Hash(stream.ToArray());
        }

        private static MarkingDocument Describe(World world, string key, Entity[] targets, int nodes)
        {
            if (targets.Length is < 1 or > ModDocuments.MaxTargets) throw new InvalidDataException("Invalid road count");
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var em = world.EntityManager;
            var doc = new MarkingDocument { Key = key, NodeCount = nodes };
            var proofs = new RoadWitness[targets.Length];
            for (int i = 0; i < targets.Length; i++)
            {
                var e = targets[i];
                if (registry == null || !em.Exists(e) || em.HasComponent<Game.Tools.Temp>(e) ||
                    em.HasComponent<Game.Common.Deleted>(e) || !registry.TryGetNetId(e, out ulong id) ||
                    !registry.TryGetEntity(id, out var bound) || bound != e ||
                    (i < nodes ? !em.HasComponent<Game.Net.Node>(e) :
                        !em.HasComponent<Game.Net.Edge>(e) || !em.HasComponent<Game.Net.Curve>(e) ||
                        !em.HasComponent<Game.Net.Road>(e) || !em.HasComponent<Game.Net.EdgeGeometry>(e)))
                    throw new InvalidDataException("Invalid marking target");
                doc.Targets.Add(id);
                proofs[i] = registry.CaptureRoadWitness(e, layout: true);
            }
            doc.Geometry = Geometry(doc.Targets, nodes, proofs);
            return doc;
        }

        private static Entity[] Resolve(World world, MarkingDocument doc)
        {
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var entities = new Entity[doc.Targets.Count];
            for (int i = 0; i < entities.Length; i++)
                if (registry == null || !registry.TryGetEntity(doc.Targets[i], out entities[i]))
                    throw new InvalidDataException("Missing marking target");
            return entities;
        }

        private byte[] Capture(World world, string key, object entry)
        {
            if (entry == null) return Array.Empty<byte>();
            var ws = _mod.Workspace(entry);
            if (ws == null || _mod.Key(ws) != key) throw new InvalidDataException("Changed marking key");
            var layout = _mod.Capture(ws);
            if (layout.Empty) return Array.Empty<byte>();
            var targets = _mod.Targets(entry, out int nodes);
            var doc = Describe(world, key, targets, nodes);
            doc.Layout = layout;
            return MarkingFormat.Encode(doc);
        }

        private void Remember(string key, byte[] value)
        {
            if (value.Length != 0) _known[key] = value;
            else _known.Remove(key);
            _unsupported.Remove(key);
        }

        private byte[] Original(string key) => _known.TryGetValue(key, out var original) ? original : Array.Empty<byte>();

        public IEnumerable<string> Keys()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            Session();
            var system = _mod.SystemFor(world);
            foreach (DictionaryEntry pair in _mod.Entries(system))
            {
                var key = (string)pair.Key;
                try
                {
                    var value = _drafts.ContainsKey(key) ? Original(key) : Capture(world, key, pair.Value);
                    if (value.Length != 0 && !CanApply(key, value, Array.Empty<byte>(), Array.Empty<Entity>(), true))
                        throw new InvalidDataException("Workspace no longer matches the road");
                    Remember(key, value);
                }
                catch (Exception ex)
                {
                    if (_unsupported.Add(key))
                        Log.Warn($"[Markings] Skipping unsupported workspace: {ex.GetBaseException().Message}");
                    continue;
                }
                if (_known.ContainsKey(key)) yield return key;
            }
            _initialized = true;
        }

        public byte[] Read(string key)
        {
            var world = World.DefaultGameObjectInjectionWorld;
            Session();
            // While the local tool is dragging, only its last committed
            // revision may be compared, sent to joining peers or overwritten.
            if (_drafts.ContainsKey(key)) return Original(key);
            return Capture(world, key, _mod.Entries(_mod.SystemFor(world))[key]);
        }

        public bool IsValid(string key, byte[] value)
        {
            if (value == null || !MarkingDocument.ValidKey(key)) return false;
            if (value.Length == 0) return true;
            try { return MarkingFormat.Decode(key, value) != null; }
            catch (Exception) { return false; }
        }

        public bool CanApply(string key, byte[] before, byte[] after, Entity[] targets, bool snapshot)
        {
            var world = World.DefaultGameObjectInjectionWorld;
            bool Reject(string reason)
            {
                if (snapshot) Log.Warn($"[Markings] Cannot restore {key}: {reason}");
                return false;
            }
            try
            {
                var image = after.Length != 0 ? after : before;
                var doc = MarkingFormat.Decode(key, image);
                var actual = Resolve(world, doc);
                if (!snapshot && !actual.SequenceEqual(targets)) return false;
                var binding = Describe(world, key, actual, doc.NodeCount);
                bool Same(MarkingDocument other) => binding.NodeCount == other.NodeCount &&
                    binding.Targets.SequenceEqual(other.Targets) && binding.Geometry.SequenceEqual(other.Geometry);
                if (!Same(doc) || before.Length != 0 && after.Length != 0 &&
                    !Same(MarkingFormat.Decode(key, before)))
                    return Reject($"road binding changed on {string.Join(",", doc.Targets)} " +
                        $"({Convert.ToBase64String(doc.Geometry)} vs {Convert.ToBase64String(binding.Geometry)})");
                var entry = _mod.Entries(_mod.SystemFor(world))[key];
                if (entry != null && (!_mod.Targets(entry, out int n).SequenceEqual(actual) || n != doc.NodeCount ||
                    _mod.Key(_mod.Workspace(entry)) != key)) return Reject("target already has a different layout");
                return _mod.CanRender(world.EntityManager, actual, doc, image, out string error) || Reject(error);
            }
            catch (Exception ex) { return Reject(ex.GetBaseException().Message); }
        }

        public void Write(string key, byte[] value, Entity[] targets, bool snapshot)
        {
            var world = World.DefaultGameObjectInjectionWorld;
            Session();
            if (_drafts.Remove(key)) Log.Warn("[Markings] Host changed the junction during a local edit.");
            var system = _mod.SystemFor(world);
            _writing = true;
            try
            {
                if (value.Length == 0) _mod.Remove.Invoke(system, new object[] { key });
                else
                {
                    var doc = MarkingFormat.Decode(key, value);
                    var entities = Resolve(world, doc);
                    var entry = _mod.Entries(system)[key] ?? _mod.Create(system, entities, doc.NodeCount);
                    if (entry == null || !_mod.Targets(entry, out int n).SequenceEqual(entities) || n != doc.NodeCount ||
                        _mod.Key(_mod.Workspace(entry)) != key) throw new InvalidDataException("Wrong marking workspace");
                    _mod.Apply(_mod.Workspace(entry), doc.Layout);
                    _mod.Dirty.Invoke(system, new object[] { key });
                }
                Remember(key, value);
            }
            finally { _writing = false; }
        }

        // JunctionMarkings calls MarkDirty after editing. Keep its temporary
        // preview local, coalesce pointer motion, then restore the committed
        // workspace before entering the ordinary host-authoritative journal.
        internal void Changed(string key)
        {
            if (_writing || ModDocuments.Applying || string.IsNullOrEmpty(key)) return;
            Session();
            if (_initialized && !_unsupported.Contains(key))
                _drafts[key] = NetworkInterface.Instance.LocalPlayer.NowMs;
        }

        internal bool RemoveLocal(ComponentSystemBase system, string key)
        {
            if (_writing || ModDocuments.Applying || string.IsNullOrEmpty(key)) return true;
            Session();
            if (!_initialized || _unsupported.Contains(key)) return true;
            if (!_known.ContainsKey(key))
            {
                _drafts.Remove(key);
                return true;
            }
            // The native renderer also prunes entries when their road has
            // been demolished. The road action already travels separately.
            var entry = _mod.Entries(system)[key];
            var em = system.EntityManager;
            if (entry == null || _mod.Targets(entry, out _).Any(e => !em.Exists(e) ||
                em.HasComponent<Game.Common.Deleted>(e)))
            {
                _drafts.Remove(key);
                _known.Remove(key);
                return true;
            }
            if (Busy)
            {
                Log.Warn("[Markings] Waiting for a prior edit. Try removal again after confirmation.");
                return false;
            }
            Finish(system, key, true);
            return false;
        }

        private static bool Busy => !ToolSyncState.CanCompareWorld || ToolSyncState.RemoteFrame ||
            ToolSyncState.Outbox.Count != 0 || ToolSyncState.PendingLocalAction != null;

        internal void Update(ComponentSystemBase system)
        {
            Session();
            if (!_initialized)
            {
                foreach (var _ in Keys()) { }
                return;
            }
            if (_drafts.Count == 0 || Busy) return;
            long now = NetworkInterface.Instance.LocalPlayer.NowMs;
            foreach (var pair in _drafts)
                if (now - pair.Value >= 120)
                {
                    Finish(system, pair.Key, false);
                    break;
                }
        }

        private void Finish(ComponentSystemBase system, string key, bool remove)
        {
            bool dirty = _drafts.Remove(key);
            var before = Original(key);
            var entry = _mod.Entries(system)[key];
            if (entry == null) return;
            var world = system.World;
            var targets = _mod.Targets(entry, out int nodes);
            var saved = before.Length == 0 ? null : MarkingFormat.Decode(key, before);
            bool restore = dirty && saved == null;
            byte[] desired;
            try
            {
                if (saved != null)
                {
                    var current = Describe(world, key, targets, nodes);
                    if (saved.NodeCount != nodes || !saved.Targets.SequenceEqual(current.Targets))
                    {
                        // A different junction now owns the same spatial key.
                        // Never put the old markings on that junction.
                        _unsupported.Add(key);
                        Log.Warn("[Markings] Junction replaced during the edit.");
                        return;
                    }
                    if (!saved.Geometry.SequenceEqual(current.Geometry))
                    {
                        // Restore the committed design only if it can still
                        // be reproduced on the moved road. Do not send it.
                        current.Layout = saved.Layout;
                        var revised = MarkingFormat.Encode(current);
                        if (_mod.CanRender(world.EntityManager, targets, current, revised))
                        {
                            restore = dirty;
                            Remember(key, revised);
                        }
                        else _unsupported.Add(key);
                        Log.Warn("[Markings] Road moved during the edit. The change was cancelled.");
                        return;
                    }
                    restore = dirty;
                }
                desired = remove ? Array.Empty<byte>() : Capture(world, key, entry);
            }
            finally
            {
                if (restore)
                {
                    // Keep the selected entry alive even for its first edit.
                    _writing = true;
                    try
                    {
                        _mod.Apply(_mod.Workspace(entry), saved?.Layout ?? new MarkingDocument.Design());
                        _mod.Dirty.Invoke(system, new object[] { key });
                    }
                    finally { _writing = false; }
                }
            }
            if (before.SequenceEqual(desired)) return;
            if (!Read(key).SequenceEqual(before) || !NetworkInterface.Instance.LocalPlayer.CanEdit ||
                !ModDocuments.TrySubmit(Schema, key, desired, targets))
                Log.Warn("[Markings] Marking edit rejected. Check the road and try again.");
        }
    }
}
