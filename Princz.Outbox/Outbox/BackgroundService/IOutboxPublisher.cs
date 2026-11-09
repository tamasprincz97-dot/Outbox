using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>Publishes a stored message and completes only when the transport has accepted the send.</summary>
/// <remarks>
/// A publisher whose messages share a transport resource, so one message can fail others, reports those others with
/// <see cref="OutboxPublishInterruptedException"/>. The dispatcher republishes each of them through
/// <see cref="PublishAloneAsync"/> and charges a retry when that fails too.
/// </remarks>
public interface IOutboxPublisher
{
    ValueTask PublishAsync(OutboxStoredMessage message, CancellationToken ct = default);

    /// <summary>
    /// Republishes a message that another message interrupted. A failure here is charged to this message, so no other send
    /// of this publisher, from any batch, may be able to cause it: hold the others back until this one finishes.
    /// A message held back until the deadline and never sent should throw <see cref="OutboxPublishNotSentException"/>.
    /// </summary>
    /// <remarks>
    /// The default only calls <see cref="PublishAsync"/>. That suits a publisher that never throws
    /// <see cref="OutboxPublishInterruptedException"/>; one that does should override this, or a concurrent batch can
    /// interrupt the retry and spend this message's retries.
    /// </remarks>
    ValueTask PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default) => PublishAsync(message, ct);
}
