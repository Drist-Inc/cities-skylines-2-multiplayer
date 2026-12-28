using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;

namespace CS2M.Commands.Handler.Internal
{
    public class WorldEditsHandler : CommandHandler<WorldEditsCommand>
    {
        public WorldEditsHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
            AllowBeforeJoined = true;
        }

        protected override void Handle(WorldEditsCommand command)
        {
            var network = NetworkInterface.Instance;
            var local = network.LocalPlayer;
            if (local.PlayerType == PlayerType.SERVER)
            {
                if (!command.Final)
                    network.GetPlayerById(command.SenderId)?.Upload?.Acknowledge(command.TransferId, command.Sent, command.PanelLimit);
            }
            else if (local.WaitingForEdits && command.SenderId == 0)
                local.JoinEdits.Receive(command, local.Construction);
        }
    }
}
