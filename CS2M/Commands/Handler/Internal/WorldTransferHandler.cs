using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;

namespace CS2M.Commands.Handler.Internal
{
    public class WorldTransferHandler : CommandHandler<WorldTransferCommand>
    {
        public WorldTransferHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
            AllowBeforeJoined = true;
            Channel = DeliveryChannel.Gameplay;
        }

        protected override void Handle(WorldTransferCommand command)
        {
            var network = NetworkInterface.Instance;
            if (network.LocalPlayer.PlayerType == PlayerType.SERVER)
            {
                if (command.Kind == WorldTransferKind.Have)
                    network.GetPlayerById(command.SenderId)?.Upload?.AcceptHave(command);
            }
            else if (network.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                network.LocalPlayer.SliceReceived(command);
            }
        }
    }
}
