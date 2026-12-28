using CS2M.API.Networking;
using CS2M.Util;
using LiteNetLib;

namespace CS2M.Networking
{
    internal sealed class ReconnectSchedule
    {
        private static readonly int[] DelayMs = { 2000, 5000, 10000, 20000 };
        private long _due;
        public int Attempt { get; private set; }

        internal bool Schedule(DisconnectReason reason, long now, PlayerStatus status) =>
            Schedule(reason, now, status is PlayerStatus.PLAYING or PlayerStatus.DOWNLOADING_MAP or PlayerStatus.LOADING_MAP);

        public bool Schedule(DisconnectReason reason, long now, bool joined)
        {
            if (!joined && Attempt == 0) return false;
            if (reason != DisconnectReason.Timeout && reason != DisconnectReason.HostUnreachable &&
                reason != DisconnectReason.NetworkUnreachable && reason != DisconnectReason.PeerNotFound &&
                reason != DisconnectReason.ConnectionFailed) return false;
            return ScheduleNext(now);
        }

        // The host may not have timed out the old socket yet. Never retry a
        // manual join, another handshake error, or more than the original budget.
        internal bool RetryBusyName(PreconditionsUtil.Errors errors, long now) =>
            Attempt != 0 && errors == PreconditionsUtil.Errors.USERNAME_NOT_AVAILABLE && ScheduleNext(now);

        private bool ScheduleNext(long now)
        {
            if (_due != 0 || Attempt >= DelayMs.Length) return false;
            _due = now + DelayMs[Attempt++];
            return true;
        }

        public bool TakeDue(long now, bool loadingMap = false)
        {
            // A disconnected LoadGame still owns the game's global read stream.
            // Keep the retry armed until its finally block has released it.
            if (loadingMap || _due == 0 || now < _due) return false;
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
