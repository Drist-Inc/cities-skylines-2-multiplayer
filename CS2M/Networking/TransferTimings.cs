using System;
using CS2M.API.Networking;

namespace CS2M.Networking
{
    internal enum TransferPhase { Idle, Host, Cache, Network, Map, Simulation, Summary }

    // One attempt, including the host wait before a full resync manifest arrives.
    // Keep verified snapshot bytes separate from compressed or delta payload bytes.
    internal sealed class TransferTimings
    {
        private readonly int[] _elapsed = new int[(int)TransferPhase.Summary];
        private long _since;
        private long _sampleAt;
        private long _lastPayload;
        private int _verified;
        private int _lastVerified;
        internal TransferPhase Phase { get; private set; }
        internal int CachedBytes { get; private set; }
        internal long PayloadBytes { get; private set; }
        internal int PayloadRate { get; private set; }
        internal int VerifiedRate { get; private set; }

        internal int Elapsed(TransferPhase phase, long now) => phase == Phase
            ? (int)Math.Min(int.MaxValue, Math.Max(0, now - _since))
            : _elapsed[(int)phase];

        private void Move(TransferPhase phase, long now)
        {
            if (phase == Phase) return;
            if (phase == TransferPhase.Idle || phase == TransferPhase.Host)
            {
                Array.Clear(_elapsed, 0, _elapsed.Length);
                CachedBytes = 0;
                PayloadBytes = 0;
                PayloadRate = VerifiedRate = 0;
            }
            else _elapsed[(int)Phase] = Elapsed(Phase, now);
            Phase = phase;
            _since = now;
        }

        internal void Status(PlayerStatus status, long now)
        {
            switch (status)
            {
                case PlayerStatus.INACTIVE:
                case PlayerStatus.GET_SERVER_INFO:
                    Move(TransferPhase.Idle, now);
                    break;
                case PlayerStatus.DIRECT_CONNECT:
                case PlayerStatus.DOWNLOADING_MAP:
                    Move(TransferPhase.Host, now);
                    break;
                case PlayerStatus.LOADING_MAP when Phase == TransferPhase.Network:
                    Move(TransferPhase.Map, now);
                    break;
                case PlayerStatus.PLAYING when Phase == TransferPhase.Map:
                    Move(TransferPhase.Simulation, now);
                    break;
            }
        }

        internal void BeginCache(long now)
        {
            if (Phase == TransferPhase.Host) Move(TransferPhase.Cache, now);
        }

        internal void EndCache(int reused, long now)
        {
            if (Phase != TransferPhase.Cache) return;
            CachedBytes = reused;
            _sampleAt = now;
            _lastPayload = 0;
            _verified = _lastVerified = reused;
            Move(TransferPhase.Network, now);
        }

        internal void Received(int verified, long payload)
        {
            if (Phase != TransferPhase.Network) return;
            _verified = verified;
            PayloadBytes = payload;
        }

        // ETA follows the verified snapshot. The displayed network speed counts only the payload.
        // Sample on the UI clock so a stall also clears the last displayed speed.
        internal void Sample(long now)
        {
            long ms = now - _sampleAt;
            if (Phase != TransferPhase.Network || ms < 500) return;
            PayloadRate = (int)Math.Min(int.MaxValue, (PayloadBytes - _lastPayload) * 1000 / ms);
            VerifiedRate = (int)Math.Min(int.MaxValue, (_verified - _lastVerified) * 1000L / ms);
            _sampleAt = now;
            _lastPayload = PayloadBytes;
            _lastVerified = _verified;
        }

        internal void Playing(long now, bool waitingForManifest, bool joinPaused)
        {
            if (waitingForManifest) Move(TransferPhase.Host, now);
            else if (Phase == TransferPhase.Host) Move(TransferPhase.Idle, now); // cancelled or timed out
            else if (Phase == TransferPhase.Simulation && !joinPaused) Move(TransferPhase.Summary, now);
            else if (Phase == TransferPhase.Summary && now - _since >= 3000) Move(TransferPhase.Idle, now);
        }
    }
}
