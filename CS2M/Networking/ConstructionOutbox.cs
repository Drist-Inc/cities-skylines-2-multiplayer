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
            internal bool Destructive;
        }

        internal const int WindowSize = 16;
        internal const int Capacity = 4096;
        private readonly Queue<Request> _waiting = new();
        private readonly SortedDictionary<uint, Request> _sent = new();
        private readonly HashSet<uint> _sequences = new();
        private readonly Dictionary<HashSet<ulong>, int> _removals = new(HashSet<ulong>.CreateSetComparer());
        private readonly Queue<(long rejectedAt, long baseRevision, HashSet<ulong> targets)> _rejected = new();
        private ToolActionCommand _pendingLocal;
        // A transport can throw after handing the packet to the socket. Keep
        // the sequence eligible for a receipt but do not let newer edits pass.
        private Request _blocked;
        private readonly Action<string> _warn;
        private bool _pumping;
        private const int MaxRetries = 3;
        private const long RejectionDelayMs = 2000;
        private const int MaxRecentRejections = 256;
        public int Count => _sequences.Count;
        public int InFlight => _sent.Count - (_blocked == null ? 0 : 1);
        public bool CanQueue => Count < Capacity;
        internal uint FirstPending
        {
            get
            {
                foreach (var request in _sent.Values)
                    if (!request.Received) return request.Action.ActionSeq;
                return _waiting.Count > 0 ? _waiting.Peek().Action.ActionSeq : 0;
            }
        }

        internal ConstructionOutbox(Action<string> warn = null) => _warn = warn ?? Log.Warn;

        // A shared endpoint or parent isn't a shared demolition. Only compare the
        // full set of actual victims, independent of order and duplicate definitions.
        private static HashSet<ulong> RemovalTargets(ToolActionCommand action)
        {
            if (action?.AwaitHost != true || action.Definitions == null) return null;
            HashSet<ulong> targets = null;
            foreach (var def in action.Definitions)
            {
                if (def == null) return null;
                if ((def.Flags & (uint)Game.Tools.CreationFlags.Delete) == 0)
                {
                    // A replacement may remove the same object but build a different
                    // one. Only the bulldozer's auxiliary parent updates can be ignored.
                    if (action.ToolName is not ("Bulldoze Tool" or "BulldozeTool") || def.OriginalNetId == 0)
                        return null;
                    continue;
                }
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
            bool destructive = action.Removal != AreaRemoval.None || action.ToolName is "Bulldoze Tool" or "BulldozeTool" ||
                action.Definitions?.Exists(d => d != null && (d.Flags & (uint)Game.Tools.CreationFlags.Delete) != 0) == true;
            return new Request { Action = action, Removals = targets, Destructive = destructive };
        }

        // Legacy caller already sent the packet. New requests always use Enqueue
        // so nothing overtakes an older action waiting for a send slot.
        public void Track(ToolActionCommand action, long now)
        {
            var request = Remember(action, RemovalTargets(action));
            request.Due = now + (request.Destructive ? 30000 : 2000);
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

        // A zone or brush edit is captured before ApplyTool. Reserve its FIFO
        // position now, but don't dispatch until ModificationEnd has run.
        internal bool ReserveLocal(ToolActionCommand action)
        {
            if (_pendingLocal != null || action?.AwaitHost != false || !Enqueue(action, 0)) return false;
            _pendingLocal = action;
            return true;
        }

        internal bool CommitLocal(ToolActionCommand action)
        {
            if (_pendingLocal == null || !ReferenceEquals(_pendingLocal, action)) return false;
            _pendingLocal = null;
            return true;
        }

        public void Pump(long now, Action<ToolActionCommand> send) => Pump(now, send, false);

        private void Pump(long now, Action<ToolActionCommand> send, bool polling)
        {
            if (_pumping || (_blocked == null && _waiting.Count == 0) || InFlight >= WindowSize) return;
            _pumping = true;
            try
            {
                // Even a synchronous test transport cannot drain thousands of
                // actions in one tick. Retry time starts when actually dispatched.
                int budget = WindowSize - InFlight;
                if (_blocked != null)
                {
                    // Poll uses the normal retry budget below, including expiry.
                    // Explicit Pump callers may retry a transient failure directly.
                    if (polling || _blocked.Destructive || _blocked.Retries == MaxRetries || (_blocked.Retries != 0 && _blocked.Due > now))
                        return;
                    var next = _waiting.Count == 0 ? null : _waiting.Peek();
                    Retry(_blocked, now, send);
                    --budget;
                    if (_waiting.Count == 0 || _waiting.Peek() != next) return;
                }
                while (budget-- > 0 && _waiting.Count > 0 && InFlight < WindowSize)
                {
                    var request = _waiting.Peek();
                    if (ReferenceEquals(request.Action, _pendingLocal)) break;
                    uint seq = request.Action.ActionSeq;
                    request.Due = now + (request.Destructive ? 30000 : 2000);
                    _sent.Add(seq, request);
                    try
                    {
                        send(request.Action);
                    }
                    catch (Exception ex)
                    {
                        if (_waiting.Count != 0 && _waiting.Peek() == request)
                        {
                            _waiting.Dequeue();
                            if (!request.Received && _sent.TryGetValue(seq, out var current) && current == request)
                                _blocked = request;
                        }
                        if (!polling) throw;
                        WarnSendFailure(request, ex);
                        return;
                    }
                    if (_waiting.Count == 0 || _waiting.Peek() != request) break; // reset while sending
                    _waiting.Dequeue();
                }
            }
            finally { _pumping = false; }
        }

        private void WarnSendFailure(Request request, Exception error) =>
            _warn($"[ToolSync] Could not send construction #{request.Action.ActionSeq} " +
                $"(attempt {request.Retries + 1}/{MaxRetries + 1}). {error.Message}");

        private void Retry(Request request, long now, Action<ToolActionCommand> send)
        {
            request.Due = now + (2000L << ++request.Retries);
            send(request.Action);
            if (request == _blocked) _blocked = null;
        }

        // The host committed this edit, but the client may still have queued work
        // before ApplyTool. Suppress further sends until the local commit releases it.
        public bool MarkReceived(uint seq)
        {
            if (!_sent.TryGetValue(seq, out var request) || request.Received || !request.Action.AwaitHost)
                return false;
            request.Received = true;
            if (request == _blocked) _blocked = null;
            return true;
        }

        // A receipt can sit behind another player's preview. Hold its window slot
        // until the local bindings (or rejection) are processed in revision order.
        internal bool AcceptReceipt(EntityNetIdBindCommand receipt, ConstructionReceiver stream, long now)
        {
            if (receipt == null || receipt.ActionSeq == 0) return false;
            uint seq = receipt.ActionSeq;
            bool sent = _sent.TryGetValue(seq, out var request);
            if (sent ? request.Received : _sequences.Contains(seq)) return false;
            if (receipt.Result == ConstructionResult.Applied)
            {
                // After a timeout the outbox entry may already be gone, but the
                // host's contiguous revision and the saved local batch still count.
                if ((sent && request.Action.AwaitHost) || !stream.Accept(receipt.Revision)) return false;
            }
            else
            {
                if (!sent || receipt.Revision != 0) return false;
                if (receipt.Result == ConstructionResult.Rejected) RememberRejection(request, now);
                else if (receipt.Result != ConstructionResult.AlreadyRemoved || request.Removals == null) return false;
            }
            if (sent)
            {
                request.Received = true;
                if (request == _blocked) _blocked = null;
            }
            return true;
        }

        public bool Reject(uint seq, long now, string reason)
        {
            // A stale negative receipt cannot cancel an accepted replay. Cooldown
            // depends only on the target set and revision, never on server text.
            if (!_sent.TryGetValue(seq, out var request) || request.Received) return false;
            Acknowledge(seq);
            RememberRejection(request, now);
            return true;
        }

        private void RememberRejection(Request request, long now)
        {
            if (request.Removals != null)
            {
                TrimRejections(now);
                if (_rejected.Count == MaxRecentRejections) _rejected.Dequeue();
                _rejected.Enqueue((now, request.Action.BaseRevision, request.Removals));
            }
        }

        internal void Interrupt(Action<ToolActionCommand, bool> remember)
        {
            foreach (var request in _sent.Values)
                remember(request.Action, true);
            foreach (var request in _waiting)
                if (!ReferenceEquals(request.Action, _pendingLocal) && !_sent.ContainsKey(request.Action.ActionSeq))
                    remember(request.Action, false);
        }

        public void Reset()
        {
            _waiting.Clear();
            _sent.Clear();
            _sequences.Clear();
            _removals.Clear();
            _rejected.Clear();
            _pendingLocal = null;
            _blocked = null;
        }

        public bool Acknowledge(uint seq)
        {
            if (!_sent.TryGetValue(seq, out var request)) return false;
            _sent.Remove(seq);
            if (request == _blocked) _blocked = null;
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
        public void Poll(long now, Action<ToolActionCommand> resend, Action<uint> expired,
            Action<ToolActionCommand, bool> remember = null)
        {
            Pump(now, resend, true);
            foreach (var pair in _sent)
            {
                var request = pair.Value;
                if (request.Received || request.Due > now) continue;
                if (request.Destructive || request.Retries == MaxRetries)
                {
                    remember?.Invoke(request.Action, true);
                    Acknowledge(pair.Key);
                    expired(pair.Key);
                }
                else
                {
                    try { Retry(request, now, resend); }
                    catch (Exception ex) { WarnSendFailure(request, ex); }
                }
                return;
            }
        }
    }
}
