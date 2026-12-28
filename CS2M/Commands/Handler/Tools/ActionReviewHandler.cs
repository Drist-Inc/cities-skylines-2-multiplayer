using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using CS2M.Systems;

namespace CS2M.Commands.Handler.Tools
{
    public sealed class ActionReviewHandler : CommandHandler<ActionReviewCommand>
    {
        public ActionReviewHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
        }

        protected override void Handle(ActionReviewCommand command)
        {
            var net = NetworkInterface.Instance;
            var local = net.LocalPlayer;
            if (local.PlayerType == PlayerType.CLIENT)
            {
                if (command.SenderId == 0) local.Review.Receive(command, ToolSyncState.History);
                return;
            }
            if (local.PlayerType != PlayerType.SERVER || command.Result != ReviewResult.Query) return;
            var sender = net.GetPlayerById(command.SenderId);
            if (sender == null || sender.PlayerStatus != PlayerStatus.PLAYING) return;
            var result = net.Journal.Review(sender.PlayerId, sender.Username, sender.LastAcceptedAction,
                command.Author, command.Sequence, out long revision);
            local.SendToClient(sender.NetPeer, new ActionReviewCommand
            {
                Author = command.Author, Sequence = command.Sequence, Result = result, Revision = revision
            });
        }
    }
}
