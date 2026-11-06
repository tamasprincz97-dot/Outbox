namespace Princz.Outbox.Outbox.BackgroundService;

internal sealed class OutboxPublishDeferredException(OperationCanceledException inner) : OperationCanceledException(
    "Publication did not start before the dispatch deadline.", inner, inner.CancellationToken);
