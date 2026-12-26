using System.Collections.Generic;
using Unity.Entities;

namespace CS2M.Systems
{
    // Collect only actual handles in existing bulk-registration passes. Holding a
    // dictionary enumerator across frames would break on a concurrent construction
    // edit. Iterating NetIds would be unbounded for sparse or imported registries.
    internal sealed class EntityKindWarmup
    {
        internal const int Threshold = 4096;
        internal const int Limit = 524288;
        private const int PageSize = 1024;
        private readonly Queue<Entity[]> _pages = new();
        private Entity[] _tail;
        private int _read, _write;
        private int _lastFrame = -1;
        internal int Count { get; private set; }

        internal void Add(Entity entity)
        {
            if (Count >= Limit) return; // the regular checksum handles any remainder
            if (_tail == null || _write == PageSize)
            {
                _tail = new Entity[PageSize];
                _pages.Enqueue(_tail);
                _write = 0;
            }
            _tail[_write++] = entity;
            Count++;
        }

        internal bool BeginFrame(int frame)
        {
            if (Count == 0 || _lastFrame == frame) return false;
            _lastFrame = frame;
            return true;
        }

        internal Entity Take()
        {
            Entity current = _pages.Peek()[_read++];
            if (--Count == 0 || _read == PageSize)
            {
                _pages.Dequeue();
                _read = 0;
                if (Count == 0) _tail = null;
            }
            return current;
        }

        internal void Reset()
        {
            _pages.Clear();
            _tail = null;
            _read = _write = Count = 0;
            _lastFrame = -1;
        }
    }
}
