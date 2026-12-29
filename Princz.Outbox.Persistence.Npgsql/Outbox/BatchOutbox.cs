using CommunityToolkit.Diagnostics;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Runs the caller's statements and inserts events in the same round trip. Get it from <c>outbox.For(batch)</c> or
/// <c>outbox.For(session, batch)</c>. Nothing is committed here: read each command's
/// <see cref="NpgsqlBatchCommand.RecordsAffected"/>, then commit with <c>outbox.CommitAsync</c> or roll back; in an inbox handler,
/// throw to roll the delivery back. An empty handle (<c>default</c>) refuses every call.
/// </summary>
/// <remarks>
/// <para><b>Every call runs the batch's statements again.</b> A second call on the same batch runs them twice; nothing stops it.
/// For several events use <see cref="ExecuteAndInsertManyAsync"/>, or add the others with
/// <c>outbox.For(connection, transaction).InsertAsync</c>. The batch may be used again in a new transaction.</para>
/// <para>It behaves as <see cref="NpgsqlOutboxWriter.InsertAsync(NpgsqlBatch, IReadOnlyCollection{IOutboxEvent}, CancellationToken)"/>:
/// the insert runs last, the statements are prepared (the first call on a physical connection costs more round trips), and the
/// batch holds only its own commands, unprepared, when the call ends. With a session, the call sets the session's connection and
/// transaction on the batch and unsets them when it ends, so one batch serves the next delivery. Messages are as for
/// <see cref="TransactionOutbox"/>: any registered type, and the runtime type decides.</para>
/// <para>A mistake that the call notices is thrown by the call itself, before there is a task, and nothing is sent. Cancellation
/// and database errors arrive through the task; a failed statement, or a cancellation while the batch runs, aborts the
/// transaction: roll it back. Await each result once.</para>
/// </remarks>
public readonly struct BatchOutbox
{
    private readonly NpgsqlOutboxWriter? _writer;
    private readonly NpgsqlBatch? _batch;
    private readonly NpgsqlInboxRepository.ProcessingSession? _session;

    internal BatchOutbox(NpgsqlOutboxWriter writer, NpgsqlBatch batch, NpgsqlInboxRepository.ProcessingSession? session) =>
        (_writer, _batch, _session) = (writer, batch, session);

    /// <summary>
    /// Runs the batch's statements, then inserts <paramref name="message"/>, in one round trip, and returns its event id: the id
    /// the event has if the transaction commits. A message with <see cref="IOutboxEvent"/> keeps its own id; another message gets
    /// a new one.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
    /// <exception cref="ArgumentException">The batch has no connection or no transaction (<c>For(batch)</c>), or another one than
    /// the session (<c>For(session, batch)</c>); the transaction is not the active one of its connection; the batch holds a null
    /// command; or the id of the message is unset or out of range.</exception>
    /// <exception cref="InvalidOperationException">The handle is empty, the transaction has ended, the connection is running
    /// another command, or the type is not registered, for example a list: several messages go to
    /// <see cref="ExecuteAndInsertManyAsync"/>.</exception>
    public ValueTask<Guid> ExecuteAndInsertAsync<T>(T message, CancellationToken ct = default) where T : notnull =>
        Writer.ExecuteAndInsertOneAsync(_batch!, _session, message, null, null, ct);

    /// <summary>
    /// Runs the batch's statements, then inserts <paramref name="message"/> under <paramref name="eventId"/>, for a caller that
    /// made the id before a first attempt. Otherwise as <see cref="ExecuteAndInsertAsync{T}(T, CancellationToken)"/>. A message
    /// with <see cref="IOutboxEvent"/> must carry the same id.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="eventId"/> is empty, out of range, or differs from the id of the
    /// message. Otherwise as <see cref="ExecuteAndInsertAsync{T}(T, CancellationToken)"/>.</exception>
    public ValueTask<Guid> ExecuteAndInsertAsync<T>(T message, Guid eventId, CancellationToken ct = default) where T : notnull =>
        Writer.ExecuteAndInsertOneAsync(_batch!, _session, message, eventId, null, ct);

    /// <summary>
    /// Runs the batch's statements, then inserts <paramref name="message"/>, with <paramref name="options"/>: the event id, and the outside message id
    /// that goes on the wire. Otherwise as <see cref="ExecuteAndInsertAsync{T}(T, CancellationToken)"/>; the call returns the event id. Write the
    /// name of the argument, <c>options: new() { ... }</c>, because a bare <c>new()</c> does not tell which overload is meant.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">The event id is empty, out of range, or differs from the id of the message; the message id is
    /// empty, or the message is an <see cref="IOutboxEvent"/>, whose own id goes on the wire. Otherwise as
    /// <see cref="ExecuteAndInsertAsync{T}(T, CancellationToken)"/>.</exception>
    public ValueTask<Guid> ExecuteAndInsertAsync<T>(T message, OutboxPublishOptions options, CancellationToken ct = default) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(options);
        return Writer.ExecuteAndInsertOneAsync(_batch!, _session, message, options.EventId, options.MessageId, ct);
    }

    /// <summary>
    /// Runs the batch's statements, then inserts <paramref name="messages"/>, of any registered types, with one statement, in one
    /// round trip, and returns their event ids in the order of the collection. Each message with <see cref="IOutboxEvent"/> keeps
    /// its own id; the others get new ones. With an empty collection the statements still run. A list of structs or a query is
    /// passed as <c>[.. items]</c>.
    /// </summary>
    /// <exception cref="ArgumentNullException">The collection or an element of it is null.</exception>
    /// <exception cref="ArgumentException">As for <see cref="ExecuteAndInsertAsync{T}(T, CancellationToken)"/>, or the collection
    /// holds another number of messages than its Count.</exception>
    /// <exception cref="InvalidOperationException">As for <see cref="ExecuteAndInsertAsync{T}(T, CancellationToken)"/>.</exception>
    public ValueTask<Guid[]> ExecuteAndInsertManyAsync(IReadOnlyCollection<object> messages, CancellationToken ct = default) =>
        Writer.ExecuteAndInsertManyAsync(_batch!, _session, messages, ct);

    private NpgsqlOutboxWriter Writer => _writer ?? ThrowHelper.ThrowInvalidOperationException<NpgsqlOutboxWriter>(
        "This handle is empty. Get one from outbox.For(batch) or outbox.For(session, batch).");
}
