using System;
using System.Collections.Generic;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using Game.Areas;
using Game.Tools;
using Unity.Entities;

namespace CS2M.Systems
{
    internal sealed class ServiceDistrictSelection
    {
        internal readonly Entity Owner;
        internal readonly HashSet<(Entity district, bool overlay)> Districts = new();

        internal ServiceDistrictSelection(Entity owner) => Owner = owner;

        internal bool ChangedTo(ServiceDistrictSelection next) =>
            next != null && Owner == next.Owner && !Districts.SetEquals(next.Districts);

        internal static ServiceDistrictSelection Capture(EntityManager em, Entity owner)
        {
            if (owner == Entity.Null || !em.Exists(owner) || em.HasComponent<Game.Common.Deleted>(owner) ||
                em.HasComponent<Temp>(owner)) return null;
            var selection = new ServiceDistrictSelection(owner);
            if (em.HasBuffer<ServiceDistrict>(owner))
            {
                var districts = em.GetBuffer<ServiceDistrict>(owner, true);
                for (int i = 0; i < districts.Length; i++)
                    selection.Districts.Add((districts[i].m_District, false));
            }
            if (em.HasBuffer<ServiceOverlayDistrict>(owner))
            {
                var overlays = em.GetBuffer<ServiceOverlayDistrict>(owner, true);
                for (int i = 0; i < overlays.Length; i++)
                    selection.Districts.Add((overlays[i].m_District, true));
            }
            return selection;
        }
    }

    // Only exists on the capturing client. The wire format still uses the
    // ordinary NetId, canonical key, geometry witness and detail fields.
    internal readonly struct SelectionTarget
    {
        internal enum Kind { Missing, Node, Edge, Object }
        internal readonly Kind Type;
        internal readonly ulong Start, End;
        internal readonly string Detail;

        private SelectionTarget(Kind type, ulong start = 0, ulong end = 0, string detail = null) =>
            (Type, Start, End, Detail) = (type, start, end, detail);

        internal static SelectionTarget Node => new(Kind.Node);
        internal static SelectionTarget Edge(ulong start, ulong end) => new(Kind.Edge, start, end);
        internal static SelectionTarget Object(string detail) => new(Kind.Object, detail: detail);
    }

    internal static class ToolSelection
    {
        // A failed binding can hold the global ACK at 32 while the player is
        // looking at revision 61. Freeze the conflict boundary at capture only.
        // The outbox and replay path must never advance an existing request.
        private static bool CanCheck(ToolActionCommand cmd, ConstructionReceiver stream) =>
            stream.FailedRevision != 0 && !stream.HasGap && stream.ProcessedThrough == stream.ReceivedThrough &&
            (stream.ProcessedThrough > stream.FailedRevision || stream.FailureReason == ConstructionReceiver.IncompleteBindings) &&
            cmd.Revision == 0 && cmd.BaseRevision == stream.AppliedThrough && cmd.References?.Count > 0;

        internal static bool TryUsePanelRevision(ToolActionCommand cmd, ConstructionReceiver stream)
        {
            // ApplyPanelRemoval recomputes the district, park, upgrade or line
            // proof immediately before submitting the deletion.
            if (!CanCheck(cmd, stream) || !DistrictDeletePatch.Valid(cmd)) return false;
            cmd.BaseRevision = stream.ProcessedThrough;
            return true;
        }

        internal static bool TryUseSelectionRevision(ToolActionCommand cmd, ConstructionReceiver stream,
            Func<ulong, SelectionTarget> resolve)
        {
            if (!CanCheck(cmd, stream) || cmd.Removal != AreaRemoval.None ||
                ToolSyncState.Guard.GetRejection(cmd, true) != null) return false;

            var targets = new Dictionary<ulong, SelectionTarget>(cmd.References.Count);
            foreach (var r in cmd.References)
            {
                var target = resolve(r.NetId);
                if (target.Type == SelectionTarget.Kind.Missing) return false;
                if (target.Type == SelectionTarget.Kind.Object)
                {
                    if (string.IsNullOrWhiteSpace(target.Detail) || r.Witness != null ||
                        r.Detail != null && r.Detail != target.Detail) return false;
                }
                else if (r.Witness == null && string.IsNullOrWhiteSpace(r.Detail)) return false;
                targets.Add(r.NetId, target);
            }

            // An edge may be a split point, an attachment, or the selected
            // segment. The two junctions are implicit dependencies in all cases.
            bool Node(ulong id) => id != 0 && targets.TryGetValue(id, out var item) &&
                item.Type == SelectionTarget.Kind.Node;
            foreach (var t in targets.Values)
                if (t.Type == SelectionTarget.Kind.Edge && (t.Start == t.End || !Node(t.Start) || !Node(t.End)))
                    return false;

            const uint delete = (uint)CreationFlags.Delete;
            bool bulldozer = cmd.ToolName is "Bulldoze Tool" or "BulldozeTool";
            foreach (var d in cmd.Definitions)
            {
                if (!cmd.AwaitHost && (d.NetCourse != null || d.ObjectDef != null || d.Upgraded != null ||
                    d.RouteWaypoints != null || (d.Flags & delete) != 0)) return false;
                if (bulldozer && d.Flags != delete) return false;
                if ((d.Flags & delete) == 0 || targets[d.OriginalNetId].Type != SelectionTarget.Kind.Edge) continue;
                var edge = targets[d.OriginalNetId];
                if (!bulldozer || d.OwnerNetId != 0 || d.AttachedNetId != 0 || d.AttachedPrefab != null ||
                    d.Upgraded != null || d.AreaNodes != null || d.ObjectDef != null || d.OwnerDef != null ||
                    d.BrushDef != null || d.Zoning != null || d.RouteWaypoints != null || d.RouteColor != null)
                    return false;
                if (d.NetCourse != null && (d.NetCourse.Start.EntityNetId != edge.Start ||
                                             d.NetCourse.End.EntityNetId != edge.End)) return false;
            }

            // Commit the new evidence only when the entire batch was proven.
            foreach (var r in cmd.References)
                if (targets[r.NetId].Type == SelectionTarget.Kind.Object) r.Detail = targets[r.NetId].Detail;
            cmd.BaseRevision = stream.ProcessedThrough;
            return true;
        }
    }
}
