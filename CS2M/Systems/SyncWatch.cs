using System.Diagnostics;
using CS2M.Commands.Data.Tools;

namespace CS2M.Systems
{
    // Measure time inside the mod separately from the wait for the next game phase.
    // Capture only numeric context for slow samples. No per-frame log or allocations.
    internal readonly struct SyncWatch
    {
        private readonly long _start;
        private readonly int _frame;

        private SyncWatch(int frame)
        {
            _start = Stopwatch.GetTimestamp();
            _frame = frame;
        }

        internal static SyncWatch Start() => new(UnityEngine.Time.frameCount);

        internal void Report(string phase, ToolActionCommand cmd, int thresholdMs = 12)
        {
            if (_start == 0) return;
            double ms = (Stopwatch.GetTimestamp() - _start) * 1000d / Stopwatch.Frequency;
            if (ms < thresholdMs) return;
            Log.Info($"[SyncPerf] {phase} seq={cmd.ActionSeq} revision={cmd.Revision} " +
                     $"definitions={cmd.Definitions?.Count} elapsed={ms:F1}ms frames={UnityEngine.Time.frameCount - _frame}");
        }
    }
}
