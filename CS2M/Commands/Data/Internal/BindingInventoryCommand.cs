using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    public sealed class BindingInventoryCommand : CommandBase
    {
        public const int MaxBytes = 8192;

        // A null mask requests a page. FromId zero requests the newest page.
        // In replies bit zero is FromId itself, and NextId walks toward older IDs.
        public ulong FromId { get; set; }
        public byte[] Presence { get; set; }
        public ulong NextId { get; set; }
        public long Revision { get; set; }
    }
}
