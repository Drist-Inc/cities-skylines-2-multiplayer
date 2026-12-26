namespace CS2M.API.Commands
{
    /// <summary>
    ///     Logical transport channels to prevent large world transfers or high-frequency cursor
    ///     updates from blocking ordered gameplay commands.
    /// </summary>
    public enum DeliveryChannel : byte
    {
        /// <summary>
        ///     Reliable ordered gameplay mutations, transactions, chat, and session events.
        /// </summary>
        Gameplay = 0,

        /// <summary>
        ///     Reliable ordered chunked world save transfer.
        /// </summary>
        WorldTransfer = 1,

        /// <summary>
        ///     Sequenced (latest-wins) ephemeral state such as remote cursors and tool previews.
        /// </summary>
        Transient = 2,
    }
}
