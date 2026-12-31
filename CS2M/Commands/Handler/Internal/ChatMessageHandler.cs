using CS2M.API;
using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;

namespace CS2M.Commands.Handler.Internal
{
    public class ChatMessageHandler : CommandHandler<ChatMessageCommand>
    {
        internal const int MaxLength = 1024;

        public ChatMessageHandler()
        {
            TransactionCmd = false;
        }

        // The server forwards the same object after dispatch, so bind the name
        // before both local display and relay. Cursor captions remain independent.
        internal static bool Prepare(ChatMessageCommand command, string sender)
        {
            if (string.IsNullOrWhiteSpace(sender) || string.IsNullOrWhiteSpace(command.Message) ||
                command.Message.Length > MaxLength) return false;
            command.Username = sender;
            return true;
        }

        protected override void Handle(ChatMessageCommand command)
        {
            Chat.Instance?.PrintChatMessage(command.Username, command.Message);
        }
    }
}
