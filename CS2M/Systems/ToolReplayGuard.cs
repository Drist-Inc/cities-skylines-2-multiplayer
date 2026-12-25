using CS2M.Commands.Data.Tools;

namespace CS2M.Systems
{
    internal sealed class ToolReplayGuard
    {
        public int ConsecutiveMismatches { get; private set; }

        public void ObserveChecksum(bool matched)
        {
            if (matched)
            {
                Reset();
            }
            else if (ConsecutiveMismatches < int.MaxValue)
            {
                ConsecutiveMismatches++;
            }
        }

        public void Reset() => ConsecutiveMismatches = 0;

        // Validate the entire batch before any definition reaches the game.
        public string GetRejection(ToolActionCommand cmd)
        {
            if (cmd?.Definitions == null || cmd.Definitions.Count == 0)
            {
                return "Missing tool definitions";
            }

            bool hasCourse = false;
            foreach (SerializedToolDefinition definition in cmd.Definitions)
            {
                if (definition == null)
                {
                    return "Null tool definition";
                }

                NetCourseDto course = definition.NetCourse;
                if (course == null) continue;

                hasCourse = true;
                if (definition.Prefab?.IsValid != true && definition.OriginalNetId == 0)
                {
                    return "Network course has no valid prefab or original entity";
                }

                if (course.Start == null || course.End == null)
                {
                    return "Missing network course endpoint";
                }

                if (!IsFinite(course) || !IsFinite(course.Start) || !IsFinite(course.End))
                {
                    return "Non-finite network course geometry";
                }
            }

            return hasCourse && ConsecutiveMismatches >= 2
                ? "Network course blocked after repeated world checksum mismatches"
                : null;
        }

        private static bool IsFinite(NetCourseDto c) =>
            IsFinite(c.Ax) && IsFinite(c.Ay) && IsFinite(c.Az) &&
            IsFinite(c.Bx) && IsFinite(c.By) && IsFinite(c.Bz) &&
            IsFinite(c.Cx) && IsFinite(c.Cy) && IsFinite(c.Cz) &&
            IsFinite(c.Dx) && IsFinite(c.Dy) && IsFinite(c.Dz) &&
            IsFinite(c.ElevX) && IsFinite(c.ElevY) && IsFinite(c.Length);

        private static bool IsFinite(CoursePosDto p) =>
            IsFinite(p.PosX) && IsFinite(p.PosY) && IsFinite(p.PosZ) &&
            IsFinite(p.RotX) && IsFinite(p.RotY) && IsFinite(p.RotZ) && IsFinite(p.RotW) &&
            IsFinite(p.ElevX) && IsFinite(p.ElevY) &&
            IsFinite(p.CourseDelta) && IsFinite(p.SplitPosition);

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
