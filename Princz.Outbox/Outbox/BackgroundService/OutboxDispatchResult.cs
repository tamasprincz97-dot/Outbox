namespace Princz.Outbox;

/// <summary>What one batch achieved. Acknowledged, Retried and Released are durable because their commit succeeded.</summary>
/// <remarks>
/// A result exists only after the save committed, so every published message is in <see cref="Acknowledged"/>.
/// <see cref="Retried"/> includes the deferred rows (<c>outbox.messages_deferred</c>), so a batch of
/// them counts as progress. <see cref="Released"/> leaves out rows released because no type is registered for their type
/// id (the <c>outbox.unknown_type</c> counter shows those), since another read would only bring them straight back.
/// </remarks>
public readonly record struct OutboxDispatchResult(
    int Acquired, int Acknowledged, int Retried, int Released = 0, bool PublisherUnavailable = false);
