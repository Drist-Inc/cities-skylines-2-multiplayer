using System;
using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    /// <summary>A complete building footprint, or an empty array to clear the preview.</summary>
    public sealed class PlayerBuildingPreviewCommand : CommandBase
    {
        private const float MaxPosition = 100000f;
        private const float MaxSize = 4096f;
        private const float MaxYaw = (float)(2 * Math.PI) + 0.0001f;

        public uint Sequence { get; set; }

        // World XYZ (m), yaw (radians), width and length (m).
        public float[] Values { get; set; }

        internal bool IsValid()
        {
            var v = Values;
            if (v == null) return false;
            if (v.Length == 0) return true;

            // Positive range checks also reject NaN and infinity.
            return v.Length == 6 &&
                   Math.Abs(v[0]) <= MaxPosition && Math.Abs(v[1]) <= MaxPosition &&
                   Math.Abs(v[2]) <= MaxPosition && Math.Abs(v[3]) <= MaxYaw &&
                   v[4] > 0 && v[4] <= MaxSize && v[5] > 0 && v[5] <= MaxSize;
        }
    }
}
