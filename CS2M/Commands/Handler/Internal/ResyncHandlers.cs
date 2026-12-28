using CS2M.API;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using CS2M.Systems;
using CS2M.Util;
using Unity.Entities;

namespace CS2M.Commands.Handler.Internal
{
    public class WorldChecksumHandler : CommandHandler<WorldChecksumCommand>
    {
        private int _deferredSession = -1;
        public WorldChecksumHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
            Channel = DeliveryChannel.Gameplay;
        }

        protected override void Handle(WorldChecksumCommand cmd)
        {
            if (NetworkInterface.Instance.LocalPlayer.PlayerType != PlayerType.CLIENT ||
                NetworkInterface.Instance.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING)
            {
                return;
            }

            var player = NetworkInterface.Instance.LocalPlayer;
            var stream = player.Construction;
            if (cmd.SenderId != 0) return;
            if (cmd.RepairId != 0 && (!player.Resync.Checking || cmd.RepairId != player.Resync.Id)) return;
            if (cmd.HistoryExpired)
            {
                // A reply belongs to the requested position. Another replay can
                // have filled that hole while this response was in flight.
                if (cmd.Revision != stream.ReceivedThrough) return;
                if (cmd.RepairId != 0)
                    player.Resync.Observe(cmd.RepairId, player.NowMs, false, false, true);
                else if (stream.MarkHistoryExpired(cmd.Revision))
                    Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning,
                        "CS2M.UI.Resync.HistoryExpired".Translate());
                return;
            }
            stream.Observe(cmd.Revision);
            // Only compare like-for-like snapshots. A receipt can still be in flight.
            if (!stream.CanCompare(cmd.Revision) || !ToolSyncState.CanCompareWorld ||
                ToolSyncState.Outbox.Count != 0 || ToolSyncState.PendingLocalAction != null ||
                ToolSyncState.PendingClientCreated.Count != 0) return;

            var registry = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null) return;
            // A paused host can send its first sample on the same frame the
            // client joins. Give the client one interval to finish its warm-up.
            if (registry.WarmingKinds && _deferredSession != ToolSyncState.Session)
            {
                _deferredSession = ToolSyncState.Session;
                Log.Info("[SyncPerf] Deferring first comparison while the client warms the registry.");
                return;
            }

            WorldChecksumReport local = registry.ComputeWorldChecksum();
            var guard = ToolSyncState.Guard;
            bool matches = local.RegisteredCount == cmd.RegisteredCount && local.Hash == cmd.Hash;
            if (matches && guard.ConsecutiveMismatches > 0)
                Log.Info($"[DesyncCheck] Registry matches host again at revision {cmd.Revision}.");
            guard.ObserveChecksum(matches);
            registry.Sectors.Finish(cmd.Revision, local.Hash);
            SectorRepair.Observe(registry, cmd, matches, guard.ConsecutiveMismatches);
            if (SectorRepair.Equivalent) guard.ObserveChecksum(true);
            World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<ToolSyncReplaySystem>()?.CheckInventory(matches || SectorRepair.Equivalent);
            player.Resync.Observe(cmd.RepairId, player.NowMs, matches || SectorRepair.Equivalent,
                stream.FailedRevision == 0 && stream.AppliedThrough == cmd.Revision, false);
            if (guard.ConsecutiveMismatches == 0) return;

            if (guard.ConsecutiveMismatches <= 3 || guard.ConsecutiveMismatches % 12 == 0)
                Log.Warn($"[DesyncCheck] Mismatch #{guard.ConsecutiveMismatches}: local=(cnt={local.RegisteredCount}, hash={local.Hash:x16}) server=(cnt={cmd.RegisteredCount}, hash={cmd.Hash:x16})");
            if (guard.ConsecutiveMismatches >= 6 && SectorRepair.NeedsAttention && guard.ShouldWarn())
            {
                Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning,
                    "CS2M.UI.Resync.Mismatch".Translate());
            }
        }
    }

    public class ResyncRequestHandler : CommandHandler<ResyncRequestCommand>
    {
        public ResyncRequestHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
        }

        protected override void Handle(ResyncRequestCommand cmd)
        {
            if (NetworkInterface.Instance.LocalPlayer.PlayerType != PlayerType.SERVER)
            {
                return;
            }

            RemotePlayer player = NetworkInterface.Instance.GetPlayerById(cmd.SenderId);
            if (player != null && player.Upload == null)
            {
                if (cmd.MissingOnly)
                {
                    if (player.ReplayCooldown.IsRunning && player.ReplayCooldown.ElapsedMilliseconds < 1000) return;
                    player.ReplayCooldown.Restart();
                    var journal = NetworkInterface.Instance.Journal;
                    if (player.PlayerStatus != PlayerStatus.PLAYING) return;
                    bool available = journal.TryReplay(cmd.AfterRevision, player.PlayerId, player.JoinedThrough, player.SendConstruction);
                    if (!available)
                    {
                        CommandInternal.Instance.SendToClient(player, new WorldChecksumCommand
                        {
                            HistoryExpired = true, RepairId = cmd.RepairId, Revision = cmd.AfterRevision
                        });
                        return;
                    }
                    if (cmd.RepairId > 0)
                    {
                        if (!SectorRepair.CanInspect(NetworkInterface.Instance)) return;
                        var registry = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
                        if (registry == null) return;
                        var sample = SimulationSyncSystem.SampleWorld(registry);
                        sample.RepairId = cmd.RepairId;
                        CommandInternal.Instance.SendToClient(player, sample);
                        return;
                    }
                    Log.Info($"[ToolSync] Replayed revisions after {cmd.AfterRevision} through {journal.Revision} for #{player.PlayerId}.");
                    return;
                }
                if (cmd.Origin is not (ResyncOrigin.Toolbar or ResyncOrigin.Chat) ||
                    player.PlayerStatus != PlayerStatus.PLAYING) return;
                Log.Info($"[Resync] Player '{player.Username}' (id={player.PlayerId}) requested full world resync. Source={cmd.Origin}, host revision={NetworkInterface.Instance.Journal.Revision}.");
                Chat.Instance?.PrintGameMessage("CS2M.UI.Resync.Sending".Translate(player.Username));
                NetworkInterface.Instance.SendWorldToPlayer(player);
            }
        }
    }
}
