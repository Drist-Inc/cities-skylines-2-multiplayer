using System.Collections.Generic;
using CS2M.API.Commands;

namespace CS2M.Commands.Data.Tools
{
    /// <summary>
    ///     Sent by the authoritative server to bind newly created client entities to canonical NetIds.
    /// </summary>
    public class EntityNetIdBindCommand : CommandBase
    {
        public uint ActionSeq { get; set; }
        public long Revision { get; set; }
        public List<EntityNetIdBinding> Bindings { get; set; } = new();
    }
}
