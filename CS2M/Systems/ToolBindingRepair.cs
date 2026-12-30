using System.Collections.Generic;
using System.Linq;
using CS2M.API;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using Unity.Entities;

namespace CS2M.Systems
{
    public partial class ToolSyncReplaySystem
    {
        private sealed class Repair
        {
            public List<(Entity entity, string key)> Local;
            public List<EntityNetIdBinding> Host;
            public long Created;
            public long Revision;
            public int Attempt;
            public EcsOutcome Outcome;
        }

        private Repair _outcomeCheck;
        private static readonly int[] OutcomeDelay = { 100, 500, 1400 };
        private readonly List<Repair> _repairs = new();
        private int _repairSession;
        private long _nextRefresh;
        private static readonly int[] RepairDelay = { 100, 1000, 5000, 11000 };

        private int TryBind(List<(Entity entity, string key)> local, List<EntityNetIdBinding> host, bool exactOnly = false)
        {
            if (local.Count == 0 || host == null || host.Count == 0) return 0;
            int matched = 0;
            foreach (var (index, id) in ToolBindingMatcher.Match(local.ConvertAll(item => item.key), host, exactOnly))
            {
                Entity entity = local[index].entity;
                if (!IsLive(entity) ||
                    (_registry.TryGetNetId(entity, out ulong priorId) && priorId != id) ||
                    (_registry.TryGetEntity(id, out Entity priorEntity) && priorEntity != entity))
                    continue;

                if (priorId == 0) _registry.RegisterWithExplicitId(entity, id);
                matched++;
            }
            return matched;
        }

        private string BindOutcome(List<(Entity entity, string key)> local, List<EntityNetIdBinding> host,
            long revision, EcsOutcome outcome)
        {
            if (outcome != null)
            {
                if (!EcsOutcome.Valid(outcome, revision)) return ConstructionReceiver.OutcomeMismatch;
                // Bind newly created parents first. Reused children are resolved by
                // the final owner buffers, independently of their Created tags.
                var ids = new HashSet<ulong>(outcome.Children.ConvertAll(row => row.Id));
                host = host?.FindAll(binding => !ids.Contains(binding.NetId));
                TryBind(local, host);
                if (!_registry.AlignOutcome(outcome, revision, out var leaves))
                {
                    var player = NetworkInterface.Instance.LocalPlayer;
                    var stream = player.Construction;
                    if (stream.FailedRevision == 0 && stream.ObservedThrough == revision &&
                        stream.ProcessedThrough + 1 == revision && stream.ReceivedThrough == revision)
                    {
                        _outcomeCheck = new Repair
                        {
                            Local = local, Host = host, Revision = revision, Created = player.NowMs, Outcome = outcome
                        };
                        stream.PendingOutcome = revision;
                    }
                    return ConstructionReceiver.OutcomeMismatch;
                }
                local = local.FindAll(pair => !leaves.Contains(pair.entity));
            }
            return BindEntitiesToServerIds(local, host, revision) ? null : ConstructionReceiver.IncompleteBindings;
        }

        private bool BindEntitiesToServerIds(List<(Entity entity, string key)> local, List<EntityNetIdBinding> host,
            long revision)
        {
            int matched = TryBind(local, host);
            int expected = host?.Count ?? 0;
            if (matched == expected && matched == local.Count) return true;
            Log.Warn($"[ToolSync] Incomplete bindings: matched={matched}, local={local.Count}, host={expected}.");
            if (expected > matched)
            {
                var samples = host.Where(b => b != null && !_registry.TryGetEntity(b.NetId, out _))
                    .Take(3).Select(b => $"#{b.NetId} {b.CanonicalKey}");
                Log.Info($"[ToolSync] Unbound host targets: {string.Join(", ", samples)}.");
            }
            if (expected == 0 && ToolSyncState.Guard.ShouldWarn())
                Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning, "The host did not confirm the new objects.");
            if (matched == expected || matched == local.Count || local.Count > 4096 || expected > 4096) return false;
            if (_repairs.Count == 32) _repairs.RemoveAt(0);
            _repairs.Add(new Repair { Local = local, Host = host, Revision = revision, Created = NetworkInterface.Instance.LocalPlayer.NowMs });
            return false;
        }

        // ECS may still be settling positions at ModificationEnd. Only revisit the
        // original batch. Never guess based on other nearby objects in the city.
        private bool Retry(Repair repair)
        {
            foreach (var item in repair.Local)
                if (!IsLive(item.entity)) return true;
            ToolBindingMatcher.RefreshUnbound(repair.Local, repair.Host,
                entity => _registry.TryGetNetId(entity, out _) ? null : _registry.GetCanonicalKey(entity), _registry.Describe);
            int matched = TryBind(repair.Local, repair.Host);
            if (matched != repair.Host.Count) return false;
            if (matched == repair.Local.Count)
            {
                NetworkInterface.Instance.LocalPlayer.Construction.ConfirmBindings(repair.Revision);
                ToolSyncState.History.Recovered(repair.Revision, through: false);
            }
            Log.Info($"[ToolSync] Recovered {matched} bindings without reapplying construction.");
            return true;
        }

        // The game can finish updating geometry after ModificationEnd. Only
        // re-read the exact same revision. Never repeat the original gesture.
        private void PollOutcome(LocalPlayer player)
        {
            var check = _outcomeCheck;
            if (check == null) return;
            var stream = player.Construction;
            long age = player.NowMs - check.Created;
            if (stream.CheckingOutcome && stream.PendingOutcome == check.Revision && age < 2000)
            {
                if (age < OutcomeDelay[check.Attempt] || !ToolSyncState.CanCompareWorld ||
                    ToolSyncState.Outbox.Count != 0 || ToolSyncState.PendingLocalAction != null) return;
                if (_registry.AlignOutcome(check.Outcome, check.Revision, out var leaves, verifyOnly: true) &&
                    VerifiedParents(check, leaves) && stream.ConfirmRepair(check.Revision))
                {
                    ToolSyncState.History.ConfirmOutcome(check.Revision);
                    Log.Info($"[ToolSync] Verified ECS revision {check.Revision} after {age} ms.");
                }
                else if (++check.Attempt < OutcomeDelay.Length) return;
            }
            if (stream.FailedRevision == check.Revision)
                Log.Warn($"[ToolSync] ECS mismatch persists at revision {check.Revision}.");
            _outcomeCheck = null;
            stream.PendingOutcome = 0;
        }

        private bool VerifiedParents(Repair check, HashSet<Entity> leaves)
        {
            var remaining = new HashSet<ulong>();
            if (check.Host != null)
                foreach (var binding in check.Host)
                    if (!remaining.Add(binding.NetId)) return false;
            foreach (var item in check.Local)
            {
                if (leaves.Contains(item.entity)) continue;
                if (!IsLive(item.entity) || !_registry.TryGetNetId(item.entity, out var id) ||
                    !remaining.Remove(id) || !_registry.TryGetEntity(id, out var bound) || bound != item.entity)
                    return false;
            }
            return remaining.Count == 0;
        }

        private void PollBindingRepairs()
        {
            var local = NetworkInterface.Instance.LocalPlayer;
            if (_repairSession != ToolSyncState.Session || local.PlayerStatus != PlayerStatus.PLAYING)
            {
                _repairSession = ToolSyncState.Session;
                _repairs.Clear();
                _outcomeCheck = null;
                local.Construction.PendingOutcome = 0;
                _nextRefresh = 0;
                ClearInventory();
                return;
            }
            if (local.PlayerType != PlayerType.CLIENT) return;
            PollOutcome(local);
            PollInventory(local);
            if (_repairs.Count == 0) return;
            long now = local.NowMs;
            HashSet<ulong> ids = null;
            for (int i = _repairs.Count - 1; i >= 0; --i)
            {
                Repair repair = _repairs[i];
                if (now - repair.Created < RepairDelay[repair.Attempt]) continue;
                if (Retry(repair) || ++repair.Attempt == RepairDelay.Length)
                {
                    _repairs.RemoveAt(i);
                    continue;
                }
                if (now < _nextRefresh) continue;
                ids ??= new HashSet<ulong>();
                foreach (var binding in repair.Host)
                {
                    if (ids.Count >= 256) break;
                    if (binding != null && binding.NetId != 0 && !_registry.TryGetEntity(binding.NetId, out _))
                        ids.Add(binding.NetId);
                }
            }
            if (ids == null || ids.Count == 0) return;
            _nextRefresh = now + 300;
            var missing = new ulong[ids.Count];
            ids.CopyTo(missing);
            local.SendToServer(new BindingRefreshCommand { Ids = missing });
        }

        private bool AwaitBindingRepair(ToolActionCommand cmd)
        {
            if (_repairs.Count == 0 || cmd.References == null) return false;
            long now = NetworkInterface.Instance.LocalPlayer.NowMs;
            foreach (var reference in cmd.References)
            {
                if (reference == null || CanResolve(reference.NetId)) continue;
                foreach (var repair in _repairs)
                    if (now - repair.Created < 650 && repair.Host.Exists(b => b?.NetId == reference.NetId))
                        return true;
            }
            return false;
        }

        internal void RefreshBindings(List<EntityNetIdBinding> bindings)
        {
            if (_repairSession != ToolSyncState.Session) return;
            var updated = bindings.ToDictionary(item => item.NetId);
            for (int i = _repairs.Count - 1; i >= 0; --i)
            {
                Repair repair = _repairs[i];
                bool changed = false;
                foreach (var old in repair.Host)
                {
                    if (old == null || !updated.TryGetValue(old.NetId, out var fresh) ||
                        _registry.TryGetEntity(old.NetId, out _)) continue;
                    old.CanonicalKey = ToolBindingMatcher.HasDetail(old.CanonicalKey)
                        ? ToolBindingMatcher.WithDetail(fresh.CanonicalKey, fresh.Detail)
                        : fresh.CanonicalKey;
                    changed = true;
                }
                if (changed && Retry(repair)) _repairs.RemoveAt(i);
            }
            ReceiveInventoryKeys(bindings);
        }
    }
}
