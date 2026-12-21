using System;

namespace CS2M.API.Commands
{
    public static class Command
    {
        public static Action<CommandBase> SendToAll, SendToServer, SendToClients;
        public static Func<Type, CommandHandler> GetCommandHandler;

        public static MultiplayerRole CurrentRole { get; set; }

        public static int LocalPlayerId { get; set; } = -1;

        public static bool IsMultiplayerActive => CurrentRole != MultiplayerRole.None;

        public static void ConnectToCSM(
            Action<CommandBase> sendToAll,
            Action<CommandBase> sendToServer,
            Action<CommandBase> sendToClients,
            Func<Type, CommandHandler> getCommandHandler)
        {
            SendToAll = sendToAll;
            SendToServer = sendToServer;
            SendToClients = sendToClients;
            GetCommandHandler = getCommandHandler;
        }
    }

    /// <summary>
    ///     What state our game is in.
    /// </summary>
    public enum MultiplayerRole
    {
        /// <summary>
        ///     The game is neither connected to a server nor acting
        ///     as a server. In this state we don't change any game mechanics.
        /// </summary>
        None,

        /// <summary>
        ///     The game is connected to a server and must broadcast
        ///     its updates to the server and apply incoming updates.
        /// </summary>
        Client,

        /// <summary>
        ///     The game is acting as a server, sending out updates to all connected
        ///     clients and coordinating client mutations.
        /// </summary>
        Server
    }
}
