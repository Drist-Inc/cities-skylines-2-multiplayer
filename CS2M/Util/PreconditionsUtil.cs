using System;
using System.Collections.Generic;
using System.Linq;
using CS2M.Commands.Data.Internal;
using CS2M.Mods;

namespace CS2M.Util
{
    public static class PreconditionsUtil
    {
        public static Result CheckPreconditions(PreconditionsCheckCommand remote)
        {
            var result = new Result();

            // Check to see if the game versions match
            if (!VersionUtil.GetGameVersion().Equals(remote.GameVersion))
            {
                Log.Debug(
                    $"[Preconditions Check] Game versions don't match Local: {VersionUtil.GetGameVersion()} Remote: {remote.GameVersion}");
                result.Errors |= Errors.GAME_VERSION_MISMATCH;
            }

            // Check to see if the mod version matches
            if (!VersionUtil.GetModVersion().Equals(remote.ModVersion))
            {
                Log.Debug(
                    $"[Preconditions Check] Mod versions don't match Local: {VersionUtil.GetModVersion()} Remote: {remote.ModVersion}");
                result.Errors |= Errors.MOD_VERSION_MISMATCH;
            }

            // Check both clients have the same DLCs enabled
            List<int> localDlcs = DlcCompat.RequiredDLCsForSync;
            if (remote.DlcIds == null || !new HashSet<int>(localDlcs).SetEquals(remote.DlcIds))
            {
                Log.Debug("[Preconditions Check] DLCs don't match.");
                result.Errors |= Errors.DLCS_MISMATCH;
            }

            CheckMods(result, ModSupport.Instance.RequiredModsForSync, ReadInventory(), remote);
            return result;
        }

        internal static List<string> ReadInventory()
        {
            try { return ModInventory.RequiredLoadedMods(); }
            catch (Exception ex)
            {
                Log.Warn("[Preconditions] Could not read the active mod list: " + ex.Message);
                return null;
            }
        }

        internal static void CheckMods(Result result, List<string> integrations, List<string> required,
            PreconditionsCheckCommand remote)
        {
            // Integrations affect the wire schema and must match in both directions.
            // Other code mods are required only when the host uses them.
            if (required == null || remote.LoadedMods == null || remote.Mods == null ||
                remote.LoadedMods.Any(string.IsNullOrWhiteSpace) || remote.Mods.Any(string.IsNullOrWhiteSpace))
            {
                result.Errors |= Errors.MOD_LIST_UNAVAILABLE;
                return;
            }
            result.MissingMods = required.Except(remote.LoadedMods, StringComparer.Ordinal).ToList();
            if (result.MissingMods.Count != 0 ||
                !new HashSet<string>(integrations, StringComparer.Ordinal).SetEquals(remote.Mods))
                result.Errors |= Errors.MODS_MISMATCH;
        }

        public class Result
        {
            public Errors Errors { get; set; } = Errors.NONE;
            public List<string> MissingMods { get; set; } = new();
        }

        [Flags]
        public enum Errors
        {
            NONE = 0,
            GAME_VERSION_MISMATCH = 1,
            MOD_VERSION_MISMATCH = 2,
            USERNAME_NOT_AVAILABLE = 4,
            PASSWORD_INCORRECT = 8,
            DLCS_MISMATCH = 16,
            MODS_MISMATCH = 32,
            MOD_LIST_UNAVAILABLE = 64,
        }
    }
}
