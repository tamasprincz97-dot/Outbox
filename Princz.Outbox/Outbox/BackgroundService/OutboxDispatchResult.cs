namespace Princz.Outbox;

/// <summary>What one batch achieved. Acknowledged, Retried and Released are durable because their commit succeeded.</summary>
/// <remarks>
/// A result exists only after the save committed, so every published message is in <see cref="Acknowledged"/>.
/// <see cref="Retried"/> includes the deferred rows (<c>outbox.messages_deferred</c>), so a batch of
/// them counts as progress. <see cref="Released"/> leaves out rows released because no type is registered for their type
/// id (the <c>outbox.unknown_type</c> counter shows those), since another read would only bring them straight back.
/// </remarks>
public readonly record struct OutboxDispatchResult(
    int Acquired, int Acknowledged, int Retried, int Released = 0, bool PublisherUnavailable = false)
{
    /// <summary>The read took fewer rows than asked for because of their size (<see cref="IOutboxCutRead"/>), so it counts as full.</summary>
    // Before PutOff: beside the other bool it does not make the struct larger.
    internal bool CutShort { get; init; }

    /// <summary>The part of <see cref="Retried"/> that was put off because its destination is paused
    /// (<see cref="OutboxOptions.DestinationTimeout"/>). These rows say nothing about the broker and are not counted as deferred.</summary>
    public int PutOff { get; init; }
}
