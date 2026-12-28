using System;

namespace CS2M.Systems
{
    internal sealed class CursorTiming
    {
        private const double SampleInterval = 1.0 / 60.0;
        private const double HeartbeatInterval = 1.0;
        private const float MinMovement = 0.02f;
        private const float JumpDistance = 64f;

        private double _nextSample = double.NegativeInfinity;
        private double _lastSent = double.NegativeInfinity;

        public void Reset()
        {
            _nextSample = double.NegativeInfinity;
            _lastSent = double.NegativeInfinity;
        }

        public bool TrySample(double now)
        {
            if (now + 0.000001 < _nextSample) return false;

            // Maintain cadence across uneven frame times. Discard missed samples after a stall.
            _nextSample = now - _nextSample >= SampleInterval
                ? now + SampleInterval
                : Math.Max(_nextSample + SampleInterval, now + SampleInterval * 0.5);
            return true;
        }

        public bool ShouldSend(double now, float distanceSquared, bool labelChanged)
        {
            if (!labelChanged && distanceSquared < MinMovement * MinMovement && now - _lastSent < HeartbeatInterval)
                return false;

            _lastSent = now;
            return true;
        }

        public static bool ShouldSnap(double packetGap, float distanceSquared) =>
            packetGap >= 0.25 || distanceSquared >= JumpDistance * JumpDistance;

        // Exponential smoothing with a 14 ms time constant, always within the received segment.
        public static float Blend(double frameSeconds) =>
            frameSeconds <= 0 ? 0f : (float)(1 - Math.Exp(-frameSeconds / 0.014));
    }
}
