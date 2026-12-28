using System.Collections.Generic;

namespace CS2M.Networking
{
    // Pre-applied tools need their local entity handles even if a receipt arrives
    // after retransmissions stop. Only active batches block world comparison.
    internal sealed class LocalConstructionBatches<T>
    {
        private readonly Dictionary<uint, List<T>> _pending = new();
        private readonly Dictionary<uint, LinkedListNode<(uint seq, List<T> batch)>> _late = new();
        private readonly LinkedList<(uint seq, List<T> batch)> _expired = new();
        internal const int LateLimit = 256;
        internal const int EntityLimit = 16384;
        private int _entities;

        internal int Count => _pending.Count;

        internal void Add(uint seq, List<T> batch)
        {
            if (_late.ContainsKey(seq)) throw new System.ArgumentException("Duplicate construction sequence");
            _pending.Add(seq, batch);
        }

        internal List<T> Take(uint seq)
        {
            if (_pending.TryGetValue(seq, out var batch))
            {
                _pending.Remove(seq);
                return batch;
            }
            return _late.TryGetValue(seq, out var node) ? RemoveLate(node) : null;
        }

        private List<T> RemoveLate(LinkedListNode<(uint seq, List<T> batch)> node)
        {
            _late.Remove(node.Value.seq);
            _expired.Remove(node);
            _entities -= node.Value.batch.Count;
            return node.Value.batch;
        }

        // A late receipt can wait behind many remote previews. Its batch must
        // survive subsequent timeouts until that receipt reaches the FIFO head.
        internal void Received(uint seq)
        {
            if (_late.TryGetValue(seq, out var node)) _pending.Add(seq, RemoveLate(node));
        }

        internal void Expire(uint seq)
        {
            if (!_pending.TryGetValue(seq, out var batch)) return;
            _pending.Remove(seq);
            if (batch.Count > EntityLimit) return;
            while (_expired.Count >= LateLimit || _entities + batch.Count > EntityLimit)
                RemoveLate(_expired.First);
            _late.Add(seq, _expired.AddLast((seq, batch)));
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
