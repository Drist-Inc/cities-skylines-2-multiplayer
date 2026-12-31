using System;
using System.Collections.Generic;
using System.Diagnostics;
using Colossal.UI.Binding;
using CS2M.API.Networking;
using CS2M.Networking;
using CS2M.Systems;
using Game;
using Unity.Mathematics;

namespace CS2M.UI
{
    public partial class UISystem
    {
        private readonly Stopwatch _panelClock = Stopwatch.StartNew();
        private ValueBinding<List<string>> _checkpoints;
        private ValueBinding<string> _restoreStatus;
        private ValueBinding<CoopOverview> _overview;
        private ValueBinding<List<HistoryRow>> _history;
        private ValueBinding<bool> _focusFailed;
        private ValueBinding<string> _localSave;
        private bool _coopOpen;
        private long _nextOverview, _failureUntil;
        private int _historyVersion = -1;
        private long _checkingRevision;

        private void RegisterCoopBindings()
        {
            AddBinding(_localSave = new ValueBinding<string>(Mod.Name, "LocalSave", ""));
            AddBinding(new TriggerBinding(Mod.Name, "SaveLocal", ClientCitySave.Request));
            AddBinding(_checkpoints = new ValueBinding<List<string>>(Mod.Name, "HostCheckpoints",
                new List<string>(), new ListWriter<string>()));
            AddBinding(_restoreStatus = new ValueBinding<string>(Mod.Name, "RestoreStatus", ""));
            AddBinding(new TriggerBinding<string>(Mod.Name, "RestoreHost", RestoreHost));
            AddBinding(_overview = new ValueBinding<CoopOverview>(Mod.Name, "CoopOverview", new CoopOverview(),
                new ValueWriter<CoopOverview>()));
            AddBinding(_history = new ValueBinding<List<HistoryRow>>(Mod.Name, "CoopHistory",
                new List<HistoryRow>(), new ListWriter<HistoryRow>(new ValueWriter<HistoryRow>())));
            AddBinding(_focusFailed = new ValueBinding<bool>(Mod.Name, "FocusFailed", false));
            AddBinding(new TriggerBinding<bool>(Mod.Name, "CoopVisible", SetCoopVisible));
            AddBinding(new TriggerBinding<int>(Mod.Name, "FocusCursor", id => FocusPlayer(id, false)));
            AddBinding(new TriggerBinding<string>(Mod.Name, "FocusChatPlayer", FocusChatPlayer));
            AddBinding(new TriggerBinding<int>(Mod.Name, "FocusMarker", id => FocusPlayer(id, true)));
            AddBinding(new TriggerBinding<string>(Mod.Name, "FocusHistory", FocusHistory));
            AddBinding(new TriggerBinding<string>(Mod.Name, "ReturnView", key => HandleView(key, true)));
            AddBinding(new TriggerBinding<string>(Mod.Name, "ForgetView", key => HandleView(key, false)));
            AddBinding(new TriggerBinding<string>(Mod.Name, "CheckEdit", key => ReviewEdit(key, r => r.CheckAgain())));
            AddBinding(new TriggerBinding<string>(Mod.Name, "SkipEdit", key => ReviewEdit(key, r => r.Skip(ToolSyncState.History))));
            AddBinding(new TriggerBinding<string>(Mod.Name, "RetryEdit", key => ReviewEdit(key, r =>
                r.Retry(NetworkInterface.Instance.LocalPlayer, World.GetExistingSystemManaged<ToolSyncReplaySystem>()))));
            AddBinding(new TriggerBinding(Mod.Name, "FocusDifference", () =>
                Focus(SectorRepair.TryGetFocus(out var p), p)));
        }

        private void RestoreHost(string label)
        {
            if (_gameMode != GameMode.MainMenu || !_joinMenuVisible.value || HostRecovery.IsRestoring ||
                NetworkInterface.Instance.LocalPlayer.PlayerStatus != PlayerStatus.INACTIVE ||
                !_checkpoints.value.Contains(label)) return;
            _restoreStatus.Update("busy");
            HostRecovery.Restore(label, success =>
            {
                _restoreStatus.Update(success ? "" : "failed");
                if (success) _joinMenuVisible.Update(false);
            });
        }

        private bool CanInspect => _gameMode == GameMode.Game &&
            NetworkInterface.Instance.LocalPlayer.PlayerStatus == PlayerStatus.PLAYING;

        private void SetCoopVisible(bool visible)
        {
            bool open = visible && CanInspect;
            if (open == _coopOpen) return;
            _coopOpen = open;
            Log.Info($"[CoopPanel] {(open ? "Opening" : "Closing")} on {NetworkInterface.Instance.LocalPlayer.PlayerType}.");
            _nextOverview = 0;
            SharedCityStats.SetWatching(_coopOpen);
            if (!_coopOpen)
            {
                _historyVersion = -1;
                _focusFailed.Update(false);
                if (_history.value.Count > 0) _history.Update(new List<HistoryRow>());
            }
        }

        private void FocusPlayer(int id, bool marker)
        {
            if (!CanInspect) return;
            var cursors = World.GetExistingSystemManaged<PlayerCursorSystem>();
            float3 p = default;
            Focus(cursors != null && cursors.TryGetTarget(id, marker, out p), p);
        }

        private void FocusChatPlayer(string name)
        {
            foreach (var player in NetworkInterface.Instance.PlayerListJoined)
            {
                if (player.Username != name || player == NetworkInterface.Instance.LocalPlayer) continue;
                FocusPlayer(player.PlayerId, false);
                return;
            }
            Focus(false, default);
        }

        private void HandleView(string key, bool restore)
        {
            var review = NetworkInterface.Instance.LocalPlayer.Review;
            if (!CanInspect || key != ToolSyncState.Session.ToString() || review.View is not { } view) return;
            if (!restore || World.GetExistingSystemManaged<PlayerCursorSystem>()?.RestoreView(view) == true)
                review.View = null;
            else Focus(false, default);
        }

        private void ReviewEdit(string key, Action<ConstructionReview> action)
        {
            var review = NetworkInterface.Instance.LocalPlayer.Review;
            if (CanInspect && review.First is { } row && key == HistoryRow.Key(row)) action(review);
        }

        private void FocusHistory(string key)
        {
            if (!CanInspect) return;
            if (NetworkInterface.Instance.LocalPlayer.Review.First is { HasPosition: true } first &&
                HistoryRow.Key(first) == key)
            {
                Focus(true, new float3(first.X, first.Y, first.Z));
                if (!_focusFailed.value) World.GetExistingSystemManaged<PlayerCursorSystem>()?.HighlightHistory(first);
                return;
            }
            // Resolve a stable key, not an array index that shifts as new edits arrive.
            foreach (var row in ToolSyncState.History.Entries)
            {
                if (!row.HasPosition || HistoryRow.Key(row) != key) continue;
                Focus(true, new float3(row.X, row.Y, row.Z));
                if (!_focusFailed.value) World.GetExistingSystemManaged<PlayerCursorSystem>()?.HighlightHistory(row);
                return;
            }
            Focus(false, default);
        }

        private void Focus(bool found, float3 target)
        {
            if (!CanInspect) return;
            bool success = found && World.GetExistingSystemManaged<PlayerCursorSystem>()?.Focus(target) == true;
            _focusFailed.Update(!success);
            _failureUntil = _panelClock.ElapsedMilliseconds + 3000;
        }

        private void TickCoopPanel()
        {
            long now = _panelClock.ElapsedMilliseconds;
            if (!CanInspect || now < _nextOverview) return;
            _nextOverview = now + 200;
            if (_localSave.value != ClientCitySave.Status) _localSave.Update(ClientCitySave.Status);
            if (_focusFailed.value && now >= _failureUntil) _focusFailed.Update(false);
            _overview.value.Capture(World.GetExistingSystemManaged<PlayerCursorSystem>(),
                World.GetExistingSystemManaged<SimulationSyncSystem>());
            _overview.TriggerUpdate();

            var history = ToolSyncState.History;
            var stream = NetworkInterface.Instance.LocalPlayer.Construction;
            long checking = stream.CheckingOutcome ? stream.FailedRevision : 0;
            if (!_coopOpen || _historyVersion == history.Version && checking == _checkingRevision) return;
            _checkingRevision = checking;
            _historyVersion = history.Version;
            var rows = new List<HistoryRow>(history.Entries.Count);
            for (int i = history.Entries.Count - 1; i >= 0; i--)
                rows.Add(new HistoryRow(history.Entries[i], checking));
            _history.Update(rows);
        }

        private static string PlayerName(int id)
        {
            if (id < 0) return "";
            foreach (var player in NetworkInterface.Instance.PlayerListConnected)
                if (player.PlayerId == id) return player.Username ?? $"#{id}";
            return $"#{id}";
        }

        private readonly struct HistoryRow : IJsonWritable
        {
            private readonly ConstructionEvent _row;
            private readonly bool _checking;
            public HistoryRow(ConstructionEvent row, long checking)
            {
                _row = row;
                _checking = checking > 0 && row.Revision == checking && row.Reason == ConstructionReceiver.OutcomeMismatch;
            }
            public static string Key(ConstructionEvent row) => $"{ToolSyncState.Session}/{row.Author}/{row.ActionSeq}";

            public void Write(IJsonWriter writer)
            {
                writer.TypeBegin(typeof(HistoryRow).FullName);
                writer.PropertyName("key"); writer.Write(Key(_row));
                writer.PropertyName("author"); writer.Write(PlayerName(_row.Author));
                writer.PropertyName("revision"); writer.Write(_row.Revision);
                writer.PropertyName("sequence"); writer.Write(_row.ActionSeq);
                writer.PropertyName("tool"); writer.Write(_row.ToolName ?? "");
                writer.PropertyName("result"); writer.Write(_checking ? "checking" : _row.Result ?? "");
                writer.PropertyName("reason"); writer.Write(_checking ? "" : _row.Reason ?? "");
                writer.PropertyName("located"); writer.Write(_row.HasPosition);
                writer.TypeEnd();
            }
        }

        private sealed class CoopOverview : IJsonWritable
        {
            private readonly List<(int id, string name, bool local, bool cursor, bool marker, long latency)> _players = new();
            private string _pause = "", _pausedBy = "", _overlap = "";
            private long _ping;

            internal void Capture(PlayerCursorSystem cursors, SimulationSyncSystem simulation)
            {
                var network = NetworkInterface.Instance;
                bool host = network.LocalPlayer.PlayerType == PlayerType.SERVER;
                _ping = host ? -1 : network.LocalPlayer.Latency;
                _pause = simulation?.JoinPaused == true ? "join" : simulation?.IsPaused == true ? "pause" : "";
                _pausedBy = _pause == "pause" ? PlayerName(simulation.PausedBy) : "";
                _overlap = PlayerName(cursors?.ConflictPlayer ?? -1);
                _players.Clear();
                foreach (var player in network.PlayerListJoined)
                {
                    int id = player.PlayerId;
                    bool local = player == network.LocalPlayer;
                    bool marker = cursors != null && cursors.TryGetTarget(id, true, out _);
                    bool cursor = cursors != null && !local && cursors.TryGetTarget(id, false, out _);
                    long latency = host && !local ? player.Latency : !host && id == 0 ? _ping : -1;
                    _players.Add((id, player.Username ?? "", local, cursor, marker, latency));
                    if (host) _ping = Math.Max(_ping, latency);
                }
            }

            public void Write(IJsonWriter writer)
            {
                var network = NetworkInterface.Instance;
                bool host = network.LocalPlayer.PlayerType == PlayerType.SERVER;
                var stream = network.LocalPlayer.Construction;
                // RemotePreview is still at the head of Incoming until the apply phase completes.
                int queued = ToolSyncState.Incoming.Count + ToolSyncState.Outbox.Count +
                    (ToolSyncState.PendingRemoteAction != null ? 1 : 0);
                int misses = ToolSyncState.Guard.ConsecutiveMismatches;
                bool checkingBindings = !host && stream.FailedRevision > 0 &&
                    (stream.CheckingOutcome || stream.FailureReason == ConstructionReceiver.IncompleteBindings &&
                    !SectorRepair.NeedsAttention && misses < 6);
                string state = checkingBindings ? "checking" : !host && stream.FailedRevision > 0 ? "failed" :
                    !host && stream.HasGap ? "gap" :
                    SectorRepair.NeedsAttention ? "different" :
                    !SectorRepair.Equivalent && (SectorRepair.Status == 1 || misses > 0) ? "checking" :
                    queued > 0 ? "pending" : SectorRepair.Status == 3 ? "repaired" : "ready";
                writer.TypeBegin(typeof(CoopOverview).FullName);
                writer.PropertyName("host"); writer.Write(host);
                var review = network.LocalPlayer.Review;
                var first = review.First;
                writer.PropertyName("viewKey"); writer.Write(review.View.HasValue ? ToolSyncState.Session.ToString() : "");
                writer.PropertyName("reviewCount"); writer.Write(review.Count);
                var pending = first == null && !host ? ToolSyncState.Outbox.FirstPending : 0;
                string pendingKey = "";
                if (pending != 0)
                    foreach (var row in ToolSyncState.History.Entries)
                        if (row.Author == network.LocalPlayer.PlayerId && row.ActionSeq == pending && row.HasPosition)
                        {
                            pendingKey = HistoryRow.Key(row);
                            break;
                        }
                writer.PropertyName("pendingKey"); writer.Write(pendingKey);
                writer.PropertyName("reviewKey"); writer.Write(first == null ? "" : HistoryRow.Key(first));
                writer.PropertyName("reviewTool"); writer.Write(first?.ToolName ?? "");
                writer.PropertyName("reviewSeq"); writer.Write(first?.ActionSeq ?? 0);
                writer.PropertyName("reviewLocated"); writer.Write(first?.HasPosition == true);
                writer.PropertyName("reviewState"); writer.Write(review.State);
                writer.PropertyName("canRetry"); writer.Write(network.LocalPlayer.CanEdit && !network.LocalPlayer.Resync.Checking &&
                    ToolSyncState.CanCompareWorld && !stream.HasGap && stream.AppliedThrough == stream.ReceivedThrough);
                writer.PropertyName("state"); writer.Write(state);
                writer.PropertyName("ping"); writer.Write(_ping);
                writer.PropertyName("queue"); writer.Write(queued);
                writer.PropertyName("pause"); writer.Write(_pause);
                writer.PropertyName("pausedBy"); writer.Write(_pausedBy);
                writer.PropertyName("overlap"); writer.Write(_overlap);
                writer.PropertyName("players"); writer.ArrayBegin((uint)_players.Count);
                foreach (var player in _players)
                {
                    writer.TypeBegin("CS2M.Participant");
                    writer.PropertyName("id"); writer.Write(player.id);
                    writer.PropertyName("name"); writer.Write(player.name);
                    writer.PropertyName("local"); writer.Write(player.local);
                    writer.PropertyName("cursor"); writer.Write(player.cursor);
                    writer.PropertyName("marker"); writer.Write(player.marker);
                    writer.PropertyName("latency"); writer.Write(player.latency);
                    writer.TypeEnd();
                }
                writer.ArrayEnd();
                // Cohtml binds a named type. Keep every field in the same order and
                // with the same type from the first render, even when the panel is closed.
                writer.PropertyName("lastPacket"); writer.Write(host ? -1 : network.LocalPlayer.LastPacketAgeMs);
                writer.PropertyName("received"); writer.Write(host ? network.Journal.Revision : stream.ReceivedThrough);
                writer.PropertyName("processed"); writer.Write(host ? network.Journal.Revision : stream.ProcessedThrough);
                writer.PropertyName("gap"); writer.Write(!host && stream.HasGap);
                writer.PropertyName("applied"); writer.Write(host ? network.Journal.Revision : stream.AppliedThrough);
                writer.PropertyName("failed"); writer.Write(host ? 0L : stream.FailedRevision);
                writer.PropertyName("reason"); writer.Write(host ? "" : stream.FailureReason ?? "");
                writer.PropertyName("outbox"); writer.Write(ToolSyncState.Outbox.Count);
                writer.PropertyName("differences"); writer.Write(SectorRepair.DifferenceCount);
                writer.PropertyName("focus"); writer.Write(SectorRepair.TryGetFocus(out _));
                writer.PropertyName("population"); writer.Write(SharedCityStats.Population);
                writer.PropertyName("lines"); writer.Write(SharedCityStats.TransportLines);
                writer.PropertyName("production"); writer.Write(SharedCityStats.ElectricityProduced);
                writer.PropertyName("demand"); writer.Write(SharedCityStats.ElectricityConsumed);
                writer.PropertyName("services"); writer.Write(SharedCityStats.ServiceBuildings);
                writer.PropertyName("money"); writer.Write(SharedCityStats.Money);
                writer.PropertyName("hasMoney"); writer.Write(SharedCityStats.HasMoney);
                writer.PropertyName("unlimitedMoney"); writer.Write(SharedCityStats.UnlimitedMoney);
                writer.PropertyName("hasMoneyDelta"); writer.Write(SharedCityStats.HasMoneyDelta);
                writer.PropertyName("moneyDelta"); writer.Write(SharedCityStats.MoneyDelta);
                writer.PropertyName("waterCapacity"); writer.Write(SharedCityStats.WaterCapacity);
                writer.PropertyName("waterDemand"); writer.Write(SharedCityStats.WaterDemand);
                writer.PropertyName("sewageCapacity"); writer.Write(SharedCityStats.SewageCapacity);
                writer.PropertyName("sewageDemand"); writer.Write(SharedCityStats.SewageDemand);
                writer.PropertyName("garbageProduction"); writer.Write(SharedCityStats.GarbageProduction);
                writer.TypeEnd();
            }
        }
    }
}
