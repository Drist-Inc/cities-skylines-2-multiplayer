using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    /// <summary>
    ///     Periodic authoritative simulation heartbeat broadcast from server to clients.
    /// </summary>
    public class SimulationTickCommand : CommandBase
    {
        public uint ServerFrameIndex { get; set; }
        public float SelectedSpeed { get; set; }
        public int PlayerMoney { get; set; }
        public bool HasMoney { get; set; }
        public bool UnlimitedMoney { get; set; }
        public bool HasLoan { get; set; }
        public int LoanAmount { get; set; }
        public uint LoanLastModified { get; set; }
        public bool HasClimate { get; set; }
        public float Temperature { get; set; }
        public float Precipitation { get; set; }
        public float Cloudiness { get; set; }
    }
}
