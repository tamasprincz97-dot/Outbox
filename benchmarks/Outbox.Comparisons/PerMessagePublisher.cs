using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Storage;

namespace Outbox.Comparisons;

/// <summary>
/// The control for the batch publish path: the same publisher without <see cref="IOutboxBatchPublisher"/>, so the dispatcher
/// publishes message by message through its own in-flight window.
/// </summary>
internal sealed class PerMessagePublisher(IOutboxPublisher inner) : IOutboxPublisher
{
    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => inner.PublishAsync(message, ct);
    public ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default) => inner.PublishAloneAsync(message, ct);
}
