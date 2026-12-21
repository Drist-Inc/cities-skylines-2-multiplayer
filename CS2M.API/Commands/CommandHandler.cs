using System;
using CS2M.API.Networking;

namespace CS2M.API.Commands
{
    public abstract class CommandHandler
    {
        /// <summary>
        ///     If this is true, client -> server packets are relayed to all other joined clients.
        /// </summary>
        public bool RelayOnServer { get; protected set; } = true;

        /// <summary>
        ///     If this is true, this command is queued until a FinishTransactionCommand is received.
        /// </summary>
        public bool TransactionCmd { get; protected set; } = true;

        /// <summary>
        ///     If this is true, the command may be received before a client has fully joined the game
        ///     (e.g., handshake, world transfer, level loaded).
        /// </summary>
        public bool AllowBeforeJoined { get; protected set; } = false;

        /// <summary>
        ///     Network channel used to transmit this command.
        /// </summary>
        public DeliveryChannel Channel { get; protected set; } = DeliveryChannel.Gameplay;

        public abstract Type GetDataType();

        public abstract void Parse(CommandBase message);

        /// <summary>
        ///     Called on the server when a client finishes loading the world and joins gameplay.
        /// </summary>
        public virtual void OnClientConnect(Player player)
        {
        }

        /// <summary>
        ///     Called on the server when a client disconnects.
        /// </summary>
        public virtual void OnClientDisconnect(Player player)
        {
        }
    }

    public abstract class CommandHandler<C> : CommandHandler where C : CommandBase
    {
        protected abstract void Handle(C command);

        public override Type GetDataType()
        {
            return typeof(C);
        }

        public override void Parse(CommandBase command)
        {
            Handle((C)command);
        }
    }
}
