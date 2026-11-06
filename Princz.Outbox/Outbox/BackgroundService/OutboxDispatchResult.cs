namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>What one batch achieved. Acknowledged, Retried and Released are durable because their commit succeeded.</summary>
public readonly record struct OutboxDispatchResult(
    int Acquired, int Published, int Acknowledged, int Retried, int Released = 0, bool PublisherUnavailable = false);
