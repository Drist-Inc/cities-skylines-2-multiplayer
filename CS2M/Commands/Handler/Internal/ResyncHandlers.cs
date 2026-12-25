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
            Channel = DeliveryChannel.Transient;
        }

        protected override void Handle(WorldChecksumCommand cmd)
        {
            if (NetworkInterface.Instance.LocalPlayer.PlayerType != PlayerType.CLIENT ||
                NetworkInterface.Instance.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING)
            {
                return;
            }

            // A host checksum can already include the action currently being previewed.
            if (!ToolSyncState.CanCompareWorld) return;

            var registry = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null) return;

            WorldChecksumReport local = registry.ComputeWorldChecksum();
            var guard = ToolSyncState.Guard;
            guard.ObserveChecksum(local.RegisteredCount == cmd.RegisteredCount && local.Hash == cmd.Hash);
            if (guard.ConsecutiveMismatches == 0) return;

            Log.Warn($"[DesyncCheck] Mismatch #{guard.ConsecutiveMismatches}: local=(cnt={local.RegisteredCount}, hash={local.Hash:x16}) server=(cnt={cmd.RegisteredCount}, hash={cmd.Hash:x16})");
            if (guard.ConsecutiveMismatches == 2)
            {
                Chat.Instance?.PrintGameMessage(Chat.MessageType.Warning,
                    "World desync detected. Type /resync in chat to re-synchronize with the host.");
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
            if (player != null)
            {
                Log.Info($"[Resync] Player '{player.Username}' (id={player.PlayerId}) requested full world resync.");
                Chat.Instance?.PrintGameMessage($"Re-synchronizing world for {player.Username}...");
                NetworkInterface.Instance.SendWorldToPlayer(player);
            }
        }
    }
}
