using System;

namespace CS2M.Networking
{
    /// <summary>Chooses a reliable channel for each block of one outgoing save.</summary>
    internal sealed class WorldTransferPacer
    {
        public const int MaxLanes = 4;

        // Channel 0 carries gameplay and 2 carries transient player updates.
        public static byte Channel(int lane) => lane == 0 ? (byte)1 : (byte)(2 + lane);

        // LiteNetLib reports queued fragments separately from its 64 in-flight packets.
        private const int QueueLimit = 36;
        private const int SampleIntervalMs = 600;
        private const int ProbeSamples = 3;
        private const int CooldownSamples = 10;

        private int _nextLane;
        private int _minimumRtt;
        private long _sampleStart = -1;
        private long _initialLosses;
        private int _blocksSent;
        private double _singleLaneGapsPerBlock;
        private int _probeSample;
        private int _probeRtt;
        private int _cooldown;
        private double _singleRate;
        private double _doubleRate;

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
            if (_sampleStart >= 0)
            {
                // Sample less frequently than the peer's 400 ms ping. Queue retries are not new RTT samples.
                if (elapsedMs - _sampleStart < SampleIntervalMs)
                {
                    return;
                }

                // The value before the first full interval may predate the first
                // ping on this route. Never pin a long transfer to that estimate.
                bool firstRtt = _minimumRtt == 0;
                if (roundTripMs > 0 && (firstRtt || roundTripMs < _minimumRtt))
                    _minimumRtt = roundTripMs;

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

                // Two RTTs no longer fit in one sample on a very slow VPN. Also
                // re-evaluate a persistently higher RTT after falling back to one
                // channel. More parallel windows can help latency but hurt a link
                // already saturated by a single channel.
                if (_probeSample >= ProbeSamples || (LaneCount == 1 && (delaySpike || roundTripMs > SampleIntervalMs / 2)))
                {
                    ProbeSecondLane(roundTripMs, elapsedMs - _sampleStart, lossSpike || firstRtt);
                }
                else
                {
                    _probeSample = 0;
                    _cooldown = 0;
                    if (lossSpike || delaySpike)
                        LaneCount = Math.Max(1, LaneCount / 2);
                    else if (_blocksSent > 0)
                        LaneCount = Math.Min(MaxLanes, LaneCount + 1);
                }
            }

            _sampleStart = elapsedMs;
            _initialLosses = losses;
            _blocksSent = 0;
        }

        private void ProbeSecondLane(int rtt, long duration, bool unstable)
        {
            if (_cooldown > 0)
            {
                _cooldown--;
                return;
            }
            if (_probeSample == 0)
            {
                _probeRtt = rtt;
                _singleRate = _doubleRate = 0;
            }
            if (unstable || _blocksSent == 0 || rtt - _probeRtt > Math.Max(10, _probeRtt / 5))
            {
                if (LaneCount == 2) _cooldown = CooldownSamples;
                LaneCount = 1;
                _probeSample = 0;
                return;
            }

            double rate = (double)_blocksSent / duration;
            ++_probeSample;
            if (_probeSample <= ProbeSamples)
            {
                _singleRate += rate;
                if (_probeSample == ProbeSamples) LaneCount = 2;
                return;
            }
            // Opening a fresh reliable window admits an initial burst unrelated
            // to acknowledgements. Exclude that sample from the comparison.
            if (_probeSample == ProbeSamples + 1) return;
            _doubleRate += rate;
            if (_probeSample < ProbeSamples * 2 + 1) return;
            if (_doubleRate >= _singleRate * 1.2)
            {
                _minimumRtt = Math.Min(_probeRtt, rtt);
            }
            else
            {
                LaneCount = 1;
                _cooldown = CooldownSamples;
            }
            _probeSample = 0;
        }
    }
}
