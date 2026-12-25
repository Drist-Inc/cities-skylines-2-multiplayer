using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using CS2M.Helpers;

namespace CS2M.Networking
{
    /// <summary>
    ///     Assembles a save in any arrival order. The manifest and accepted block buffers
    ///     must remain immutable because subsequent downloads and streams can share them.
    /// </summary>
    internal sealed class WorldDownload
    {
        public const int BlockSize = 32768;
        internal const int HashSize = 32;

        private readonly byte[] _manifest;
        private readonly byte[][] _blocks;

        public int ReceivedBytes { get; private set; }
        public int TotalBytes { get; }
        public bool Complete => ReceivedBytes == TotalBytes;

        internal int Count => _blocks.Length;
        internal byte[] Manifest => _manifest;
        internal byte[] GetBlock(int index) => _blocks[index];
        internal int ExpectedLength(int index) => BlockLength(TotalBytes, index);
        internal Action<int, byte[]> BlockAccepted { private get; set; }

        public static byte[] BuildManifest(IReadOnlyList<byte[]> blocks, int totalBytes)
        {
            int count = BlockCount(totalBytes);
            if (blocks == null || blocks.Count != count)
            {
                throw new InvalidDataException("World block count does not match the save size.");
            }

            var manifest = new byte[count * HashSize];
            using SHA256 sha = SHA256.Create();
            for (int i = 0; i < count; i++)
            {
                byte[] block = blocks[i];
                ValidateLength(totalBytes, i, block);
                Buffer.BlockCopy(sha.ComputeHash(block), 0, manifest, i * HashSize, HashSize);
            }

            return manifest;
        }

        public WorldDownload(int totalBytes, byte[] manifest, WorldDownload previous = null)
        {
            int count = BlockCount(totalBytes);
            if (manifest == null || manifest.Length != count * HashSize)
            {
                throw new InvalidDataException("World manifest length does not match the save size.");
            }

            TotalBytes = totalBytes;
            _manifest = manifest;
            _blocks = new byte[count][];
            if (previous == null)
            {
                return;
            }

            // Every non-null block passed SHA-256 validation when first received.
            int sharedCount = Math.Min(count, previous._blocks.Length);
            for (int i = 0; i < sharedCount; i++)
            {
                byte[] block = previous._blocks[i];
                if (block != null && block.Length == BlockLength(totalBytes, i) &&
                    HashMatches(i, previous._manifest, i * HashSize))
                {
                    _blocks[i] = block;
                    ReceivedBytes += block.Length;
                }
            }
        }

        public byte[] GetHaveBitmap()
        {
            var bitmap = new byte[(_blocks.Length + 7) / 8];
            for (int i = 0; i < _blocks.Length; i++)
            {
                if (_blocks[i] != null)
                {
                    bitmap[i >> 3] |= (byte)(1 << (i & 7));
                }
            }

            return bitmap;
        }

        public bool Add(int index, byte[] block)
        {
            if (index < 0 || index >= _blocks.Length)
            {
                throw new InvalidDataException($"Invalid world block index {index}.");
            }

            ValidateLength(TotalBytes, index, block);
            using SHA256 sha = SHA256.Create();
            if (!HashMatches(index, sha.ComputeHash(block), 0))
            {
                throw new InvalidDataException($"Checksum mismatch for world block {index}.");
            }

            return Accept(index, block);
        }

        // The disk cache is optional. Treat damaged slots as missing and fetch them normally.
        internal bool RestoreBlock(int index, byte[] block, SHA256 sha)
        {
            return block.Length == ExpectedLength(index) &&
                   HashMatches(index, sha.ComputeHash(block), 0) && Accept(index, block);
        }

        private bool Accept(int index, byte[] block)
        {
            if (_blocks[index] != null)
            {
                return false;
            }

            _blocks[index] = block;
            ReceivedBytes += block.Length;
            BlockAccepted?.Invoke(index, block);
            return true;
        }

        public SlicedPacketStream ToStream()
        {
            if (!Complete)
            {
                throw new InvalidOperationException("The world download is incomplete.");
            }

            var stream = new SlicedPacketStream(BlockSize);
            foreach (byte[] block in _blocks)
            {
                stream.AppendSlice(block, takeOwnership: true);
            }

            return stream;
        }

        private static int BlockCount(int totalBytes)
        {
            if (totalBytes <= 0)
            {
                throw new InvalidDataException("World size must be positive.");
            }

            return 1 + (totalBytes - 1) / BlockSize;
        }

        private static int BlockLength(int totalBytes, int index) => Math.Min(BlockSize, totalBytes - index * BlockSize);

        private static void ValidateLength(int totalBytes, int index, byte[] block)
        {
            if (block == null || block.Length != BlockLength(totalBytes, index))
            {
                throw new InvalidDataException($"Invalid size for world block {index}.");
            }
        }

        internal bool HashMatches(int index, byte[] hashes, int offset)
        {
            int start = index * HashSize;
            for (int i = 0; i < HashSize; i++)
            {
                if (_manifest[start + i] != hashes[offset + i])
                {
                    return false;
                }
            }

            return true;
        }
    }
}
