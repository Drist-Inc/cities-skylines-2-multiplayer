using System;

namespace CS2M.Networking
{
    /// <summary>Chooses a reliable channel for each block of one outgoing save.</summary>
    internal sealed class WorldTransferPacer
    {
        public const int MaxLanes = 4;

        // LiteNetLib reports queued fragments separately from its 64 in-flight packets.
        private const int QueueLimit = 36;
        private const int SampleIntervalMs = 600;

        private int _nextLane;
        private int _minimumRtt;
        private long _sampleStart = -1;
        private long _initialLosses;
        private int _blocksSent;
        private double _singleLaneGapsPerBlock;

        public int LaneCount { get; private set; } = 1;

        public int SelectLane(long elapsedMs, int roundTripMs, long losses, Func<int, int> queuedPackets)
        {
            UpdateLaneCount(elapsedMs, roundTripMs, losses);

            // Rotate the starting point so equally empty queues share the work.
            int selected = -1;
            int minimum = QueueLimit;
            for (int i = 0; i < LaneCount; i++)
            {
                int lane = (_nextLane + i) % LaneCount;
                int queued = queuedPackets(lane);
                if (queued < minimum)
                {
                    selected = lane;
                    minimum = queued;
                }
            }

            if (selected >= 0)
            {
                _nextLane = selected + 1;
                _blocksSent++;
            }

            return selected;
        }

        private void UpdateLaneCount(long elapsedMs, int roundTripMs, long losses)
        {
            if (roundTripMs > 0 && (_minimumRtt == 0 || roundTripMs < _minimumRtt))
            {
                _minimumRtt = roundTripMs;
            }

            if (_sampleStart >= 0)
            {
                // Sample less frequently than the peer's 400 ms ping. Queue retries are not new RTT samples.
                if (elapsedMs - _sampleStart < SampleIntervalMs)
                {
                    return;
                }

                // Partial ACKs can count packets still in flight. Compare gaps per block to the
                // single-channel baseline, ignoring isolated gaps and pre-transfer losses.
                long gaps = Math.Max(0, losses - _initialLosses);
                double gapsPerBlock = (double)gaps / Math.Max(1, _blocksSent);
                bool lossSpike = gaps >= 4 && gapsPerBlock > 2 * _singleLaneGapsPerBlock + 0.5;
                bool delaySpike = roundTripMs - _minimumRtt > Math.Max(20, _minimumRtt / 3);
                if (LaneCount == 1 && _blocksSent > 0)
                {
                    _singleLaneGapsPerBlock = gapsPerBlock;
                }

                if (lossSpike || delaySpike)
                {
                    LaneCount = Math.Max(1, LaneCount / 2);
                }
                else if (_blocksSent > 0)
                {
                    LaneCount = Math.Min(MaxLanes, LaneCount + 1);
                }
            }

            _sampleStart = elapsedMs;
            _initialLosses = losses;
            _blocksSent = 0;
        }
    }
}
