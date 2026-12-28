using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    // Keep transfer extensions after WorldTransferCommand in the MessagePack type table.
    // Same reliable ordered channel as the edits. The client echoes a non-final
    // checkpoint once it has room for the next batch.
    public class WorldEditsCommand : CommandBase
    {
        public int TransferId { get; set; }
        public int Sent { get; set; }
        public long Revision { get; set; }
        public bool Final { get; set; }
        public bool PanelLimit { get; set; }
    }
}
