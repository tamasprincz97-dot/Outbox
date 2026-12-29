namespace Princz.Outbox;

/// <summary>
/// Publishes one message that belongs to no business data. Each call opens a connection of its own and commits its own
/// transaction, so it returns only when the message is stored. <c>AddStandaloneOutbox</c> registers it and names its database.
/// </summary>
/// <remarks>
/// <para>Not for a message about business data: a message published here stays when the business transaction rolls back. Not for
/// an inbox handler: publish through its session, so that the message and the marker commit together. The library cannot notice
/// an open EF Core or Npgsql transaction of the caller. Nor for a job that can run twice, which needs a row of its own for each
/// run.</para>
/// <para>What an outcome means. Returns: committed. <see cref="OutboxCommitUnknownException"/>: the message may be stored, or may
/// still be. Its <see cref="OutboxCommitUnknownException.EventIds"/> holds the event id, also one that the library made: repeat
/// the call with it. Any other error, a cancellation included: this call stored nothing. An earlier call with an unknown outcome
/// stays unknown. The call repeats nothing by itself, except once after a serialization failure (40001).</para>
/// <para>An application may replace this service in its tests.</para>
/// </remarks>
public interface IStandaloneOutbox
{
    /// <summary>
    /// Stores <paramref name="message"/> in a transaction of its own and wakes the dispatcher. An ordinary message gets a new
    /// event id, so a second call sends a second message. A message with <see cref="IOutboxEvent"/> behaves as if its id had been
    /// passed.
    /// </summary>
    /// <param name="message">The message. Its runtime type must be registered; it needs no interface of this library. The content,
    /// the trace (<c>Activity.Current</c>) and the correlation id (<see cref="IOutboxCorrelated"/>) are read at the call.</param>
    /// <param name="ct">Cancels the call. A cancellation after the insert was sent leaves the outcome unknown.</param>
    /// <returns>The event id, and whether this call stored the message.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
    /// <exception cref="ArgumentException">The id of the message is unset or out of range.</exception>
    /// <exception cref="InvalidOperationException">The type is not registered, or the call runs inside a <c>TransactionScope</c>;
    /// both are thrown before there is a task. Or, through the task, the event id is stored with another message.</exception>
    /// <exception cref="OutboxCommitUnknownException">The outcome is unknown.</exception>
    Task<OutboxPublishReceipt> PublishInNewTransactionAsync<T>(T message, CancellationToken ct = default) where T : notnull;

    /// <summary>
    /// Stores <paramref name="message"/> under <paramref name="eventId"/>, for a caller that repeats the call after a lost answer.
    /// Make the id with <see cref="OutboxMessageIds.New()"/> once, just before the first attempt, never from a planned time.
    /// </summary>
    /// <remarks>
    /// <para>While the first message with this id is stored, a second call compares its type, its format, its content before
    /// compression and its outside message id. The same message gives <see cref="OutboxStoreResult.AlreadyStored"/>, another one an error that says what
    /// differs. The trace and the correlation id are not compared. After the first message was deleted, by the dispatcher or by
    /// the cleanup, the call stores the message again under the same id, and only the inbox of a consumer still drops the copy.</para>
    /// <para>The message must serialize to the same bytes at every attempt. A value that is computed while it is serialized (a time, a
    /// random number), a <c>HashSet</c> that was built again, and other options or another version of the serializer can change them.
    /// The call then fails as for another message. Do not answer that error with a new id: it would store a second message.</para>
    /// </remarks>
    /// <param name="message">The message. A message with <see cref="IOutboxEvent"/> must carry the same id.</param>
    /// <param name="eventId">The event id: time-ordered and not empty.</param>
    /// <param name="ct">Cancels the call. A cancellation after the insert was sent leaves the outcome unknown.</param>
    /// <returns>The event id, and whether this call or an earlier one stored the message.</returns>
    /// <exception cref="ArgumentException"><paramref name="eventId"/> is empty, out of range, or differs from the id of the
    /// message.</exception>
    /// <exception cref="InvalidOperationException">As for the call without an id.</exception>
    /// <exception cref="OutboxCommitUnknownException">The outcome is unknown.</exception>
    Task<OutboxPublishReceipt> PublishInNewTransactionAsync<T>(T message, Guid eventId, CancellationToken ct = default) where T : notnull;

    /// <summary>
    /// Stores <paramref name="message"/> with <paramref name="options"/>: the event id, and the outside message id that goes on the
    /// wire. With an event id it behaves as <see cref="PublishInNewTransactionAsync{T}(T, Guid, CancellationToken)"/>, and the
    /// comparison also covers the message id; without one it always stores a new message. Write the name of the argument,
    /// <c>options: new() { ... }</c>, because a bare <c>new()</c> does not tell which overload is meant.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="options">The event id for a repeated call, and the message id that consumers see.</param>
    /// <param name="ct">Cancels the call. A cancellation after the insert was sent leaves the outcome unknown.</param>
    /// <returns>The event id, never the message id, and whether this call or an earlier one stored the message.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">The event id is empty, out of range, or differs from the id of the message; the message id
    /// is empty, or the message is an <see cref="IOutboxEvent"/>, whose own id goes on the wire.</exception>
    /// <exception cref="InvalidOperationException">As for the call without an id.</exception>
    /// <exception cref="OutboxCommitUnknownException">The outcome is unknown.</exception>
    Task<OutboxPublishReceipt> PublishInNewTransactionAsync<T>(T message, OutboxPublishOptions options, CancellationToken ct = default) where T : notnull;
}

/// <summary>What a call of <see cref="IStandaloneOutbox"/> did. Its transaction has committed.</summary>
/// <param name="EventId">The event id of the message.</param>
/// <param name="Result">Whether this call or an earlier one stored it.</param>
public readonly record struct OutboxPublishReceipt(Guid EventId, OutboxStoreResult Result);

/// <summary>Which call stored the message. Both values are a success.</summary>
#pragma warning disable CA1008 // A default receipt must not read as a success.
public enum OutboxStoreResult
#pragma warning restore CA1008
{
    /// <summary>This call stored the message.</summary>
    Stored = 1,
    /// <summary>An earlier call stored the same message under this event id; the two were compared.</summary>
    AlreadyStored = 2,
}
