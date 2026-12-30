using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using CS2M.API;
using CS2M.API.Helpers;
using CS2M.Commands.Data.Tools;
using CS2M.Injections;
using CS2M.Networking;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Mods
{
    public static partial class ModChanges
    {
        internal static bool TryCapture(string schema, IReadOnlyList<Entity> targets, Action edit)
        {
            if (Applying || IgnoreHelper.Instance.IsIgnored() || !ValidKey(schema) ||
                !Handlers.TryGetValue(schema, out var handler)) return false;
            try
            {
                return CaptureInWorld(schema, targets, edit, handler.Codec, handler.Kind);
            }
            catch (Exception ex)
            {
                Log.Warn($"[ModChanges] Cannot capture {schema}: {ex.GetBaseException().Message}");
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool CaptureInWorld(string schema, IReadOnlyList<Entity> targets, Action edit,
            IEcsProperty codec, ModPropertyTarget kind)
        {
            if (!CityPatchGuard.ShouldSend() || !NetworkInterface.Instance.LocalPlayer.CanEdit ||
                ToolSyncState.RemoteFrame || !ToolSyncState.CanCompareWorld) return false;
            var world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !world.IsCreated) return false;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null) return false;
            int session = ToolSyncState.Session;
            EntityNetIdBinding Identify(Entity target) =>
                session == ToolSyncState.Session && world.IsCreated &&
                ReferenceEquals(world, World.DefaultGameObjectInjectionWorld)
                    ? Binding(registry, target, kind) : null;

            var em = registry.EntityManager;
            return TryCaptureValues(targets, edit, target => codec.Read(em, target),
                (target, value) => codec.Write(em, target, value), codec.IsValid, Identify,
                changes => TrySubmitBatch(schema, changes));
        }

        // Only the declared property and target set participate. A codec may
        // reuse a scratch buffer, and the gesture may change the UI selection.
        internal static bool TryCaptureValues(IReadOnlyList<Entity> targets, Action edit,
            Func<Entity, byte[]> read, Action<Entity, byte[]> write, Func<byte[], bool> isValid,
            Func<Entity, EntityNetIdBinding> identify,
            Func<IReadOnlyList<(Entity Target, byte[] Value)>, bool> submit)
        {
            if (Applying || IgnoreHelper.Instance.IsIgnored() || edit == null || targets == null ||
                edit.GetInvocationList().Any(d => d.Method.IsDefined(typeof(AsyncStateMachineAttribute), false)))
                return false;
            int count = targets.Count;
            if (count is < 1 or > MaxItems) return false;
            var snapshots = new (Entity Target, EntityNetIdBinding Proof, byte[] Value)[count];
            var changes = new List<(Entity Target, byte[] Value)>(count);
            Applying = true;
            try
            {
                using var scope = IgnoreHelper.Instance.Scope();
                var ids = new HashSet<ulong>();
                int bytes = 0;
                for (int i = 0; i < count; i++)
                {
                    var target = targets[i];
                    if (target == Entity.Null || identify(target) is not { } proof ||
                        proof.NetId is 0 or ulong.MaxValue || !ids.Add(proof.NetId) ||
                        string.IsNullOrWhiteSpace(proof.CanonicalKey) ||
                        (proof.Witness == null ? string.IsNullOrWhiteSpace(proof.Detail) :
                            proof.Detail != null || !RoadWitness.IsValid(proof.Witness))) return false;
                    var before = read(target);
                    if (!Bounded(before) || !isValid(before) || (bytes += before.Length) > MaxBatchBytes)
                        return false;
                    snapshots[i] = (target, proof, before.ToArray());
                }

                try
                {
                    edit();
                    bytes = 0;
                    foreach (var (target, _, before) in snapshots)
                    {
                        var after = read(target);
                        if (!Bounded(after) || !isValid(after)) return false;
                        if (before.SequenceEqual(after)) continue;
                        if ((bytes += before.Length + after.Length) > MaxBatchBytes) return false;
                        changes.Add((target, after.ToArray()));
                    }
                }
                finally
                {
                    Restore(snapshots, read, write);
                }

                foreach (var (target, proof, _) in snapshots)
                    if (identify(target) is not { } current || proof.NetId != current.NetId ||
                        proof.CanonicalKey != current.CanonicalKey || proof.Detail != current.Detail ||
                        proof.Witness != null && !RoadWitness.Matches(proof.Witness, current.Witness)) return false;
            }
            finally { Applying = false; }
            return changes.Count == 0 || submit(changes);
        }

        // Even a throwing gesture may already have modified several objects.
        // Check the whole selection again after all reverse writes have run.
        private static void Restore((Entity Target, EntityNetIdBinding Proof, byte[] Value)[] snapshots,
            Func<Entity, byte[]> read, Action<Entity, byte[]> write)
        {
            List<Exception> errors = null;
            for (int i = snapshots.Length - 1; i >= 0; i--)
            {
                var (target, _, before) = snapshots[i];
                try
                {
                    if (read(target) is { } value && before.SequenceEqual(value)) continue;
                }
                catch (Exception) { /* An unreadable intermediate value still needs restoring. */ }
                try { write(target, before.ToArray()); }
                catch (Exception ex) { (errors ??= new List<Exception>()).Add(ex); }
            }
            foreach (var (target, proof, before) in snapshots)
            {
                try
                {
                    if (read(target) is not { } value || !before.SequenceEqual(value))
                        throw new InvalidOperationException($"Mod capture rollback failed on #{proof.NetId}");
                }
                catch (Exception ex) { (errors ??= new List<Exception>()).Add(ex); }
            }
            if (errors != null) throw new AggregateException(errors);
        }
    }
}
