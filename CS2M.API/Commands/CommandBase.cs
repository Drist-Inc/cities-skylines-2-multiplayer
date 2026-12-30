
namespace CS2M.API.Commands
{
    /// <summary>
    ///     Base type for a MessagePack command. CS2M assigns the wire ID.
    ///     Use EcsEdits for persistent changes that need host validation and replay.
    /// </summary>
    public abstract class CommandBase
    {
        /// <summary>
        ///     The id of the sending player. -1 for the server.
        /// </summary>
        public int SenderId { get; set; }
    }
}
