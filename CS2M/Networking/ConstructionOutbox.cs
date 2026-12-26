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
            internal HashSet<ulong> Removals;
            internal long Due;
            internal int Retries;
            internal bool Received;
        }

        internal const int WindowSize = 16;
        internal const int Capacity = 4096;
        private readonly Queue<Request> _waiting = new();
        private readonly SortedDictionary<uint, Request> _sent = new();
        private readonly HashSet<uint> _sequences = new();
        private readonly Dictionary<HashSet<ulong>, int> _removals = new(HashSet<ulong>.CreateSetComparer());
        private readonly Queue<(long rejectedAt, long baseRevision, HashSet<ulong> targets)> _rejected = new();
        private bool _pumping;
        private const int MaxRetries = 3;
        private const long RejectionDelayMs = 2000;
        private const int MaxRecentRejections = 256;
        public int Count => _sequences.Count;
        public int InFlight => _sent.Count;
        public bool CanQueue => Count < Capacity;

        // A shared endpoint or parent isn't a shared demolition. Only compare the
        // full set of actual victims, independent of order and duplicate definitions.
        private static HashSet<ulong> RemovalTargets(ToolActionCommand action)
        {
            if (action?.AwaitHost != true || action.Definitions == null) return null;
            HashSet<ulong> targets = null;
            foreach (var def in action.Definitions)
            {
                if (def == null) return null;
                if ((def.Flags & (uint)Game.Tools.CreationFlags.Delete) == 0) continue;
                if (def.OriginalNetId == 0) return null;
                (targets ??= new HashSet<ulong>()).Add(def.OriginalNetId);
            }
            return targets;
        }

        private void TrimRejections(long now)
        {
            while (_rejected.Count > 0 && now - _rejected.Peek().rejectedAt >= RejectionDelayMs)
                _rejected.Dequeue();
        }

        public bool IsAwaitingRemoval(ToolActionCommand action, long now = 0)
        {
            if (action == null || (_removals.Count == 0 && _rejected.Count == 0)) return false;
            return IsDuplicate(RemovalTargets(action), action.BaseRevision, now);
        }

        private bool IsDuplicate(HashSet<ulong> targets, long revision, long now)
        {
            if (targets == null) return false;
            if (_removals.ContainsKey(targets)) return true;
            TrimRejections(now);
            foreach (var rejection in _rejected)
                if (rejection.baseRevision == revision && rejection.targets.SetEquals(targets)) return true;
            return false;
        }

        private Request Remember(ToolActionCommand action, HashSet<ulong> targets)
        {
            if (!_sequences.Add(action.ActionSeq)) throw new ArgumentException("Duplicate construction sequence");
            if (targets != null)
            {
                _removals.TryGetValue(targets, out int count);
                _removals[targets] = count + 1;
            }
            return new Request { Action = action, Removals = targets };
        }

        // Legacy caller already sent the packet. New requests always use Enqueue
        // so nothing overtakes an older action waiting for a send slot.
        public void Track(ToolActionCommand action, long now)
        {
            var request = Remember(action, RemovalTargets(action));
            request.Due = now + 2000;
            _sent.Add(action.ActionSeq, request);
        }

        public bool Enqueue(ToolActionCommand action, long now)
        {
            if (!CanQueue || action == null || action.ActionSeq == 0 || _sequences.Contains(action.ActionSeq))
                return false;
            var targets = RemovalTargets(action);
            if (IsDuplicate(targets, action.BaseRevision, now)) return false;
            _waiting.Enqueue(Remember(action, targets));
            return true;
        }

        public void Pump(long now, Action<ToolActionCommand> send)
        {
            if (_pumping || _waiting.Count == 0 || InFlight >= WindowSize) return;
            _pumping = true;
            try
            {
                // Even a synchronous test transport cannot drain thousands of
                // actions in one tick. Retry time starts when actually dispatched.
                int budget = WindowSize - InFlight;
                while (budget-- > 0 && _waiting.Count > 0 && InFlight < WindowSize)
                {
                    var request = _waiting.Peek();
                    uint seq = request.Action.ActionSeq;
                    request.Due = now + 2000;
                    _sent.Add(seq, request);
                    try
                    {
                        send(request.Action);
                    }
                    catch
                    {
                        // Keep an unsent head in place. A synchronous receipt or
                        // session reset inside the callback must still take effect.
                        if (_waiting.Count != 0 && _waiting.Peek() == request)
                        {
                            if (request.Received || !_sent.Remove(seq)) _waiting.Dequeue();
                        }
                        throw;
                    }
                    if (_waiting.Count == 0 || _waiting.Peek() != request) break; // reset while sending
                    _waiting.Dequeue();
                }
            }
            finally { _pumping = false; }
        }

        // The host committed this edit, but the client may still have queued work
        // before ApplyTool. Suppress further sends until the local commit releases it.
        public bool MarkReceived(uint seq)
        {
            if (!_sent.TryGetValue(seq, out var request) || request.Received || !request.Action.AwaitHost)
                return false;
            request.Received = true;
            return true;
        }

        public bool Reject(uint seq, long now, string reason)
        {
            // A stale negative receipt cannot cancel an accepted replay. Cooldown
            // depends only on the target set and revision, never on server text.
            if (!_sent.TryGetValue(seq, out var request) || request.Received) return false;
            Acknowledge(seq);
            if (request.Removals != null)
            {
                TrimRejections(now);
                if (_rejected.Count == MaxRecentRejections) _rejected.Dequeue();
                _rejected.Enqueue((now, request.Action.BaseRevision, request.Removals));
            }
            return true;
        }

        public void Reset()
        {
            _waiting.Clear();
            _sent.Clear();
            _sequences.Clear();
            _removals.Clear();
            _rejected.Clear();
        }

        public bool Acknowledge(uint seq)
        {
            if (!_sent.TryGetValue(seq, out var request)) return false;
            _sent.Remove(seq);
            _sequences.Remove(seq);
            var targets = request.Removals;
            if (targets != null)
            {
                int count = _removals[targets];
                if (count == 1) _removals.Remove(targets);
                else _removals[targets] = count - 1;
            }
            return true;
        }

        // Pace retries to one per update even after a long render stall.
        public void Poll(long now, Action<ToolActionCommand> resend, Action<uint> expired)
        {
            Pump(now, resend);
            foreach (var pair in _sent)
            {
                var request = pair.Value;
                if (request.Received || request.Due > now) continue;
                if (request.Retries == MaxRetries)
                {
                    Acknowledge(pair.Key);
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
