using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    public class WorldChecksumCommand : CommandBase
    {
        public long Revision { get; set; }
        public int RegisteredCount { get; set; }
        public ulong Hash { get; set; }
        public uint FrameIndex { get; set; }
        public int Money { get; set; }
        public int RepairId { get; set; }
        public bool HistoryExpired { get; set; }
    }

    public enum ResyncOrigin : byte
    {
        Unspecified, Toolbar, Chat
    }

    public class ResyncRequestCommand : CommandBase
    {
        public ResyncOrigin Origin { get; set; }
        public bool MissingOnly { get; set; }
        public int RepairId { get; set; }
        public long AfterRevision { get; set; }
    }
}
