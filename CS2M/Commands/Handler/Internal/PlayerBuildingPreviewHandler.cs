using System.Runtime.CompilerServices;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Commands.Handler.Internal
{
    public sealed class PlayerBuildingPreviewHandler : CommandHandler<PlayerBuildingPreviewCommand>
    {
        // A reconnect may reuse the numeric player ID with a fresh sequence.
        private sealed class LastPreview
        {
            public uint Sequence;
        }

        private readonly ConditionalWeakTable<RemotePlayer, LastPreview> _last = new();

        public PlayerBuildingPreviewHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
            Channel = DeliveryChannel.Transient;
        }

        internal bool TryAccept(RemotePlayer sender, PlayerBuildingPreviewCommand command)
        {
            if (sender == null || sender.PlayerStatus != PlayerStatus.PLAYING ||
                command == null || command.SenderId != sender.PlayerId || !command.IsValid()) return false;

            if (!_last.TryGetValue(sender, out LastPreview previous))
            {
                previous = new LastPreview();
                _last.Add(sender, previous);
            }
            else if (unchecked((int)(command.Sequence - previous.Sequence)) <= 0) return false;

            previous.Sequence = command.Sequence;
            return true;
        }

        protected override void Handle(PlayerBuildingPreviewCommand command)
        {
            NetworkInterface network = NetworkInterface.Instance;
            if (network.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING ||
                command == null || command.SenderId == network.LocalPlayer.PlayerId) return;

            // NetworkManager has already replaced SenderId with the authenticated peer's ID.
            RemotePlayer sender = network.GetPlayerById(command.SenderId);
            if (!TryAccept(sender, command)) return;
            if (network.LocalPlayer.PlayerType == PlayerType.SERVER)
                network.SendToOtherClients(command, sender);

            var system = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<BuildingPreviewSystem>();
            system?.UpdateRemotePreview(command);
        }
    }
}
