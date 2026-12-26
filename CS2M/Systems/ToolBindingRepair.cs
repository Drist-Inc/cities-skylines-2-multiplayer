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
        }

        private readonly List<Repair> _repairs = new();
        private int _repairSession;
        private long _nextRefresh;
        private static readonly int[] RepairDelay = { 100, 1000, 5000, 11000 };

        private int TryBind(List<(Entity entity, string key)> local, List<EntityNetIdBinding> host, bool exactOnly = false)
        {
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

        private bool BindEntitiesToServerIds(List<(Entity entity, string key)> local, List<EntityNetIdBinding> host,
            long revision, List<RoadDecoration> decorations = null)
        {
            int matched = TryBind(local, host);
            int expected = host?.Count ?? 0;
            int aligned = _registry.AlignDecorations(decorations);
            if (aligned > 0)
            {
                Log.Debug($"[ToolSync] Aligned {aligned}/{decorations.Count} road objects at revision {revision}.");
                // A cabinet can acquire its host ID during owner-group alignment.
                // Verify the live batch now, before scheduling a repair with stale keys.
                if (matched < expected && expected == local.Count && expected <= 4096 &&
                    local.TrueForAll(item => IsLive(item.entity)))
                {
                    for (int i = 0; i < local.Count; i++)
                    {
                        var entity = local[i].entity;
                        local[i] = (entity, _registry.GetCanonicalKey(entity));
                    }
                    ToolBindingMatcher.RefineDuplicates(local, _registry.Describe);
                    matched = TryBind(local, host);
                }
            }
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
            for (int i = 0; i < repair.Local.Count; ++i)
            {
                Entity entity = repair.Local[i].entity;
                if (!IsLive(entity)) return true;
                if (!_registry.TryGetNetId(entity, out _))
                {
                    var key = _registry.GetCanonicalKey(entity);
                    if (ToolBindingMatcher.HasDetail(repair.Local[i].key))
                        key = ToolBindingMatcher.WithDetail(key, _registry.Describe(entity));
                    repair.Local[i] = (entity, key);
                }
            }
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

        private void PollBindingRepairs()
        {
            var local = NetworkInterface.Instance.LocalPlayer;
            if (_repairSession != ToolSyncState.Session || local.PlayerStatus != PlayerStatus.PLAYING)
            {
                _repairSession = ToolSyncState.Session;
                _repairs.Clear();
                _nextRefresh = 0;
                ClearInventory();
                return;
            }
            if (local.PlayerType != PlayerType.CLIENT) return;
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
