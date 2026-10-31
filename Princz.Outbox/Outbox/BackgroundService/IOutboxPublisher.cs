using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>Publishes a leased message and completes only when the transport has accepted the send.</summary>
public interface IOutboxPublisher
{
    ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default);
}
