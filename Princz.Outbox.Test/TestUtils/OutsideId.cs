using System.Text;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>Stored messages with an outside message id, as the store reads them.</summary>
internal static class OutsideId
{
    internal static OutboxStoredMessage WithOutsideId(this OutboxStoredMessage message, Guid messageId) =>
        message.WithMetadata(OutboxMetadata.Format(messageId));

    internal static OutboxStoredMessage WithMetadata(this OutboxStoredMessage message, string metadata) =>
        message with { Metadata = Encoding.UTF8.GetBytes(metadata) };
}
