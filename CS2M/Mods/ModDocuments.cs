using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using CS2M.Commands.Data.Tools;
using CS2M.Injections;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Mods
{
    /// <summary>
    /// A named, versioned collection of city records. An empty value means absence.
    /// Keys enumerates only shared city records that need to travel outside the save.
    /// Never expose local files, preferences, runtime entity indices or executable data.
    /// Read must be deterministic and Write synchronous and reversible. CanApply checks
    /// ownership and topology, including when restoring records without live targets.
    /// </summary>
    public interface IModDocument
    {
        IEnumerable<string> Keys();
        byte[] Read(string key);
        bool IsValid(string key, byte[] value);
        bool CanApply(string key, byte[] before, byte[] after, Entity[] targets, bool snapshot);
        void Write(string key, byte[] value, Entity[] targets, bool snapshot);
    }

    public sealed class DocumentChange
    {
        public string Key { get; set; }
        public byte[] BeforeHash { get; set; }
        public byte[] After { get; set; }
    }

    // One edit is one compare-and-set. The ordinary construction journal orders
    // it with roads, demolitions and zoning, including the originating client.
    public static class ModDocuments
    {
        internal const int MaxBytes = 256 * 1024;
        internal const int MaxTargets = 128;
        private static readonly Dictionary<string, IModDocument> Handlers = new(StringComparer.Ordinal);
        internal static IEnumerable<string> RequiredSchemas => Handlers.Keys.OrderBy(s => s, StringComparer.Ordinal);
        internal static void Clear() => Handlers.Clear();
        internal static bool IsRegistered(string schema) => schema != null && Handlers.ContainsKey(schema);
        public static bool Applying => ModChanges.Applying;

        public static bool Register(string schema, IModDocument adapter)
        {
            if (!ModChanges.ValidKey(schema) || adapter == null || IsRegistered(schema)) return false;
            Handlers.Add(schema, adapter);
            return true;
        }

        internal static IModDocument Adapter(string schema) =>
            ModChanges.ValidKey(schema) && Handlers.TryGetValue(schema, out var adapter) ? adapter : null;

        internal static bool Valid(IModDocument adapter, string key, byte[] value) =>
            adapter != null && key?.Length is > 0 and <= 256 && !string.IsNullOrWhiteSpace(key) &&
            !key.Any(c => char.IsControl(c) || char.IsSurrogate(c)) &&
            value?.Length <= MaxBytes && adapter.IsValid(key, value);

        internal static byte[] Hash(byte[] value)
        {
            using var sha = SHA256.Create();
            return sha.ComputeHash(value);
        }

        private static bool NetworkTarget(NetworkEntityRegistrySystem registry, Entity entity)
        {
            var em = registry.EntityManager;
            return entity != Entity.Null && em.Exists(entity) && !em.HasComponent<Game.Tools.Temp>(entity) &&
                !em.HasComponent<Game.Common.Deleted>(entity) &&
                (em.HasComponent<Game.Net.Node>(entity) || em.HasComponent<Game.Net.Edge>(entity));
        }

        /// <summary>Call on the game thread before committing a local edit. Preserve target order.</summary>
        public static bool TrySubmit(string schema, string key, byte[] desired, IReadOnlyList<Entity> targets)
        {
            if (Applying || targets == null || targets.Count > MaxTargets || !CityPatchGuard.ShouldSend()) return false;
            try
            {
                var world = World.DefaultGameObjectInjectionWorld;
                var registry = world?.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
                var adapter = Adapter(schema);
                if (registry == null || !Valid(adapter, key, desired)) return false;
                var before = adapter.Read(key);
                if (!Valid(adapter, key, before)) return false;
                if (before.SequenceEqual(desired)) return true;

                var proofs = new List<EntityNetIdBinding>(targets.Count);
                var seen = new HashSet<ulong>();
                foreach (var target in targets)
                {
                    if (!NetworkTarget(registry, target) || !registry.TryGetNetId(target, out ulong id) ||
                        !seen.Add(id) || !registry.TryGetEntity(id, out var other) || other != target) return false;
                    proofs.Add(new EntityNetIdBinding
                    {
                        NetId = id, CanonicalKey = registry.GetCanonicalKey(target),
                        Witness = RoadWitness.Capture(registry, target)
                    });
                }
                if (!adapter.CanApply(key, before, desired, targets.ToArray(), false)) return false;
                var change = new DocumentChange { Key = key, BeforeHash = Hash(before), After = desired.ToArray() };
                var cmd = ToolSyncState.LocalAction(schema, new() { new() { Document = change } }, awaitHost: true);
                cmd.EditKind = DirectEditKind.Document;
                cmd.References = proofs;
                return DirectEdits.Submit(cmd) == null;
            }
            catch (Exception ex)
            {
                Log.Warn($"[ModDocuments] Cannot queue {schema}: {ex.GetBaseException().Message}");
                return false;
            }
        }

        internal static string Validate(ToolActionCommand cmd)
        {
            if (cmd.Definitions.Count != 1 || cmd.References.Count > MaxTargets ||
                cmd.Definitions[0] is not { Document: { } change, Prefab: null, ObjectDef: null, RandomSeed: 0 } ||
                change.BeforeHash?.Length != 32 ||
                cmd.References.Exists(p => p.Detail != null || !RoadWitness.IsValid(p.Witness)))
                return "Invalid document or target";
            try
            {
                if (Valid(Adapter(cmd.ToolName), change.Key, change.After) &&
                    !Hash(change.After).SequenceEqual(change.BeforeHash)) return null;
            }
            catch (Exception) { }
            return "Invalid document content";
        }

        internal static string Apply(ToolActionCommand cmd, NetworkEntityRegistrySystem registry)
        {
            var targets = new Entity[cmd.References.Count];
            for (int i = 0; i < targets.Length; i++)
            {
                ulong id = cmd.References[i].NetId;
                if (!registry.TryGetEntity(id, out targets[i]) || !NetworkTarget(registry, targets[i]) ||
                    !registry.TryGetNetId(targets[i], out ulong reverse) || reverse != id)
                    return $"Missing document target #{id}";
            }
            return Commit(new[] { (cmd.ToolName, cmd.Definitions[0].Document) }, targets, false);
        }

        // Snapshot writes are preflighted as a unit. Even a handler throwing after
        // a partial mutation must restore its previous record before play resumes.
        internal static string Commit(IReadOnlyList<(string Schema, DocumentChange Change)> edits,
            Entity[] targets, bool snapshot)
        {
            if (Applying) return "Recursive document write";
            var writes = new List<(IModDocument Adapter, string Key, byte[] Before, byte[] After)>();
            foreach (var (schema, edit) in edits)
            {
                var adapter = Adapter(schema);
                if (!Valid(adapter, edit.Key, edit.After)) return "Invalid document content";
                var before = adapter.Read(edit.Key);
                if (!Valid(adapter, edit.Key, before) ||
                    (!snapshot && (edit.BeforeHash == null || !Hash(before).SequenceEqual(edit.BeforeHash))))
                    return "Document changed before replay";
                if (before.SequenceEqual(edit.After))
                {
                    if (snapshot) continue;
                    return "Unchanged document";
                }
                if (!adapter.CanApply(edit.Key, before, edit.After, targets, snapshot))
                    return "Invalid document binding";
                writes.Add((adapter, edit.Key, before.ToArray(), edit.After));
            }

            return ModChanges.ApplyValues(writes.Count, i => writes[i].Before, i => writes[i].After,
                i => writes[i].Adapter.Read(writes[i].Key),
                (i, value) => writes[i].Adapter.Write(writes[i].Key, value, targets, snapshot));
        }
    }
}
