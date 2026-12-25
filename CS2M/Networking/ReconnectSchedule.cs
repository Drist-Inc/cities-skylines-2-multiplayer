using LiteNetLib;

namespace CS2M.Networking
{
    internal sealed class ReconnectSchedule
    {
        private static readonly int[] DelayMs = { 2000, 5000, 10000, 20000 };
        private long _due;
        public int Attempt { get; private set; }

        public bool Schedule(DisconnectReason reason, long now, bool joined)
        {
            if (_due != 0 || Attempt >= DelayMs.Length || (!joined && Attempt == 0)) return false;
            if (reason != DisconnectReason.Timeout && reason != DisconnectReason.HostUnreachable &&
                reason != DisconnectReason.NetworkUnreachable && reason != DisconnectReason.PeerNotFound &&
                reason != DisconnectReason.ConnectionFailed) return false;
            _due = now + DelayMs[Attempt++];
            return true;
        }

        public bool TakeDue(long now)
        {
            if (_due == 0 || now < _due) return false;
            _due = 0;
            return true;
        }

        public void Reset()
        {
            Attempt = 0;
            _due = 0;
        }
    }
}
