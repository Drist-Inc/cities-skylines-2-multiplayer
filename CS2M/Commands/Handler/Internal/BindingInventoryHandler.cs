using System.Runtime.CompilerServices;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Commands.Handler.Internal
{
    public sealed class BindingInventoryHandler : CommandHandler<BindingInventoryCommand>
    {
        private sealed class RequestTime
        {
            internal long Milliseconds;
        }

        private readonly ConditionalWeakTable<RemotePlayer, RequestTime> _lastRequest = new();

        public BindingInventoryHandler()
        {
            // Use an idle reliable transfer lane so a fragmented page cannot stall gameplay.
            Channel = DeliveryChannel.WorldTransfer;
            TransactionCmd = false;
            RelayOnServer = false;
        }

        internal bool TryAcceptRequest(RemotePlayer player, BindingInventoryCommand request,
            long revision, ulong nextNetId, long nowMs)
        {
            if (player == null || player.PlayerType != PlayerType.CLIENT || player.PlayerStatus != PlayerStatus.PLAYING ||
                player.Upload != null || request == null || request.SenderId != player.PlayerId ||
                request.Presence != null || request.NextId != 0 || revision < 0 || request.Revision != revision ||
                !BindingInventory.CanRequest(request.FromId, nextNetId) || nowMs < 0) return false;

            if (_lastRequest.TryGetValue(player, out var previous))
            {
                if (nowMs - previous.Milliseconds < 1000) return false;
            }
            else
            {
                previous = new RequestTime();
                _lastRequest.Add(player, previous);
            }
            previous.Milliseconds = nowMs;
            return true;
        }

        protected override void Handle(BindingInventoryCommand command)
        {
            var network = NetworkInterface.Instance;
            var local = network.LocalPlayer;
            if (command == null || local.PlayerStatus != PlayerStatus.PLAYING || network.IsTransferringWorld ||
                !ToolSyncState.CanCompareWorld || ToolSyncState.PendingLocalAction != null ||
                ToolSyncState.PendingClientCreated.Count != 0) return;

            var world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !world.IsCreated) return;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null) return;

            if (local.PlayerType == PlayerType.SERVER)
            {
                var player = network.GetPlayerById(command.SenderId);
                long revision = network.Journal.Revision;
                if (!TryAcceptRequest(player, command, revision, registry.NextNetId, local.NowMs)) return;
                var page = registry.CreateInventoryPage(command.FromId, revision);
                if (page != null) network.SendToClient(player, page);
                return;
            }

            if (local.PlayerType != PlayerType.CLIENT || local.Construction.HasGap ||
                local.Construction.ReceivedThrough != command.Revision) return;
            ulong[] missing = registry.FindMissingBindings(command);
            if (missing != null)
                world.GetExistingSystemManaged<ToolSyncReplaySystem>()?.ObserveInventory(missing, command.NextId);
        }
    }
}
