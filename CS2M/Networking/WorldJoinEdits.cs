using CS2M.Commands.Data.Internal;

namespace CS2M.Networking
{
    // PLAYING permits remote replay. Local edits wait until the host's final
    // checkpoint has also been applied by the game and its panel systems.
    internal sealed class WorldJoinEdits
    {
        private int _transferId, _sent;
        private bool _confirmed, _ackDue;
        internal long Start { get; private set; }
        internal long Target { get; private set; }
        internal bool Ready { get; private set; }

        internal void Begin(int transferId, long snapshot)
        {
            _transferId = transferId;
            _sent = 0;
            Start = Target = snapshot;
            Ready = _confirmed = _ackDue = false;
        }

        internal void Receive(WorldEditsCommand message, ConstructionReceiver edits)
        {
            if (_confirmed || _transferId == 0 || message.TransferId != _transferId ||
                message.Sent < _sent || message.Revision < Target) return;
            _sent = message.Sent;
            Target = message.Revision;
            _confirmed = message.Final;
            _ackDue = !_confirmed;
            // Only the final marker proves a missing revision is a gap.
            if (_confirmed) edits.Observe(Target);
        }

        internal WorldEditsCommand Poll(ConstructionReceiver edits, int tools, int panels)
        {
            if (_confirmed)
                Ready |= edits.AppliedThrough >= Target && panels == 0;
            if (!_ackDue || tools >= WorldUpload.BatchPackets) return null;
            // A missing revision can hold the first dependent panel indefinitely.
            // The journal can replay gaps only after the final checkpoint. Allow
            // that checkpoint to arrive unless the next batch could overflow.
            if (panels >= WorldUpload.BatchPackets && !edits.HasGap) return null;
            _ackDue = false;
            return new WorldEditsCommand
            {
                TransferId = _transferId, Sent = _sent,
                PanelLimit = panels > PanelInbox.PerPeer - WorldUpload.BatchPackets
            };
        }
    }
}
