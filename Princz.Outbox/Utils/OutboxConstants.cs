namespace Princz.Outbox.Utils
{
    public static class OutboxConstants
    {
        public static readonly string OutboxMessageIdName = "OutboxMessageId";
        [Obsolete("Not used by the library. Removed in 2.0.")]
        public static readonly string OutboxMessageTypeName = "OutboxMessageType";
    }
}
