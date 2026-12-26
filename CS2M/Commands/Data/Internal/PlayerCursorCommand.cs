using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    public class PlayerCursorCommand : CommandBase
    {
        public string Username { get; set; }
        public string ToolName { get; set; }
        public float PosX { get; set; }
        public float PosY { get; set; }
        public float PosZ { get; set; }
    }
}
