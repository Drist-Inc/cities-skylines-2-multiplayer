using System;
using System.Collections.Generic;
using CS2M.Commands.Data.Tools;

namespace CS2M.Systems
{
    public sealed class TrafficPriority
    {
        public byte Index { get; set; }
        public byte Group { get; set; }
        public byte Carriageway { get; set; }
        public byte Priority { get; set; }
        public bool IsEnd { get; set; }
    }

    public sealed class TrafficLane
    {
        public byte Index { get; set; }
        public byte Carriageway { get; set; }
        public byte Group { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }

        // Offsets on the road composition, never world positions.
        internal bool Valid() => Math.Abs(X) <= 1024 && Math.Abs(Y) <= 1024 && Math.Abs(Z) <= 1024;
        internal bool Same(TrafficLane other) =>
            Index == other.Index && Group == other.Group && Carriageway == other.Carriageway &&
            Math.Abs(X - other.X) < 0.001f && Math.Abs(Y - other.Y) < 0.001f && Math.Abs(Z - other.Z) < 0.001f;

        // GenerateConnectionLanesJob passes Edge.m_End == node to GetAdditionalLaneDetails
        // for each endpoint. Keep this frame on the wire and in the test fixture.
        internal static float ConnectorX(float compositionX, bool end) => end ? compositionX : -compositionX;

        // Some generated buffers use the opposite lateral axis. Only local ECS
        // rows may be normalized, after checking the actual indexed lane.
        internal bool MatchesLocal(TrafficLane row) =>
            Index == row.Index && Group == row.Group && Carriageway == row.Carriageway &&
            Math.Abs(Math.Abs(X) - Math.Abs(row.X)) < 0.001f &&
            Math.Abs(Y - row.Y) < 0.001f && Math.Abs(Z - row.Z) < 0.001f;
    }

    public sealed class TrafficLink
    {
        public ulong TargetNetId { get; set; }
        public TrafficLane Target { get; set; }
        public ushort Method { get; set; }
        public bool Unsafe { get; set; }
    }

    public sealed class TrafficEdit
    {
        public ulong NodeNetId { get; set; }
        public ulong EdgeNetId { get; set; }
        public TrafficPriority[] Priorities { get; set; }
        public TrafficPriority[] BeforePriorities { get; set; }
        public TrafficLane Source { get; set; }
        public byte Flags { get; set; }
        // Null means no override. An empty buffer explicitly blocks all turns.
        public TrafficLink[] Links { get; set; }
        public TrafficLink[] BeforeLinks { get; set; }

        internal const int Limit = 256;
        internal const byte Remove = 4, Modify = 17, Create = 18;

        private static bool ValidSigns(TrafficPriority[] signs)
        {
            if (signs == null || signs.Length > Limit) return false;
            var lanes = new HashSet<(byte, bool)>();
            foreach (var sign in signs)
                if (sign == null || sign.Priority > 3 || !lanes.Add((sign.Index, sign.IsEnd))) return false;
            return true;
        }

        private bool ValidLinks(TrafficLink[] links)
        {
            if (links == null) return true;
            if (links.Length > Limit) return false;
            var lanes = new HashSet<(ulong, byte, ushort)>();
            const int methods = 2 | 16 | 16384; // Road, Track, Bicycle
            foreach (var row in links)
                if (row?.Target?.Valid() != true || row.TargetNetId == 0 || row.TargetNetId == NodeNetId ||
                    row.Method == 0 || (row.Method & ~methods) != 0 ||
                    !lanes.Add((row.TargetNetId, row.Target.Index, row.Method))) return false;
            return true;
        }

        internal bool IsWellFormed()
        {
            if (NodeNetId == 0 || EdgeNetId == 0 || NodeNetId == EdgeNetId) return false;
            if (Priorities != null)
                return Source == null && Flags == 0 && Links == null && BeforeLinks == null &&
                    ValidSigns(Priorities) && ValidSigns(BeforePriorities);
            if (BeforePriorities != null || Source?.Valid() != true || !ValidLinks(Links) || !ValidLinks(BeforeLinks))
                return false;
            // Quick actions can emit Modify with a null owner, creating a new override.
            return Flags switch
            {
                Remove => Links == null && BeforeLinks != null,
                Create => Links != null && BeforeLinks == null,
                Modify => Links != null,
                _ => false
            };
        }

        internal IEnumerable<ulong> References()
        {
            yield return NodeNetId;
            yield return EdgeNetId;
            if (Links != null) foreach (var row in Links) yield return row.TargetNetId;
            if (BeforeLinks != null) foreach (var row in BeforeLinks) yield return row.TargetNetId;
        }
    }

    internal static class TrafficTool
    {
        internal const string Priorities = "Priorities Tool", Connector = "Lane Connector Tool";
        internal static bool IsTool(string name) => name is Priorities or Connector;

        internal static bool SameSigns(TrafficPriority[] expected, TrafficPriority[] current)
        {
            // ApplyPrioritiesSystem drops Default signs and may remove the whole buffer.
            int count = 0;
            foreach (var item in expected)
            {
                if (item.Priority == 0) continue;
                count++;
                if (!Array.Exists(current, x => x.Index == item.Index && x.Group == item.Group &&
                    x.Carriageway == item.Carriageway && x.IsEnd == item.IsEnd && x.Priority == item.Priority))
                    return false;
            }
            return count == current.Length;
        }

        internal static bool SameLinks(TrafficLink[] expected, TrafficLink[] current)
        {
            if (expected == null || current == null) return expected == current;
            if (expected.Length != current.Length) return false;
            foreach (var link in expected)
                if (!Array.Exists(current, x => x.TargetNetId == link.TargetNetId && x.Method == link.Method &&
                    x.Unsafe == link.Unsafe && x.Target.Same(link.Target))) return false;
            return true;
        }

        private static bool Endpoint(CoursePosDto p, NetCourseDto c, ulong node, bool end) =>
            p != null && p.EntityNetId == node && p.Flags == (end ? 2u : 1u) && p.ParentMesh == -1 &&
            p.CourseDelta == (end ? 1f : 0f) && p.SplitPosition == 0 && p.ElevX == 0 && p.ElevY == 0 &&
            p.PosX == c.Ax && p.PosY == c.Ay && p.PosZ == c.Az;

        // Both Traffic tools emit one zero-length NetCourse at the edited junction.
        // Never replay it alone if an incompatible plugin skipped the actual payload.
        internal static bool ValidBatch(ToolActionCommand cmd, Func<ulong, bool> missing)
        {
            if (!IsTool(cmd.ToolName)) return !cmd.Definitions.Exists(d => d?.Extras?.Traffic != null);
            if (!cmd.AwaitHost || cmd.EditKind != DirectEditKind.None || cmd.Removal != AreaRemoval.None ||
                cmd.Definitions.Count < 2 || cmd.Definitions.Count > TrafficEdit.Limit + 1) return false;
            bool signs = cmd.ToolName == Priorities;
            var sources = new HashSet<(ulong, int)>();
            ulong junction = 0;
            bool course = false;
            int rows = 0;
            foreach (var d in cmd.Definitions)
            {
                if (d == null || d.Flags != 0 || d.OriginalNetId == 0 || d.OwnerNetId != 0 || d.AttachedNetId != 0 ||
                    d.AttachedPrefab != null || d.SubPrefab != null || d.ObjectDef != null || d.OwnerDef != null ||
                    d.BrushDef != null || d.Zoning != null || d.Upgraded != null || d.AreaNodes != null ||
                    d.RouteWaypoints != null || d.RouteColor != null) return false;
                var edit = d.Extras?.Traffic;
                ulong node;
                if (edit == null)
                {
                    var c = d.NetCourse;
                    node = d.OriginalNetId;
                    // MathUtils.Length samples the point 16 times. Float rounding can make the sum nonzero.
                    if (course || d.Extras != null || d.Prefab?.IsValid != true || c == null ||
                        !(c.Length >= 0 && c.Length <= 0.25f) || c.ElevX != 0 || c.ElevY != 0 ||
                        c.FixedIndex != -1 || !Endpoint(c.Start, c, node, false) || !Endpoint(c.End, c, node, true) ||
                        c.Ax != c.Bx || c.Ax != c.Cx || c.Ax != c.Dx || c.Ay != c.By || c.Ay != c.Cy ||
                        c.Ay != c.Dy || c.Az != c.Bz || c.Az != c.Cz || c.Az != c.Dz) return false;
                    course = true;
                }
                else
                {
                    node = edit.NodeNetId;
                    if (d.Prefab != null || d.NetCourse != null || !d.Extras.IsWellFormed() ||
                        signs != (edit.Priorities != null) || d.OriginalNetId != (signs ? edit.EdgeNetId : node) ||
                        !sources.Add((edit.EdgeNetId, edit.Source?.Index ?? 0))) return false;
                    rows += (edit.Priorities?.Length ?? 0) + (edit.BeforePriorities?.Length ?? 0) +
                        (edit.Links?.Length ?? 0) + (edit.BeforeLinks?.Length ?? 0);
                    if (rows > 4096) return false;
                    foreach (ulong id in edit.References()) if (missing(id)) return false;
                }
                if (junction != 0 && node != junction) return false;
                junction = node;
            }
            return course;
        }
    }
}
