using System;
using CS2M.Commands.Data.Internal;

namespace CS2M.Systems
{
    internal sealed class BuildingPreviewStream
    {
        public const double ExpirySeconds = 0.85;
        private const double SampleInterval = 1.0 / 30;
        private const double RefreshInterval = 0.25;
        // BuildingUtils.GetLotExtents returns half extents of four metres per cell.
        public const float CellSize = 8f;
        private readonly PlayerBuildingPreviewCommand _packet = new() { Values = Array.Empty<float>() };
        private readonly float[] _values = new float[6];
        private double _nextSample;
        private double _nextRefresh;

        public void Reset()
        {
            _nextSample = _nextRefresh = 0;
            _packet.Values = Array.Empty<float>();
            // Sequence survives a map reload within the same connection.
        }

        public bool TrySample(double now)
        {
            if (now + 0.000001 < _nextSample) return false;
            _nextSample = now - _nextSample >= SampleInterval
                ? now + SampleInterval
                : Math.Max(_nextSample + SampleInterval, now + SampleInterval * 0.5);
            return true;
        }

        public PlayerBuildingPreviewCommand Clear()
        {
            if (_packet.Values.Length == 0) return null;
            _packet.Values = Array.Empty<float>();
            _packet.Sequence = unchecked(_packet.Sequence + 1);
            return _packet;
        }

        // Local +Z faces the street. Projecting it onto XZ preserves the heading on a slope.
        public PlayerBuildingPreviewCommand GetUpdate(double now, float x, float y, float z,
            float forwardX, float forwardZ, int columns, int rows)
        {
            float horizontal = forwardX * forwardX + forwardZ * forwardZ;
            if (!(horizontal > 0.0001f) || float.IsInfinity(horizontal)) return Clear();
            float yaw = (float)Math.Atan2(forwardX, forwardZ);
            float width = columns * CellSize;
            float length = rows * CellSize;
            bool visible = _packet.Values.Length != 0;
            if (visible && now < _nextRefresh &&
                Math.Abs(_values[0] - x) < 0.02f && Math.Abs(_values[1] - y) < 0.02f &&
                Math.Abs(_values[2] - z) < 0.02f && Math.Abs(_values[3] - yaw) < 0.001f &&
                _values[4] == width && _values[5] == length) return null;

            _values[0] = x;
            _values[1] = y;
            _values[2] = z;
            _values[3] = yaw;
            _values[4] = width;
            _values[5] = length;
            _packet.Values = _values;
            if (!_packet.IsValid())
            {
                if (visible) return Clear();
                _packet.Values = Array.Empty<float>();
                return null;
            }

            _nextRefresh = now + RefreshInterval;
            _packet.Sequence = unchecked(_packet.Sequence + 1);
            return _packet;
        }
    }
}
