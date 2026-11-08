using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>Publishes a stored message and completes only when the transport has accepted the send.</summary>
public interface IOutboxPublisher
{
    ValueTask PublishAsync(OutboxStoredMessage message, CancellationToken ct = default);

    /// <summary>Retries without sibling publishes when a coordinator shares this publisher across batches.</summary>
    [Obsolete("The dispatcher no longer calls this; a message republished alone goes through PublishAsync. Removed in 2.0.")]
    ValueTask PublishIsolatedAsync(OutboxStoredMessage message, CancellationToken ct = default) => PublishAsync(message, ct);
}

