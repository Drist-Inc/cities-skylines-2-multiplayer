using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;

namespace CS2M.Commands.Handler.Internal
{
    public class FinishTransactionHandler : CommandHandler<FinishTransactionCommand>
    {
        public FinishTransactionHandler()
        {
            TransactionCmd = false;
            RelayOnServer = true;
        }

        protected override void Handle(FinishTransactionCommand command)
        {
            TransactionHandler.FinishReceived(command.SenderId);
        }
    }
}
