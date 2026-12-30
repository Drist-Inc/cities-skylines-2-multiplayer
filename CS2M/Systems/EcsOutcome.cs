using System;
using System.Collections.Generic;
using System.Text;
using CS2M.Commands.Data.Tools;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using PrefabRef = Game.Prefabs.PrefabRef;

namespace CS2M.Systems
{
    // One bounded postcondition shared by a replay and its author's receipt.
    public sealed class EcsOutcome
    {
        internal const int Limit = 16384;
        internal const int TextLimit = 768 * 1024;
        internal static int TextBytes(ChildPose row) => Encoding.UTF8.GetByteCount(row.Prefab) +
            (row.Proof == null ? 0 : Encoding.UTF8.GetByteCount(row.Proof));
        public ulong[] Roots { get; set; }
        public List<ChildPose> Children { get; set; }
        public ulong Digest { get; set; }
        public int Count { get; set; }

        internal static bool Valid(EcsOutcome value, long revision)
        {
            if (value == null) return true;
            if (revision <= 0 || value.Roots == null || value.Roots.Length > Limit ||
                value.Count < 0 || value.Count > Limit || value.Children == null ||
                value.Children.Count > ChildPose.Limit || value.Children.Count > value.Count) return false;
            ulong previous = 0;
            foreach (ulong id in value.Roots)
            {
                if (id <= previous || id == ulong.MaxValue) return false;
                previous = id;
            }
            int bytes = 0;
            var ids = new HashSet<ulong>();
            foreach (var row in value.Children)
            {
                if (row == null || !row.Valid() || !ids.Add(row.Id)) return false;
                bytes += TextBytes(row);
                if (bytes > TextLimit) return false;
            }
            return !value.Children.Exists(row => ids.Contains(row.OwnerId));
        }

        // A transform describes its final children by owner and pose. Sending
        // their Created keys too would duplicate most of a large rebuild.
        // Keep ordinary construction bindings intact for missing-creation repair.
        internal void CompactTransform(ToolActionCommand cmd)
        {
            if (cmd.EditKind != DirectEditKind.Transform || Children.Count == 0) return;
            var children = new HashSet<ulong>();
            foreach (var row in Children) children.Add(row.Id);
            cmd.AssignedBindings.RemoveAll(b => children.Contains(b.NetId));
        }
    }

    public partial class NetworkEntityRegistrySystem
    {
        private EntityQuery _changedZones;
        private EntityQuery _secondaryObjects;

        private sealed class EditScope
        {
            internal readonly List<Entity> Members = new();
            internal readonly List<Entity> Leaves = new();
            internal readonly List<ChildPose> Rows = new();
        }

        // Capture parents before demolition, when the original link is still available.
        internal void RememberOwners(ToolActionCommand cmd)
        {
            if (cmd.PreviousOwners != null) return;
            var parents = new HashSet<ulong>();
            foreach (var d in cmd.Definitions)
                if (d.OriginalNetId != 0 && TryGetEntity(d.OriginalNetId, out var item))
                    AddParent(item, parents);
            cmd.PreviousOwners = new ulong[parents.Count];
            parents.CopyTo(cmd.PreviousOwners);
        }

        private void AddParent(Entity item, HashSet<ulong> ids)
        {
            if (!EntityManager.HasComponent<Owner>(item)) return;
            ulong id = OutcomeLink(EntityManager.GetComponentData<Owner>(item).m_Owner);
            if (id != 0 && id != ulong.MaxValue) ids.Add(id);
        }

        internal EcsOutcome CaptureOutcome(ToolActionCommand cmd)
        {
            var roots = new HashSet<ulong>(cmd.PreviousOwners ?? Array.Empty<ulong>());
            foreach (var d in cmd.Definitions)
            {
                roots.Add(d.OriginalNetId);
                roots.Add(d.OwnerNetId);
                roots.Add(d.AttachedNetId);
            }
            if (cmd.References != null)
                foreach (var r in cmd.References) roots.Add(r.NetId);
            foreach (var binding in cmd.AssignedBindings)
            {
                roots.Add(binding.NetId);
                if (TryGetEntity(binding.NetId, out var item)) AddParent(item, roots);
            }
            if (cmd.Definitions.Exists(d => d.Zoning != null))
            {
                using var blocks = _changedZones.ToEntityArray(Allocator.Temp);
                foreach (var block in blocks)
                    if (TryGetNetId(block, out var id)) roots.Add(id);
            }
            roots.Remove(0);
            if (roots.Count == 0) return null;
            if (roots.Count > EcsOutcome.Limit) return TooLarge();
            var ids = new ulong[roots.Count];
            roots.CopyTo(ids);
            Array.Sort(ids);
            var scope = ReadScope(ids);
            if (scope == null) return TooLarge();
            // Assign IDs only after validating the entire bounded snapshot.
            for (int i = 0; i < scope.Rows.Count; i++)
                if (scope.Rows[i].Id == 0) scope.Rows[i].Id = RegisterEntity(scope.Leaves[i]);
            return new EcsOutcome
            {
                Roots = ids, Children = scope.Rows, Count = scope.Members.Count, Digest = Digest(scope)
            };

            EcsOutcome TooLarge()
            {
                Log.Warn($"[ToolSync] ECS result exceeds the scope limit for {cmd.ToolName} seq={cmd.ActionSeq}. Using world comparison.");
                return null;
            }
        }

        private ulong Digest(EditScope scope)
        {
            var set = new OutcomeSet();
            foreach (var entity in scope.Members)
                set.Add(OutcomeFingerprint(entity, OutcomeLink(entity)));
            return set.Value;
        }

        private EditScope ReadScope(ulong[] roots)
        {
            var em = EntityManager;
            var scope = new EditScope();
            var visited = new HashSet<Entity>();
            var leaves = new HashSet<Entity>();
            var queue = new Queue<(Entity item, int depth)>();
            int bytes = 0;
            bool network = false;
            bool IncludeChild(Entity parent, Entity child)
            {
                if (!TryChildPose(parent, child, out var row)) return true;
                if (!leaves.Add(child) || scope.Rows.Count >= ChildPose.Limit) return false;
                bytes += EcsOutcome.TextBytes(row);
                if (bytes > EcsOutcome.TextLimit) return false;
                scope.Leaves.Add(child);
                scope.Rows.Add(row);
                return true;
            }
            void Add(Entity e, int depth)
            {
                if (e == Entity.Null || !em.Exists(e) || em.HasComponent<Deleted>(e) ||
                    em.HasComponent<Temp>(e) || !visited.Add(e)) return;
                queue.Enqueue((e, depth));
            }
            foreach (var id in roots)
                if (TryGetEntity(id, out var e)) Add(e, 0);
            while (queue.Count > 0)
            {
                if (visited.Count > EcsOutcome.Limit) return null;
                var (e, depth) = queue.Dequeue();
                scope.Members.Add(e);
                network |= em.HasComponent<Edge>(e) || em.HasComponent<Node>(e);
                if (em.HasBuffer<SubObject>(e))
                {
                    var children = em.GetBuffer<SubObject>(e, true);
                    if (children.Length > EcsOutcome.Limit) return null;
                    foreach (var obj in children)
                    {
                        var child = obj.m_SubObject;
                        Add(child, depth + 1);
                        if (!IncludeChild(e, child)) return null;
                    }
                }
                if (em.HasBuffer<SubNet>(e))
                    foreach (var link in em.GetBuffer<SubNet>(e, true)) Add(link.m_SubNet, depth + 1);
                if (em.HasBuffer<Game.Areas.SubArea>(e))
                    foreach (var area in em.GetBuffer<Game.Areas.SubArea>(e, true)) Add(area.m_Area, depth + 1);
                if (em.HasBuffer<Game.Buildings.InstalledUpgrade>(e))
                    foreach (var upgrade in em.GetBuffer<Game.Buildings.InstalledUpgrade>(e, true)) Add(upgrade.m_Upgrade, depth + 1);
                if (depth >= 3) continue;
                if (em.HasComponent<Edge>(e))
                {
                    var edge = em.GetComponentData<Edge>(e);
                    Add(edge.m_Start, depth + 1);
                    Add(edge.m_End, depth + 1);
                }
                else if (em.HasBuffer<ConnectedEdge>(e))
                    foreach (var edge in em.GetBuffer<ConnectedEdge>(e, true)) Add(edge.m_Edge, depth + 1);
            }
            // A rebuild can reuse a secondary before it reappears in its
            // owner's SubObject buffer. Only accept live leaves of the exact
            // owners already in scope. Never infer ownership from distance.
            if (network)
            {
                _secondaryObjects.CompleteDependency();
                var ids = em.GetEntityTypeHandle();
                var owners = em.GetComponentTypeHandle<Owner>(true);
                using var chunks = _secondaryObjects.ToArchetypeChunkArray(Allocator.Temp);
                foreach (var chunk in chunks)
                {
                    var entities = chunk.GetNativeArray(ids);
                    var links = chunk.GetNativeArray(ref owners);
                    for (int i = 0; i < entities.Length; i++)
                    {
                        var parent = links[i].m_Owner;
                        if (!visited.Contains(parent)) continue;
                        var child = entities[i];
                        if (leaves.Contains(child)) continue;
                        if (!IncludeChild(parent, child)) return null;
                        if (!leaves.Contains(child) || visited.Contains(child)) continue;
                        if (scope.Members.Count >= EcsOutcome.Limit) return null;
                        scope.Members.Add(child);
                    }
                }
            }
            return scope;
        }

        private bool TryChildPose(Entity parent, Entity e, out ChildPose row)
        {
            row = null;
            var em = EntityManager;
            if (e == Entity.Null || !em.Exists(e) || em.HasComponent<Deleted>(e) ||
                em.HasComponent<Temp>(e) ||
                !em.HasComponent<Owner>(e) || em.GetComponentData<Owner>(e).m_Owner != parent ||
                !em.HasComponent<Transform>(e) || !em.HasComponent<PrefabRef>(e) ||
                !em.HasComponent<Static>(e) && !em.HasComponent<Tree>(e) ||
                em.HasComponent<Game.Buildings.Building>(e) || em.HasComponent<Game.Buildings.Extension>(e) ||
                em.HasComponent<Game.Buildings.ServiceUpgrade>(e) || em.HasComponent<Game.Areas.Extractor>(e) ||
                em.HasComponent<Game.Areas.Area>(e) || em.HasComponent<Lane>(e) ||
                em.HasComponent<Node>(e) || em.HasComponent<Edge>(e) ||
                em.HasBuffer<SubObject>(e) && em.GetBuffer<SubObject>(e, true).Length != 0 ||
                em.HasBuffer<SubNet>(e) || em.HasBuffer<Game.Areas.SubArea>(e) ||
                em.HasBuffer<Game.Buildings.InstalledUpgrade>(e)) return false;
            ulong ownerId = OutcomeLink(parent);
            if (ownerId == 0 || ownerId == ulong.MaxValue) return false;
            var prefab = _prefabTable.GetPrefabDebugName(em.GetComponentData<PrefabRef>(e).m_Prefab);
            if (string.IsNullOrEmpty(prefab) || prefab.Length > 512) return false;
            string proof = null;
            bool secondary = SecondaryObject(e, out _, out _);
            bool hidden = em.HasComponent<Overridden>(e);
            if (hidden && !secondary) return false;
            if (!secondary || hidden)
            {
                string detail = Describe(e);
                if (string.IsNullOrEmpty(detail)) return false;
                proof = (hidden ? "overridden/" : "") + GetCanonicalKey(e) + "/" + detail;
                if (proof.Length > 1024) return false;
            }
            TryGetNetId(e, out ulong id);
            var t = em.GetComponentData<Transform>(e);
            var p = t.m_Position;
            var q = t.m_Rotation.value;
            row = new ChildPose
            {
                Id = id, OwnerId = ownerId, Prefab = prefab, Proof = proof,
                X = p.x, Y = p.y, Z = p.z, Qx = q.x, Qy = q.y, Qz = q.z, Qw = q.w
            };
            return true;
        }

        internal bool AlignOutcome(EcsOutcome outcome, long revision, out HashSet<Entity> leaves, bool verifyOnly = false)
        {
            leaves = null;
            var scope = ReadScope(outcome.Roots);
            if (scope == null) return false;
            bool Occupied(ulong id) => TryGetEntity(id, out var prior) && !EntityManager.HasComponent<Deleted>(prior);
            var plan = ChildPose.PlanBindings(outcome.Children, scope.Rows, Occupied);
            if (plan == null) return false;
            leaves = new HashSet<Entity>(scope.Leaves);
            int aligned = 0, reported = 0;
            for (int i = 0; i < plan.Length; i++)
            {
                var row = outcome.Children[i];
                if (plan[i] < 0)
                {
                    if (verifyOnly) return false;
                    if (reported++ < 3)
                        Log.Info($"[ToolSync] Unmatched child at revision {revision}, owner={row.OwnerId}, id={row.Id}, prefab={row.Prefab}.");
                    continue;
                }
                var e = scope.Leaves[plan[i]];
                if (!TryGetNetId(e, out var id) || id != row.Id)
                {
                    if (verifyOnly) return false;
                    RegisterWithExplicitId(e, row.Id);
                }
                // Only secondary road objects have a known safe pose correction.
                if (!verifyOnly && row.IsRoad) AlignPose(e, row);
                aligned++;
            }
            bool complete = aligned == outcome.Children.Count && aligned == scope.Rows.Count &&
                scope.Members.Count == outcome.Count && Digest(scope) == outcome.Digest;
            if (!complete && !verifyOnly)
                Log.Info($"[ToolSync] Checking ECS at revision {revision}, aligned={aligned}, " +
                    $"children={scope.Rows.Count}/{outcome.Children.Count}, entities={scope.Members.Count}/{outcome.Count}.");
            return complete;
        }
    }
}
