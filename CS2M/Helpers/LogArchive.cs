using System;
using System.IO;
using System.IO.Compression;

namespace CS2M.Helpers
{
    internal static class LogArchive
    {
        private const int MaxBytesPerLog = 8 * 1024 * 1024;
        private static readonly string[] LogNames =
        {
            "Logs/CS2M.log", "Logs/CS2M-prev.log", "Player.log", "Player-prev.log",
            "Logs/CS2M-Desync.txt"
        };

        internal static void Save(string profileDirectory, string zipPath)
        {
            string profile = Path.GetFullPath(profileDirectory);
            string destination = Path.GetFullPath(zipPath);
            // Keep the staging file on the same volume so the final rename is atomic.
            string temporary = Path.Combine(Path.GetDirectoryName(destination), Path.GetRandomFileName());
            var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (output)
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
                {
                    var buffer = new byte[65536];
                    bool found = false;
                    foreach (string name in LogNames)
                    {
                        string path = Path.GetFullPath(Path.Combine(profile, name));
                        if (string.Equals(destination, path, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("The log archive cannot replace a source log.");

                        if (!File.Exists(path) || IsLink(path) || IsLink(Path.GetDirectoryName(path))) continue;
                        using var log = new FileStream(path, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete);
                        using Stream entry = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
                        CopyTail(log, entry, buffer);
                        found = true;
                    }
                    if (!found) throw new FileNotFoundException("No CS2M or player logs were found.");
                }

                if (File.Exists(destination)) File.Replace(temporary, destination, null);
                else File.Move(temporary, destination);
            }
            catch
            {
                File.Delete(temporary);
                throw;
            }
        }

        private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

        private static void CopyTail(FileStream log, Stream entry, byte[] buffer)
        {
            // Snapshot the end once. Appends by the running game cannot grow this archive.
            long end = log.Length;
            log.Position = Math.Max(0, end - MaxBytesPerLog);
            while (log.Position < end)
            {
                int count = log.Read(buffer, 0, (int)Math.Min(end - log.Position, buffer.Length));
                if (count == 0) break;
                entry.Write(buffer, 0, count);
            }
        }
    }
}
