using System;
using System.Collections.Generic;
using System.Linq;
using CS2M.API;
using CS2M.API.Helpers;
using CS2M.Commands.Data.Tools;
using CS2M.Injections;
using CS2M.Systems;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Unity.Entities;

namespace CS2M.Mods
{
    /// <summary>
    /// A versioned property of a persistent city object. Register on both
    /// peers before connecting. Encode only stable data, never local entities.
    /// Read returns null for an unsupported target. Write must be reversible.
    /// </summary>
    public interface IObjectProperty : IEcsProperty { }

    public sealed class PropertyChange
    {
        public string Schema { get; set; }
        public byte[] Before { get; set; }
        public byte[] After { get; set; }
    }

    public enum ModPropertyTarget
    {
        StaticObject, District, Edge
    }

    // Only locally registered handlers can apply values. No runtime type names
    // or memory layouts are supplied by a network peer.
    public static partial class ModChanges
    {
        internal const int MaxBytes = 4096;
        internal const int MaxItems = 64;
        private const int MaxBatchBytes = 64 * 1024;
        public static bool Applying { get; private set; }
        private static readonly Dictionary<string, (IEcsProperty Codec, ModPropertyTarget Kind)> Handlers =
            new(StringComparer.Ordinal);

        internal static IEnumerable<string> RequiredSchemas => Handlers
            .Select(pair => pair.Value.Kind == ModPropertyTarget.StaticObject
                ? pair.Key : $"{pair.Value.Kind}/{pair.Key}")
            .OrderBy(k => k, StringComparer.Ordinal);

        internal static void Clear() => Handlers.Clear();
        internal static bool IsRegistered(string schema) => Handlers.ContainsKey(schema);

#if CS2M_TEST_FAULTS
        internal static byte[] ReadForProbe(EntityManager em, string schema, Entity target)
        {
            if (!Handlers.TryGetValue(schema, out var handler) || !Supported(em, target, handler.Kind)) return null;
            var value = handler.Codec.Read(em, target);
            return Bounded(value) && handler.Codec.IsValid(value) ? value.ToArray() : null;
        }
#endif

        internal static bool ValidKey(string key) => key != null && key.Length is > 0 and <= 64 &&
            key.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-' or '_');

        /// <summary>Register on the game thread before joining or hosting.</summary>
        public static bool Register(string schema, IObjectProperty adapter,
            ModPropertyTarget target = ModPropertyTarget.StaticObject) => RegisterExternal(schema, adapter, target);

        internal static bool RegisterExternal(string schema, IEcsProperty adapter, ModPropertyTarget target)
        {
            if (Applying || !ValidKey(schema) || adapter == null || Handlers.ContainsKey(schema) ||
                target is not (ModPropertyTarget.StaticObject or ModPropertyTarget.District or ModPropertyTarget.Edge))
                return false;
            Handlers.Add(schema, (adapter, target));
            return true;
        }

        internal static bool UnregisterExternal(string schema, IEcsProperty adapter) =>
            !Applying && ValidKey(schema) && Handlers.TryGetValue(schema, out var handler) &&
            ReferenceEquals(handler.Codec, adapter) && Handlers.Remove(schema);

        private static bool Supported(EntityManager em, Entity target, ModPropertyTarget kind)
        {
            if (target == Entity.Null || !em.Exists(target) || em.HasComponent<Deleted>(target) ||
                em.HasComponent<Game.Tools.Temp>(target) || !em.HasComponent<PrefabRef>(target)) return false;
            return kind switch
            {
                ModPropertyTarget.District => em.HasComponent<Game.Areas.Area>(target) &&
                    em.HasComponent<Game.Areas.District>(target),
                ModPropertyTarget.Edge => em.HasComponent<Game.Net.Edge>(target) && em.HasComponent<Game.Net.Curve>(target),
                ModPropertyTarget.StaticObject => em.HasComponent<Transform>(target) &&
                    !em.HasComponent<Game.Net.Node>(target) && !em.HasComponent<Game.Net.Edge>(target) &&
                    (em.HasComponent<Static>(target) || em.HasComponent<Tree>(target) ||
                     em.HasComponent<Game.Buildings.Building>(target)),
                _ => false
            };
        }

        /// <summary>Call before making a local change. True means queued or already equal.</summary>
        public static bool TrySubmit(string schema, Entity target, byte[] desired) =>
            TrySubmitBatch(schema, new[] { (target, desired) });

        private static EntityNetIdBinding Binding(NetworkEntityRegistrySystem registry, Entity target,
            ModPropertyTarget kind)
        {
            if (!Supported(registry.EntityManager, target, kind) ||
                !registry.TryGetNetId(target, out ulong id) || id == 0 || id == ulong.MaxValue ||
                !registry.TryGetEntity(id, out var back) || target != back) return null;
            bool edge = kind == ModPropertyTarget.Edge;
            return new EntityNetIdBinding
            {
                NetId = id, CanonicalKey = registry.GetCanonicalKey(target),
                Detail = edge ? null : registry.SelectionDetail(target),
                Witness = edge ? RoadWitness.Capture(registry, target) : null
            };
        }

        /// <summary>Submit one gesture. Never apply the local preview as a fallback on failure.</summary>
        public static bool TrySubmitBatch(string schema, IReadOnlyList<(Entity Target, byte[] Value)> changes)
        {
            if (Applying || !ValidKey(schema) || !Handlers.TryGetValue(schema, out var handler) ||
                changes == null || changes.Count is < 1 or > MaxItems || !CityPatchGuard.ShouldSend()) return false;
            var registry = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null) return false;
            try
            {
                var targets = new HashSet<ulong>();
                var definitions = new List<SerializedToolDefinition>(changes.Count);
                var proofs = new List<EntityNetIdBinding>(changes.Count);
                foreach (var (target, desired) in changes)
                {
                    if (!Bounded(desired) || Binding(registry, target, handler.Kind) is not { } proof ||
                        !targets.Add(proof.NetId)) return false;

                    var previous = handler.Codec.Read(registry.EntityManager, target);
                    if (!Bounded(previous) || !handler.Codec.IsValid(previous) || !handler.Codec.IsValid(desired))
                        return false;
                    if (previous.SequenceEqual(desired)) continue;
                    definitions.Add(new SerializedToolDefinition
                    {
                        OriginalNetId = proof.NetId,
                        Property = new PropertyChange
                        {
                            Schema = schema, Before = previous.ToArray(), After = desired.ToArray()
                        }
                    });
                    proofs.Add(proof);
                }
                if (definitions.Count == 0) return true;
                var cmd = ToolSyncState.LocalAction(schema, definitions, awaitHost: true);
                cmd.EditKind = DirectEditKind.Property;
                cmd.References.AddRange(proofs);
                return DirectEdits.Submit(cmd) == null;
            }
            catch (Exception ex)
            {
                Log.Warn($"[ModChanges] Cannot queue {schema}: {ex.GetBaseException().Message}");
                return false;
            }
        }

        private static bool Bounded(byte[] value) => value?.Length is > 0 and <= MaxBytes;

        internal static string Validate(ToolActionCommand cmd)
        {
            if (cmd.Definitions.Count is < 1 or > MaxItems || cmd.References.Count != cmd.Definitions.Count ||
                !ValidKey(cmd.ToolName) || !Handlers.TryGetValue(cmd.ToolName, out var handler))
                return "Invalid mod property batch";
            int bytes = 0;
            for (int i = 0; i < cmd.Definitions.Count; i++)
            {
                var item = cmd.Definitions[i];
                var proof = cmd.References[i];
                if (item.Property is not { } change || item.Prefab != null || item.ObjectDef != null ||
                    item.RandomSeed != 0 || proof.NetId != item.OriginalNetId || change.Schema != cmd.ToolName ||
                    !Bounded(change.Before) || !Bounded(change.After) || change.Before.SequenceEqual(change.After))
                    return "Invalid mod property";
                if (handler.Kind == ModPropertyTarget.Edge
                    ? proof.Detail != null || !RoadWitness.IsValid(proof.Witness)
                    : proof.Witness != null || string.IsNullOrWhiteSpace(proof.Detail))
                    return "Missing mod property identity";
                bytes += change.Before.Length + change.After.Length;
                if (bytes > MaxBatchBytes) return "Mod property batch too large";
                try
                {
                    if (!handler.Codec.IsValid(change.Before) || !handler.Codec.IsValid(change.After))
                        return "Invalid mod value";
                }
                catch (Exception) { return "Invalid mod value"; }
            }
            return null;
        }

        internal static string Apply(ToolActionCommand cmd, NetworkEntityRegistrySystem registry)
        {
            var handler = Handlers[cmd.ToolName];
            var em = registry.EntityManager;
            var entities = new Entity[cmd.Definitions.Count];
            for (int i = 0; i < entities.Length; i++)
            {
                var id = cmd.Definitions[i].OriginalNetId;
                if (!registry.TryGetEntity(id, out var target) || !Supported(em, target, handler.Kind) ||
                    !registry.TryGetNetId(target, out var back) || back != id)
                    return $"Changed mod property target #{id}";
                entities[i] = target;
            }
            return ApplyBatch(cmd.Definitions, i => handler.Codec.Read(em, entities[i]),
                (i, value) => handler.Codec.Write(em, entities[i], value), i => em.AddComponent<Updated>(entities[i]));
        }

        internal static string ApplyBatch(List<SerializedToolDefinition> items, Func<int, byte[]> read,
            Action<int, byte[]> write, Action<int> markUpdated)
        {
            for (int i = 0; i < items.Count; i++)
                if (read(i) is not { } current || !items[i].Property.Before.SequenceEqual(current))
                    return $"Mod property changed on #{items[i].OriginalNetId}";

            return ApplyValues(items.Count, i => items[i].Property.Before, i => items[i].Property.After,
                read, write, markUpdated);
        }

        // All property batches, live catalog edits and join snapshots share
        // the same verification, reentrancy guard and reverse-order rollback.
        internal static string ApplyValues(int count, Func<int, byte[]> before, Func<int, byte[]> after,
            Func<int, byte[]> read, Action<int, byte[]> write, Action<int> markUpdated = null)
        {
            if (Applying) return "Recursive mod edit";
            // Keep the scope through the catch block. Rollback invokes the same
            // codecs and hooks as forward replay and must not echo them either.
            using var scope = IgnoreHelper.Instance.Scope();
            Applying = true;
            int last = -1;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    last = i;
                    write(i, after(i).ToArray());
                }
                for (int i = 0; i < count; i++)
                {
                    if (read(i) is not { } value || !after(i).SequenceEqual(value))
                        throw new InvalidOperationException("Mod edit not applied");
                    markUpdated?.Invoke(i);
                }
                return null;
            }
            catch (Exception failure)
            {
                // A codec may throw after it mutates its target. Include that target
                // and continue undoing earlier writes even if one undo fails.
                List<Exception> errors = null;
                for (int i = last; i >= 0; i--)
                {
                    try
                    {
                        write(i, before(i).ToArray());
                        markUpdated?.Invoke(i);
                        if (read(i) is not { } value || !before(i).SequenceEqual(value))
                            throw new InvalidOperationException("Mod edit rollback failed");
                    }
                    catch (Exception ex) { (errors ??= new List<Exception> { failure }).Add(ex); }
                }
                if (errors != null) throw new AggregateException(errors);
                throw;
            }
            finally { Applying = false; }
        }
    }
}
