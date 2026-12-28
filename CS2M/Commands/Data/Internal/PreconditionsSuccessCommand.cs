using System.Collections.Generic;
using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    public class PreconditionsSuccessCommand : CommandBase
    {
        public int AssignedPlayerId { get; set; }
        public string CitySession { get; set; }
        public string ServerUsername { get; set; }
        public List<int> JoinedPlayerIds { get; set; } = new();
        public List<string> JoinedPlayerNames { get; set; } = new();
    }
}
