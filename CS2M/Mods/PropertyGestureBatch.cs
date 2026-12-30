using System;
using System.Collections.Generic;
using System.Linq;
using CS2M.API.Commands;
using CS2M.Injections;
using CS2M.Networking;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Mods
{
    // Panel updates carry absolute values. Keep the first observed state and
    // the last intent per target until the control has been quiet for a while.
    internal abstract class PropertyGestureBatch<T> where T : struct
    {
        private readonly int _capacity, _delay, _expiry;
        private readonly Dictionary<Entity, (long Due, byte[] Before, T Edit)> _pending = new();
        private readonly Dictionary<Entity, byte[]> _sent = new();
        private ConstructionEvent _receipt;
        private int _session;

        protected PropertyGestureBatch(int capacity, int delay, int expiry)
        {
            _capacity = capacity;
            _delay = delay;
            _expiry = expiry;
        }

        internal int Count => _pending.Count;
        internal bool Empty => _pending.Count == 0 && _sent.Count == 0;
        internal void Clear()
        {
            _pending.Clear();
            _sent.Clear();
            _receipt = null;
        }

        private void Check(int session)
        {
            if (session != _session) Clear();
            _session = session;
        }

        protected abstract bool ValidState(byte[] value);
        protected virtual T Combine(T old, T next) => next;
        // Return null if a touched field changed while the panel was active.
        protected abstract byte[] Resolve(byte[] before, byte[] current, T edit);

        // Avoid reading optional ECS components via reflection on every drag frame.
        internal byte[] Baseline(int session, Entity target, IObjectProperty adapter, EntityManager em)
        {
            Check(session);
            return _pending.TryGetValue(target, out var item) ? item.Before : adapter.Read(em, target);
        }

        protected bool Stage(int session, long now, Entity target, byte[] before, T edit, bool valid)
        {
            Check(session);
            if (target == Entity.Null || !valid || !ValidState(before))
            {
                _pending.Remove(target);
                return false;
            }
            if (_pending.TryGetValue(target, out var item))
            {
                before = item.Before;
                edit = Combine(item.Edit, edit);
            }
            else
            {
                if (_pending.Count >= _capacity) return false;
                // A second drag can begin before the first reaches this peer.
                // Its baseline is conditional on the previous host receipt.
                before = _sent.TryGetValue(target, out var sent) ? sent : before.ToArray();
            }
            _pending[target] = (now + _delay, before, edit);
            return true;
        }

        protected void StageAll(int session, long now, T edit)
        {
            Check(session);
            foreach (var target in _pending.Keys.ToArray())
                Stage(session, now, target, _pending[target].Before, edit, true);
            foreach (var pair in _sent)
                if (!_pending.ContainsKey(pair.Key)) Stage(session, now, pair.Key, pair.Value, edit, true);
        }

        internal bool Flush(int session, long now, Func<Entity, byte[]> read,
            Func<IReadOnlyList<(Entity Target, byte[] Value)>, bool> submit, bool confirmed = true)
        {
            Check(session);
            if (!confirmed)
                foreach (var target in _sent.Keys) _pending.Remove(target);
            _sent.Clear();
            if (!HasReadyTarget(now)) return true;

            var ready = _pending.Where(p => p.Value.Due <= now)
                .OrderBy(p => p.Value.Due).Take(ModChanges.MaxItems).ToArray();
            var batch = new List<(Entity Target, byte[] Value)>(ready.Length);
            foreach (var pair in ready)
            {
                _pending.Remove(pair.Key);
                var (due, before, edit) = pair.Value;
                if (now - due > _expiry) continue;
                var current = read(pair.Key);
                if (!ValidState(current)) continue;
                var value = Resolve(before, current, edit);
                if (ValidState(value) && !value.SequenceEqual(current)) batch.Add((pair.Key, value));
            }
            if (batch.Count == 0) return true;
            if (!submit(batch)) return false;
            foreach (var pair in batch) _sent.Add(pair.Target, pair.Value);
            return true;
        }

        private bool HasReadyTarget(long now)
        {
            foreach (var item in _pending.Values)
                if (item.Due <= now) return true;
            return false;
        }

        internal void Update(string schema, IObjectProperty adapter)
        {
            if (Empty) return;
            var world = World.DefaultGameObjectInjectionWorld;
            if (!Command.IsMultiplayerActive || adapter == null || world == null || !world.IsCreated ||
                !NetworkInterface.Instance.LocalPlayer.CanEdit)
            {
                Clear();
                return;
            }
            if (!CityPatchGuard.ShouldSend() || !ToolSyncState.CanCompareWorld || ToolSyncState.RemoteFrame ||
                ToolSyncState.Outbox.Count != 0 || ToolSyncState.PendingLocalAction != null) return;
            var local = NetworkInterface.Instance.LocalPlayer;
            bool Submit(IReadOnlyList<(Entity Target, byte[] Value)> batch)
            {
                uint seq = ToolSyncState.NextActionSeq;
                if (!ModChanges.TrySubmitBatch(schema, batch)) return false;
                _receipt = ToolSyncState.History.Entries.LastOrDefault(e =>
                    e.Author == local.PlayerId && e.ActionSeq == seq && e.ToolName == schema);
                return true;
            }
            try
            {
                var em = world.EntityManager;
                if (!Flush(ToolSyncState.Session, local.NowMs, target => adapter.Read(em, target),
                    Submit, _receipt?.Result == "applied"))
                    Log.Warn($"[ModChanges] Could not queue {schema}.");
            }
            catch (Exception ex)
            {
                Log.Warn($"[ModChanges] Cannot submit {schema}: {ex.GetBaseException().Message}");
            }
        }
    }
}
