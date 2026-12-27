using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Game.Modding;
using Game.Settings;
using Game.UI.Widgets;
using System.Collections.Generic;

namespace CS2M.Settings
{

    [FileLocation(Mod.Name)]
    [SettingsUITabOrder(Section)]
    [SettingsUIGroupOrder(GeneralSettings)]
    [SettingsUIShowGroupName(GeneralSettings)]
    public class ModSettings : ModSetting
    {
        private const string Section = "CS2M";
        private const string GeneralSettings = "GeneralSettings";

        [SettingsUISection(Section, GeneralSettings)]
        [SettingsUIDropdown(typeof(ModSettings), nameof(GetLoggingLevels))]
        [SettingsUISetter(typeof(ModSettings), nameof(OnSetLoggingLevel))]
        public int LoggingLevel { get; set; }

        // Edited in the multiplayer menu, persisted with the rest of the mod settings.
        [SettingsUIHidden]
        public int OwnMarkerColor { get; set; }

        [SettingsUIHidden]
        public int OwnMarkerSize { get; set; }

        [SettingsUIHidden]
        public int OtherMarkerColor { get; set; }

        [SettingsUIHidden]
        public int OtherMarkerSize { get; set; }

        [SettingsUIHidden]
        public bool MarkerSound { get; set; }

        [SettingsUIHidden]
        public bool ShowMarkerArrows { get; set; }

        [SettingsUIHidden]
        public string CursorLabel { get; set; }

        [SettingsUIHidden]
        public bool ShowCursorLabels { get; set; }

        [SettingsUIHidden]
        public int CursorLabelSize { get; set; }

        [SettingsUIHidden]
        public int CursorLabelColor { get; set; }

        public ModSettings(IMod mod) : base(mod)
        {
            SetDefaults();
        }

        public sealed override void SetDefaults()
        {
            LoggingLevel = Level.Info.severity;
            ResetMarkers();
        }

        internal void ResetMarkers()
        {
            OwnMarkerColor = OtherMarkerColor = 0;
            OwnMarkerSize = OtherMarkerSize = 100;
            MarkerSound = false;
            ShowMarkerArrows = true;
            CursorLabel = string.Empty;
            ShowCursorLabels = true;
            CursorLabelSize = 100;
            CursorLabelColor = 0;
        }

        public static DropdownItem<int>[] GetLoggingLevels()
        {
            List<DropdownItem<int>> list = new List<DropdownItem<int>>();
            foreach (Level level in new[] { Level.Error, Level.Warn, Level.Info, Level.Debug, Level.Trace })
            {
                DropdownItem<int> dropdownItem = new DropdownItem<int>
                {
                    value = level.severity,
                    displayName = level.ToString()
                };
                list.Add(dropdownItem);
            }

            return list.ToArray();
        }

        public void OnSetLoggingLevel(int level)
        {
            Log.SetLoggingLevel(Level.GetLevel(level));
        }
    }
}
