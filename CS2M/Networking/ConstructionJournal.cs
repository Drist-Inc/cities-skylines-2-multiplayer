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
            public int Size => Action.Length + (Receipt?.Length ?? 0);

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
            _bytes = 0;
        }

        public Entry Append(ToolActionCommand cmd, Func<CommandBase, byte[]> encode)
        {
            cmd.Revision = checked(Revision + 1);
            byte[] action = encode(cmd);
            byte[] receipt = cmd.SenderId == 0 ? null : encode(new EntityNetIdBindCommand
            {
                ActionSeq = cmd.ActionSeq, Revision = cmd.Revision, Bindings = cmd.AssignedBindings
            });
            var entry = new Entry(cmd.Revision, cmd.SenderId, cmd.ActionSeq, action, receipt);
            Revision = cmd.Revision;
            _entries.Enqueue(entry);
            _bytes += entry.Size;
            while (_entries.Count > _maxActions || _bytes > _maxBytes)
                _bytes -= _entries.Dequeue().Size;
            return entry;
        }

        public bool TryGetReceipt(int author, uint actionSeq, out byte[] receipt)
        {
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
        private long _observed;
        private long _retryAt;
        private int _requests;
        public long ReceivedThrough { get; private set; }
        public bool HasGap => _observed > ReceivedThrough;

        public void Reset(long snapshot)
        {
            _observed = ReceivedThrough = snapshot;
            _requests = 0;
            _retryAt = 0;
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
