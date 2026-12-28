using System;
using System.Collections.Generic;

namespace CS2M.Systems
{
    // Standalone trees keep their horizontal placement until removal or rebind.
    // Their sector slots also store the hashes needed for subtraction. Keep a
    // dense handle list for liveness checks when Unity's tree order changes.
    internal sealed class TreeChecksums<T>
    {
        private readonly SectorTable _sectors;
        private Dictionary<T, (int slot, ulong id)> _slots = new();
        private readonly List<T> _handles = new();
        private int? _checkedVersion;
        internal int Count => _handles.Count;
        internal T this[int index] => _handles[index];
        internal ulong Xor { get; private set; }
        internal ulong Sum { get; private set; }

        internal TreeChecksums(SectorTable sectors) => _sectors = sectors;

        internal void Reserve(int capacity)
        {
            if (Count != 0 || capacity <= _handles.Capacity) return;
            _handles.Capacity = capacity;
            _slots = new Dictionary<T, (int, ulong)>(capacity);
        }

        internal bool Contains(T entity) => _slots.ContainsKey(entity);
        internal bool NeedsCheck(int orderVersion) => _checkedVersion != orderVersion;
        internal void Checked(int orderVersion) => _checkedVersion = orderVersion;

        internal void Add(T entity, ulong id, ulong fingerprint)
        {
            if (id == 0) throw new ArgumentOutOfRangeException(nameof(id));
            if (fingerprint == 0) throw new ArgumentOutOfRangeException(nameof(fingerprint));
            _slots.Add(entity, (Count, id));
            _handles.Add(entity);
            Xor ^= fingerprint;
            Sum = unchecked(Sum + fingerprint);
            _sectors.StageTree(id, fingerprint);
        }

        internal bool Remove(T entity)
        {
            if (!_slots.TryGetValue(entity, out var item)) return false;
            int last = Count - 1;
            if (item.slot != last)
            {
                var moved = _handles[last];
                _handles[item.slot] = moved;
                _slots[moved] = (item.slot, _slots[moved].id);
            }
            _handles.RemoveAt(last);
            _slots.Remove(entity);
            ulong hash = _sectors.StageTree(item.id, 0);
            Xor ^= hash;
            Sum = unchecked(Sum - hash);
            return true;
        }

        internal void Reset()
        {
            _slots.Clear();
            _handles.Clear();
            _checkedVersion = null;
            Xor = Sum = 0;
            _sectors.Reset();
        }
    }
}
