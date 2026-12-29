using System;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace CS2M.Networking
{
    internal static class WorldCacheFiles
    {
        private const long RoleBudget = 512L * 1024 * 1024;
        private const int FileLimit = 64;

        // The game persists the original session GUID across normal saves and renames.
        // Only a derived key travels with the manifest. Never use peer text as a path.
        internal static byte[] CityKey(Guid session)
        {
            if (session == Guid.Empty) return null;
            using var sha = SHA256.Create();
            return sha.ComputeHash(Encoding.UTF8.GetBytes("CS2M/city/" + session.ToString("N")));
        }

        // Players may have joined at different revisions. Keep their patch bases separate.
        internal static byte[] HostKey(byte[] cityKey, string player)
        {
            if (cityKey?.Length != WorldDownload.HashSize) return null;
            using var sha = SHA256.Create();
            return sha.ComputeHash(Encoding.UTF8.GetBytes(BitConverter.ToString(cityKey) + "/" + player));
        }

        internal static string PathFor(string directory, byte[] cityKey, bool host)
        {
            if (cityKey?.Length != WorldDownload.HashSize) throw new ArgumentException(nameof(cityKey));
            return Path.Combine(directory, "world-cache-v2", host ? "host" : "client",
                BitConverter.ToString(cityKey).Replace("-", "") + ".bin");
        }

        // Only size and count cause eviction. A timestamp is just an ordering hint.
        internal static void Trim(string keepPath, long budget = RoleBudget, int limit = FileLimit)
        {
            try
            {
                var keep = new FileInfo(keepPath);
                var files = keep.Directory.EnumerateFiles("*.bin")
                    .Where(f => f.Name.Length == 2 * WorldDownload.HashSize + 4 &&
                        Path.GetFileNameWithoutExtension(f.Name).All(Uri.IsHexDigit) &&
                        (f.Attributes & FileAttributes.ReparsePoint) == 0)
                    .OrderBy(f => f.LastWriteTimeUtc).ToArray();
                long bytes = files.Sum(f => f.Length);
                int count = files.Length;
                foreach (var file in files)
                {
                    if (bytes <= budget && count <= limit) break;
                    if (file.Name.Equals(keep.Name, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        long length = file.Length;
                        file.Delete();
                        bytes -= length;
                        count--;
                    }
                    catch (Exception ex) when (Unavailable(ex)) { }
                }
            }
            catch (Exception ex) when (Unavailable(ex)) { }
        }

        private static bool Unavailable(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;
    }
}
