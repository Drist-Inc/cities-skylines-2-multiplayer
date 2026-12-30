using System;
using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;

namespace CS2M.Networking
{
    // One ordered log for a single host session. Serialized records are shared by all peers.
    internal sealed class ConstructionJournal
    {
        internal readonly struct Entry
        {
            public readonly long Revision;
            public readonly int Author;
            public readonly uint ActionSeq;
            public readonly byte[] Action;
            public readonly byte[] Receipt;
            public int Size => Action.Length + (ReferenceEquals(Action, Receipt) ? 0 : Receipt?.Length ?? 0);

            public Entry(long revision, int author, uint actionSeq, byte[] action, byte[] receipt)
            {
                Revision = revision;
                Author = author;
                ActionSeq = actionSeq;
                Action = action;
                Receipt = receipt;
            }

            // During a reload even the author's local preview is replaced.
            public byte[] ForPlayer(int player, long joinedThrough) =>
                player == Author && Revision > joinedThrough && Receipt != null ? Receipt : Action;
        }

        private readonly Queue<Entry> _entries = new();
        // A refusal or an already-completed demolition consumes no world revision.
        // Keep those responses separately so retries cannot evict actual edits.
        private readonly Queue<(int author, uint seq, byte[] packet)> _decisions = new();
        // The queues own the packets and their independent eviction budgets.
        // Both fresh edits and retries hit this index on the simulation thread.
        private readonly Dictionary<(int author, uint seq), (byte[] packet, ConstructionResult result, long revision)> _receipts = new();
        private readonly Dictionary<int, (string name, uint last)> _departed = new();
        private readonly Queue<int> _departureOrder = new();
        internal string SessionId { get; private set; } = Guid.NewGuid().ToString("N");
        // The send queue can outlive replay packets. Keep only the two latest
        // revisions per ID, with bounded identity evidence for confirmed deletes.
        // No references to serialized actions, road witnesses or mutable bindings.
        internal const int TargetWindow = ConstructionOutbox.Capacity + ConstructionOutbox.WindowSize;
        internal const int MaxTargetChanges = 65536;
        private const int MaxProofChars = 1024 * 1024;
        private struct Target
        {
            public long Last, Previous;
            public string Key, Detail;
            public int ProofChars => (Key?.Length ?? 0) + (Detail?.Length ?? 0);
        }

        private readonly Queue<(long revision, ulong id)> _changes = new();
        private readonly Dictionary<ulong, Target> _targets = new();
        private long _expiredThrough;
        private int _proofChars;
        private long _decisionBytes;
        private readonly int _maxBytes;
        private readonly int _maxActions;
        private long _bytes;
        public long Revision { get; private set; }

        public ConstructionJournal(int maxActions = 512, int maxBytes = 16 * 1024 * 1024)
        {
            if (maxActions < 1 || maxBytes < 1) throw new ArgumentOutOfRangeException();
            _maxBytes = maxBytes;
            _maxActions = maxActions;
        }

        public void Clear()
        {
            SessionId = Guid.NewGuid().ToString("N");
            _departed.Clear();
            _departureOrder.Clear();
            Revision = 0;
            _entries.Clear();
            _changes.Clear();
            _targets.Clear();
            _expiredThrough = 0;
            _proofChars = 0;
            _decisions.Clear();
            _receipts.Clear();
            _decisionBytes = 0;
            _bytes = 0;
        }

        public Entry Append(ToolActionCommand cmd, Func<CommandBase, byte[]> encode)
        {
            cmd.Revision = checked(Revision + 1);
            byte[] action = encode(cmd);
            byte[] receipt = cmd.SenderId == 0 ? null : cmd.AwaitHost ? action : encode(new EntityNetIdBindCommand
            {
                ActionSeq = cmd.ActionSeq, Revision = cmd.Revision, Bindings = cmd.AssignedBindings, Outcome = cmd.Outcome
            });
            var entry = new Entry(cmd.Revision, cmd.SenderId, cmd.ActionSeq, action, receipt);
            Revision = cmd.Revision;
            RecordTargets(cmd.References);
            _entries.Enqueue(entry);
            if (receipt != null) _receipts[(entry.Author, entry.ActionSeq)] = (receipt, ConstructionResult.Applied, Revision);
            _bytes += entry.Size;
            while (_entries.Count > _maxActions || _bytes > _maxBytes)
            {
                var oldest = _entries.Dequeue();
                if (oldest.Receipt != null) ForgetReceipt(oldest.Author, oldest.ActionSeq, oldest.Receipt);
                _bytes -= oldest.Size;
            }
            return entry;
        }

        private void ExpireThrough(long revision)
        {
            if (revision <= _expiredThrough) return;
            _expiredThrough = revision;
            while (_changes.Count > 0 && _changes.Peek().revision <= revision)
            {
                var change = _changes.Dequeue();
                if (!_targets.TryGetValue(change.id, out var target) || target.Last != change.revision) continue;
                _proofChars -= target.ProofChars;
                _targets.Remove(change.id);
            }
        }

        private void RecordTargets(List<EntityNetIdBinding> references)
        {
            ExpireThrough(Revision - TargetWindow);
            if (references == null || references.Count == 0) return;
            // Always evict entire revisions. If a single operation exceeds the
            // budget no request predating it can be checked safely.
            if (references.Count > MaxTargetChanges)
            {
                ExpireThrough(Revision);
                return;
            }
            while (_changes.Count > MaxTargetChanges - references.Count)
                ExpireThrough(_changes.Peek().revision);
            foreach (var reference in references)
            {
                if (reference == null || reference.NetId == 0) continue;
                ulong id = reference.NetId;
                _targets.TryGetValue(id, out var prior);
                if (prior.Last == Revision) continue;
                _proofChars -= prior.ProofChars;
                _targets[id] = new Target { Last = Revision, Previous = prior.Last };
                _changes.Enqueue((Revision, id));
            }
        }

        public byte[] Decide(int author, uint seq, ConstructionResult result, string reason,
            Func<CommandBase, byte[]> encode)
        {
            if (result == ConstructionResult.Applied) throw new ArgumentOutOfRangeException(nameof(result));
            if (TryGetReceipt(author, seq, out byte[] prior)) return prior;
            var packet = encode(new EntityNetIdBindCommand { ActionSeq = seq, Result = result, Reason = reason });
            _decisions.Enqueue((author, seq, packet));
            _receipts[(author, seq)] = (packet, result, 0);
            _decisionBytes += packet.Length;
            while (_decisions.Count > _maxActions || _decisionBytes > _maxBytes)
            {
                var oldest = _decisions.Dequeue();
                ForgetReceipt(oldest.author, oldest.seq, oldest.packet);
                _decisionBytes -= oldest.packet.Length;
            }
            return packet;
        }

        // Keep proof only for explicit deletes whose targets are gone after ModificationEnd.
        // A missing entity by itself is never evidence of a successful earlier demolition.
        public void ConfirmRemovals(ToolActionCommand cmd, Func<ulong, bool> exists)
        {
            if (cmd.Revision <= _expiredThrough || cmd.Revision != Revision || cmd.References == null) return;
            HashSet<ulong> removed = null;
            foreach (var d in cmd.Definitions)
                if (IsDelete(d) && d.OriginalNetId != 0 && !exists(d.OriginalNetId))
                    (removed ??= new HashSet<ulong>()).Add(d.OriginalNetId);
            if (removed == null) return;
            foreach (var target in cmd.References)
            {
                if (target == null || !removed.Contains(target.NetId) ||
                    !_targets.TryGetValue(target.NetId, out var change) || change.Last != Revision ||
                    change.Key != null || string.IsNullOrEmpty(target.CanonicalKey) ||
                    target.CanonicalKey.Length > 1024 || target.Detail?.Length > 128) continue;
                change.Key = target.CanonicalKey;
                change.Detail = target.Detail;
                // A missing proof rejects a duplicate. It never allows a second deletion.
                if (change.ProofChars > MaxProofChars - _proofChars) continue;
                _proofChars += change.ProofChars;
                _targets[target.NetId] = change;
            }
        }

        private static bool IsDelete(SerializedToolDefinition d) =>
            (d.Flags & (uint)Game.Tools.CreationFlags.Delete) != 0;

        // Compare only the dependencies of this edit. Independent neighbourhoods can
        // progress concurrently. Evicted history cannot establish a safe precondition.
        public ConstructionResult CheckTargets(ToolActionCommand cmd, Func<ulong, bool> exists, out string reason)
        {
            reason = null;
            if (cmd.BaseRevision < 0 || cmd.BaseRevision > Revision)
            {
                reason = "Invalid construction revision";
                return ConstructionResult.Rejected;
            }
            if (cmd.References == null || cmd.References.Count == 0 || cmd.BaseRevision == Revision)
                return ConstructionResult.Applied;
            if (cmd.BaseRevision < _expiredThrough)
            {
                reason = "Target history expired";
                return ConstructionResult.Rejected;
            }
            bool allRemoved = cmd.Definitions.Count > 0 && cmd.Definitions.TrueForAll(IsDelete);
            HashSet<ulong> victims = null;
            if (allRemoved)
            {
                victims = new HashSet<ulong>();
                foreach (var def in cmd.Definitions) victims.Add(def.OriginalNetId);
            }
            ulong changed = 0;
            foreach (var target in cmd.References)
            {
                ulong id = target.NetId;
                bool touched = _targets.TryGetValue(id, out var change) && change.Last > cmd.BaseRevision;
                if (touched) changed = id;
                if (allRemoved && victims.Remove(id))
                    allRemoved = touched && change.Previous <= cmd.BaseRevision && change.Key != null &&
                        !exists(id) && change.Key == target.CanonicalKey && change.Detail == target.Detail;
            }
            if (allRemoved && victims.Count == 0) return ConstructionResult.AlreadyRemoved;
            if (changed == 0) return ConstructionResult.Applied;
            reason = $"Target #{changed} changed since revision {cmd.BaseRevision}";
            return ConstructionResult.Rejected;
        }

        private void ForgetReceipt(int author, uint seq, byte[] packet)
        {
            if (_receipts.TryGetValue((author, seq), out var current) && ReferenceEquals(current.packet, packet))
                _receipts.Remove((author, seq));
        }

        public bool TryGetReceipt(int author, uint actionSeq, out byte[] receipt)
        {
            bool found = _receipts.TryGetValue((author, actionSeq), out var item);
            receipt = item.packet;
            return found;
        }

        internal void Depart(int id, string name, uint last)
        {
            if (id <= 0 || _departed.ContainsKey(id)) return;
            if (_departureOrder.Count >= 64) _departed.Remove(_departureOrder.Dequeue());
            _departureOrder.Enqueue(id);
            _departed.Add(id, (name, last));
        }

        // The ordered channel fences earlier edits. An evicted receipt is never proof
        // that the edit failed. Only sequences beyond the high water mark are absent.
        internal ReviewResult Review(int sender, string name, uint last, int author, uint seq, out long revision)
        {
            revision = 0;
            if (seq == 0 || sender <= 0 || author <= 0) return ReviewResult.Unknown;
            if (author != sender)
            {
                if (!_departed.TryGetValue(author, out var old) || old.name != name) return ReviewResult.Unknown;
                last = old.last;
            }
            if (_receipts.TryGetValue((author, seq), out var item))
            {
                revision = item.revision;
                return item.result == ConstructionResult.Rejected ? ReviewResult.Rejected : ReviewResult.Applied;
            }
            return seq > last ? ReviewResult.Missing : ReviewResult.Unknown;
        }

        public bool TryReplay(long after, int player, long joinedThrough, Action<byte[]> send)
        {
            if (after < 0 || after > Revision || after < Revision - _entries.Count) return false;
            foreach (var entry in _entries)
                if (entry.Revision > after) send(entry.ForPlayer(player, joinedThrough));
            return true;
        }
    }

    // Only contiguous commands can enter the ECS queue. A dropped tail is recovered
    // from the same journal as a hole in the middle, even when simulation is paused.
    internal sealed class ConstructionReceiver
    {
        internal const string IncompleteBindings = "Incomplete construction bindings";
        internal const string OutcomeMismatch = "ECS result differs from host";
        private const long FirstRetryMs = 1500;
        private readonly List<(long revision, string reason)> _failures = new();
        private long _observed;
        private long _lastRequest = -FirstRetryMs;
        private int _requests;
        private bool _historyExpired, _warned;
        public long ReceivedThrough { get; private set; }
        public long AppliedThrough { get; private set; }
        // Includes failed replays. Only a fresh selection with its own complete
        // identity checks can use this as a conflict boundary, never as an ACK.
        internal long ProcessedThrough => _processedThrough;
        public long FailedRevision { get; private set; }
        public string FailureReason { get; private set; }
        internal long PendingOutcome { get; set; }
        internal bool CheckingOutcome => PendingOutcome > 0 && FailureReason == OutcomeMismatch &&
            CanRetryCreation(PendingOutcome);
        private long _processedThrough;
        public bool HasGap => _observed > ReceivedThrough;
        // Include holes seen before a dependent UI action arrived. Later edits
        // must not move this action's prerequisite as the queue drains.
        internal long ObservedThrough => _observed;
        internal bool CanCompare(long revision) =>
            !HasGap && revision == ReceivedThrough && revision == _processedThrough;

        public void Reset(long snapshot)
        {
            _observed = ReceivedThrough = AppliedThrough = _processedThrough = snapshot;
            FailedRevision = 0;
            PendingOutcome = 0;
            FailureReason = null;
            _failures.Clear();
            _requests = 0;
            _lastRequest = -FirstRetryMs;
            _historyExpired = _warned = false;
        }

        // Called only after ModificationEnd or a receipt has been checked. Keep the
        // first hole visible even if unrelated later operations succeeded locally.
        public void Complete(long revision, string failure = null)
        {
            if (revision <= _processedThrough || revision > ReceivedThrough) return;
            if (revision != _processedThrough + 1) failure = "Skipped local construction";
            if (failure != null && (_failures.Count == 0 || _failures[_failures.Count - 1].reason == IncompleteBindings))
            {
                // A failed replay can only be cleared by a verified world comparison.
                // Bound the recoverable prefix alongside the 32-entry ECS repair queue.
                _failures.Add((_processedThrough + 1, _failures.Count >= 32 ? "Binding repair queue exhausted" : failure));
            }
            _processedThrough = revision;
            RecalculateApplied();
        }

        private void RecalculateApplied()
        {
            FailedRevision = _failures.Count == 0 ? 0 : _failures[0].revision;
            FailureReason = _failures.Count == 0 ? null : _failures[0].reason;
            AppliedThrough = FailedRevision == 0 ? _processedThrough : FailedRevision - 1;
        }

        public void ConfirmBindings(long revision)
        {
            _failures.RemoveAll(f => f.revision == revision && f.reason == IncompleteBindings);
            RecalculateApplied();
        }

        internal bool CanRetryCreation(long revision) =>
            revision > 0 && _failures.Count == 1 && FailedRevision == revision &&
            CanCompare(revision);

        internal void CompleteCreationRetry(long revision, bool bound)
        {
            // ApplyTool has already run. A newer received (still queued) command
            // must not hide this outcome or be acknowledged by this repair.
            if (revision <= 0 || _failures.Count != 1 || FailedRevision != revision ||
                revision != _processedThrough) return;
            if (bound) _failures.Clear();
            else _failures[0] = (revision, IncompleteBindings);
            RecalculateApplied();
        }

        // Never jump over an outstanding preview or apply an old repair to a newer world.
        internal bool ConfirmCompleteBindings(long revision) =>
            _failures.TrueForAll(f => f.reason == IncompleteBindings) && ConfirmRepair(revision);

        public bool ConfirmRepair(long revision)
        {
            if (FailedRevision == 0 || !CanCompare(revision)) return false;
            _failures.Clear();
            RecalculateApplied();
            return true;
        }

        public void Observe(long revision) => _observed = Math.Max(_observed, revision);

        public bool Accept(long revision)
        {
            Observe(revision);
            if (revision <= ReceivedThrough || revision != ReceivedThrough + 1) return false;
            ReceivedThrough = revision;
            // A partial replay moves the first missing revision. Keep the host
            // cooldown, but don't carry a long backoff over to the next hole.
            _requests = 0;
            _historyExpired = false;
            if (!HasGap) _warned = false;
            return true;
        }

        public bool ShouldRequest(long nowMs)
        {
            if (!HasGap || _historyExpired) return false;
            long delay = _requests switch { 0 or 1 => FirstRetryMs, 2 => 3000, _ => 15000 };
            if (nowMs - _lastRequest < delay) return false;
            _lastRequest = nowMs;
            if (_requests < 4) ++_requests;
            return true;
        }

        internal bool WarnIfStalled(long nowMs)
        {
            if (!HasGap || _historyExpired || _warned || _requests < 3 ||
                (_requests == 3 && nowMs - _lastRequest < 6000)) return false;
            _warned = true;
            return true;
        }

        internal bool MarkHistoryExpired(long afterRevision)
        {
            if (!HasGap || _requests == 0 || _historyExpired || afterRevision != ReceivedThrough) return false;
            _historyExpired = true;
            return true;
        }
    }
}
