using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using CS2M.Helpers;
using CS2M.Mods;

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
        internal const int PrefixSize = 8;

        private readonly byte[] _manifest;
        private readonly byte[][] _blocks;

        public int ReceivedBytes { get; private set; }
        public int TotalBytes { get; }
        public bool Complete => ReceivedBytes == TotalBytes;

        internal int Count => _blocks.Length;
        internal byte[] Manifest => _manifest;
        internal WorldDelta Delta { get; set; }
        internal byte[] GetBlock(int index) => _blocks[index];
        internal int ExpectedLength(int index) => BlockLength(TotalBytes, index);
        internal Action<int, byte[]> BlockAccepted { private get; set; }
        internal int MemoryHits { get; private set; }
        internal int DiskHits { get; private set; }
        internal int RelocatedHits { get; private set; }
        internal int ShiftedHits { get; private set; }
        internal int UnmatchedSlots { get; set; }
        internal int DamagedSlots { get; set; }
        internal string CacheStatus { get; set; } = "disabled";
        internal string CacheSummary => $"cache={CacheStatus}, RAM={MemoryHits}, disk={DiskHits}, " +
            $"relocated={RelocatedHits}, shifted={ShiftedHits}, missing={Count - MemoryHits - DiskHits}/{Count}, " +
            $"unmatched slots={UnmatchedSlots}, damaged slots={DamagedSlots}";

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

        public static byte[] BuildPrefixes(IReadOnlyList<byte[]> blocks)
        {
            if (blocks == null || blocks.Count == 0 || blocks.Count > BlockCount(int.MaxValue))
                throw new InvalidDataException("Invalid world block count.");

            var prefixes = new byte[blocks.Count * PrefixSize];
            for (int i = 0; i < blocks.Count; i++)
            {
                var block = blocks[i];
                if (block == null || block.Length == 0 || block.Length > BlockSize ||
                    (i + 1 < blocks.Count && block.Length != BlockSize))
                    throw new InvalidDataException($"Invalid size for world block {i}.");
                Buffer.BlockCopy(block, 0, prefixes, i * PrefixSize, Math.Min(PrefixSize, block.Length));
            }
            return prefixes;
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
            if (previous != null) new ReuseIndex(this).ReuseMemory(previous);
        }

        // Exists only while preparing the bitmap. Look up all destinations by length and
        // the complete SHA-256, including duplicate blocks and offsets beyond the old EOF.
        internal sealed class ReuseIndex
        {
            private readonly WorldDownload _download;
            private readonly Dictionary<(int, string), List<int>> _targets = new();

            public ReuseIndex(WorldDownload download)
            {
                _download = download;
                for (int i = 0; i < download.Count; i++)
                {
                    var key = Key(download.ExpectedLength(i), download._manifest, i * HashSize);
                    if (!_targets.TryGetValue(key, out var indices))
                        _targets.Add(key, indices = new List<int>(1));
                    indices.Add(i);
                }
            }

            private static (int, string) Key(int length, byte[] hashes, int offset) =>
                (length, Convert.ToBase64String(hashes, offset, HashSize));

            public void ReuseMemory(WorldDownload previous)
            {
                // Every non-null block passed SHA-256 validation when first received.
                for (int i = 0; i < previous.Count && _targets.Count > 0; i++)
                {
                    var block = previous._blocks[i];
                    if (block == null) continue;
                    var key = Key(block.Length, previous._manifest, i * HashSize);
                    if (_targets.TryGetValue(key, out var indices))
                    {
                        _download.MemoryHits += Fill(indices, i, block);
                        _targets.Remove(key);
                    }
                }
            }

            // A disk header is only a filter. Verify the bytes before satisfying even
            // one destination, and keep looking after any corrupt copy.
            public bool ReadSlot(int slot, int length, byte[] digest, BinaryReader reader, SHA256 sha)
            {
                var key = Key(length, digest, 0);
                bool inPlace = slot < _download.Count && _download.ExpectedLength(slot) == length &&
                               _download.HashMatches(slot, digest, 0);
                if (!_targets.TryGetValue(key, out var indices) && !inPlace)
                {
                    _download.UnmatchedSlots++;
                    return false;
                }

                byte[] block = reader.ReadBytes(length);
                int target = inPlace ? slot : indices[0];
                if (block.Length != length || !_download.HashMatches(target, sha.ComputeHash(block), 0))
                {
                    _download.DamagedSlots++;
                    return false;
                }
                if (indices != null)
                {
                    _download.DiskHits += Fill(indices, slot, block);
                    _targets.Remove(key);
                }
                return inPlace;
            }

            // A prefix only identifies a candidate window. Allocate the retained copy
            // after its complete digest and length match at least one missing block.
            public void TryShifted(byte[] window, int offset, int length, SHA256 sha, bool disk)
            {
                var key = Key(length, sha.ComputeHash(window, offset, length), 0);
                if (!_targets.TryGetValue(key, out var indices)) return;
                var block = new byte[length];
                Buffer.BlockCopy(window, offset, block, 0, length);
                int hits = Fill(indices, -1, block);
                _targets.Remove(key);
                _download.ShiftedHits += hits;
                if (disk) _download.DiskHits += hits;
                else _download.MemoryHits += hits;
            }

            private int Fill(List<int> indices, int source, byte[] block)
            {
                foreach (int i in indices)
                {
                    if (i != source) _download.RelocatedHits++;
                    _download.Accept(i, block);
                }
                return indices.Count;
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

        // Share every complete block with the save. Only the boundary block
        // and the small document tail need new buffers. Do not modify the
        // stream retained by host recovery or blocks retained by the cache.
        internal static IReadOnlyList<byte[]> WithDocuments(IReadOnlyList<byte[]> save, byte[] documents)
        {
            if (documents.Length > ModDocumentSnapshot.Limit || save.Count == 0)
                throw new InvalidDataException("Invalid document transfer");
            if (documents.Length == 0) return save;
            var blocks = new List<byte[]>(save.Count + documents.Length / BlockSize + 1);
            for (int i = 0; i < save.Count - 1; i++) blocks.Add(save[i]);
            var last = save[save.Count - 1];
            var tail = new SlicedPacketStream(BlockSize);
            tail.Write(last, 0, last.Length);
            tail.Write(documents, 0, documents.Length);
            tail.Flush();
            blocks.AddRange(tail.GetSlices());
            return blocks;
        }

        public SlicedPacketStream ToStream() => ToStream(0, out _);

        internal static int ValidateDocumentLength(int totalBytes, int documentBytes)
        {
            if (documentBytes < 0 || documentBytes > ModDocumentSnapshot.Limit || documentBytes >= totalBytes)
                throw new InvalidDataException("Invalid document transfer length");
            return documentBytes;
        }

        internal SlicedPacketStream ToStream(int documentBytes, out byte[] documents)
        {
            if (!Complete)
            {
                throw new InvalidOperationException("The world download is incomplete.");
            }

            ValidateDocumentLength(TotalBytes, documentBytes);
            int remaining = TotalBytes - documentBytes;
            documents = new byte[documentBytes];
            int written = 0;
            var stream = new SlicedPacketStream(BlockSize);
            foreach (byte[] block in _blocks)
            {
                int saveBytes = Math.Min(remaining, block.Length);
                if (saveBytes == block.Length) stream.AppendSlice(block, takeOwnership: true);
                else
                {
                    if (saveBytes > 0) stream.Write(block, 0, saveBytes);
                    Buffer.BlockCopy(block, saveBytes, documents, written, block.Length - saveBytes);
                    written += block.Length - saveBytes;
                }
                remaining -= saveBytes;
            }
            stream.Flush();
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
