using System;
using Unity.Mathematics;

namespace CS2M.Systems
{
    // Broad-phase bounds followed by a separating-axis test on rotated lots and short
    // strips of the rendered road. This is a planning hint, never a build permission.
    internal sealed class PreviewFootprint
    {
        private struct Strip
        {
            public float2 Center, Across, Along, Half;
            public float Low, High;

            public float Radius(float2 axis) =>
                math.abs(math.dot(axis, Across)) * Half.x + math.abs(math.dot(axis, Along)) * Half.y;

            public bool Overlaps(in Strip other)
            {
                if (High < other.Low || Low > other.High) return false;
                float2 d = other.Center - Center;
                return math.abs(math.dot(d, Across)) < Half.x + other.Radius(Across) &&
                       math.abs(math.dot(d, Along)) < Half.y + other.Radius(Along) &&
                       math.abs(math.dot(d, other.Across)) < other.Half.x + Radius(other.Across) &&
                       math.abs(math.dot(d, other.Along)) < other.Half.y + Radius(other.Along);
            }
        }

        private const int Steps = 8;
        private Strip[] _strips = Array.Empty<Strip>();
        private int _count;
        private float2 _min, _max;
        private double _expires;

        private void Begin(int count, double expires)
        {
            if (_strips.Length < count) _strips = new Strip[count];
            _count = 0;
            _min = new float2(float.MaxValue);
            _max = new float2(float.MinValue);
            _expires = expires;
        }

        private void Add(float2 center, float2 along, float2 half, float low, float high)
        {
            float2 across = new(along.y, -along.x);
            float2 radius = math.abs(across) * half.x + math.abs(along) * half.y;
            _min = math.min(_min, center - radius);
            _max = math.max(_max, center + radius);
            _strips[_count++] = new Strip
            {
                Center = center, Along = along, Across = across, Half = half,
                Low = low - 3f, High = high + 3f
            };
        }

        internal void SetBuilding(float[] lot, double now)
        {
            Begin(1, now + BuildingPreviewStream.ExpirySeconds);
            if (lot.Length != 6) return;
            math.sincos(lot[3], out float s, out float c);
            Add(new float2(lot[0], lot[2]), new float2(s, c), new float2(lot[4], lot[5]) * 0.5f, lot[1], lot[1]);
        }

        private static float3 Point(float[] coordinates, int i) =>
            new(coordinates[i], coordinates[i + 1], coordinates[i + 2]);

        internal void SetRoads(float[] curves, double now, int count = int.MaxValue, bool utility = false)
        {
            const int stride = RoadPreviewStream.Stride;
            int segments = count < 0 ? curves.Length / stride : Math.Min(curves.Length / stride, count);
            Begin(segments * Steps, now + RoadPreviewStream.ExpirySeconds);
            for (int i = 0; i < segments * stride; i += stride)
            {
                float3 a = Point(curves, i), b = Point(curves, i + 3);
                float3 c = Point(curves, i + 6), d = Point(curves, i + 9);
                float3 from = a;
                for (int step = 1; step <= Steps; step++)
                {
                    float t = (float)step / Steps, u = 1f - t;
                    float3 to = a * (u*u*u) + b * (3*u*u*t) + c * (3*u*t*t) + d * (t*t*t);
                    float2 delta = to.xz - from.xz;
                    float length = math.length(delta);
                    if (length > 0.001f)
                        Add((to.xz + from.xz) * 0.5f, delta / length, new float2(utility ? 1f : 4f, length * 0.5f + 0.1f),
                            math.min(from.y, to.y), math.max(from.y, to.y));
                    from = to;
                }
            }
        }

        internal void Clear() => _count = 0;

        internal bool Overlaps(PreviewFootprint other, double now)
        {
            if (now >= _expires || now >= other._expires || _count == 0 || other._count == 0 ||
                math.any(_max < other._min) || math.any(_min > other._max)) return false;
            for (int i = 0; i < _count; i++)
            for (int j = 0; j < other._count; j++)
                if (_strips[i].Overlaps(other._strips[j])) return true;
            return false;
        }
    }
}
