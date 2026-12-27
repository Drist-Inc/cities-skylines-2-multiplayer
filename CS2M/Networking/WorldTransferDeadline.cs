namespace CS2M.Networking
{
    // Sample one transfer on the game thread using elapsed real time, even while paused.
    internal sealed class WorldTransferDeadline
    {
        internal const int PreparationMs = 180000;
        internal const int DownloadIdleMs = 120000;
        internal const int LoadMs = 180000;

        private long _lastProgress;
        private long _tcpBytes;
        private int _udpBlocks;
        private int _queued;
        private bool _manifest;
        private bool _have;
        private bool _loading;

        internal string Expired(long now, bool manifest, bool have, long tcpBytes,
            int udpBlocks, int queuedFragments, bool allBlocksSent)
        {
            if (!_loading)
            {
                // SendAsync completes when the last UDP block is queued. A slow link
                // may still be draining several channels before the game can load.
                _loading = allBlocksSent && queuedFragments == 0;
                if (_loading || (manifest && !_manifest) || (have && !_have) ||
                    tcpBytes > _tcpBytes || udpBlocks > _udpBlocks || queuedFragments < _queued)
                    _lastProgress = now;
                _manifest = manifest;
                _have = have;
                _tcpBytes = tcpBytes;
                _udpBlocks = udpBlocks;
                _queued = queuedFragments;
            }

            long idle = now - _lastProgress;
            if (_loading) return idle >= LoadMs ? "waiting for ClientLevelLoaded" : null;
            if (!_manifest) return idle >= PreparationMs ? "preparing snapshot" : null;
            return idle >= DownloadIdleMs ? "downloading map" : null;
        }
    }
}
