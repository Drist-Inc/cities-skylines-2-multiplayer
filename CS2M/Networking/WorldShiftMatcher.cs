using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace CS2M.Networking
{
    // Locate blocks that survived a byte insertion or deletion. The scan is optional:
    // any unverified bytes are requested from the host through the normal bitmap.
    internal sealed class WorldShiftMatcher
    {
        private const int Size = WorldDownload.BlockSize;
        private const int Prefix = WorldDownload.PrefixSize;
        private const int Slot = WorldDownloadCache.SlotSize;
        private const int MaxSlots = WorldDownloadCache.MaxBlocks;
        private const int TimeLimitMs = 3000;

        private readonly WorldDownload _download;
        private readonly WorldDownload.ReuseIndex _index;
        private readonly Stopwatch _timer = Stopwatch.StartNew();
        private readonly byte[] _window = new byte[Size * 2];
        private readonly byte[] _rightmost = new byte[65536];
        private readonly Dictionary<ulong, int> _attempts = new();
        private readonly ulong _tailKey;
        private int _tailLength;
        private int _remainingHashes = 2 * MaxSlots;

        public static void Restore(WorldDownload download, WorldDownload.ReuseIndex index, byte[] prefixes,
            WorldDownload previous, BinaryReader reader, long fileLength)
        {
            if (download.Complete || download.Count > MaxSlots || prefixes == null ||
                prefixes.Length != download.Count * Prefix || (previous == null && fileLength == 0)) return;

            var matcher = new WorldShiftMatcher(download, index, prefixes);
            if (matcher._attempts.Count == 0) return;
            using SHA256 sha = SHA256.Create();
            if (previous != null) matcher.Scan(Math.Min(previous.Count, MaxSlots), previous, null, 0, sha);
            if (fileLength != 0) matcher.Scan((int)((fileLength + Slot - 1) / Slot), null, reader, fileLength, sha);
        }

        private WorldShiftMatcher(WorldDownload download, WorldDownload.ReuseIndex index, byte[] prefixes)
        {
            _download = download;
            _index = index;
            for (int i = 0; i < download.Count; i++)
            {
                if (download.GetBlock(i) != null) continue;
                int length = download.ExpectedLength(i);
                if (length < Prefix) continue;
                int start = i * Prefix;
                ulong key = BitConverter.ToUInt64(prefixes, start);
                if (length < Size)
                {
                    _tailKey = key;
                    _tailLength = length;
                }

                // Allow some collisions, but never hash every offset in a run of zeros.
                _attempts[key] = _attempts.TryGetValue(key, out int limit) ? limit + 1 : 9;
                for (byte j = 1; j < Prefix; j++)
                {
                    int pair = prefixes[start + j - 1] | (prefixes[start + j] << 8);
                    if (_rightmost[pair] < j) _rightmost[pair] = j;
                }
            }
        }

        private bool Finished => _download.Complete || _remainingHashes <= 0 ||
                                 _timer.ElapsedMilliseconds >= TimeLimitMs;

        // A candidate starts in the first half of the window and can extend at most
        // one slot into the next. Missing or truncated slots break contiguity.
        private void Scan(int count, WorldDownload previous, BinaryReader reader, long fileLength, SHA256 sha)
        {
            int prior = 0;
            for (int i = 0; i <= count && !Finished; i++)
            {
                int next = 0;
                if (i < count)
                {
                    if (previous == null) next = ReadSlot(reader, i * Slot, fileLength);
                    else
                    {
                        byte[] block = previous.GetBlock(i);
                        if (block != null)
                        {
                            next = block.Length;
                            Buffer.BlockCopy(block, 0, _window, Size, next);
                        }
                    }
                }
                if (prior > 0) Match(prior, prior == Size ? prior + next : prior, sha, previous == null);
                if (next > 0) Buffer.BlockCopy(_window, Size, _window, 0, next);
                prior = next;
            }
        }

        private int ReadSlot(BinaryReader reader, int offset, long fileLength)
        {
            const int header = Slot - Size;
            long available = fileLength - offset - header;
            if (available <= 0) return 0;
            reader.BaseStream.Position = offset;
            int length = reader.ReadInt32();
            if (length <= 0 || length > Size || length > available ||
                (length != Size && length != available)) return 0;
            reader.BaseStream.Position = offset + header;
            return reader.Read(_window, Size, length) == length ? length : 0;
        }

        private void Match(int prior, int available, SHA256 sha, bool disk)
        {
            int last = Math.Min(prior - 1, available - (_tailLength > 0 ? _tailLength : Size));
            int start = 0;
            while (start <= last)
            {
                // Align the final pair with its rightmost occurrence in any prefix.
                // A pair absent from all prefixes rules out seven starts at once.
                int pair = _window[start + Prefix - 2] | (_window[start + Prefix - 1] << 8);
                int skip = Prefix - 1 - _rightmost[pair];
                if (skip > 0)
                {
                    start += skip;
                    continue;
                }

                ulong key = BitConverter.ToUInt64(_window, start);
                if (_attempts.TryGetValue(key, out int limit) && limit > 0)
                {
                    if (Finished) return;
                    _attempts[key] = limit - 1;
                    if (start + Size <= available)
                    {
                        _remainingHashes--;
                        _index.TryShifted(_window, start, Size, sha, disk);
                    }
                    if (_tailLength > 0 && key == _tailKey && start + _tailLength <= available)
                    {
                        _remainingHashes--;
                        _index.TryShifted(_window, start, _tailLength, sha, disk);
                        if (_download.GetBlock(_download.Count - 1) != null) _tailLength = 0;
                    }
                }
                start++;
            }
        }
    }
}
