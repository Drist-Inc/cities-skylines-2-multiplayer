using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Colossal.UI.Binding;
using Colossal.PSI.Common;

namespace CS2M.Mods
{
    public enum ModSupportType
    {
        Unknown,
        Unsupported,
        Supported,
        KnownWorking,
        Synced,
        Standard,
        Local,
        Simulation,
        Content,
    }

    public readonly struct ModSupportStatus : IJsonWritable
    {
        public ModSupportStatus(string name, ModSupportType type, bool clientSide)
            : this(name, DlcId.Invalid, type, clientSide, "Mod", "", "", true) { }

        public ModSupportStatus(string name, DlcId dlcId, ModSupportType type, bool clientSide)
            : this(name, dlcId, type, clientSide, "DLC", "", "", true) { }

        internal ModSupportStatus(string name, DlcId dlcId, ModSupportType type, bool clientSide,
            string category, string version, string detail, bool installed)
        {
            Name = name;
            DlcId = dlcId;
            Type = type;
            ClientSide = clientSide;
            Category = category;
            Version = version;
            Detail = detail;
            Installed = installed;
        }

        public string Category { get; }
        public string Version { get; }
        public string Detail { get; }
        public bool Installed { get; }
        public string Name { get; }
        public DlcId DlcId { get; }
        public ModSupportType Type { get; }
        public bool ClientSide { get; }

        public void Write(IJsonWriter writer)
        {
            writer.TypeBegin(this.GetType().FullName);
            writer.PropertyName("name");
            writer.Write(this.Name);
            writer.PropertyName("support");
            writer.Write(this.Type.ToString());
            writer.PropertyName("client_side");
            writer.Write(this.ClientSide);
            writer.PropertyName("category");
            writer.Write(Category);
            writer.PropertyName("version");
            writer.Write(Version);
            writer.PropertyName("detail");
            writer.Write(Detail);
            writer.PropertyName("installed");
            writer.Write(Installed);
            writer.TypeEnd();
        }
    }

    public static class ModCompat
    {
        private static readonly string[] ClientSideMods = { "I18NEverywhere.I18NEverywhere" };
        private static readonly string[] IgnoredMods = { };

        internal static bool IsIgnored(string entry) => IgnoredMods.Contains(entry);
        internal static bool IsClientSide(string entry) => ClientSideMods.Contains(entry);

        // Documentation only. Catalog membership neither grants a network
        // capability nor makes the package mandatory for a different playset.
        internal readonly struct Package
        {
            internal readonly string Category, Key, Build, Name, Version, Detail;
            internal readonly ModSupportType Status;
            internal readonly bool ClientSide;

            internal Package(string category, string key, string build, string name, string version,
                ModSupportType status, string detail = "", bool clientSide = false)
            {
                Category = category;
                Key = key;
                Build = build;
                Name = name;
                Version = version;
                Status = status;
                Detail = detail;
                ClientSide = clientSide;
            }

            internal ModSupportStatus Row(bool installed) => new(Name, DlcId.Invalid, Status, ClientSide,
                Status == ModSupportType.Content ? "Content" : Category, Version, Detail, installed);
        }

        private static readonly Lazy<Package[]> Catalog = new(() => ReadCatalog().ToArray());

        internal static IEnumerable<Package> ReadCatalog()
        {
            using var stream = typeof(ModCompat).Assembly.GetManifestResourceStream("CS2M.PlaysetCatalog.tsv");
            using var reader = new StreamReader(stream);
            if (reader.ReadLine() != "kind\tkey\tbuild\tname\tversion\tstatus\tdetail")
                throw new InvalidDataException("Invalid CS2M catalog header");
            var keys = new HashSet<(string, string)>();
            while (reader.ReadLine() is { } line)
            {
                var fields = line.Split('\t');
                if (fields.Length != 7 || fields.Any(string.IsNullOrWhiteSpace) ||
                    fields[0] is not ("Mod" or "Content") || !keys.Add((fields[0], fields[1])) ||
                    fields[2].Length != (fields[0] == "Mod" ? 32 : 64) || !fields[2].All(Uri.IsHexDigit) ||
                    !Enum.TryParse<ModSupportType>(fields[5], out var status) || !Enum.IsDefined(typeof(ModSupportType), status))
                    throw new InvalidDataException("Invalid CS2M catalog row");
                yield return new Package(fields[0], fields[1], fields[2], fields[3], fields[4], status,
                    "CS2M.UI.ModDetail." + fields[6]);
            }
        }

        internal static IEnumerable<ModSupportStatus> Describe(IEnumerable<Package> active)
        {
            var known = Catalog.Value.ToDictionary(p => (p.Category, p.Key));
            var seen = new HashSet<(string, string, string)>();
            foreach (var item in active)
            {
                if (!seen.Add((item.Category, item.Key, item.Build))) continue;
                if (!known.TryGetValue((item.Category, item.Key), out var reference))
                {
                    yield return item.Row(true);
                    continue;
                }

                known.Remove((item.Category, item.Key));
                bool exact = item.Build == reference.Build;
                var status = item.Status switch
                {
                    ModSupportType.Unsupported => ModSupportType.Unsupported,
                    ModSupportType.Supported => ModSupportType.Supported,
                    _ when !exact => ModSupportType.Unknown,
                    _ when reference.Status == ModSupportType.Synced && item.Status != ModSupportType.Synced =>
                        ModSupportType.Unknown,
                    _ => reference.Status
                };
                bool described = exact && status != ModSupportType.Unsupported && status != ModSupportType.Unknown;
                yield return new ModSupportStatus(reference.Name, DlcId.Invalid, status, item.ClientSide,
                    reference.Status == ModSupportType.Content ? "Content" : reference.Category,
                    exact ? reference.Version : item.Version, described ? reference.Detail : "", true);
            }
            foreach (var item in known.Values) yield return item.Row(false);
        }

        public static IEnumerable<ModSupportStatus> GetModSupport()
        {
            var support = ModSupport.Instance;
            support.EnsureTools();
            var active = new List<Package>();
            foreach (var mod in ModInventory.Visible(ModInventory.Entries()))
            {
                var assembly = mod.Entry.Assembly.GetName();
                var id = mod.Entry.Module.ModuleVersionId;
                var status = support.ToolAdapters.Contains(ModSupport.UnavailablePrefix + assembly.Name)
                    ? ModSupportType.Unsupported : support.BoundModules.Contains(id) ? ModSupportType.Synced :
                    support.ConnectedMods.Any(c => c.ModClass == mod.Entry) ? ModSupportType.Supported : ModSupportType.Unknown;
                active.Add(new Package("Mod", assembly.Name, id.ToString("N"), mod.Name,
                    assembly.Version?.ToString() ?? "", status, clientSide: mod.ClientSide));
            }
            try
            {
                foreach (var package in PlaysetInventory.ActivePackages())
                    active.Add(new Package("Content", package.Name, package.Digest, package.Name, "", ModSupportType.Unknown));
            }
            catch (Exception ex)
            {
                // A failed asset read must not break menu navigation. Connection
                // validation independently refuses an incomplete inventory.
                Log.Warn("[ModSync] Cannot list active content: " + ex.Message);
            }
            return Describe(active);
        }
    }
}
