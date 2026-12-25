using System.Collections.Generic;

namespace CS2M.Networking
{
    // Pre-applied tools need their local entity handles even if a receipt arrives
    // after retransmissions stop. Only active batches block world comparison.
    internal sealed class LocalConstructionBatches<T>
    {
        private readonly Dictionary<uint, List<T>> _pending = new();
        private readonly Dictionary<uint, List<T>> _late = new();
        private readonly Queue<uint> _expired = new();
        private const int LateLimit = 256;
        private const int EntityLimit = 16384;
        private int _entities;

        internal int Count => _pending.Count;

        internal void Add(uint seq, List<T> batch) => _pending.Add(seq, batch);

        internal List<T> Take(uint seq)
        {
            if (_pending.TryGetValue(seq, out var batch))
            {
                _pending.Remove(seq);
                return batch;
            }
            if (!_late.TryGetValue(seq, out batch)) return null;
            _late.Remove(seq);
            _entities -= batch.Count;
            return batch;
        }

        internal void Expire(uint seq)
        {
            if (!_pending.TryGetValue(seq, out var batch)) return;
            _pending.Remove(seq);
            if (batch.Count > EntityLimit) return;
            while (_expired.Count >= LateLimit || _entities + batch.Count > EntityLimit)
            {
                uint oldest = _expired.Dequeue();
                if (!_late.TryGetValue(oldest, out var old)) continue;
                _late.Remove(oldest);
                _entities -= old.Count;
            }
            _late.Add(seq, batch);
            _expired.Enqueue(seq);
            _entities += batch.Count;
        }

        internal void Clear()
        {
            _pending.Clear();
            _late.Clear();
            _expired.Clear();
            _entities = 0;
        }
    }
}
