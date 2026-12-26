using System;
using CS2M.Commands.Data.Internal;

namespace CS2M.Systems
{
    // Every packet replaces the whole preview. A lost packet cannot leave out part of a curve.
    internal sealed class RoadPreviewStream
    {
        public const int Stride = 12;
        public const double ExpirySeconds = 0.85;
        private const double SampleInterval = 1.0 / 30;
        private const double RefreshInterval = 0.25;
        private const float MinChange = 0.02f;

        public readonly float[] Coordinates = new float[Stride * PlayerRoadPreviewCommand.MaxSegments];
        private readonly PlayerRoadPreviewCommand _packet = new();
        private float[] _sent = Array.Empty<float>();
        private double _nextSample;
        private double _nextRefresh;

        public void Reset()
        {
            _sent = Array.Empty<float>();
            _nextSample = 0;
            _nextRefresh = 0;
            // Sequence must survive a resync while the connection stays open.
        }

        public bool TrySample(double now)
        {
            if (now + 0.000001 < _nextSample) return false;
            _nextSample = now - _nextSample >= SampleInterval
                ? now + SampleInterval
                : Math.Max(_nextSample + SampleInterval, now + SampleInterval * 0.5);
            return true;
        }

        // The caller serializes the packet synchronously before taking another sample.
        public PlayerRoadPreviewCommand GetUpdate(int count, double now, bool utility = false)
        {
            if (count < 0 || count > PlayerRoadPreviewCommand.MaxSegments) return null;
            int length = count * Stride;
            if (length == 0 && _sent.Length == 0) return null;

            utility = utility && count > 0;
            bool changed = length != _sent.Length || _packet.Utility != utility;
            for (int i = 0; !changed && i < length; i++)
                changed = Math.Abs(Coordinates[i] - _sent[i]) >= MinChange;

            if (!changed && now < _nextRefresh) return null;
            if (changed)
            {
                if (_sent.Length != length) _sent = length == 0 ? Array.Empty<float>() : new float[length];
                Array.Copy(Coordinates, _sent, length);
                _packet.Utility = utility;
                _packet.Curves = _sent;
                if (_packet.Payload == null)
                {
                    _sent = Array.Empty<float>();
                    return null;
                }
            }

            _nextRefresh = now + RefreshInterval;
            _packet.Sequence = unchecked(_packet.Sequence + 1);
            return _packet;
        }
    }
}
