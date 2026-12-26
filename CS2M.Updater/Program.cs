using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using CS2M.Helpers;

namespace CS2M.Updater
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return 2;
            try
            {
                string exe = Assembly.GetExecutingAssembly().Location;
                if (Path.GetFileName(exe) != "CS2M.Updater.exe") return 2;
                string workspace = Path.GetDirectoryName(exe);
                // Open a new local status file only after establishing our location.
                // An existing status file also prevents repeated use of this workspace.
                UpdatePackage.CheckWorkspace(workspace);
                using var status = new FileStream(Path.Combine(workspace, "status.txt"), FileMode.CreateNew,
                    FileAccess.Write, FileShare.Read);
                try
                {
                    if (args.Length != 3 || !int.TryParse(args[0], NumberStyles.None,
                            CultureInfo.InvariantCulture, out int pid) || pid <= 0)
                        throw new ArgumentException("Expected a game process ID, version and SHA-256.");
                    UpdatePackage.CheckArguments(args[1], args[2]);
                    using (var game = Process.GetProcessById(pid))
                    {
                        // Keep the original process handle. Never kill or relaunch the game.
                        _ = game.Handle;
                        if (!string.Equals(game.ProcessName, "Cities2", StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(Path.GetFileName(game.MainModule?.FileName), "Cities2.exe",
                                StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("The selected process is not Cities2.");
                        WriteStatus(status, "waiting");
                        game.WaitForExit();
                    }
                    UpdatePackage.Install(workspace, args[1], args[2]);
                    WriteStatus(status, "installed");
                    return 0;
                }
                catch (Exception ex)
                {
                    WriteStatus(status, "failed " + ex.Message);
                    return 1;
                }
            }
            catch (Exception)
            {
                // Invalid workspace, duplicate launch, or no safe location to report to.
                return 2;
            }
        }

        private static void WriteStatus(FileStream file, string value)
        {
            byte[] data = Encoding.UTF8.GetBytes(value);
            file.Position = 0;
            file.Write(data, 0, data.Length);
            file.SetLength(data.Length);
            file.Flush(true);
        }
    }
}
