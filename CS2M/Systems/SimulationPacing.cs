using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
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
        // A paused city can still spend money, e.g. buying a tile. Also retry
        // the final sample if the transient channel lost it.
        internal static bool Due(uint current, uint previous, float speed, long elapsedMs = 0) =>
            unchecked(current - previous) >= Heartbeat ||
            speed == 0f && (current != previous || elapsedMs >= 1000);

        internal static bool ValidSpeed(float speed) => speed >= 0f && !float.IsInfinity(speed);
    }

    // Speed changes are ordered on the reliable channel. A delayed transient
    // sample, even one from the same paused frame, cannot undo a later click.
    internal struct ClientSimulationClock
    {
        private uint? _frame;
        private bool _joinSpeedApplied;
        internal float Speed { get; private set; }

        internal void ConfirmSpeed(SpeedPauseCommand command)
        {
            Speed = command.SelectedSpeed;
            Advance(command.FrameIndex);
        }

        // The game ignores speed writes during load and applies the local
        // pause preference just before its first normal PreSimulation.
        internal bool RestoreJoinSpeed(float current, bool loading)
        {
            if (_joinSpeedApplied) return false;
            _joinSpeedApplied = !loading;
            return current != Speed;
        }

        internal bool Advance(uint frame)
        {
            if (_frame.HasValue && unchecked((int)(frame - _frame.Value)) < 0) return false;
            _frame = frame;
            return true;
        }

        internal bool ShouldWait(uint localFrame, bool waiting)
        {
            if (!_frame.HasValue || Speed <= 0f) return false;
            int lead = unchecked((int)(localFrame - _frame.Value));
            return lead > (waiting ? SimulationPacing.MaxLead / 2 : SimulationPacing.MaxLead);
        }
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
