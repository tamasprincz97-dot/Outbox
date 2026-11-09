namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// Signals that this process has no type registered for a row's type id, usually because a newer version wrote it during a
/// rolling deploy. The dispatcher releases the row without spending a retry, counts it in <c>outbox.unknown_type</c>
/// and logs each type id once.
/// </summary>
public sealed class OutboxUnknownMessageTypeException(int typeId)
    : Exception($"No message type is registered for type id {typeId}.")
{
    public int TypeId { get; } = typeId;
}
