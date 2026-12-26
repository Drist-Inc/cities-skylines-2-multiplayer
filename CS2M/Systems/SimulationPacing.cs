using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Networking;
using Game.UI.InGame;
using HarmonyLib;

namespace CS2M.Systems
{
    internal static class SimulationPacing
    {
        internal const int MaxLead = 12;
        // A join pause is owned by the host, including the frame between
        // ClientLevelLoaded and the next simulation update.
        internal static bool AllowClientSpeed(bool transferring, bool joinPaused, bool requestedBarrier) =>
            !transferring && !joinPaused && !requestedBarrier;
        private const uint Heartbeat = 4;
        internal static bool Due(uint current, uint previous, float speed) =>
            unchecked(current - previous) >= Heartbeat || speed == 0f && current != previous;
    }

    // Focus is local to this window. Temporarily suppress only the focus-driven
    // auto-pause. User pause, game barriers and loading still work as usual.
    [HarmonyPatch(typeof(TimeUISystem), "OnUpdate")]
    internal static class MultiplayerFocusPatch
    {
        private static void Prefix(ref bool ___m_HasFocus, out bool __state)
        {
            __state = !___m_HasFocus && Command.IsMultiplayerActive &&
                NetworkInterface.Instance.LocalPlayer.PlayerStatus == PlayerStatus.PLAYING &&
                NetworkInterface.Instance.PlayerListJoined.Count > 1;
            if (__state) ___m_HasFocus = true;
        }

        private static void Postfix(ref bool ___m_HasFocus, bool __state)
        {
            if (__state) ___m_HasFocus = false;
        }
    }
}
