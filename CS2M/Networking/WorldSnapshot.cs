using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace CS2M.Networking
{
    // One immutable base per host session. Never send its contents to the next peer.
    internal sealed class WorldSnapshot
    {
        internal const int Limit = 96 * 1024 * 1024;
        internal readonly byte[] Bytes;
        internal readonly byte[] Id;
        internal readonly WorldFrame[] Frames;

        private WorldSnapshot(byte[] bytes, byte[] id, WorldFrame[] frames)
        {
            Bytes = bytes;
            Id = id;
            Frames = frames;
        }

        internal static WorldSnapshot Capture(IReadOnlyList<byte[]> blocks, int length, byte[] manifest)
        {
            if (length > Limit || length < 4 * WorldDownload.BlockSize) return null;
            var bytes = new byte[length];
            for (int i = 0; i < blocks.Count; i++)
                Buffer.BlockCopy(blocks[i], 0, bytes, i * WorldDownload.BlockSize, blocks[i].Length);
            if (!WorldFrameCodec.TryParse(bytes, out var frames)) return null;
            using var sha = SHA256.Create();
            return new WorldSnapshot(bytes, sha.ComputeHash(manifest), frames);
        }

        // Slot headers alone are not trusted. Check the entire base before passing
        // any frame to the native codec. No client file identifiers leave the client.
        internal static WorldSnapshot ReadBase(BinaryReader reader, long length, byte[] offer, SHA256 sha)
        {
            const int slot = WorldDownloadCache.SlotSize;
            const int size = WorldDownload.BlockSize;
            const int hash = WorldDownload.HashSize;
            if (length <= 0 || length > (Limit / size) * slot) return null;
            int count = 1 + (int)((length - 1) / slot);
            int last = (int)length - (count - 1) * slot - sizeof(int) - hash;
            if (last < 1 || last > size) return null;
            var hashes = new byte[count * hash];
            for (int i = 0; i < count; i++)
            {
                reader.BaseStream.Position = i * slot;
                if (reader.ReadInt32() != (i == count - 1 ? last : size) ||
                    reader.Read(hashes, i * hash, hash) != hash) return null;
            }
            byte[] id = sha.ComputeHash(hashes);
            for (int i = 0; i < hash; i++)
                if (id[i] != offer[i]) return null;

            var bytes = new byte[(count - 1) * size + last];
            for (int i = 0; i < count; i++)
            {
                int n = i == count - 1 ? last : size;
                reader.BaseStream.Position = i * slot + sizeof(int) + hash;
                if (reader.Read(bytes, i * size, n) != n) return null;
                byte[] digest = sha.ComputeHash(bytes, i * size, n);
                for (int j = 0; j < hash; j++)
                    if (digest[j] != hashes[i * hash + j]) return null;
            }
            if (!WorldFrameCodec.TryParse(bytes, out var frames)) return null;
            return new WorldSnapshot(bytes, id, frames);
        }
    }
}
