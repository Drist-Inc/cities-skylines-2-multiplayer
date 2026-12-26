using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Commands.Handler.Tools
{
    public class ToolActionHandler : CommandHandler<ToolActionCommand>
    {
        public ToolActionHandler()
        {
            TransactionCmd = false;
            // Server explicitly relays after authoritative execution and NetId assignment
            RelayOnServer = false;
        }

        protected override void Handle(ToolActionCommand command)
        {
            var replay = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<ToolSyncReplaySystem>();
            replay?.EnqueueToolAction(command);
        }
    }
}
