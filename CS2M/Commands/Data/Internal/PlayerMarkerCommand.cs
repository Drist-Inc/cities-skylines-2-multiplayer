using System;
using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    // A map pin is independent of cursor motion. It must survive the next transient update.
    public sealed class PlayerMarkerCommand : CommandBase
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }

        internal static bool IsPositionValid(float x, float y, float z) =>
            Math.Abs(x) <= 65536f && Math.Abs(z) <= 65536f && Math.Abs(y) <= 16384f;
    }
}
