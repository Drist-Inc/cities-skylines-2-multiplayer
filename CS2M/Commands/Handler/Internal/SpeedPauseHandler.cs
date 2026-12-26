using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Commands.Handler.Internal
{
    public class SpeedPauseHandler : CommandHandler<SpeedPauseCommand>
    {
        public SpeedPauseHandler()
        {
            TransactionCmd = false;
            RelayOnServer = true;
        }

        protected override void Handle(SpeedPauseCommand command)
        {
            var sync = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<SimulationSyncSystem>();
            sync?.ApplyRemoteSpeed(command);
        }
    }
}
