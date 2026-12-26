using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    public class PlayerLeftCommand : CommandBase
    {
        public int PlayerId { get; set; }
        public string Username { get; set; }
        public string Reason { get; set; }
    }
}
