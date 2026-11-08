namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>What one batch achieved. Acknowledged, Retried and Released are durable because their commit succeeded.</summary>
/// <remarks>A result exists only after the save committed, so every published message is in <see cref="Acknowledged"/>.</remarks>
public readonly record struct OutboxDispatchResult(
    int Acquired, int Acknowledged, int Retried, int Released = 0, bool PublisherUnavailable = false);
