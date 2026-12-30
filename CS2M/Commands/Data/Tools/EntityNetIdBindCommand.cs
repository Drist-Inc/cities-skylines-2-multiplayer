using System.Collections.Generic;
using CS2M.API.Commands;

namespace CS2M.Commands.Data.Tools
{
    public enum ConstructionResult : byte
    {
        Applied,
        Rejected,
        AlreadyRemoved
    }

    /// <summary>
    ///     Sent by the authoritative server to bind newly created client entities to canonical NetIds.
    /// </summary>
    public class EntityNetIdBindCommand : CommandBase
    {
        public uint ActionSeq { get; set; }
        public long Revision { get; set; }
        public ConstructionResult Result { get; set; }
        public string Reason { get; set; }
        public Systems.EcsOutcome Outcome { get; set; }
        public List<EntityNetIdBinding> Bindings { get; set; } = new();
    }
}
