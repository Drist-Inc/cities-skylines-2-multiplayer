using System;
using System.Collections.Generic;
using CS2M.API.Commands;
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
            Revision = 0;
            _entries.Clear();
            _changes.Clear();
            _targets.Clear();
            _expiredThrough = 0;
            _proofChars = 0;
            _decisions.Clear();
            _decisionBytes = 0;
            _bytes = 0;
        }

        public Entry Append(ToolActionCommand cmd, Func<CommandBase, byte[]> encode)
        {
            cmd.Revision = checked(Revision + 1);
            byte[] action = encode(cmd);
            byte[] receipt = cmd.SenderId == 0 ? null : cmd.AwaitHost ? action : encode(new EntityNetIdBindCommand
            {
                ActionSeq = cmd.ActionSeq, Revision = cmd.Revision, Bindings = cmd.AssignedBindings
            });
            var entry = new Entry(cmd.Revision, cmd.SenderId, cmd.ActionSeq, action, receipt);
            Revision = cmd.Revision;
            RecordTargets(cmd.References);
            _entries.Enqueue(entry);
            _bytes += entry.Size;
            while (_entries.Count > _maxActions || _bytes > _maxBytes)
            {
                var oldest = _entries.Dequeue();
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
            _decisionBytes += packet.Length;
            while (_decisions.Count > _maxActions || _decisionBytes > _maxBytes)
                _decisionBytes -= _decisions.Dequeue().packet.Length;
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
            var victims = new HashSet<ulong>();
            if (allRemoved)
                foreach (var def in cmd.Definitions) victims.Add(def.OriginalNetId);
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

        public bool TryGetReceipt(int author, uint actionSeq, out byte[] receipt)
        {
            foreach (var decision in _decisions)
            {
                if (decision.author != author || decision.seq != actionSeq) continue;
                receipt = decision.packet;
                return true;
            }
            foreach (var entry in _entries)
            {
                if (entry.Author != author || entry.ActionSeq != actionSeq || entry.Receipt == null) continue;
                receipt = entry.Receipt;
                return true;
            }
            receipt = null;
            return false;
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
        private readonly List<(long revision, string reason)> _failures = new();
        private long _observed;
        private long _retryAt;
        private int _requests;
        public long ReceivedThrough { get; private set; }
        public long AppliedThrough { get; private set; }
        // Includes failed replays. Only a fresh selection with its own complete
        // identity checks can use this as a conflict boundary, never as an ACK.
        internal long ProcessedThrough => _processedThrough;
        public long FailedRevision { get; private set; }
        public string FailureReason { get; private set; }
        private long _processedThrough;
        public bool HasGap => _observed > ReceivedThrough;

        public void Reset(long snapshot)
        {
            _observed = ReceivedThrough = AppliedThrough = _processedThrough = snapshot;
            FailedRevision = 0;
            FailureReason = null;
            _failures.Clear();
            _requests = 0;
            _retryAt = 0;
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
            revision == _processedThrough && !HasGap && ReceivedThrough == revision;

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
            if (FailedRevision == 0 || HasGap || revision != ReceivedThrough || _processedThrough != revision)
                return false;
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
            if (!HasGap) _requests = 0;
            return true;
        }

        public bool ShouldRequest(long nowMs)
        {
            if (!HasGap || nowMs < _retryAt || _requests >= 3) return false;
            _retryAt = nowMs + (1500L << _requests++);
            return true;
        }
    }
}
