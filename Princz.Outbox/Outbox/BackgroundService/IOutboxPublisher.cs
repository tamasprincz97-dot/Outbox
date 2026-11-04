using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>Publishes a leased message and completes only when the transport has accepted the send.</summary>
public interface IOutboxPublisher
{
    ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default);

    /// <summary>Retries without sibling publishes when a coordinator shares this publisher across batches.</summary>
    ValueTask PublishIsolatedAsync(OutboxLeasedMessage message, CancellationToken ct = default) => PublishAsync(message, ct);
}

/// <summary>
/// Thrown by a publisher when the broker cannot be reached, as opposed to rejecting this message.
/// Unless another message in the batch succeeded, the dispatcher then pauses without spending retries.
/// </summary>
public sealed class OutboxPublisherUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    /// <summary>The failure cannot belong to any message, so it spends no retry even if another message in the batch succeeded.</summary>
    public bool IndependentOfMessage { get; init; }
}

/// <summary>
/// Thrown by a publisher when a channel shared with other messages failed, so this message may not be at fault.
/// The dispatcher republishes it alone, where the same failure counts against the message. It may be a duplicate.
/// </summary>
public sealed class OutboxPublishInterruptedException(string message, Exception? innerException = null)
    : Exception(message, innerException);

internal sealed class OutboxPublishDeferredException(OperationCanceledException inner) : OperationCanceledException(
    "Publication did not start before the dispatch deadline.", inner, inner.CancellationToken);

