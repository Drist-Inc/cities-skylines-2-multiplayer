using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Commands.Handler.Internal
{
    public sealed class PlayerMarkerHandler : CommandHandler<PlayerMarkerCommand>
    {
        public PlayerMarkerHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
            Channel = DeliveryChannel.Gameplay;
        }

        protected override void Handle(PlayerMarkerCommand command)
        {
            var network = NetworkInterface.Instance;
            if (command == null || network.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING ||
                command.SenderId == network.LocalPlayer.PlayerId) return;
            var sender = network.GetPlayerById(command.SenderId);
            if (sender?.PlayerStatus != PlayerStatus.PLAYING) return;
            var cursors = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<PlayerCursorSystem>();
            if (cursors?.TryPlaceMarker(command) == true && network.LocalPlayer.PlayerType == PlayerType.SERVER)
                network.SendToOtherClients(command, sender);
        }
    }
}
