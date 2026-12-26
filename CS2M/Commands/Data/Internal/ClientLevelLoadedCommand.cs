using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    /// <summary>
    ///     Sent by a client to the server once it has finished loading the transferred world save.
    /// </summary>
    public class ClientLevelLoadedCommand : CommandBase
    {
        public int TransferId { get; set; }
    }
}
