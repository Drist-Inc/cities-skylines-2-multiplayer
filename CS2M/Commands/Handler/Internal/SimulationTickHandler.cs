using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Commands.Handler.Internal
{
    public class SimulationTickHandler : CommandHandler<SimulationTickCommand>
    {
        public SimulationTickHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
            Channel = DeliveryChannel.Transient;
        }

        protected override void Handle(SimulationTickCommand command)
        {
            var sync = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<SimulationSyncSystem>();
            sync?.ApplyServerHeartbeat(command);
        }
    }
}
