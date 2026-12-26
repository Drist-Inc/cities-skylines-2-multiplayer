using CS2M.API;
using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;

namespace CS2M.Commands.Handler.Internal
{
    public class PlayerLeftHandler : CommandHandler<PlayerLeftCommand>
    {
        public PlayerLeftHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
            AllowBeforeJoined = true;
        }

        protected override void Handle(PlayerLeftCommand command)
        {
            NetworkInterface.Instance.HandleRemotePlayerLeft(command.PlayerId);
            string reason = string.IsNullOrEmpty(command.Reason) ? "disconnected" : command.Reason;
            Chat.Instance?.PrintGameMessage($"{command.Username} left the game ({reason}).");
        }
    }
}
