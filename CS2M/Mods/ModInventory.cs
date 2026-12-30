using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Game.Modding;
using Game.SceneFlow;

namespace CS2M.Mods
{
    internal static class ModInventory
    {
        internal static List<string> RequiredLoadedMods() =>
            BuildInventory(Entries(), PlaysetInventory.RequiredPackages());

        // AssemblyVersion often stays at 1.0.0.0 across incompatible releases.
        // The module ID is the same for local and Paradox copies of one build.
        internal static List<string> BuildInventory(IEnumerable<(bool Loaded, Type Entry)> entries,
            IEnumerable<string> packages) =>
            Visible(entries).Where(mod => !mod.ClientSide)
                .Select(mod => CodeKey(mod.Name, mod.Entry.Assembly.GetName().Version, mod.Entry.Module.ModuleVersionId))
                .Concat(packages).Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToList();

        internal static string CodeKey(string name, Version version, Guid module) => $"{name} {version} |{module:N}";

        // Only relax a well-formed inventory entry. Preserve the full entry
        // point, including spaces, and keep code and assets separate.
        internal static string BuildIdentity(string key)
        {
            int suffix = key.LastIndexOf(" |", StringComparison.Ordinal);
            if (suffix <= 0) return null;
            string digest = key.Substring(suffix + 2);
            if (digest.Length == 32 && Guid.TryParseExact(digest, "N", out _))
            {
                int split = key.LastIndexOf(' ', suffix - 1);
                if (split <= 0) return null;
                string token = key.Substring(split + 1, suffix - split - 1);
                return Version.TryParse(token, out var version) && version.ToString() == token
                    ? "dll/" + key.Substring(0, split) : null;
            }
            if (digest.Length != 64 || !digest.All(Uri.IsHexDigit)) return null;
            string package = key.Substring(0, suffix);
            int size = package.LastIndexOf(".cok [", StringComparison.Ordinal);
            if (size <= 0 || !package.EndsWith(" B]", StringComparison.Ordinal) || size + 9 >= suffix)
                return null;
            string bytes = package.Substring(size + 6, suffix - size - 9);
            return long.TryParse(bytes, NumberStyles.None, CultureInfo.InvariantCulture, out var length) && length > 0
                ? "cok/" + package.Substring(0, size + 4) : null;
        }

        internal static string DisplayName(string key)
        {
            int suffix = key.LastIndexOf(" |", StringComparison.Ordinal);
            if (suffix <= 0) return key;
            var digest = key.Substring(suffix + 2);
            return Guid.TryParseExact(digest, "N", out _) || digest.Length == 64 && digest.All(Uri.IsHexDigit)
                ? key.Substring(0, suffix) : key;
        }

        internal static IEnumerable<(bool Loaded, Type Entry)> Entries()
        {
            foreach (ModManager.ModInfo info in GameManager.instance.modManager)
            {
                if (info?.asset == null || info.instances == null) continue;
                // isLoaded only means the assembly was loaded. OnLoad can still have failed.
                bool loaded = info.isLoaded && info.state == ModManager.ModInfo.State.Loaded;
                foreach (IMod instance in info.instances)
                    yield return (loaded, instance?.GetType());
            }
        }

        internal static IEnumerable<(Type Entry, string Name, bool ClientSide)> Visible(
            IEnumerable<(bool Loaded, Type Entry)> entries)
        {
            foreach (var (loaded, type) in entries)
            {
                if (!loaded || type == null || type == typeof(Mod)) continue;
                // Closed generic type names can include version-qualified assembly names.
                string entry = (type.IsGenericType ? type.GetGenericTypeDefinition() : type).FullName;
                if (ModCompat.IsIgnored(entry)) continue;
                string name = Identifier(type.Assembly.GetName().Name, entry);
                yield return (type, name, ModCompat.IsClientSide(entry));
            }
        }

        internal static string Identifier(string assembly, string entry)
        {
            // Never fall back to a file name, asset path, or assembly-qualified name.
            if (!IsName(assembly) || !IsName(entry))
            {
                // Keep an unusual entry required without exposing path-like metadata,
                // silently dropping it, or breaking the main menu.
                using var sha = SHA256.Create();
                var digest = sha.ComputeHash(Encoding.UTF8.GetBytes(assembly + "\0" + entry));
                return "Mod [" + BitConverter.ToString(digest).Replace("-", "") + "]";
            }

            // The common Traffic.Mod case reads as Traffic. Other entry points keep
            // their type to distinguish mods sharing an assembly or a class name.
            return entry == assembly + ".Mod" ? assembly : $"{assembly} ({entry})";
        }

        private static bool IsName(string value) =>
            !string.IsNullOrWhiteSpace(value) && !value.Any(c => char.IsControl(c) ||
                c == '/' || c == '\\' || c == ':' || c == ',' || c == '(' || c == ')');
    }
}
