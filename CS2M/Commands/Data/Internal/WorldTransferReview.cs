using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    public enum ReviewResult : byte { Query, Unknown, Applied, Missing, Rejected }

    // No original payload crosses the wire when checking a decision.
    public sealed class ActionReviewCommand : CommandBase
    {
        public int Author { get; set; }
        public uint Sequence { get; set; }
        public ReviewResult Result { get; set; }
        public long Revision { get; set; }
    }
}
