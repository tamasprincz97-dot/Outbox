using CommunityToolkit.Diagnostics;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Inserts events in one Npgsql transaction or in the transaction of an inbox session. Get it from
/// <c>outbox.For(connection, transaction)</c> or <c>outbox.For(session)</c>. Nothing is committed here: commit with
/// <c>outbox.CommitAsync</c>, or let the inbox commit. An empty handle (<c>default</c>) refuses every call.
/// </summary>
/// <remarks>
/// <para>A message may be of any registered type; it needs no interface of this library. Its runtime type decides about the
/// type id and the serializer. The content, the trace (<c>Activity.Current</c>) and the correlation id
/// (<see cref="IOutboxCorrelated"/>) are read at the call.</para>
/// <para>A mistake that the call notices is thrown by the call itself, before there is a task, so it is seen also when the
/// <c>await</c> is forgotten. Cancellation and database errors arrive through the task. A failed insert, and a cancellation or
/// timeout while it runs, leave the transaction aborted: roll it back. The first insert on a physical connection prepares the
/// statement there, one more round trip. Await each result once.</para>
/// </remarks>
public readonly struct TransactionOutbox
{
    private readonly NpgsqlOutboxWriter? _writer;
    private readonly NpgsqlConnection? _connection;
    private readonly NpgsqlTransaction? _transaction;
    private readonly NpgsqlInboxRepository.ProcessingSession? _session;

    internal TransactionOutbox(NpgsqlOutboxWriter writer, NpgsqlConnection connection, NpgsqlTransaction transaction,
        NpgsqlInboxRepository.ProcessingSession? session) =>
        (_writer, _connection, _transaction, _session) = (writer, connection, transaction, session);

    /// <summary>
    /// Inserts <paramref name="message"/> and returns its event id: the id the event has if the transaction commits. A message
    /// with <see cref="IOutboxEvent"/> keeps its own id; another message gets a new one.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
    /// <exception cref="ArgumentException">The transaction is not the active one of its connection, or the id of the message is
    /// unset or out of range.</exception>
    /// <exception cref="InvalidOperationException">The handle is empty, the transaction has ended, or the type is not registered,
    /// for example a list: several messages go to <see cref="InsertManyAsync"/>.</exception>
    public ValueTask<Guid> InsertAsync<T>(T message, CancellationToken ct = default) where T : notnull =>
        Writer.InsertOneAsync(_connection!, _transaction!, _session, message, null, null, ct);

    /// <summary>
    /// Inserts <paramref name="message"/> under <paramref name="eventId"/>, for a caller that made the id before a first attempt.
    /// Otherwise as <see cref="InsertAsync{T}(T, CancellationToken)"/>. A message with <see cref="IOutboxEvent"/> must carry the
    /// same id.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="eventId"/> is empty, out of range, or differs from the id of the
    /// message. Otherwise as <see cref="InsertAsync{T}(T, CancellationToken)"/>.</exception>
    public ValueTask<Guid> InsertAsync<T>(T message, Guid eventId, CancellationToken ct = default) where T : notnull =>
        Writer.InsertOneAsync(_connection!, _transaction!, _session, message, eventId, null, ct);

    /// <summary>
    /// Inserts <paramref name="message"/> with <paramref name="options"/>: the event id, and the outside message id
    /// that goes on the wire. Otherwise as <see cref="InsertAsync{T}(T, CancellationToken)"/>; the call returns the event id. Write the
    /// name of the argument, <c>options: new() { ... }</c>, because a bare <c>new()</c> does not tell which overload is meant.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">The event id is empty, out of range, or differs from the id of the message; the message id is
    /// empty, or the message is an <see cref="IOutboxEvent"/>, whose own id goes on the wire. Otherwise as
    /// <see cref="InsertAsync{T}(T, CancellationToken)"/>.</exception>
    public ValueTask<Guid> InsertAsync<T>(T message, OutboxPublishOptions options, CancellationToken ct = default) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(options);
        return Writer.InsertOneAsync(_connection!, _transaction!, _session, message, options.EventId, options.MessageId, ct);
    }

    /// <summary>
    /// Inserts <paramref name="messages"/>, of any registered types, with one statement and returns their event ids in the order
    /// of the collection. Each message with <see cref="IOutboxEvent"/> keeps its own id; the others get new ones. An empty
    /// collection sends nothing. A list of structs or a query is passed as <c>[.. items]</c>.
    /// </summary>
    /// <exception cref="ArgumentNullException">The collection or an element of it is null.</exception>
    /// <exception cref="ArgumentException">As for <see cref="InsertAsync{T}(T, CancellationToken)"/>, or the collection holds
    /// another number of messages than its Count.</exception>
    /// <exception cref="InvalidOperationException">As for <see cref="InsertAsync{T}(T, CancellationToken)"/>.</exception>
    public ValueTask<Guid[]> InsertManyAsync(IReadOnlyCollection<object> messages, CancellationToken ct = default) =>
        Writer.InsertManyAsync(_connection!, _transaction!, _session, messages, ct);

    private NpgsqlOutboxWriter Writer => _writer ?? ThrowHelper.ThrowInvalidOperationException<NpgsqlOutboxWriter>(
        "This handle is empty. Get one from outbox.For(connection, transaction) or outbox.For(session).");
}
