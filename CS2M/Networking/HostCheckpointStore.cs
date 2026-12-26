using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CS2M.Helpers;

namespace CS2M.Networking
{
    // These are private save streams, not game save slots. A checkpoint never contains
    // commands to replay. Its revision identifies the snapshot for diagnostics only.
    internal sealed class HostCheckpointStore
    {
        internal const int MaxBytes = 256 * 1024 * 1024;
        internal const int Retained = 3;
        private const int Magic = 0x014D3243; // C2M, format 1
        private const int HeaderSize = 4 + 16 + 8 + 8 + 4 + 32;
        private const string Extension = ".cs2mhost";
        private readonly string _directory;
        private readonly byte[] _compatibility;
        private long _lastCreated;

        public HostCheckpointStore(string directory, string compatibility)
        {
            _directory = directory;
            using var sha = SHA256.Create();
            _compatibility = sha.ComputeHash(Encoding.UTF8.GetBytes(compatibility));
        }

        private sealed class Entry
        {
            public string Path;
            public string Label;
            public long Created;
        }

        private IEnumerable<Entry> Entries(bool compatibleOnly)
        {
            if (!Directory.Exists(_directory)) yield break;
            foreach (string path in Directory.EnumerateFiles(_directory, "*" + Extension))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) continue;
                Entry entry;
                try
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                    using var file = File.OpenRead(path);
                    using var reader = new BinaryReader(file);
                    if (file.Length < HeaderSize + 32 || reader.ReadInt32() != Magic ||
                        new Guid(reader.ReadBytes(16)) != id) continue;
                    long ticks = reader.ReadInt64();
                    long revision = reader.ReadInt64();
                    int length = reader.ReadInt32();
                    if (ticks <= 0 || ticks > DateTime.MaxValue.Ticks || revision < 0 ||
                        length <= 0 || length > MaxBytes || file.Length != HeaderSize + length + 32) continue;
                    if (compatibleOnly && !reader.ReadBytes(32).SequenceEqual(_compatibility)) continue;
                    var time = new DateTime(ticks, DateTimeKind.Utc).ToLocalTime();
                    entry = new Entry
                    {
                        Path = path,
                        Created = ticks,
                        Label = string.Format(CultureInfo.InvariantCulture,
                            "{0:yyyy-MM-dd HH:mm:ss} / {1:F1} MiB / #{2} / {3}",
                            time, length / 1048576d, revision, id.ToString("N").Substring(0, 8))
                    };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                yield return entry;
            }
        }

        public List<string> List() => Entries(true).OrderByDescending(entry => entry.Created)
            .Select(entry => entry.Label).ToList();

        public void Save(IReadOnlyList<byte[]> blocks, int length, long revision)
        {
            if (length <= 0 || length > MaxBytes || revision < 0 ||
                blocks == null || blocks.Count != (length - 1) / WorldDownload.BlockSize + 1)
                throw new InvalidDataException("Invalid checkpoint size or revision.");
            Directory.CreateDirectory(_directory);
            Guid id = Guid.NewGuid();
            string path = Path.Combine(_directory, id.ToString("N") + Extension);
            string staging = path + ".tmp";
            bool staged = false;
            try
            {
                using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var sha = SHA256.Create())
                {
                    staged = true;
                    using (var output = new CryptoStream(file, sha, CryptoStreamMode.Write, true))
                    using (var writer = new BinaryWriter(output))
                    {
                        _lastCreated = Math.Max(DateTime.UtcNow.Ticks, _lastCreated + 1);
                        writer.Write(Magic);
                        writer.Write(id.ToByteArray());
                        writer.Write(_lastCreated);
                        writer.Write(revision);
                        writer.Write(length);
                        writer.Write(_compatibility);
                        int remaining = length;
                        foreach (var block in blocks)
                        {
                            if (block?.Length != Math.Min(remaining, WorldDownload.BlockSize))
                                throw new InvalidDataException("Invalid checkpoint block size.");
                            writer.Write(block);
                            remaining -= block.Length;
                        }
                        output.FlushFinalBlock();
                    }
                    file.Write(sha.Hash, 0, sha.Hash.Length);
                    file.Flush(true);
                }

                // Do not rotate any good copy until the new bytes pass read-back.
                Verify(staging, id, null);
                File.Move(staging, path);
                staged = false;
                // Never rotate out the file we just saved, even after a clock adjustment.
                foreach (var old in Entries(false).Where(entry => entry.Path != path)
                             .OrderByDescending(entry => entry.Created).Skip(Retained - 1))
                    File.Delete(old.Path);
                foreach (var partial in Directory.EnumerateFiles(_directory, "*" + Extension + ".tmp"))
                {
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(partial)),
                            "N", out _) && File.GetLastWriteTimeUtc(partial) < DateTime.UtcNow.AddHours(-1))
                        File.Delete(partial);
                }
            }
            finally
            {
                if (staged) File.Delete(staging);
            }
        }

        public SlicedPacketStream Read(string label)
        {
            // A UI string can only select a current entry. Never interpret it as a file name.
            var entry = Entries(true).SingleOrDefault(item => item.Label == label);
            if (entry == null) throw new InvalidDataException("Missing or incompatible checkpoint.");
            var result = new SlicedPacketStream(WorldDownload.BlockSize);
            Verify(entry.Path, Guid.ParseExact(Path.GetFileNameWithoutExtension(entry.Path), "N"), result);
            return result;
        }

        private void Verify(string path, Guid id, SlicedPacketStream target)
        {
            using var file = File.OpenRead(path);
            using var reader = new BinaryReader(file);
            using var sha = SHA256.Create();
            byte[] header = reader.ReadBytes(HeaderSize);
            if (header.Length != HeaderSize || BitConverter.ToInt32(header, 0) != Magic ||
                !header.Skip(4).Take(16).SequenceEqual(id.ToByteArray()) ||
                !header.Skip(HeaderSize - 32).SequenceEqual(_compatibility))
                throw new InvalidDataException("Wrong checkpoint or incompatible game configuration.");
            int remaining = BitConverter.ToInt32(header, HeaderSize - 36);
            if (remaining <= 0 || remaining > MaxBytes || file.Length != HeaderSize + remaining + 32)
                throw new InvalidDataException("Invalid checkpoint length.");
            sha.TransformBlock(header, 0, header.Length, header, 0);
            var block = new byte[WorldDownload.BlockSize];
            while (remaining > 0)
            {
                int size = Math.Min(block.Length, remaining);
                if (reader.Read(block, 0, size) != size) throw new EndOfStreamException();
                sha.TransformBlock(block, 0, size, block, 0);
                target?.Write(block, 0, size);
                remaining -= size;
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            if (!reader.ReadBytes(32).SequenceEqual(sha.Hash))
                throw new InvalidDataException("Damaged host checkpoint.");
            target?.Flush();
        }
    }
}
