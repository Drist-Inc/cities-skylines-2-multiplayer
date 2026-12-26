using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Game.Modding;
using Game.SceneFlow;

namespace CS2M.Mods
{
    // Code mods only. A content pack or UI module without an IMod entry point
    // does not appear here. Asset names and paths can differ across profiles.
    internal static class ModInventory
    {
        internal static List<string> RequiredLoadedMods() => RequiredNames(Entries());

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

        internal static List<string> RequiredNames(IEnumerable<(bool Loaded, Type Entry)> entries) =>
            Visible(entries).Where(mod => !mod.ClientSide).Select(mod => mod.Name)
                .Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToList();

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
