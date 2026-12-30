using System.Collections.Generic;
using CS2M.API.Networking;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;

namespace CS2M.Systems
{
    // These tools edit existing components, without a vanilla construction preview.
    // They still go through the ordinary ordered journal, target checks and receipts.
    internal static class DirectEdits
    {
        internal const int Limit = 512;

        internal static bool Handles(ToolActionCommand cmd) => cmd.EditKind != DirectEditKind.None;

        internal static string Submit(ToolActionCommand cmd)
        {
            var local = NetworkInterface.Instance.LocalPlayer;
            if (!local.CanEdit || local.PlayerStatus != PlayerStatus.PLAYING) return "Waiting for host edits";
            string error = ToolSyncState.Guard.GetRejection(cmd, true);
            if (error != null) return error;
            if (!ToolSyncState.QueueLocalRequest(cmd, local.PlayerType, local.NowMs)) return "Construction queue full";
            if (local.PlayerType == PlayerType.CLIENT)
                ToolSyncState.Outbox.Pump(local.NowMs, local.SendToServer);
            return null;
        }

        internal static string Validate(ToolActionCommand cmd)
        {
            if (!cmd.AwaitHost || cmd.Removal != AreaRemoval.None || cmd.Definitions.Count > Limit ||
                cmd.References == null || cmd.References.Count > Limit * 3 ||
                !EcsOutcome.Valid(cmd.Outcome, cmd.Revision))
                return "Invalid direct edit batch";
            if (cmd.AssignedBindings?.Count > 0)
            {
                // Only a committed journal entry can bind regenerated objects.
                if (cmd.Revision <= 0) return "Unexpected direct edit bindings";
                var ids = new HashSet<ulong>();
                foreach (var b in cmd.AssignedBindings)
                    if (b == null || b.NetId == 0 || b.NetId == ulong.MaxValue ||
                        string.IsNullOrWhiteSpace(b.CanonicalKey) || !ids.Add(b.NetId))
                        return "Invalid regenerated object";
                foreach (var r in cmd.References)
                    if (r == null || ids.Contains(r.NetId)) return "Reused direct edit target";
            }
            var targets = new HashSet<ulong>();
            foreach (var d in cmd.Definitions)
            {
                if ((d.OriginalNetId == 0) != (cmd.EditKind == DirectEditKind.Document) ||
                    !targets.Add(d.OriginalNetId) || d.Flags != 0 ||
                    d.MissingDeleteDependency || d.SubPrefab != null || d.OwnerDef != null ||
                    d.OwnerNetId != 0 || d.AttachedPrefab != null || d.Extras != null ||
                    d.BrushDef != null || d.Upgraded != null || d.Zoning != null ||
                    d.RouteWaypoints != null || d.RouteColor != null)
                    return "Invalid direct edit target";
                if (cmd.EditKind != DirectEditKind.Transform && (d.NetCourse != null || d.AreaNodes != null || d.AttachedNetId != 0))
                    return "Unexpected geometry";
            }
            return cmd.EditKind switch
            {
                DirectEditKind.Transform => TransformSync.Validate(cmd),
                DirectEditKind.Tree => TreeEditSync.Validate(cmd),
                DirectEditKind.ObjectOption => ObjectOptionSync.Validate(cmd),
                DirectEditKind.Property => Mods.ModChanges.Validate(cmd),
                DirectEditKind.Document => Mods.ModDocuments.Validate(cmd),
                DirectEditKind.SubElement => SubElementSync.Validate(cmd),
                _ => "Unknown tool"
            };
        }

        internal static string Apply(ToolActionCommand cmd, NetworkEntityRegistrySystem registry) =>
            cmd.EditKind switch
            {
                DirectEditKind.Transform => TransformSync.Apply(cmd, registry),
                DirectEditKind.Tree => TreeEditSync.Apply(cmd, registry),
                DirectEditKind.ObjectOption => ObjectOptionSync.Apply(cmd, registry),
                DirectEditKind.Property => Mods.ModChanges.Apply(cmd, registry),
                DirectEditKind.Document => Mods.ModDocuments.Apply(cmd, registry),
                DirectEditKind.SubElement => SubElementSync.Apply(cmd, registry),
                _ => "Unknown tool"
            };
    }
}
