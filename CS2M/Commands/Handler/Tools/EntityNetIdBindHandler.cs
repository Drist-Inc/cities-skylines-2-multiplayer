using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Commands.Handler.Tools
{
    public class EntityNetIdBindHandler : CommandHandler<EntityNetIdBindCommand>
    {
        public EntityNetIdBindHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
        }

        protected override void Handle(EntityNetIdBindCommand command)
        {
            var replay = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<ToolSyncReplaySystem>();
            replay?.EnqueueBindings(command);
        }
    }
}
