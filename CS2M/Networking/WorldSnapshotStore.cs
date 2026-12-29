using System;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;

namespace CS2M.Networking
{
    // Only the last complete upload is useful for frame patches. Cache I/O runs on
    // a worker thread and must never prevent an ordinary transfer.
    internal sealed class WorldSnapshotStore
    {
        private const int Magic = 0x01425357; // WSB, format 1
        private static readonly object WriteGate = new();
        private readonly string _directory;

        internal WorldSnapshotStore(string directory) => _directory = directory;

        internal WorldSnapshot Load(byte[] cityKey)
        {
            if (cityKey?.Length != WorldDownload.HashSize || string.IsNullOrWhiteSpace(_directory)) return null;
            WorldSnapshot snapshot = null;
            try
            {
                string path = WorldCacheFiles.PathFor(_directory, cityKey, true);
                if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var reader = new BinaryReader(file))
                {
                    if (reader.ReadInt32() != Magic || !reader.ReadBytes(cityKey.Length).SequenceEqual(cityKey))
                        return null;
                    snapshot = WorldSnapshot.ReadHostBase(reader);
                }
                if (snapshot != null) File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
            catch (Exception ex) when (Unavailable(ex)) { }
            return snapshot;
        }

        internal void Save(byte[] cityKey, WorldSnapshot snapshot)
        {
            if (snapshot == null || cityKey?.Length != WorldDownload.HashSize || string.IsNullOrWhiteSpace(_directory))
                return;
            try
            {
                string path = WorldCacheFiles.PathFor(_directory, cityKey, true);
                lock (WriteGate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
                    string partial = path + ".tmp";
                    // Reuse the staging name after a crash. Never truncate the active base.
                    if (File.Exists(partial)) File.Delete(partial);
                    try
                    {
                        using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (var writer = new BinaryWriter(file))
                        {
                            writer.Write(Magic);
                            writer.Write(cityKey);
                            writer.Write(snapshot.Id);
                            writer.Write(snapshot.Bytes);
                        }
                        if (File.Exists(path)) File.Replace(partial, path, null);
                        else File.Move(partial, path);
                    }
                    finally
                    {
                        if (File.Exists(partial)) File.Delete(partial);
                    }
                    WorldCacheFiles.Trim(path);
                }
            }
            catch (Exception ex) when (Unavailable(ex)) { }
        }

        private static bool Unavailable(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or NotSupportedException or
                ArgumentException or SecurityException or CryptographicException;
    }
}
