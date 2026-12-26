using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;

namespace CS2M.Commands.Handler.Internal
{
    public class ClientLevelLoadedHandler : CommandHandler<ClientLevelLoadedCommand>
    {
        public ClientLevelLoadedHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
            AllowBeforeJoined = true;
        }

        protected override void Handle(ClientLevelLoadedCommand command)
        {
            NetworkInterface.Instance.HandleClientLevelLoaded(command.SenderId, command.TransferId);
        }
    }
}
