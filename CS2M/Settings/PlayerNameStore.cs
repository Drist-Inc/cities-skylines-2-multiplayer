using System;
using System.IO;
using System.Text;

namespace CS2M.Settings
{
    // Keep the display name outside Mods so updates preserve it. Each Unity
    // profile owns its own ModsData folder, including both local test windows.
    internal sealed class PlayerNameStore
    {
        private readonly string _profile;
        private string _saved = "Player";
        internal PlayerNameStore(string profile) => _profile = profile;

        private string FileName(bool create)
        {
            string path = _profile;
            foreach (string part in new[] { "ModsData", "CS2M", "player-name.txt" })
            {
                path = Path.Combine(path, part);
                if (create && part != "player-name.txt") Directory.CreateDirectory(path);
                if (!Directory.Exists(path) && !File.Exists(path)) continue;
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Unexpected link in player name path.");
            }
            return path;
        }

        private static string Clean(string name) =>
            string.IsNullOrWhiteSpace(name) || name.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0
                ? "Player" : name.Trim();

        internal string Load()
        {
            try
            {
                var file = new FileInfo(FileName(false));
                if (file.Exists && file.Length <= 16384)
                    _saved = Clean(File.ReadAllText(file.FullName, Encoding.UTF8));
            }
            catch (Exception ex) { Log.Warn("[Profile] Cannot read player name: " + ex.Message); }
            return _saved;
        }

        internal string Save(string value)
        {
            string name = Clean(value);
            if (name == _saved) return name;
            try
            {
                string path = FileName(true);
                string tmp = path + "." + Guid.NewGuid().ToString("N");
                File.WriteAllText(tmp, name, new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
                _saved = name;
            }
            catch (Exception ex) { Log.Warn("[Profile] Cannot save player name: " + ex.Message); }
            return name;
        }
    }
}
