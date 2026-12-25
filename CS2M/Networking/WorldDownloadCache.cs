using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace CS2M.Networking
{
    /// <summary>
    ///     One client-owned cache. Each slot contains a length, a SHA-256 digest and up to
    ///     one block of uncompressed data. Its offset is the block index. No connection
    ///     details are persisted. A torn write can invalidate only the affected slot.
    /// </summary>
    internal sealed class WorldDownloadCache
    {
        internal const string FileName = "world-download-v1.bin";
        private const int SlotSize = sizeof(int) + WorldDownload.HashSize + WorldDownload.BlockSize;
        internal const int MaxBlocks = 256 * 1024 * 1024 / SlotSize;
        private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

        private readonly string _directory;
        private readonly object _gate = new();
        private Task _tail = Task.CompletedTask;
        private int _generation;
        private List<(int index, byte[] block)> _pending;

        public WorldDownloadCache(string directory) => _directory = directory;

        // Validate the network manifest synchronously. All file access and hashing of
        // restored data run off the game thread, in sequence with any prior writes.
        public Task<WorldDownload> OpenAsync(int totalBytes, byte[] manifest, WorldDownload previous = null)
        {
            var download = new WorldDownload(totalBytes, manifest, previous);
            lock (_gate)
            {
                int generation = ++_generation;
                _tail = _tail.ContinueWith(_ => Restore(download, generation), TaskScheduler.Default);
                return WhenReady(_tail, download);
            }
        }

        // Keep only the non-generic I/O task in the cache so it cannot retain an entire city.
        private static async Task<WorldDownload> WhenReady(Task task, WorldDownload download)
        {
            await task.ConfigureAwait(false);
            return download;
        }

        public Task FlushAsync()
        {
            lock (_gate) return _tail;
        }

        private void Restore(WorldDownload download, int generation)
        {
            if (string.IsNullOrWhiteSpace(_directory)) return;
            try
            {
                Directory.CreateDirectory(_directory);
                string path = Path.Combine(_directory, FileName);
                var info = new FileInfo(path);
                TimeSpan age = DateTime.UtcNow - info.LastWriteTimeUtc;
                using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (age > Lifetime || age < TimeSpan.FromMinutes(-5) || file.Length > MaxBlocks * SlotSize)
                    file.SetLength(0);

                int count = Math.Min(download.Count, MaxBlocks);
                long originalLength = file.Length;
                bool hasRamBlocks = download.ReceivedBytes > 0;
                using var reader = new BinaryReader(file, System.Text.Encoding.UTF8, true);
                using var writer = new BinaryWriter(file, System.Text.Encoding.UTF8, true);
                using SHA256 sha = SHA256.Create();
                var digest = new byte[WorldDownload.HashSize];
                int lastValidEnd = 0;
                for (int i = 0; i < count; i++)
                {
                    int offset = i * SlotSize;
                    int length = download.ExpectedLength(i);
                    int end = offset + sizeof(int) + digest.Length + length;
                    if (end > originalLength && !hasRamBlocks) break;
                    int storedLength = 0;
                    bool candidate = false;
                    if (end <= originalLength)
                    {
                        if (file.Position != offset) file.Position = offset;
                        storedLength = reader.ReadInt32();
                        candidate = storedLength == length && reader.Read(digest, 0, digest.Length) == digest.Length &&
                                    download.HashMatches(i, digest, 0);
                    }

                    byte[] verified = download.GetBlock(i);
                    if (verified != null)
                    {
                        // RAM can hold newer blocks than the last successful disk batch.
                        if (!candidate) WriteSlot(file, writer, download.Manifest, i, verified);
                        lastValidEnd = end;
                        continue;
                    }

                    // The stored digest is just a fast filter. Always check actual bytes
                    // against the fresh server manifest before advertising a block.
                    if (candidate && download.RestoreBlock(i, reader.ReadBytes(length), sha))
                        lastValidEnd = end;
                    else if (storedLength != 0)
                    {
                        // Retire stale records even when later slots are reusable.
                        file.Position = offset;
                        writer.Write(0);
                    }
                }

                if (file.Length > lastValidEnd) file.SetLength(lastValidEnd);
                byte[] manifest = download.Manifest;
                download.BlockAccepted = (index, block) => Enqueue(generation, manifest, index, block);
            }
            catch (Exception ex) when (IsCacheError(ex))
            {
                // Unavailable storage must not interrupt a valid network transfer.
            }
        }

        private void Enqueue(int generation, byte[] manifest, int index, byte[] block)
        {
            if (index >= MaxBlocks) return;
            lock (_gate)
            {
                if (generation != _generation) return;
                if (_pending == null)
                {
                    _pending = new List<(int, byte[])>();
                    _tail = _tail.ContinueWith(_ => WriteBatchAsync(generation, manifest),
                        TaskScheduler.Default).Unwrap();
                }
                _pending.Add((index, block));
            }
        }

        private async Task WriteBatchAsync(int generation, byte[] manifest)
        {
            await Task.Delay(100).ConfigureAwait(false);
            List<(int index, byte[] block)> batch;
            lock (_gate)
            {
                batch = _pending;
                _pending = null;
            }

            try
            {
                using var file = new FileStream(Path.Combine(_directory, FileName), FileMode.OpenOrCreate,
                    FileAccess.Write, FileShare.None, 128 * 1024);
                using var writer = new BinaryWriter(file);
                batch.Sort((a, b) => a.index.CompareTo(b.index));
                foreach (var (index, block) in batch) WriteSlot(file, writer, manifest, index, block);
            }
            catch (Exception ex) when (IsCacheError(ex))
            {
                // Stop retrying every batch on a full disk. A new manifest retries the cache.
                lock (_gate)
                {
                    if (_generation == generation) _generation++;
                }
            }
        }

        private static void WriteSlot(FileStream file, BinaryWriter writer, byte[] manifest, int index, byte[] block)
        {
            int offset = index * SlotSize;
            if (file.Position != offset) file.Position = offset;
            writer.Write(block.Length);
            writer.Write(manifest, index * WorldDownload.HashSize, WorldDownload.HashSize);
            writer.Write(block);
        }

        private static bool IsCacheError(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;
    }
}
