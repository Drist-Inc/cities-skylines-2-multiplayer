using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using CS2M.API;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using Unity.Mathematics;

namespace CS2M.Systems
{
    internal static class SectorRepair
    {
        private static readonly Queue<(ulong page, ulong digest)> Pages = new();
        private static readonly List<SectorRecord> Remote = new();
        private static readonly List<SectorRecord> Here = new();
        private static readonly SectorAgreement Agreement = new();
        private static uint _survey;
        private static long _revision, _sendAt, _timeout;
        private static ulong _hostHash, _localHash, _expected, _hostMax;
        private static int _hostCount;
        private static SectorCommand _request;
        private static NetworkEntityRegistrySystem _registry;
        private static float3? _focus;
        private static bool _reported;
        private static long _checkingRevision = -1;
        private static int _matches;

        internal static int Status { get; private set; }
        internal static bool Surveying => _request != null;
        internal static int SurveyDone { get; private set; }
        internal static int SurveyTotal { get; private set; }
        internal static int DifferenceCount { get; private set; }
        internal static bool NeedsAttention => Status == 2 && !Equivalent &&
            NetworkInterface.Instance.LocalPlayer.Recovery.Confirmed && ToolSyncState.Guard.ConsecutiveMismatches >= 6;
        internal static bool Equivalent
        {
            get
            {
                if (!Agreement.Confirmed) return false;
                var stream = NetworkInterface.Instance.LocalPlayer.Construction;
                return stream.CanCompare(_revision) && stream.FailedRevision == 0;
            }
        }
        internal static bool TryGetFocus(out float3 position)
        {
            position = _focus.GetValueOrDefault();
            return _focus.HasValue;
        }

        private static void End()
        {
            SurveyDone = SurveyTotal = 0;
            Pages.Clear();
            Remote.Clear();
            Here.Clear();
            _request = null;
            _registry = null;
        }

        internal static void Reset()
        {
            End();
            Agreement.Reset();
            _reported = false;
            _checkingRevision = -1;
            _matches = 0;
            _focus = null;
            Status = DifferenceCount = 0;
        }

        internal static bool CanInspect(NetworkInterface net) =>
            net.LocalPlayer.PlayerStatus == PlayerStatus.PLAYING && !net.IsTransferringWorld &&
            ToolSyncState.CanCompareWorld && ToolSyncState.PendingLocalAction == null &&
            ToolSyncState.PendingClientCreated.Count == 0 && ToolSyncState.Outbox.Count == 0;

        internal static void Observe(NetworkEntityRegistrySystem registry, WorldChecksumCommand host,
            bool matches, int consecutive)
        {
            var stream = NetworkInterface.Instance.LocalPlayer.Construction;
            if (matches)
            {
                NetworkInterface.Instance.LocalPlayer.Recovery.Clear();
                bool wasDifferent = Status == 1 || Status == 2;
                End();
                Agreement.Reset();
                _focus = null;
                _reported = false;
                DifferenceCount = 0;
                Status = wasDifferent ? 3 : 0;
                // This comparison covers object bindings, not arbitrary tools.
                // Never acknowledge a rejected edit merely because its count matches.
                if (stream.FailedRevision != 0 && stream.FailureReason == ConstructionReceiver.IncompleteBindings)
                {
                    if (_checkingRevision != host.Revision) _matches = 0;
                    _checkingRevision = host.Revision;
                    if (++_matches >= 2 && stream.ConfirmCompleteBindings(host.Revision))
                    {
                        Status = 3;
                        ToolSyncState.History.Recovered(host.Revision);
                    }
                }
                return;
            }

            _matches = 0;
            if (registry.RegisteredCount != host.RegisteredCount) Agreement.Reset();
            bool same = _revision == host.Revision && _hostHash == host.Hash &&
                _localHash == registry.Sectors.WorldHash && _hostCount == host.RegisteredCount;
            if (!same)
            {
                NetworkInterface.Instance.LocalPlayer.Recovery.Clear();
                End();
                _reported = false;
                _focus = null;
                DifferenceCount = 0;
            }
            if (Agreement.Current(registry.Sectors, host.Revision, host.RegisteredCount, host.Hash) && Equivalent) return;
            if (consecutive < 2) { Status = 1; return; }
            if (_request != null && _registry == registry) return;
            End();
            Status = 2;
            if (!CanInspect(NetworkInterface.Instance)) return;
            if (++_survey == 0) ++_survey;
            _revision = host.Revision;
            _localHash = registry.Sectors.WorldHash;
            _hostHash = host.Hash;
            _hostCount = host.RegisteredCount;
            _registry = registry;
            Schedule(true, 0);
        }

        private static void Schedule(bool summary, ulong page)
        {
            _request = new SectorCommand
            {
                Revision = _revision, WorldHash = _hostHash, Page = page, Survey = _survey,
                Summary = summary, Values = summary ? null : _registry.Sectors.Values(page)
            };
            _timeout = 0;
            _sendAt = NetworkInterface.Instance.LocalPlayer.NowMs + 110;
        }

        private static bool Current(LocalPlayer local) => local.PlayerType == PlayerType.CLIENT &&
            local.Construction.CanCompare(_revision) &&
            _registry != null && _registry.Sectors.Revision == _revision &&
            _registry.Sectors.WorldHash == _localHash && CanInspect(NetworkInterface.Instance);

        internal static void Poll(LocalPlayer local)
        {
            if (_request == null) return;
            if (!Current(local) || _timeout != 0 && local.NowMs > _timeout)
            {
                End();
                return;
            }
            if (_timeout != 0 || local.NowMs < _sendAt) return;
            _timeout = local.NowMs + 3500;
            local.SendToServer(_request);
        }

        // Network callbacks can run before Poll notices an expired request.
        internal static bool AcceptsReply(SectorCommand request, SectorCommand reply, long now, long timeout) =>
            request != null && reply?.Reply == true && timeout != 0 && now <= timeout &&
            reply.Survey == request.Survey && reply.WorldHash == request.WorldHash &&
            reply.Revision == request.Revision && reply.Page == request.Page &&
            reply.Summary == request.Summary && reply.MaxPage <= SectorPlan.LastPage;

        internal static void Receive(NetworkEntityRegistrySystem registry, SectorCommand cmd)
        {
            var local = NetworkInterface.Instance.LocalPlayer;
            if (!AcceptsReply(_request, cmd, local.NowMs, _timeout) || _registry != registry || !Current(local)) return;
            var table = registry.Sectors;
            if (cmd.Summary && cmd.Page == 0) _hostMax = cmd.MaxPage;
            else if (_hostMax != cmd.MaxPage) { End(); return; }
            if (cmd.Summary)
            {
                if (cmd.Values?.Length != SectorTable.Window || cmd.Rows != null) return;
                if (!SectorPlan.CanSurvey(table.MaxPage, cmd.MaxPage)) { End(); return; }
                for (int i = 0; i < cmd.Values.Length; ++i)
                {
                    ulong page = cmd.Page + (ulong)i;
                    if (cmd.Values[i] != table.Digest(page)) Pages.Enqueue((page, cmd.Values[i]));
                }
                local.Resync.Progress(local.NowMs);
                // Only count validated host replies. The detail page count becomes known
                // as the summaries arrive.
                SurveyDone++;
                SurveyTotal = 1 + (int)(Math.Max(table.MaxPage, cmd.MaxPage) / SectorTable.Window) + Pages.Count;
                ulong next = cmd.Page + SectorTable.Window;
                if (next <= Math.Max(table.MaxPage, cmd.MaxPage))
                {
                    Schedule(true, next);
                    return;
                }
            }
            else
            {
                if (!SectorPlan.ValidatePage(cmd, _request.Values, table.Digest(cmd.Page), _expected))
                {
                    End();
                    return;
                }
                local.Resync.Progress(local.NowMs);
                SurveyDone++;
                foreach (var other in cmd.Rows)
                {
                    if (Remote.Count == SectorTable.Limit) { Complete(false); return; }
                    var mine = registry.ReadSectorRecord(other.Id, _request.Values[(other.Id - 1) % SectorTable.Width]);
                    if (mine == null) { End(); return; }
                    Remote.Add(other);
                    Here.Add(mine);
                }
            }
            if (Pages.Count == 0) { Complete(true); return; }
            var detail = Pages.Dequeue();
            _expected = detail.digest;
            Schedule(false, detail.page);
        }

        private static void Complete(bool complete)
        {
            try
            {
                DifferenceCount = Remote.Count;
                bool full = complete && Pages.Count == 0 && _hostMax == _registry.Sectors.MaxPage &&
                    _registry.RegisteredCount == _hostCount;
                bool rounding = Agreement.Verify(_registry.Sectors, _revision, _hostCount, _hostHash, Here, Remote, full);
                if (Remote.Count == 0) return;
                // Terrain readback can change a static child's pose on later frames.
                // Only repair verified children after a complete, current survey.
                if (full && !rounding && _registry.AlignSectorDecorations(Here, Remote) > 0)
                {
                    Status = 1;
                    NetworkInterface.Instance.LocalPlayer.Recovery.Clear();
                    Log.Info($"[Sector] Restored child transforms from host at revision {_revision}. Awaiting verification.");
                    return;
                }
                var first = Remote[0].Fingerprint != 0 ? Remote[0] : Here[0];
                _focus = new float3(first.X, first.Y, first.Z);
                if (!_reported)
                {
                    _reported = true;
                    RecordIncident(complete);
                }
                if (rounding)
                {
                    var local = NetworkInterface.Instance.LocalPlayer;
                    local.Recovery.Clear();
                    // Equivalent requires a clean ledger. Resolve verified binding
                    // failures first, using the same guard as exact checksum matches.
                    if (Agreement.ConfirmBindings(local.Construction))
                        ToolSyncState.History.Recovered(_revision);
                    if (Equivalent)
                    {
                        Status = DifferenceCount = 0;
                        _focus = null;
                        Log.Info($"[Sector] Confirmed {Remote.Count} rounding differences in two full surveys at revision {_revision}. No bindings changed.");
                    }
                    else Status = 1;
                    return;
                }
                if (!complete)
                {
                    // A large repaint can change more than the survey limit
                    // without changing the object count. Warn only after the
                    // usual two stable observations. Never apply a partial edit.
                    CheckRecovery();
                    return;
                }
                // Replay only when a single skipped action accounts for the entire
                // difference. Do not mix a binding change and a tool replay in one pass.
                if (Here.TrueForAll(row => row.Fingerprint == 0))
                {
                    var replay = _registry.World.GetExistingSystemManaged<ToolSyncReplaySystem>();
                    if (replay?.RetrySkippedCreation(Remote) == true) Status = 1;
                    else CheckRecovery();
                    return;
                }
                var before = new List<SectorRecord>();
                var after = new List<SectorRecord>();
                for (int i = 0; i < Here.Count; i++)
                {
                    // A change to a node ID also changes its adjacent edges' checksums.
                    if (SameBindingAndContent(Here[i], Remote[i])) continue;
                    before.Add(Here[i]);
                    after.Add(Remote[i]);
                }
                if (before.Count == 0 || !_registry.ApplySectorPlan(before, after))
                {
                    CheckRecovery();
                    return;
                }
                // Keep the warning until an independent, fresh checksum from the host.
                Log.Info($"[Sector] Reassigned {before.Count} verified bindings at revision {_revision}. Awaiting verification.");
                Status = 1;
            }
            finally { End(); }
        }

        internal static bool SameBindingAndContent(SectorRecord a, SectorRecord b) =>
            a.Key == b.Key && a.Detail == b.Detail && a.ContentDigest == b.ContentDigest;

        internal static bool HasMaterialChange(IReadOnlyList<SectorRecord> local, IReadOnlyList<SectorRecord> host)
        {
            for (int i = 0; i < local.Count; i++)
                if (IsMaterialChange(local[i], host[i])) return true;
            return false;
        }

        internal static bool IsMaterialChange(SectorRecord a, SectorRecord b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
            if (a.Fingerprint == 0 || b.Fingerprint == 0 ||
                dx * dx + dy * dy + dz * dz > 0.02 * 0.02 ||
                a.Curve != null && b.Curve != null && SectorPrecision.CurveDelta(a.Curve, b.Curve) > 0.02)
                return true;
            // Upgrades and reconnected roads can keep the same coordinates.
            return SectorPrecision.Classify(a, b) is "kind" or "prefab" or "bindings" or "content";
        }

        private static void CheckRecovery()
        {
            var local = NetworkInterface.Instance.LocalPlayer;
            bool material = local.Construction.FailedRevision != 0 || HasMaterialChange(Here, Remote);
            if (!local.Recovery.Observe(local.NowMs, _revision, _localHash, _hostHash, Current(local), material))
                return;
            // Keep checking bindings and leave a full reload to the client.
            Log.Warn($"[Sector] Confirmed construction mismatch at revision {_revision}. Continuing local repair without reloading the city.");
        }

        private static void RecordIncident(bool complete)
        {
            var stream = NetworkInterface.Instance.LocalPlayer.Construction;
            int localCount = _registry.RegisteredCount;
            Log.Warn($"[Sector] Revision {_revision}, differences={Remote.Count}, complete={complete}, localCount={localCount}, hostCount={_hostCount}.");
            var b = SectorDiagnostics.BeginReport(stream, ToolSyncState.History, localCount, _hostCount,
                _localHash, _hostHash, complete);
            if (b == null) return;
            for (int i = 0; i < Remote.Count; i++)
            {
                var a = Here[i];
                var b2 = Remote[i];
                string delta = FormattableString.Invariant(
                    $"id={a.Id} class={SectorPrecision.Classify(a, b2)} deltaXYZ=({b2.X - (double)a.X:F7},{b2.Y - (double)a.Y:F7},{b2.Z - (double)a.Z:F7}) maxCurveDelta={SectorPrecision.CurveDelta(a.Curve, b2.Curve):F7}");
                if (i < 3) Log.Info("[Sector] " + delta);
                b.Append(delta).AppendLine(FormattableString.Invariant(
                    $" local={a.Fingerprint:x16} at={a.X:G9},{a.Y:G9},{a.Z:G9} host={b2.Fingerprint:x16} at={b2.X:G9},{b2.Y:G9},{b2.Z:G9} sameKey={a.Key == b2.Key} sameContext={a.Detail == b2.Detail}"));
                if (a.Links != null || b2.Links != null)
                    b.AppendLine($"  links local={Links(a)} host={Links(b2)}");
            }
            static string Links(SectorRecord row) => row.Links == null ? "unknown" : string.Join(",", row.Links);
            var directory = Path.Combine(UnityEngine.Application.persistentDataPath, "Logs");
            var report = b.ToString();
            _ = Task.Run(() =>
            {
                try
                {
                    if (!Directory.Exists(directory) ||
                        (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
                    string path = Path.Combine(directory, "CS2M-Desync.txt");
                    if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
                    File.WriteAllText(path, report);
                }
                catch (Exception ex) { Log.Warn("[Sector] Cannot save diagnostics: " + ex.Message); }
            });
        }
    }

    internal static class SectorDiagnostics
    {
        internal static StringBuilder BeginReport(ConstructionReceiver stream, ConstructionHistory history,
            int localCount, int hostCount, ulong localHash, ulong hostHash, bool complete)
        {
            // A survey can finish after the city unloads. Keep the last populated report.
            if (localCount == 0 && hostCount > 0) return null;

            var b = new StringBuilder();
            b.AppendLine($"UTC={DateTime.UtcNow:O} received={stream.ReceivedThrough} processed={stream.ProcessedThrough} " +
                $"applied={stream.AppliedThrough} failed={stream.FailedRevision} failureReason={Reason(stream.FailureReason)}");
            b.AppendLine($"local={localHash:x16} host={hostHash:x16} complete={complete} localCount={localCount} hostCount={hostCount}");
            foreach (var e in history.Entries)
            {
                b.Append($"revision={e.Revision} playerId={e.Author} seq={e.ActionSeq} result={e.Result}");
                if (!string.IsNullOrEmpty(e.Reason)) b.Append(" reason=").Append(Reason(e.Reason));
                b.AppendLine();
            }
            return b;
        }

        // A rejection reason can come from the host. Keep each event on one bounded line.
        private static string Reason(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            int length = 0;
            while (length < text.Length && length < 160 && !char.IsControl(text[length]) &&
                text[length] != '\u2028' && text[length] != '\u2029') length++;
            return text.Substring(0, length);
        }
    }
}
