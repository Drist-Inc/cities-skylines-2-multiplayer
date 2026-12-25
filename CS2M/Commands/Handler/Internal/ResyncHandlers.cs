using CS2M.API;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Commands.Handler.Internal
{
    public class WorldChecksumHandler : CommandHandler<WorldChecksumCommand>
    {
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

            var stream = NetworkInterface.Instance.LocalPlayer.Construction;
            stream.Observe(cmd.Revision);
            // Only compare like-for-like snapshots. A receipt can still be in flight.
            if (stream.ReceivedThrough != cmd.Revision || stream.HasGap || !ToolSyncState.CanCompareWorld ||
                ToolSyncState.PendingClientCreated.Count != 0) return;

            var registry = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null) return;

            WorldChecksumReport local = registry.ComputeWorldChecksum();
            var guard = ToolSyncState.Guard;
            bool matches = local.RegisteredCount == cmd.RegisteredCount && local.Hash == cmd.Hash;
            World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<ToolSyncReplaySystem>()?.CheckInventory(matches);
            if (matches && guard.ConsecutiveMismatches > 0)
                Log.Info($"[DesyncCheck] Registry matches host again at revision {cmd.Revision}.");
            guard.ObserveChecksum(matches);
            if (guard.ConsecutiveMismatches == 0) return;

            if (guard.ConsecutiveMismatches <= 3 || guard.ConsecutiveMismatches % 12 == 0)
                Log.Warn($"[DesyncCheck] Mismatch #{guard.ConsecutiveMismatches}: local=(cnt={local.RegisteredCount}, hash={local.Hash:x16}) server=(cnt={cmd.RegisteredCount}, hash={cmd.Hash:x16})");
            if (guard.ConsecutiveMismatches == 4 && guard.ShouldWarn())
            {
                Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning,
                    "City still differs from the host. Use the resync button if any changes are missing.");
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
                    if (journal.TryReplay(cmd.AfterRevision, player.PlayerId, player.JoinedThrough, player.SendConstruction))
                    {
                        Log.Info($"[ToolSync] Replayed revisions after {cmd.AfterRevision} through {journal.Revision} for #{player.PlayerId}.");
                    }
                    else
                    {
                        CommandInternal.Instance.SendToClient(player, new ChatMessageCommand
                        {
                            Username = Mod.Name,
                            Message = "The missing changes are no longer in the host history. Use /resync to reload the city."
                        });
                    }
                    return;
                }
                Log.Info($"[Resync] Player '{player.Username}' (id={player.PlayerId}) requested full world resync.");
                Chat.Instance?.PrintGameMessage($"Re-synchronizing world for {player.Username}...");
                NetworkInterface.Instance.SendWorldToPlayer(player);
            }
        }
    }
}
