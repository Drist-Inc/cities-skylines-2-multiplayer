using System.Collections.Generic;
using System.Linq;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using Unity.Collections;
using Unity.Entities;

namespace CS2M.Systems
{
    public partial class NetworkEntityRegistrySystem
    {
        internal NativeArray<Entity> SnapshotPersistentEntities() =>
            _persistentQuery.ToEntityArray(Allocator.Persistent);
    }

    public partial class ToolSyncReplaySystem
    {
        // A disagreement can be discovered long after the original construction batch
        // has expired. Ask the host for presence bits first, then for only the missing keys.
        private ulong _inventoryPage;
        private long _scanRevision;
        private long _lastInventoryMs = -5000;
        private long _awaitingPageUntil;
        private long _awaitingKeysUntil;
        private HashSet<ulong> _inventoryIds;
        private List<EntityNetIdBinding> _inventoryKeys;
        private NativeArray<Entity> _candidates;
        private int _scanOffset;
        private readonly List<Entity> _unassigned = new();
        private const int MaxUnassigned = 4096;

        protected override void OnDestroy()
        {
            ClearInventory();
            base.OnDestroy();
        }

        private void FinishScan()
        {
            if (_candidates.IsCreated) _candidates.Dispose();
            _unassigned.Clear();
            _scanOffset = 0;
            _awaitingKeysUntil = 0;
            _inventoryIds = null;
            _inventoryKeys = null;
        }

        private void ClearInventory()
        {
            FinishScan();
            _awaitingPageUntil = 0;
            _inventoryPage = 0;
            _lastInventoryMs = -5000;
        }

        internal void CheckInventory(bool matches)
        {
            if (matches)
            {
                ClearInventory();
                return;
            }
            var local = NetworkInterface.Instance.LocalPlayer;
            if (local.NowMs - _lastInventoryMs < 4500 || _repairSession != ToolSyncState.Session) return;
            FinishScan();
            _lastInventoryMs = local.NowMs;
            _awaitingPageUntil = local.NowMs + 4000;
            _scanRevision = local.Construction.ReceivedThrough;
            local.SendToServer(new BindingInventoryCommand { FromId = _inventoryPage, Revision = _scanRevision });
        }

        internal void ObserveInventory(ulong[] missing, ulong nextId)
        {
            var local = NetworkInterface.Instance.LocalPlayer;
            if (_awaitingPageUntil == 0 || local.NowMs > _awaitingPageUntil || !SameWorld(local)) return;
            _awaitingPageUntil = 0;
            _inventoryPage = nextId;
            if (missing.Length == 0) return;
            _inventoryIds = new HashSet<ulong>(missing);
            Log.Info($"[ToolSync] Background inventory found {_inventoryIds.Count} unknown host IDs on this page.");
        }

        private bool SameWorld(LocalPlayer local) => _repairSession == ToolSyncState.Session &&
            local.Construction.ReceivedThrough == _scanRevision && !local.Construction.HasGap &&
            ToolSyncState.PendingClientCreated.Count == 0 && ToolSyncState.CanCompareWorld;

        private void ReceiveInventoryKeys(List<EntityNetIdBinding> bindings)
        {
            if (_inventoryIds == null || _awaitingKeysUntil == 0 || _inventoryKeys != null) return;
            var filtered = bindings.Where(b => _inventoryIds.Contains(b.NetId) &&
                !_registry.TryGetEntity(b.NetId, out _) && !string.IsNullOrEmpty(b.Detail)).ToList();
            if (filtered.Count != 0) _inventoryKeys = filtered;
        }

        private void PollInventory(LocalPlayer local)
        {
            if (_inventoryIds == null) return;
            if (!SameWorld(local) || (_awaitingKeysUntil != 0 && local.NowMs > _awaitingKeysUntil))
            {
                FinishScan();
                return;
            }
            if (_awaitingKeysUntil == 0)
            {
                if (local.NowMs < _nextRefresh) return;
                _nextRefresh = local.NowMs + 300;
                _awaitingKeysUntil = local.NowMs + 4000;
                local.SendToServer(new BindingRefreshCommand { Ids = _inventoryIds.ToArray() });
                return;
            }
            if (_inventoryKeys == null) return;
            if (!_candidates.IsCreated) _candidates = _registry.SnapshotPersistentEntities();
            // The common case is a large number of already registered trees. Spread
            // dictionary lookups across frames and read ECS only for unassigned entities.
            int end = System.Math.Min(_scanOffset + 12288, _candidates.Length);
            for (; _scanOffset < end; _scanOffset++)
            {
                Entity entity = _candidates[_scanOffset];
                if (_registry.TryGetNetId(entity, out _)) continue;
                if (_unassigned.Count >= MaxUnassigned)
                {
                    Log.Warn("[ToolSync] Too many unregistered entities to identify safely. Skipping inventory pass.");
                    FinishScan();
                    return;
                }
                _unassigned.Add(entity);
            }
            if (_scanOffset < _candidates.Length) return;
            try
            {
                var pending = new List<(Entity entity, string key)>();
                var baseKeys = new HashSet<string>(_inventoryKeys.Select(b => b.CanonicalKey));
                foreach (var e in _unassigned)
                {
                    if (!IsLive(e) || _registry.TryGetNetId(e, out _)) continue;
                    string key = _registry.GetCanonicalKey(e);
                    if (baseKeys.Contains(key))
                        pending.Add((e, ToolBindingMatcher.WithDetail(key, _registry.Describe(e))));
                }
                // Outside the original batch require both exact geometry and context.
                var strict = _inventoryKeys.ConvertAll(b => new EntityNetIdBinding
                {
                    NetId = b.NetId,
                    CanonicalKey = ToolBindingMatcher.WithDetail(b.CanonicalKey, b.Detail)
                });
                int restored = TryBind(pending, strict, exactOnly: true);
                Log.Info($"[ToolSync] Background inventory restored {restored}/{strict.Count} IDs, {_unassigned.Count} candidates.");
            }
            finally { FinishScan(); }
        }
    }
}
