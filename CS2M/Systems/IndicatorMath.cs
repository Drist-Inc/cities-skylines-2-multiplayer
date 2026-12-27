using System;

namespace CS2M.Systems
{
    internal static class IndicatorMath
    {
        internal static int ColorIndex(int choice, int player) =>
            choice >= 1 && choice <= 7 ? choice : 1 + player % 6;

        internal static int Size(int value, int minimum = 50, int maximum = 250) =>
            (int)Math.Round(Math.Min(maximum, Math.Max(minimum, value)) / 25.0) * 25;

        // Keep spaces while editing. Send a single line and never split a surrogate pair.
        internal static string Clean(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            int length = Math.Min(24, value.Length);
            for (int i = 0; i < length; i++)
            {
                char c = value[i];
                if (char.IsControl(c) || c is >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069')
                    return value.Substring(0, i);
                if (!char.IsSurrogate(c)) continue;
                if (i + 1 >= length || !char.IsSurrogatePair(c, value[i + 1])) return value.Substring(0, i);
                i++;
            }
            return length == value.Length ? value : value.Substring(0, length);
        }

        // Unity viewport has its origin at bottom left. The UI has it at top left.
        internal static bool Project(float u, float v, float depth, float aspect, bool arrows,
            out float x, out float y, out float angle, out bool outside)
        {
            x = u;
            y = 1 - v;
            angle = 0;
            outside = depth <= 0 || x < 0 || x > 1 || y < 0 || y > 1;
            if (!(Math.Abs(x) < float.MaxValue && Math.Abs(y) < float.MaxValue &&
                Math.Abs(depth) < float.MaxValue && aspect > 0 && aspect < float.MaxValue)) return false;
            if (!outside) return true;
            if (!arrows) return false;

            // Perspective mirrors both axes for a point behind the camera.
            double dx = (x - .5) * (depth < 0 ? -1 : 1);
            double dy = (y - .5) * (depth < 0 ? -1 : 1);
            if (Math.Abs(dx) + Math.Abs(dy) < 1e-6) dy = 1;
            double extent = Math.Max(Math.Abs(dx) / .43, Math.Abs(dy) / .38);
            x = (float)(.5 + dx / extent);
            y = (float)(.5 + dy / extent);
            angle = (float)(Math.Atan2(dy, dx * aspect) * 180 / Math.PI);
            return true;
        }
    }
}
