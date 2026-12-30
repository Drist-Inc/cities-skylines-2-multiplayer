using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    public enum WorldTransferKind : byte
    {
        Manifest = 1,
        Have = 2,
        Block = 3,
        DeltaOffer = 4,
        CityKey = 5
    }

    // Sent once. Keep the per-block header independent of cache metadata.
    public class WorldManifest
    {
        public long SnapshotRevision { get; set; }
        public int TotalBytes { get; set; }
        public byte[] Prefixes { get; set; }
    }

    // Control messages travel in order with the handshake. Data blocks may arrive in any order.
    public class WorldTransferCommand : CommandBase
    {
        public WorldTransferKind Kind { get; set; }
        public int TransferId { get; set; }
        public WorldManifest Manifest { get; set; }
        // Block: zero-based block index. Manifest: byte length of the optional
        // document tail. Older manifests have zero here. Adding a key to
        // WorldManifest would break its fixed MessagePack layout.
        public int BlockIndex { get; set; }
        public bool Compressed { get; set; }

        // A manifest may offer a transfer for one snapshot on the existing server port.
        // No endpoint supplied by this command is used for the connection.
        public byte[] TcpToken { get; set; }

        // Manifest: one SHA-256 per block. Have: little-endian bitmap. Block: raw or LZ4 data.
        public byte[] Payload { get; set; }
    }
}
