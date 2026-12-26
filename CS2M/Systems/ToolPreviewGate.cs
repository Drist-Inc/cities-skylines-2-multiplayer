using CS2M.Commands.Data.Tools;

namespace CS2M.Systems
{
    internal enum PreviewStep { Clear, Spawn, Wait, Apply, Blocked, Missing, Error, Stale }

    // One head of the FIFO owns the tool. A delayed Temp can be observed again,
    // but neither the definitions nor the apply pass may be issued a second time.
    internal sealed class ToolPreviewGate
    {
        internal const int MaxFrames = 3;
        private ToolActionCommand _owner;
        private int _session;
        private int _started;
        private PreviewStep _step;

        internal void Reset() => _owner = null;

        internal bool Owns(ToolActionCommand cmd, int session) =>
            cmd != null && ReferenceEquals(_owner, cmd) && session == _session;

        internal PreviewStep Prepare(ToolActionCommand cmd, int session, int frame, bool occupied)
        {
            if (cmd == null) return PreviewStep.Stale;
            if (Owns(cmd, session))
            {
                if (_step != PreviewStep.Clear) return PreviewStep.Stale;
                if (frame == _started) return PreviewStep.Wait;
                if (occupied) return WaitOrExpire(frame, PreviewStep.Blocked);
            }

            _owner = cmd;
            _session = session;
            _started = frame;
            return _step = occupied ? PreviewStep.Clear : PreviewStep.Spawn;
        }

        internal PreviewStep Result(ToolActionCommand cmd, int session, int frame, bool ready, bool error)
        {
            if (!Owns(cmd, session) || _step != PreviewStep.Spawn) return PreviewStep.Stale;
            if (error) return _step = PreviewStep.Error;
            if (!ready || frame == _started) return WaitOrExpire(frame, PreviewStep.Missing);
            return _step = PreviewStep.Apply;
        }

        private PreviewStep WaitOrExpire(int frame, PreviewStep expired)
        {
            if (unchecked((uint)(frame - _started)) < MaxFrames) return PreviewStep.Wait;
            return _step = expired;
        }
    }
}
