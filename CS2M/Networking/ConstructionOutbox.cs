using System;
using System.Collections.Generic;
using CS2M.Commands.Data.Tools;

namespace CS2M.Networking
{
    // One session only. A map reload replaces all speculative changes, so an old
    // request must never be resubmitted against the new snapshot.
    internal sealed class ConstructionOutbox
    {
        private sealed class Request
        {
            internal ToolActionCommand Action;
            internal long Due;
            internal int Retries;
        }

        private readonly SortedDictionary<uint, Request> _pending = new();
        private const int MaxRetries = 3;

        public void Track(ToolActionCommand action, long now)
        {
            _pending.Add(action.ActionSeq, new Request { Action = action, Due = now + 2000 });
        }

        public void Reset() => _pending.Clear();
        public void Acknowledge(uint seq) => _pending.Remove(seq);

        // Pace retries to one per update even after a long render stall.
        public void Poll(long now, Action<ToolActionCommand> resend, Action<uint> expired)
        {
            if (_pending.Count == 0) return;
            foreach (var pair in _pending)
            {
                var request = pair.Value;
                if (request.Due > now) continue;
                if (request.Retries == MaxRetries)
                {
                    _pending.Remove(pair.Key);
                    expired(pair.Key);
                }
                else
                {
                    request.Due = now + (2000L << ++request.Retries);
                    resend(request.Action);
                }
                return;
            }
        }
    }
}
