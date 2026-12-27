using System;

namespace CS2M.Networking
{
    /// <summary>Chooses a reliable channel for each block of one outgoing save.</summary>
    internal sealed class WorldTransferPacer
    {
        public const int MaxLanes = 24;
        private const int FastRouteLanes = 4;
        private const int LongRouteRttMs = 200;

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
        private int _confirmedLanes;
        private int _trialBlocks;
        private int _fasterSamples;
        private long _trialElapsed;
        private double _confirmedRate;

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

                // A lost fragment can hold up the whole first queue for more than
                // one RTT. Include the wait in the baseline rate.
                if (LaneCount == 1 && _confirmedLanes > 0 && _blocksSent == 0 &&
                    elapsedMs - _sampleStart < 2 * SampleIntervalMs)
                    return;

                // The value before the first full interval may predate the first
                // ping on this route. Never pin a long transfer to that estimate.
                if (roundTripMs > 0 && (_minimumRtt == 0 || roundTripMs < _minimumRtt))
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

                // Skip the admission burst on a new window. Only the next full interval
                // may accelerate. A late spike must pass the normal multi-sample probe.
                double rate = (double)_blocksSent / (elapsedMs - _sampleStart);
                if (_minimumRtt >= LongRouteRttMs && _confirmedLanes > 0 && _cooldown == 0 && LaneCount < MaxLanes &&
                    _probeSample == 0 && roundTripMs > 0 && roundTripMs <= _minimumRtt + 12 && gapsPerBlock <= 6 &&
                    _blocksSent >= Math.Max(5, LaneCount * 3) && rate >= _confirmedRate * 1.25)
                {
                    _confirmedLanes = LaneCount;
                    // Bound the baseline to a conservative payload estimate per
                    // 64-fragment window so a burst cannot inflate the next target.
                    _confirmedRate = Math.Min(rate, LaneCount * 2.35 / _minimumRtt);
                    _probeRtt = _minimumRtt;
                    LaneCount = Math.Min(MaxLanes, LaneCount * 2);
                    _probeSample = -1;
                }
                else if (_confirmedLanes > 0 || _minimumRtt >= LongRouteRttMs || (LaneCount == 1 && delaySpike))
                {
                    Probe(roundTripMs, elapsedMs - _sampleStart, lossSpike, gapsPerBlock);
                }
                else
                {
                    if (lossSpike || delaySpike)
                        LaneCount = Math.Max(1, LaneCount / 2);
                    else if (_blocksSent > 0)
                        LaneCount = Math.Min(FastRouteLanes, LaneCount + 1);
                }
            }

            _sampleStart = elapsedMs;
            _initialLosses = losses;
            _blocksSent = 0;
        }

        private void Probe(int rtt, long duration, bool lossSpike, double gapsPerBlock)
        {
            // Exclude the initial burst even if the handshake already supplied an RTT.
            if (_confirmedLanes == 0)
            {
                _confirmedLanes = LaneCount;
                return;
            }

            bool testing = LaneCount > _confirmedLanes;
            bool delayed = _probeRtt != 0 && rtt - _probeRtt > Math.Max(20, _probeRtt / 4);
            double currentRate = (double)_blocksSent / duration;
            // Small gaps are common with partial ACKs. After warm-up, more
            // than half a reliable window of gaps per block indicates a backlog.
            bool congested = testing && _probeSample >= 0 &&
                (gapsPerBlock > 32 || lossSpike && currentRate < _confirmedRate * 0.5);
            if (delayed || _blocksSent == 0 || congested)
            {
                BackOff(delayed || LaneCount > 1);
                return;
            }

            if (_cooldown > 0)
            {
                --_cooldown;
                return;
            }
            if (_probeRtt == 0) _probeRtt = rtt;

            if (_probeSample == -1)
            {
                // Initial admission to a new queue does not measure delivery.
                _probeSample = 0;
                return;
            }
            if (_probeSample == 0)
            {
                _fasterSamples = 0;
                _trialBlocks = 0;
                _trialElapsed = 0;
            }
            if (currentRate > _confirmedRate * 1.1) ++_fasterSamples;
            _trialBlocks += _blocksSent;
            _trialElapsed += duration;
            if (++_probeSample < ProbeSamples) return;
            _probeSample = 0;

            // Relative progress across all bounded queues over three complete
            // intervals. Neither a single burst nor opening a fresh window suffices.
            double rate = (double)_trialBlocks / _trialElapsed;
            // Require 40% of the additional window to translate to useful throughput.
            double requiredGain = 1 + 0.4 * (LaneCount - _confirmedLanes) / _confirmedLanes;
            bool tooSlow = testing
                ? rate < _confirmedRate * requiredGain || _fasterSamples < 2
                : rate < _confirmedRate * 0.65;
            if (tooSlow)
            {
                BackOff(true);
                return;
            }

            _confirmedLanes = LaneCount;
            _confirmedRate = rate;
            int limit = _probeRtt >= LongRouteRttMs ? MaxLanes : FastRouteLanes;
            if (LaneCount >= limit) return;
            LaneCount = Math.Min(limit, LaneCount * 2);
            _probeSample = -1;
        }

        private void BackOff(bool cooldown)
        {
            LaneCount = LaneCount > _confirmedLanes ? _confirmedLanes : Math.Max(1, LaneCount / 2);
            _confirmedLanes = LaneCount;
            _confirmedRate = 0;
            _cooldown = cooldown ? CooldownSamples : 0;
            _probeRtt = 0;
            _probeSample = 0;
        }
    }
}
