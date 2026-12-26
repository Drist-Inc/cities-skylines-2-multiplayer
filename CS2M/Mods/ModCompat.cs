using System.Collections.Generic;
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
    }

    public readonly struct ModSupportStatus : IJsonWritable
    {
        public ModSupportStatus(string name, ModSupportType type, bool clientSide)
        {
            Name = name;
            DlcId = DlcId.Invalid;
            Type = type;
            ClientSide = clientSide;
        }

        public ModSupportStatus(string name, DlcId dlcId, ModSupportType type, bool clientSide)
        {
            Name = name;
            DlcId = dlcId;
            Type = type;
            ClientSide = clientSide;
        }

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
            writer.TypeEnd();
        }
    }

    public static class ModCompat
    {
        private static readonly string[] ClientSideMods = { "I18NEverywhere.I18NEverywhere" };
        private static readonly string[] IgnoredMods = { };

        private static readonly string[] KnownToWork = { };
        private static readonly string[] UnsupportedMods = { };

        internal static bool IsIgnored(string entry) => IgnoredMods.Contains(entry);
        internal static bool IsClientSide(string entry) => ClientSideMods.Contains(entry);

        public static IEnumerable<ModSupportStatus> GetModSupport()
        {
            foreach (var mod in ModInventory.Visible(ModInventory.Entries()))
            {
                string entry = mod.Entry.FullName;
                var support = KnownToWork.Contains(entry) ? ModSupportType.KnownWorking :
                    ModSupport.Instance.ConnectedMods.Any(connection => connection.ModClass == mod.Entry)
                        ? ModSupportType.Supported :
                    UnsupportedMods.Contains(entry) ? ModSupportType.Unsupported : ModSupportType.Unknown;
                yield return new ModSupportStatus(mod.Name, support, mod.ClientSide);
            }
        }
    }
}
