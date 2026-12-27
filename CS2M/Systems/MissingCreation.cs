using System.Collections.Generic;
using CS2M.API;
using CS2M.API.Networking;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using Game.Tools;

namespace CS2M.Systems
{
    // One previously skipped, never applied, additive operation. Its host
    // output must explain all missing IDs at this revision before we retry.
    internal static class MissingCreation
    {
        internal static bool IsAdditive(ToolActionCommand cmd) =>
            cmd != null && cmd.Revision > 0 &&
            (cmd.ToolName is "Net Tool" or "NetTool" or "Object Tool" or "ObjectTool" or "Area Tool" or "AreaTool") &&
            cmd.Definitions?.Count > 0 && cmd.Definitions.Count <= SectorTable.Limit &&
            cmd.AssignedBindings?.Count > 0 && cmd.AssignedBindings.Count <= SectorTable.Limit &&
            cmd.Definitions.TrueForAll(d => d != null && d.OriginalNetId == 0 &&
                (d.Flags & (uint)CreationFlags.Delete) == 0 && d.Upgraded == null &&
                d.Zoning == null && d.BrushDef == null && d.RouteWaypoints == null &&
                (cmd.ToolName is "Area Tool" or "AreaTool"
                    ? cmd.AwaitHost && d.AreaNodes?.Count >= 3 && d.Prefab?.IsValid == true &&
                        d.NetCourse == null && d.ObjectDef == null && d.OwnerNetId == 0 && d.AttachedNetId == 0
                    : d.AreaNodes == null && (d.NetCourse != null || d.ObjectDef != null)));

        internal static bool Verified(ToolActionCommand cmd, ConstructionReceiver stream,
            IReadOnlyList<SectorRecord> missing)
        {
            if (!IsAdditive(cmd) || !stream.CanRetryCreation(cmd.Revision) || missing == null ||
                missing.Count != cmd.AssignedBindings.Count) return false;
            var expected = new Dictionary<ulong, string>();
            foreach (var binding in cmd.AssignedBindings)
            {
                if (binding == null || binding.NetId == 0 || expected.ContainsKey(binding.NetId) ||
                    string.IsNullOrEmpty(binding.CanonicalKey)) return false;
                expected.Add(binding.NetId, binding.CanonicalKey);
            }
            foreach (var row in missing)
            {
                if (row == null || row.Fingerprint == 0 || !expected.TryGetValue(row.Id, out var key) ||
                    (row.Key != key && ToolBindingMatcher.WithDetail(row.Key, row.Detail) != key)) return false;
                expected.Remove(row.Id);
            }
            return true;
        }
    }

    public partial class ToolSyncReplaySystem
    {
        private ToolActionCommand _skippedCreation;
        private ToolActionCommand _retryingCreation;
        private int _skippedSession;
        private long _retriedRevision = -1;

        private void RememberSkipped(ToolActionCommand cmd)
        {
            if (NetworkInterface.Instance.LocalPlayer.PlayerType != PlayerType.CLIENT ||
                !MissingCreation.IsAdditive(cmd) || _skippedSession == ToolSyncState.Session &&
                _retriedRevision == cmd.Revision) return;
            _skippedSession = ToolSyncState.Session;
            _retriedRevision = -1;
            _skippedCreation = cmd;
        }

        internal bool RetrySkippedCreation(IReadOnlyList<SectorRecord> missing)
        {
            var stream = NetworkInterface.Instance.LocalPlayer.Construction;
            var cmd = _skippedCreation;
            if (_skippedSession != ToolSyncState.Session || !MissingCreation.Verified(cmd, stream, missing) ||
                ToolSyncState.Guard.GetRejection(cmd, true) != null || ValidateReferences(cmd) != null ||
                !_tempQuery.IsEmpty || HasLocalDefinitions()) return false;
            foreach (var b in cmd.AssignedBindings)
                if (_registry.TryGetEntity(b.NetId, out _)) return false;

            _skippedCreation = null;
            _retryingCreation = cmd;
            _retriedRevision = cmd.Revision;
            ToolSyncState.Incoming.Enqueue(cmd);
            ToolSyncState.History.Record(cmd, "pending");
            Log.Info($"[Sector] Replaying verified missing creation at revision {cmd.Revision} once.");
            return true;
        }
    }
}
