using System;
using System.Collections.Generic;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Systems;

namespace CS2M.Networking
{
    // Kept only in memory. An address or a city name can refer to a different
    // world after a restart. Only the same running host can vouch for a request.
    internal sealed class ConstructionReview
    {
        private sealed class Entry
        {
            internal ToolActionCommand Action;
            internal ConstructionEvent Location;
            internal bool Unsent;
        }

        private readonly Queue<Entry> _queue = new();
        private string _session, _name;
        private long _deadline;
        internal CameraBookmark? View;
        internal bool HasSession => !string.IsNullOrEmpty(_session);
        internal int Count => _queue.Count;
        internal string State { get; private set; } = "";
        internal ConstructionEvent First => Count == 0 ? null : _queue.Peek().Location;
        internal bool RetryAllowed => State is "missing" or "declined";

        internal bool Enter(string session, string name)
        {
            bool same = HasSession && session == _session && name == _name;
            _session = session;
            _name = name;
            if (!same)
            {
                _queue.Clear();
                View = null;
            }
            StartNext();
            return same;
        }

        internal void Interrupt(ConstructionOutbox outbox)
        {
            outbox.Interrupt(Remember);
            StartNext();
        }

        private void StartNext()
        {
            State = Count == 0 ? "" : _queue.Peek().Unsent ? "missing" : "query";
        }

        internal void Remember(ToolActionCommand action, bool sent)
        {
            if (!HasSession || action == null || action.ActionSeq == 0) return;
            var row = new ConstructionEvent
            {
                Author = action.SenderId, ActionSeq = action.ActionSeq, ToolName = action.ToolName
            };
            row.Locate(action);
            _queue.Enqueue(new Entry { Action = action, Location = row, Unsent = !sent });
            if (Count == 1) StartNext();
        }

        internal void Poll(long now, Action<ActionReviewCommand> send)
        {
            if (State == "waiting" && now >= _deadline) State = "unknown";
            if (State != "query") return;
            var row = First;
            _deadline = now + 8000;
            State = "waiting";
            send(new ActionReviewCommand { Author = row.Author, Sequence = row.ActionSeq });
        }

        internal void CheckAgain()
        {
            if (State == "unknown") State = "query";
        }

        internal void Receive(ActionReviewCommand answer, ConstructionHistory history)
        {
            if (State is not ("waiting" or "unknown") ||
                answer.Sequence != First.ActionSeq || answer.Author != First.Author) return;
            switch (answer.Result)
            {
                case ReviewResult.Applied:
                    Finish(history, "applied", answer.Revision);
                    break;
                case ReviewResult.Missing:
                    State = "missing";
                    break;
                case ReviewResult.Rejected:
                    State = "declined";
                    history.Finish(First.Author, First.ActionSeq, 0, "rejected");
                    break;
                default:
                    State = "unknown";
                    break;
            }
        }

        internal void Skip(ConstructionHistory history)
        {
            if (Count != 0 && State is not ("waiting" or "query")) Finish(history, "skipped");
        }

        private void Finish(ConstructionHistory history, string status, long revision = 0)
        {
            var row = First;
            history.Finish(row.Author, row.ActionSeq, revision, status);
            _queue.Dequeue();
            StartNext();
        }

        internal bool Retry(int playerId, ConstructionHistory history, Func<ToolActionCommand, bool> valid,
            Func<ToolActionCommand, bool> enqueue)
        {
            if (!RetryAllowed || playerId <= 0) return false;
            var old = _queue.Peek().Action;
            // Keep the selection-time revision and identity proofs. Re-basing
            // would let an old click target a recently replaced entity.
            var request = new ToolActionCommand
            {
                SenderId = playerId, AwaitHost = true, ToolName = old.ToolName,
                References = old.References, Definitions = old.Definitions, Removal = old.Removal, EditKind = old.EditKind,
                BaseRevision = old.BaseRevision, ActionSeq = ToolSyncState.NextActionSeq++
            };
            if (!valid(request))
            {
                State = "changed";
                return false;
            }
            if (!enqueue(request)) return false;
            Finish(history, "retried");
            return true;
        }

        internal void Retry(LocalPlayer local, ToolSyncReplaySystem replay)
        {
            if (local.PlayerType != PlayerType.CLIENT || !local.CanEdit || local.Resync.Checking ||
                !ToolSyncState.CanCompareWorld || replay == null || local.Construction.HasGap ||
                local.Construction.AppliedThrough != local.Construction.ReceivedThrough) return;
            Retry(local.PlayerId, ToolSyncState.History,
                cmd => cmd.BaseRevision <= local.Construction.AppliedThrough &&
                       ToolSyncState.Guard.GetRejection(cmd, true) == null && replay.ValidateReferences(cmd) == null &&
                       (cmd.Removal == AreaRemoval.None || replay.ValidPanelTarget(cmd, out _)),
                cmd => ToolSyncState.QueueLocalRequest(cmd, PlayerType.CLIENT, local.NowMs, reviewing: true));
        }
    }
}
