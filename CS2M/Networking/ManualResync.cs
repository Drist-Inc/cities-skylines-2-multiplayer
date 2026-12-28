using CS2M.Commands.Data.Internal;

namespace CS2M.Networking
{
    internal enum ResyncStage { Idle, Repair, Verified, Fallback, Waiting }

    // Only a local request can start a reload. Periodic checks cannot arm this state machine.
    internal sealed class ManualResync
    {
        private const long ProbeIntervalMs = 2000;
        private const long IdleMs = 25000;
        private const long NoticeMs = 1800;
        private long _nextProbe, _deadline, _progress, _started;
        private long _received, _processed;
        private int _id;
        private ResyncOrigin _origin;
        internal ResyncStage Stage { get; private set; }
        internal bool Checking => Stage == ResyncStage.Repair;
        internal int Id => _id;

        internal bool Start(ResyncOrigin origin, long now)
        {
            if (Stage != ResyncStage.Idle || origin is not (ResyncOrigin.Toolbar or ResyncOrigin.Chat))
                return false;
            _origin = origin;
            _id = _id == int.MaxValue ? 1 : _id + 1;
            _started = _nextProbe = _progress = now;
            _received = _processed = -1;
            Stage = ResyncStage.Repair;
            return true;
        }

        internal void Reset() => Stage = ResyncStage.Idle;

        internal void Progress(long now)
        {
            if (Checking) _progress = now;
        }

        // A replay can fill the network queue quickly and take many frames to
        // apply. Only a strictly newer position on either side counts as work.
        private void Advance(long now, ref long previous, long revision)
        {
            if (!Checking || revision <= previous) return;
            if (previous >= 0) Progress(now);
            previous = revision;
        }

        internal void ObserveProcessed(long now, long processed) => Advance(now, ref _processed, processed);

        // A periodic heartbeat, a stale reply, or a revision that has not finished replay
        // is not proof of convergence. Confirm only a fresh host comparison after replay.
        internal void Observe(int id, long now, bool matches, bool applied, bool unavailable)
        {
            if (!Checking || id != _id) return;
            if (unavailable) Notify(now, ResyncStage.Fallback);
            else if (matches && applied) Notify(now, ResyncStage.Verified);
        }

        private void Notify(long now, ResyncStage stage)
        {
            Stage = stage;
            _deadline = now + NoticeMs;
        }

        internal ResyncRequestCommand Poll(long now, long received, bool surveying)
        {
            if (Checking)
            {
                Advance(now, ref _received, received);
                if (now - _progress >= IdleMs || now - _started >= 60000)
                    Notify(now, ResyncStage.Fallback);
                else if (now >= _nextProbe && !surveying)
                {
                    _nextProbe = now + ProbeIntervalMs;
                    return new ResyncRequestCommand
                    {
                        Origin = _origin, RepairId = _id, MissingOnly = true, AfterRevision = received
                    };
                }
            }
            if (Stage == ResyncStage.Verified && now >= _deadline) Reset();
            if (Stage != ResyncStage.Fallback || now < _deadline) return null;
            Stage = ResyncStage.Waiting;
            return new ResyncRequestCommand { Origin = _origin };
        }
    }
}
