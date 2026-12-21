using CS2M.API;
using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;

namespace CS2M.Commands.Handler.Internal
{
    public class PlayerJoinedHandler : CommandHandler<PlayerJoinedCommand>
    {
        public PlayerJoinedHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
            AllowBeforeJoined = true;
        }

        protected override void Handle(PlayerJoinedCommand command)
        {
            NetworkInterface.Instance.HandleRemotePlayerJoined(command.PlayerId, command.Username);
            Chat.Instance?.PrintGameMessage($"{command.Username} joined the game.");
        }
    }
}
