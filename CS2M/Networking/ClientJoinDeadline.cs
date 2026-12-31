using CS2M.API.Networking;

namespace CS2M.Networking
{
    // Transport keepalives do not prove that the host sent a reply or that
    // the download advanced. Only sample after processing queued packets.
    internal sealed class ClientJoinDeadline
    {
        private long _deadline;
        private int _verified;
        private long _payload;

        internal void Status(PlayerStatus status, long now)
        {
            _verified = 0;
            _payload = 0;
            _deadline = status switch
            {
                PlayerStatus.CONNECTION_ESTABLISHED => now + NetworkManager.HandshakeTimeoutMs,
                PlayerStatus.DOWNLOADING_MAP => now + WorldTransferDeadline.PreparationMs,
                _ => 0
            };
        }

        internal void Manifest(long now) => _deadline = now + WorldTransferDeadline.DownloadIdleMs;

        internal void Received(int verified, long payload, long now)
        {
            if (verified <= _verified && payload <= _payload) return;
            _verified = verified;
            _payload = payload;
            _deadline = now + WorldTransferDeadline.DownloadIdleMs;
        }

        internal bool Expired(long now) => _deadline != 0 && now >= _deadline;
    }
}
