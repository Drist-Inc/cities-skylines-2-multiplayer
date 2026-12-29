using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace CS2M.Networking
{
    /// <summary>
    ///     One cache per city. Each slot contains a length, a SHA-256 digest and up to
    ///     one block of uncompressed data. Its offset is the block index. No connection
    ///     details are persisted. A torn write can invalidate only the affected slot.
    /// </summary>
    internal sealed class WorldDownloadCache
    {
        internal const string FileName = "world-download-v1.bin";
        internal const int SlotSize = sizeof(int) + WorldDownload.HashSize + WorldDownload.BlockSize;
        internal const int MaxBlocks = 256 * 1024 * 1024 / SlotSize;

        private readonly string _directory;
        private readonly object _gate = new();
        private Task _tail = Task.CompletedTask;
        private int _generation;
        private string _lastWriteError;
        private List<(int index, byte[] block)> _pending;

        public WorldDownloadCache(string directory) => _directory = directory;

        // Validate the network manifest synchronously. All file access and hashing of
        // restored data run off the game thread, in sequence with any prior writes.
        public Task<WorldDownload> OpenAsync(int totalBytes, byte[] manifest, WorldDownload previous = null,
            byte[] prefixes = null, byte[] deltaOffer = null, byte[] cityKey = null)
        {
            var download = new WorldDownload(totalBytes, manifest);
            byte[] key = (byte[])cityKey?.Clone();
            lock (_gate)
            {
                int generation = ++_generation;
                _tail = _tail.ContinueWith(_ => Restore(download, generation, previous, prefixes, deltaOffer, key),
                    TaskScheduler.Default);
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

        private void Restore(WorldDownload download, int generation, WorldDownload previous, byte[] prefixes,
            byte[] deltaOffer, byte[] cityKey)
        {
            var index = new WorldDownload.ReuseIndex(download);
            if (previous != null) index.ReuseMemory(previous);
            if (string.IsNullOrWhiteSpace(_directory))
            {
                WorldShiftMatcher.Restore(download, index, prefixes, previous, null, 0);
                return;
            }
            try
            {
                bool keyed = cityKey != null;
                string path = keyed
                    ? WorldCacheFiles.PathFor(_directory, cityKey, false)
                    : Path.Combine(_directory, FileName);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                RestoreSlots(path, keyed, download, index, previous, prefixes, deltaOffer);
                byte[] manifest = download.Manifest;
                download.BlockAccepted = (i, block) => Enqueue(generation, path, keyed, manifest, i, block);
                if (keyed)
                {
                    // Modification time orders eviction only. The manifest determines validity.
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                    WorldCacheFiles.Trim(path);
                }
            }
            catch (Exception ex) when (IsCacheError(ex))
            {
                // Unavailable storage must not interrupt a valid network transfer.
                download.CacheStatus = "unavailable:" + ex.GetType().Name;
            }
            if (_lastWriteError != null)
            {
                download.CacheStatus += ", previous write failed=" + _lastWriteError;
                _lastWriteError = null;
            }
        }

        private FileStream OpenLegacy()
        {
            // A pre-upgrade file has no city identity. Import only verified matches
            // and keep it available for older hosts and other cities.
            try
            {
                string path = Path.Combine(_directory, FileName);
                return File.Exists(path) ? File.OpenRead(path) : null;
            }
            catch (Exception ex) when (IsCacheError(ex))
            {
                return null;
            }
        }

        private void RestoreSlots(string path, bool keyed, WorldDownload download, WorldDownload.ReuseIndex index,
            WorldDownload previous, byte[] prefixes, byte[] deltaOffer)
        {
            using (var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                download.CacheStatus = file.Length == 0 ? "empty" : "ready";
                if (file.Length > MaxBlocks * SlotSize)
                {
                    download.CacheStatus = "oversized";
                    file.SetLength(0);
                }

                using var legacy = keyed && file.Length == 0 ? OpenLegacy() : null;
                bool importing = legacy != null && legacy.Length <= MaxBlocks * SlotSize;
                if (importing) download.CacheStatus = "legacy";
                var source = importing ? legacy : file;
                int count = Math.Min(download.Count, MaxBlocks);
                long originalLength = source.Length;
                var inPlace = new bool[count];
                using var reader = new BinaryReader(source, System.Text.Encoding.UTF8, true);
                using var writer = new BinaryWriter(file, System.Text.Encoding.UTF8, true);
                using SHA256 sha = SHA256.Create();
                var digest = new byte[WorldDownload.HashSize];

                // Scan the entire old file first. Rewriting during the scan can destroy
                // the source of a later swap or an entry beyond the new, shorter save.
                for (int i = 0; i * SlotSize < originalLength; i++)
                {
                    int offset = i * SlotSize;
                    if (originalLength - offset < sizeof(int))
                    {
                        download.DamagedSlots++;
                        break;
                    }
                    if (source.Position != offset) source.Position = offset;
                    int length = reader.ReadInt32();
                    if (length == 0) continue;
                    if (length < 0 || length > WorldDownload.BlockSize ||
                        originalLength - source.Position < digest.Length + length ||
                        reader.Read(digest, 0, digest.Length) != digest.Length)
                    {
                        download.DamagedSlots++;
                        continue;
                    }
                    if (index.ReadSlot(i, length, digest, reader, sha) && !importing) inPlace[i] = true;
                }

                WorldShiftMatcher.Restore(download, index, prefixes, previous, reader, originalLength);
                download.Delta = WorldDelta.Restore(download, reader, originalLength, deltaOffer, sha);

                // A fresh save often has no hits. Truncate once instead of issuing
                // thousands of random writes just to erase the old length fields.
                int last = count - 1;
                while (last >= 0 && download.GetBlock(last) == null) last--;
                int lastValidEnd = last < 0 ? 0 : last * SlotSize + sizeof(int) + digest.Length +
                    download.GetBlock(last).Length;
                for (int i = 0; i <= last; i++)
                {
                    int offset = i * SlotSize;
                    var verified = download.GetBlock(i);
                    if (verified != null)
                    {
                        if (!inPlace[i]) WriteSlot(file, writer, download.Manifest, i, verified);
                    }
                    else if (!importing && offset < originalLength)
                    {
                        // Retire stale records even when later slots are reusable.
                        file.Position = offset;
                        writer.Write(0);
                    }
                }

                if (file.Length > lastValidEnd) file.SetLength(lastValidEnd);
            }
        }

        private void Enqueue(int generation, string path, bool keyed, byte[] manifest, int index, byte[] block)
        {
            if (index >= MaxBlocks) return;
            lock (_gate)
            {
                if (generation != _generation) return;
                if (_pending == null)
                {
                    _pending = new List<(int, byte[])>();
                    _tail = _tail.ContinueWith(_ => WriteBatchAsync(generation, path, keyed, manifest),
                        TaskScheduler.Default).Unwrap();
                }
                _pending.Add((index, block));
            }
        }

        private async Task WriteBatchAsync(int generation, string path, bool keyed, byte[] manifest)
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
                batch.Sort((a, b) => a.index.CompareTo(b.index));
                bool grew;
                using (var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 128 * 1024))
                using (var writer = new BinaryWriter(file))
                {
                    long length = file.Length;
                    foreach (var (index, block) in batch) WriteSlot(file, writer, manifest, index, block);
                    grew = file.Length > length;
                }
                if (keyed && grew) WorldCacheFiles.Trim(path);
            }
            catch (Exception ex) when (IsCacheError(ex))
            {
                // Stop retrying every batch on a full disk. A new manifest retries the cache.
                _lastWriteError = ex.GetType().Name;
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
