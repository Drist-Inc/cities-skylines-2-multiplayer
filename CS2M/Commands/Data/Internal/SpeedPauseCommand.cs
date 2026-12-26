using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    public class SpeedPauseCommand : CommandBase
    {
        public float SelectedSpeed { get; set; }
        public uint FrameIndex { get; set; }
        public bool IsJoinBarrier { get; set; }
    }
}
