using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>Publishes a leased message and completes only when the transport has accepted the send.</summary>
public interface IOutboxPublisher
{
    ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default);
}

/// <summary>
/// Thrown by a publisher when the broker cannot be reached, as opposed to rejecting this message.
/// Unless another message in the batch succeeded, the dispatcher then pauses without spending retries.
/// </summary>
public sealed class OutboxPublisherUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);
