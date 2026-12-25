using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    public enum WorldTransferKind : byte
    {
        Manifest = 1,
        Have = 2,
        Block = 3
    }

    // Control messages travel in order with the handshake. Data blocks may arrive in any order.
    public class WorldTransferCommand : CommandBase
    {
        public WorldTransferKind Kind { get; set; }
        public int TransferId { get; set; }
        public long SnapshotRevision { get; set; }
        public int TotalBytes { get; set; }
        public int BlockIndex { get; set; }
        public bool Compressed { get; set; }

        // Manifest: one SHA-256 per block. Have: little-endian bitmap. Block: raw or LZ4 data.
        public byte[] Payload { get; set; }
    }
}
