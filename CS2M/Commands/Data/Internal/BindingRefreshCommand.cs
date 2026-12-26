using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;

namespace CS2M.Commands.Data.Internal
{
    /// <summary>
    ///     Clients request current keys by ID. The host replies with the surviving bindings.
    ///     Exactly one of the two collections is present in each message.
    /// </summary>
    public sealed class BindingRefreshCommand : CommandBase
    {
        public const int MaxIds = 256;
        public ulong[] Ids { get; set; }
        public List<EntityNetIdBinding> Bindings { get; set; }
    }
}
