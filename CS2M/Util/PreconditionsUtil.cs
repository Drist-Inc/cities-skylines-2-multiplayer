using System;
using System.Collections.Generic;
using System.Linq;
using CS2M.Commands.Data.Internal;
using CS2M.Mods;

namespace CS2M.Util
{
    public static class PreconditionsUtil
    {
        public static Result CheckPreconditions(PreconditionsCheckCommand remote, bool allowDifferentModVersions = false)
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

            CheckMods(result, ModSupport.Instance.RequiredModsForSync, ReadInventory(), remote, allowDifferentModVersions);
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

        internal static bool IsUnavailable(string capability) =>
            capability?.StartsWith(ModSupport.UnavailablePrefix, StringComparison.Ordinal) == true;

        internal static void CheckMods(Result result, List<string> integrations, List<string> required,
            PreconditionsCheckCommand remote, bool allowDifferentModVersions = false)
        {
            // Equal capability sets may mean that the same hook failed on both PCs.
            // Only return a flag for client failures. The client has its own names.
            bool unavailable = integrations.Any(IsUnavailable) || remote.Mods?.Any(IsUnavailable) == true;
            if (unavailable) result.Errors |= Errors.SYNC_UNAVAILABLE;

            // Integrations affect the wire schema and must match in both directions.
            // Host code builds and active content must be present on the client.
            if (required == null || remote.LoadedMods == null || remote.Mods == null ||
                remote.LoadedMods.Any(string.IsNullOrWhiteSpace) || remote.Mods.Any(string.IsNullOrWhiteSpace))
            {
                result.Errors |= Errors.MOD_LIST_UNAVAILABLE;
                return;
            }
            var missing = required.Except(remote.LoadedMods, StringComparer.Ordinal).ToList();
            if (allowDifferentModVersions && missing.Count > 0)
            {
                // One client package must never satisfy two different required builds.
                var host = required.Distinct(StringComparer.Ordinal).ToLookup(ModInventory.BuildIdentity, StringComparer.Ordinal);
                var client = remote.LoadedMods.Distinct(StringComparer.Ordinal).ToLookup(ModInventory.BuildIdentity, StringComparer.Ordinal);
                foreach (string key in missing)
                {
                    var identity = ModInventory.BuildIdentity(key);
                    if (identity != null && host[identity].Count() == 1 && client[identity].Count() == 1)
                        result.DifferentVersions.Add(ModInventory.DisplayName(key));
                    else
                        result.MissingMods.Add(ModInventory.DisplayName(key));
                }
            }
            else result.MissingMods = missing.Select(ModInventory.DisplayName).ToList();
            if (result.MissingMods.Count != 0 ||
                !unavailable && !new HashSet<string>(integrations, StringComparer.Ordinal).SetEquals(remote.Mods))
                result.Errors |= Errors.MODS_MISMATCH;
        }

        public class Result
        {
            public Errors Errors { get; set; } = Errors.NONE;
            public List<string> MissingMods { get; set; } = new();
            internal List<string> DifferentVersions { get; } = new();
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
            SYNC_UNAVAILABLE = 128,
        }
    }
}
