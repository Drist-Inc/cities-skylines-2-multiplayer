namespace CS2M.Networking
{
    // One response per incident, only after two independent surveys of a quiet
    // revision. A fresh snapshot may not trigger a reload loop by itself.
    internal sealed class ConstructionRecovery
    {
        private long _snapshot, _revision = -1, _lastAttempt = -1, _since, _retryAt;
        private ulong _local, _host;
        internal bool Confirmed { get; private set; }

        internal void Snapshot(long revision)
        {
            _snapshot = revision;
            Clear();
        }

        internal void Disconnect()
        {
            _lastAttempt = -1;
            _retryAt = 0;
            Snapshot(0);
        }

        internal void Clear()
        {
            Confirmed = false;
            _revision = -1;
        }

        internal bool Observe(long now, long revision, ulong local, ulong host, bool idle, bool material)
        {
            if (!idle || !material || local == host || revision <= _snapshot)
            {
                Clear();
                return false;
            }
            if (_revision != revision || _local != local || _host != host)
            {
                _revision = revision;
                _local = local;
                _host = host;
                _since = now;
                Confirmed = false;
                return false;
            }
            if (now - _since < 4000) return false;
            Confirmed = true;
            if (now < _retryAt || _lastAttempt >= revision) return false;
            _lastAttempt = revision;
            _retryAt = now + 120000;
            return true;
        }
    }
}
