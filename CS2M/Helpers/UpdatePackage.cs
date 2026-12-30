using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;

namespace CS2M.Helpers
{
    // Shared by the game (preflight) and the independent post-exit helper. Nothing
    // from the ZIP or the command line can specify the installation directory.
    internal static class UpdatePackage
    {
        private const string UpdatesDirectory = "CS2M-Updates";
        internal const int MaxZipBytes = 32 * 1024 * 1024;
        private const long MaxExpandedBytes = 64L * 1024 * 1024;
        private const int MaxEntries = 16;
        private static readonly string[] Required =
        {
            "CS2M.dll", "CS2M.API.dll", "CS2M.BaseGame.dll", "CS2M.Updater.exe",
            "CS2M.mjs", "CS2M.css", "lang/de-DE.json", "lang/en-US.json", "lang/pl-PL.json", "lang/ru-RU.json"
        };
        private static readonly HashSet<string> Allowed = new(Required, StringComparer.Ordinal)
        {
            "README.md", "LICENSE", "CS2M.mjs.LICENSE.txt"
        };

        private static void CheckPath(string path, bool directory)
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                ((attributes & FileAttributes.Directory) != 0) != directory)
                throw new IOException("Unexpected file, directory or link in the update path.");
        }

        private static DirectoryInfo CheckProfile(string profileRoot)
        {
            var profile = new DirectoryInfo(profileRoot);
            if (profile.Parent == null || profile.Name.Equals(UpdatesDirectory, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Invalid profile directory.");
            for (var parent = profile; parent != null; parent = parent.Parent)
                CheckPath(parent.FullName, true);
            string mods = Path.Combine(profile.FullName, "Mods");
            string mod = Path.Combine(mods, "CS2M");
            CheckPath(mods, true);
            CheckPath(mod, true);
            CheckPath(Path.Combine(mod, "CS2M.dll"), false);
            CheckPath(Path.Combine(mod, "CS2M.Updater.exe"), false);
            return profile;
        }

        internal static string CreateWorkspace(string profileRoot)
        {
            // The game indexes DLLs, UI modules and even ZIPs anywhere under
            // the profile, including ModsData. Keep rollback on the same volume.
            var profile = CheckProfile(profileRoot);
            var root = profile.Parent;
            foreach (string name in new[] { UpdatesDirectory, profile.Name, Guid.NewGuid().ToString("N") })
            {
                root = root.CreateSubdirectory(name);
                CheckPath(root.FullName, true);
            }
            return root.FullName;
        }

        internal static string CheckWorkspace(string workspace)
        {
            var directory = new DirectoryInfo(workspace);
            if (!Guid.TryParseExact(directory.Name, "N", out _))
                throw new IOException("Invalid update identifier.");
            CheckPath(directory.FullName, true);
            var profileFolder = directory.Parent;
            var updates = profileFolder?.Parent;
            if (updates?.Parent == null || !updates.Name.Equals(UpdatesDirectory, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Not a CS2M update workspace.");
            CheckPath(profileFolder.FullName, true);
            CheckPath(updates.FullName, true);
            var profile = CheckProfile(Path.Combine(updates.Parent.FullName, profileFolder.Name));
            return Path.Combine(profile.FullName, "Mods", "CS2M");
        }

        internal static Version CheckArguments(string version, string sha256)
        {
            if (!Version.TryParse(version, out var v) || v.Build < 0 || v.Revision >= 0 ||
                v.Major > 65534 || v.Minor > 65534 || v.Build > 65534 || v.ToString(3) != version)
                throw new InvalidDataException("Expected a numeric major.minor.patch version.");
            if (sha256?.Length != 64) throw new InvalidDataException("Missing SHA-256.");
            foreach (char c in sha256)
                if (!Uri.IsHexDigit(c)) throw new InvalidDataException("Invalid SHA-256.");
            return new Version(v.Major, v.Minor, v.Build, 0);
        }

        internal static void Validate(string zipPath, string version, string sha256)
        {
            string workspace = Path.GetDirectoryName(Path.GetFullPath(zipPath));
            if (Path.GetFileName(zipPath) != "update.zip") throw new InvalidDataException("Unexpected file name.");
            CheckWorkspace(workspace);
            var expected = CheckArguments(version, sha256);
            string stage = Stage(workspace, expected, sha256);
            RemoveStagingFiles(stage);
        }

        // Only the helper calls this after its handle to Cities2 signals process exit.
        // A per-profile exclusive handle serializes helpers for different workspaces.
        internal static void Install(string workspace, string version, string sha256,
            Action<string, string> moveDirectory = null)
        {
            var expected = CheckArguments(version, sha256);
            string mod = CheckWorkspace(workspace);
            string backup = Path.Combine(workspace, "backup");
            string lockFile = Path.Combine(Directory.GetParent(workspace).FullName, "installer.lock");
            using var guard = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (Directory.Exists(backup) || File.Exists(backup)) throw new IOException("Backup already exists.");
            if (ReadIdentity(mod, "CS2M.dll") >= expected)
                throw new InvalidDataException("The installed CS2M version is already current or newer.");

            string stage = Stage(workspace, expected, sha256);
            moveDirectory ??= Directory.Move;
            try
            {
                CheckWorkspace(workspace);
                moveDirectory(mod, backup);
                try
                {
                    moveDirectory(stage, mod);
                }
                catch
                {
                    // Same volume, no copying over a live DLL, no deletion of the old mod.
                    Directory.Move(backup, mod);
                    throw;
                }
            }
            finally
            {
                RemoveStagingFiles(stage);
            }
        }

        private static string Stage(string workspace, Version expected, string sha256)
        {
            string zip = Path.Combine(workspace, "update.zip");
            CheckPath(zip, false);
            // Hold one read-only handle through verification and extraction. In particular,
            // never rely on preflight validation performed by the game before it exited.
            using var file = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length <= 0 || file.Length > MaxZipBytes) throw new InvalidDataException("Invalid ZIP size.");
            using var sha = SHA256.Create();
            string digest = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
            if (!digest.Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The ZIP SHA-256 does not match the release.");
            file.Position = 0;
            using var archive = new ZipArchive(file, ZipArchiveMode.Read);
            var files = CheckEntries(archive);
            string stage = Path.Combine(workspace, "stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                CheckPath(stage, true);
                CheckPath(Directory.CreateDirectory(Path.Combine(stage, "lang")).FullName, true);
                var buffer = new byte[65536];
                foreach (var pair in files)
                {
                    // Only exact, preapproved relative names reach Path.Combine.
                    using var input = pair.Value.Open();
                    using var output = new FileStream(Path.Combine(stage, pair.Key), FileMode.CreateNew,
                        FileAccess.Write, FileShare.None);
                    long remaining = pair.Value.Length;
                    int count;
                    while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        remaining -= count;
                        if (remaining < 0) throw new InvalidDataException("Oversized ZIP member.");
                        output.Write(buffer, 0, count);
                    }
                    if (remaining != 0) throw new InvalidDataException("Truncated ZIP member.");
                }
                foreach (string binary in Required)
                {
                    if (!binary.EndsWith(".dll", StringComparison.Ordinal) &&
                        !binary.EndsWith(".exe", StringComparison.Ordinal)) continue;
                    var actual = ReadIdentity(stage, binary);
                    if (actual != expected)
                        throw new InvalidDataException($"{binary} has version {actual}, expected {expected}.");
                }
                return stage;
            }
            catch
            {
                RemoveStagingFiles(stage);
                throw;
            }
        }

        private static Version ReadIdentity(string directory, string name)
        {
            // Inspect assembly metadata only. Never load or execute downloaded code.
            var identity = AssemblyName.GetAssemblyName(Path.Combine(directory, name));
            if (identity.Name != Path.GetFileNameWithoutExtension(name))
                throw new InvalidDataException("Incorrect assembly identity for " + name);
            return identity.Version;
        }

        private static Dictionary<string, ZipArchiveEntry> CheckEntries(ZipArchive archive)
        {
            if (archive.Entries.Count > MaxEntries) throw new InvalidDataException("Too many ZIP members.");
            var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                // Compress-Archive emits backslashes on Windows. Linux zip emits slashes.
                string path = entry.FullName.Replace('\\', '/');
                if (!seen.Add(path) || !path.StartsWith("CS2M/", StringComparison.Ordinal))
                    throw new InvalidDataException("Repeated or unexpected ZIP path.");
                bool directory = path == "CS2M/" || path == "CS2M/lang/";
                int kind = (entry.ExternalAttributes >> 16) & 0xF000;
                if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                    (kind != 0 && kind != (directory ? 0x4000 : 0x8000)))
                    throw new InvalidDataException("ZIP links and special files are not allowed.");
                if (directory && entry.Length == 0) continue;
                string relative = path.Substring("CS2M/".Length);
                if (!Allowed.Contains(relative) || entry.Length <= 0 || entry.Length > MaxZipBytes ||
                    (total += entry.Length) > MaxExpandedBytes)
                    throw new InvalidDataException("Invalid release file or expanded size.");
                files.Add(relative, entry);
            }
            foreach (string name in Required)
                if (!files.ContainsKey(name)) throw new InvalidDataException("Missing release file: " + name);
            return files;
        }

        private static void RemoveStagingFiles(string stage)
        {
            // Remove only files we could have created in this private staging folder.
            if (!Directory.Exists(stage)) return;
            CheckPath(stage, true);
            string lang = Path.Combine(stage, "lang");
            if (Directory.Exists(lang)) CheckPath(lang, true);
            foreach (string name in Allowed) File.Delete(Path.Combine(stage, name));
            if (Directory.Exists(lang)) Directory.Delete(lang);
            Directory.Delete(stage);
        }
    }
}
