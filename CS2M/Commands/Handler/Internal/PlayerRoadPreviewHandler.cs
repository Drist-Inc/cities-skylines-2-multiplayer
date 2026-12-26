using System.Runtime.CompilerServices;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Commands.Handler.Internal
{
    public sealed class PlayerRoadPreviewHandler : CommandHandler<PlayerRoadPreviewCommand>
    {
        // Player objects are scoped to a connection. A new session can reuse an ID
        // and restart its sequence, including when a client reconnects to a new host.
        private sealed class LastPreview
        {
            public uint Sequence;
        }

        private readonly ConditionalWeakTable<RemotePlayer, LastPreview> _last = new();

        public PlayerRoadPreviewHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false; // Relay only after validating the preview.
            Channel = DeliveryChannel.Transient;
        }

        internal bool TryAccept(RemotePlayer sender, PlayerRoadPreviewCommand command)
        {
            if (sender == null || sender.PlayerStatus != PlayerStatus.PLAYING ||
                command == null || command.SenderId != sender.PlayerId) return false;

            if (_last.TryGetValue(sender, out LastPreview previous) &&
                unchecked((int)(command.Sequence - previous.Sequence)) <= 0) return false;
            if (command.Curves == null) return false;

            if (previous == null)
            {
                previous = new LastPreview();
                _last.Add(sender, previous);
            }
            previous.Sequence = command.Sequence;
            return true;
        }

        protected override void Handle(PlayerRoadPreviewCommand command)
        {
            NetworkInterface network = NetworkInterface.Instance;
            if (network.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING ||
                command == null || command.SenderId == network.LocalPlayer.PlayerId) return;

            // NetworkManager replaces SenderId with the authenticated peer's player ID.
            RemotePlayer sender = network.GetPlayerById(command.SenderId);
            if (!TryAccept(sender, command)) return;
            if (network.LocalPlayer.PlayerType == PlayerType.SERVER)
                network.SendToOtherClients(command, sender);

            var system = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<RoadPreviewSystem>();
            system?.UpdateRemotePreview(command);
        }
    }
}
