using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Systems;
using Unity.Entities;

namespace CS2M.Commands.Handler.Internal
{
    public class PlayerCursorHandler : CommandHandler<PlayerCursorCommand>
    {
        public PlayerCursorHandler()
        {
            TransactionCmd = false;
            RelayOnServer = true;
            Channel = DeliveryChannel.Transient;
        }

        protected override void Handle(PlayerCursorCommand command)
        {
            var cursors = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<PlayerCursorSystem>();
            cursors?.UpdateRemoteCursor(command);
        }

        public override void OnClientDisconnect(Player player)
        {
            var cursors = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<PlayerCursorSystem>();
            cursors?.RemoveRemoteCursor(player.PlayerId);
        }
    }
}
