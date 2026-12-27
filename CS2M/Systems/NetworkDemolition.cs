using System;
using System.Collections.Generic;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using Game.Tools;

namespace CS2M.Systems
{
    internal static class NetworkDemolition
    {
        // Called once at capture, before the outbox. A failed replay can hold the
        // global acknowledgement back even after the player sees newer pipe segments.
        // Never advance a queued click, a retry, or the receiver's global state.
        internal static bool TryUseSelectionRevision(ToolActionCommand cmd, ConstructionReceiver stream,
            Func<ulong, (ulong start, ulong end)> endpoints)
        {
            if (stream.FailedRevision == 0 || stream.HasGap || stream.ProcessedThrough != stream.ReceivedThrough ||
                stream.ProcessedThrough <= stream.FailedRevision || cmd.BaseRevision != stream.AppliedThrough ||
                !cmd.AwaitHost || cmd.Revision != 0 || cmd.Removal != AreaRemoval.None ||
                cmd.ToolName is not ("Bulldoze Tool" or "BulldozeTool") ||
                cmd.Definitions == null || cmd.Definitions.Count == 0 || cmd.References == null)
                return false;

            // Both the original edge and its junctions must have been captured.
            // ValidateReferences checks every identity on the host before preview
            // and again before commit. Later edits still conflict in CheckTargets.
            var expected = new HashSet<ulong>();
            foreach (var d in cmd.Definitions)
            {
                if (d == null || d.Flags != (uint)CreationFlags.Delete || d.OriginalNetId == 0 ||
                    d.MissingDependency || d.MissingDeleteDependency || d.OwnerNetId != 0 ||
                    d.AttachedNetId != 0 || d.AttachedPrefab != null || d.Upgraded != null ||
                    d.AreaNodes != null || d.ObjectDef != null || d.OwnerDef != null || d.BrushDef != null ||
                    d.Zoning != null || d.RouteWaypoints != null || d.RouteColor != null) return false;
                var (start, end) = endpoints(d.OriginalNetId);
                if (start == 0 || end == 0 || start == end || start == d.OriginalNetId || end == d.OriginalNetId)
                    return false;
                if (d.NetCourse != null && (d.NetCourse.Start?.EntityNetId != start ||
                                             d.NetCourse.End?.EntityNetId != end)) return false;
                expected.Add(d.OriginalNetId);
                expected.Add(start);
                expected.Add(end);
            }
            foreach (var r in cmd.References)
            {
                if (r == null || !expected.Remove(r.NetId) || string.IsNullOrWhiteSpace(r.CanonicalKey) ||
                    (r.Witness == null && string.IsNullOrWhiteSpace(r.Detail))) return false;
            }
            if (expected.Count != 0) return false;
            cmd.BaseRevision = stream.ProcessedThrough;
            return true;
        }
    }
}
