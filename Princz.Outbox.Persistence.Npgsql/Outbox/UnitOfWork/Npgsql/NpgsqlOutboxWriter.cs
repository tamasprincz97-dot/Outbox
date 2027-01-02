using System.Data;
using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using Princz.Outbox.Threading;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Inserts events in a transaction the application owns, for code whose transaction is opened elsewhere (repositories on
/// Npgsql or Dapper, an inbox handler on <see cref="NpgsqlInbox.TryClaimAsync(NpgsqlConnection, NpgsqlTransaction, Guid, int, CancellationToken)"/>).
/// The events commit or roll back with the caller's writes. One instance serves any number of concurrent calls. An inbox
/// handler on the Npgsql inbox repository passes its session instead, and the caller's own statements can go in the insert's
/// round trip in an <see cref="NpgsqlBatch"/>.
/// </summary>
/// <remarks>
/// <para>The transaction must be on the database the dispatcher reads; the writer cannot check this. It never commits, rolls
/// back, closes or disposes anything of the caller, so <see cref="OutboxOptions.CommitWithInsert"/> does not apply: the
/// caller sends COMMIT. After the commit, call <see cref="NotifyCommitted"/> to wake the dispatcher; without it the
/// dispatcher's polling finds the rows. A session of the Npgsql inbox repository wakes it by itself after its commit.</para>
/// <para>It writes like the <see cref="OutboxWriterMode.Array"/> unit of work, whatever writer mode is registered: the same
/// ids, type ids, payloads, trace parent and correlation, in one typed UNNEST insert.</para>
/// </remarks>
/// <param name="serializer">Serializes the payloads; a <see cref="IOutboxSerializerSelector"/> chooses per type.</param>
/// <param name="timeProvider">The clock of the id time check (<see cref="OutboxOptions.MaxIdClockSkew"/>).</param>
/// <param name="notifier">Woken by <see cref="NotifyCommitted"/>; null wakes nothing.</param>
/// <param name="layout">The table layout of the outbox schema.</param>
/// <param name="maxIdClockSkew">How far ahead of the clock an id may be; default <see cref="OutboxOptions.DefaultMaxIdClockSkew"/>.</param>
/// <param name="maxIdAge">How old an id may be; null for no limit (<see cref="OutboxOptions.MaxIdAge"/>).</param>
/// <param name="schema">The schema of the outbox tables (<c>AddOutboxSchema</c>).</param>
public sealed partial class NpgsqlOutboxWriter(
    IOutboxSerializer serializer,
    TimeProvider timeProvider,
    IOutboxNotifier? notifier = null,
    OutboxStorageLayout layout = OutboxStorageLayout.SingleTable,
    TimeSpan? maxIdClockSkew = null,
    TimeSpan? maxIdAge = null,
    string schema = "outbox")
{
    // OutboxLayoutSql.For throws for an undefined layout or a refused schema, so a wrong value fails when the writer is built.
    private readonly OutboxLayoutSql _sql = OutboxLayoutSql.For(layout, schema);

    internal OutboxLayoutSql Sql => _sql;

    /// <summary>For a test of a handler, which has no host: an event with a <see cref="MessageAttribute"/> is registered when it is first written.</summary>
    internal bool RegistersNamedMessages { get; init; }

    private readonly ObjectPool<NpgsqlArrayWriteBuffer> _buffers = NpgsqlOutboxUnitOfWorkProvider.ArrayBufferPool(OutboxLayoutSql.For(layout, schema));
    private readonly TimeSpan _maxIdClockSkew = maxIdClockSkew ?? OutboxOptions.DefaultMaxIdClockSkew;

    /// <summary>
    /// Serializes <paramref name="messages"/>, whatever their types, and inserts them in <paramref name="transaction"/> with
    /// one statement. Nothing is kept for later: the rows are in the transaction when the call returns. An empty collection
    /// sends nothing. The first call on a physical connection prepares the statement there, one more round trip, and so does
    /// the first call there whose events differ in serializer format, because that uses a second form of the statement.
    /// </summary>
    /// <remarks>
    /// <para>Every message is checked and serialized before anything is sent, so an argument error, or a token canceled before
    /// the call, leaves the transaction as it was. A failed insert, for example a duplicate id, and a cancellation or timeout
    /// while the insert runs leave the transaction aborted, as any failed statement does: roll it back, or back to a
    /// savepoint set before the call. Do not commit it: Npgsql's <c>CommitAsync</c> on an aborted transaction rolls back
    /// without throwing, so the caller's own writes are lost silently. Retrying the whole transaction is the caller's work.</para>
    /// <para><c>outbox.messages_enqueued</c> counts the messages at the insert, before the caller commits.</para>
    /// <para>Struct events are boxed in the collection, and the collection is the caller's allocation; the payloads go to a
    /// pooled buffer.</para>
    /// </remarks>
    /// <param name="connection">The caller's open connection; it runs the insert.</param>
    /// <param name="transaction">The caller's open transaction on <paramref name="connection"/>.</param>
    /// <param name="messages">The events. Each must have its own <see cref="IOutboxEvent.OutboxMessageId"/> and a registered type.</param>
    /// <param name="ct">Cancels the insert; a cancellation while it runs aborts the transaction.</param>
    /// <exception cref="ArgumentNullException">An argument, or an element of <paramref name="messages"/>, is null.</exception>
    /// <exception cref="ArgumentException">The transaction is not the active one of <paramref name="connection"/>, or an id is
    /// empty or out of range.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended, or a message type is not registered.</exception>
    public ValueTask InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyCollection<IOutboxEvent> messages,
        CancellationToken ct = default) => WriteAsync(connection, transaction, null, messages, null, ct);

    /// <summary>
    /// Inserts <paramref name="messages"/> in the transaction of an inbox handler's <paramref name="session"/>, as
    /// <see cref="InsertAsync(NpgsqlConnection, NpgsqlTransaction, IReadOnlyCollection{IOutboxEvent}, CancellationToken)"/>
    /// does. The session wakes the dispatcher once, after its commit has succeeded, however many calls inserted events in
    /// it: the handler cannot call <see cref="NotifyCommitted"/> at that moment, because <see cref="InboxProcessor"/> commits
    /// after the handler has returned.
    /// </summary>
    /// <remarks>
    /// <para>The session must come from the Npgsql inbox repository, for one delivery or for a group. A rollback, a failed
    /// commit and an empty collection, which sends nothing, wake nothing; an exception of the notifier is swallowed.</para>
    /// <para>Failure, cancellation and round trips are as for the overload with connection and transaction. A failed insert
    /// aborts the session's transaction: let the exception leave the handler, and the delivery rolls back.</para>
    /// </remarks>
    /// <param name="session">The session the handler received.</param>
    /// <param name="messages">The events. Each must have its own <see cref="IOutboxEvent.OutboxMessageId"/> and a registered type.</param>
    /// <param name="ct">Cancels the insert; a cancellation while it runs aborts the transaction.</param>
    /// <exception cref="ArgumentNullException">An argument, or an element of <paramref name="messages"/>, is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="session"/> is not a session of the Npgsql inbox repository (with
    /// the EF Core session, add the events to its context; with another session, use the overload with connection and
    /// transaction and call <see cref="NotifyCommitted"/> after the commit), or an id is empty or out of range.</exception>
    /// <exception cref="InvalidOperationException">The session's transaction has ended, or a message type is not
    /// registered.</exception>
    public ValueTask InsertAsync(IInboxProcessingSession session, IReadOnlyCollection<IOutboxEvent> messages,
        CancellationToken ct = default)
    {
        var npgsql = NpgsqlSession(session);
        return WriteAsync(npgsql.Connection, npgsql.NpgsqlTransaction, null, messages, npgsql, ct);
    }

    /// <summary>
    /// Sends the commands of <paramref name="batch"/> and the insert of <paramref name="messages"/> in one round trip, in the
    /// batch's transaction; the insert runs last. The writer never commits: read each command's
    /// <see cref="NpgsqlBatchCommand.RecordsAffected"/> after the call, then commit or roll back, and call
    /// <see cref="NotifyCommitted"/> after the commit. Without events the batch's commands still run; a batch without
    /// commands and without events sends nothing.
    /// </summary>
    /// <remarks>
    /// <para>The writer prepares the batch: the first call on a physical connection costs one more round trip, and so does the
    /// first there with a new command text or a second serializer format; with two or more commands, each new text costs its
    /// own round trip there. Keep the command texts constant and put the values in parameters, because each distinct text is
    /// prepared and stays on the connection. All commands are prepared before the first one runs, so a command cannot use a
    /// table or a <c>search_path</c> that an earlier command of the batch creates or sets: send that one on the transaction
    /// before the call. Rows the commands return are discarded. The same batch, and each of its commands, may be used again,
    /// also with another connection: the commands are left unprepared.</para>
    /// <para>Every message is checked and serialized before anything is sent, so an argument error, or a token canceled
    /// before the call, leaves the transaction as it was. A failed statement, the caller's or the insert's, and a cancellation
    /// or timeout while the batch runs abort the transaction, as any failed statement does: roll it back, and do not commit
    /// it, because Npgsql's <c>CommitAsync</c> on an aborted transaction rolls back without throwing. Whatever the outcome,
    /// the batch holds only its own commands again when the call ends.</para>
    /// <para><c>outbox.messages_enqueued</c> counts the messages at the insert, before the caller commits.</para>
    /// </remarks>
    /// <param name="batch">The caller's commands, none or more, with the open connection and its active transaction.</param>
    /// <param name="messages">The events. Each must have its own <see cref="IOutboxEvent.OutboxMessageId"/> and a registered type.</param>
    /// <param name="ct">Cancels the batch; a cancellation while it runs aborts the transaction.</param>
    /// <exception cref="ArgumentNullException">An argument, or an element of <paramref name="messages"/>, is null.</exception>
    /// <exception cref="ArgumentException">The batch has no connection or no transaction, the transaction is not the
    /// active one of the connection, the batch holds a null command, or an id is empty or out of range.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended, the connection is running another command,
    /// or a message type is not registered.</exception>
    public ValueTask InsertAsync(NpgsqlBatch batch, IReadOnlyCollection<IOutboxEvent> messages, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Connection is null || batch.Transaction is null)
            ThrowHelper.ThrowArgumentException(nameof(batch), "Set the batch's Connection to an open connection and its Transaction to that connection's active transaction.");
        return WriteAsync(batch.Connection, batch.Transaction, batch, messages, null, ct);
    }

    /// <summary>
    /// Sets the connection and the transaction of an inbox handler's <paramref name="session"/> on <paramref name="batch"/>,
    /// then sends it as <see cref="InsertAsync(NpgsqlBatch, IReadOnlyCollection{IOutboxEvent}, CancellationToken)"/> does, so
    /// the handler creates the batch with its commands alone. When the call inserted events, the session wakes the dispatcher
    /// after its commit, as with <see cref="InsertAsync(IInboxProcessingSession, IReadOnlyCollection{IOutboxEvent}, CancellationToken)"/>.
    /// </summary>
    /// <remarks>
    /// <para>The writer never commits: read the affected rows and throw from the handler to roll the delivery back.
    /// Preparation, failure, cancellation and the batch's commands after the call are as for the overload with the batch
    /// alone. The writer sets the session's connection and transaction only for the call and leaves both unset when it
    /// ends, whatever the outcome, so the handler can keep the batch for the next delivery.</para>
    /// </remarks>
    /// <param name="session">The session the handler received.</param>
    /// <param name="batch">The handler's commands, none or more. Its connection and transaction are unset or the session's.</param>
    /// <param name="messages">The events. Each must have its own <see cref="IOutboxEvent.OutboxMessageId"/> and a registered type.</param>
    /// <param name="ct">Cancels the batch; a cancellation while it runs aborts the transaction.</param>
    /// <exception cref="ArgumentNullException">An argument, or an element of <paramref name="messages"/>, is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="session"/> is not a session of the Npgsql inbox repository, the
    /// batch has another connection or transaction than the session (it is left unchanged), the batch holds a null command,
    /// or an id is empty or out of range.</exception>
    /// <exception cref="InvalidOperationException">The session's transaction has ended, the connection is running another
    /// command, or a message type is not registered.</exception>
    public ValueTask InsertAsync(IInboxProcessingSession session, NpgsqlBatch batch, IReadOnlyCollection<IOutboxEvent> messages,
        CancellationToken ct = default)
    {
        var npgsql = NpgsqlSession(session);
        ArgumentNullException.ThrowIfNull(batch);
        if ((batch.Connection is { } connection && !ReferenceEquals(connection, npgsql.Connection))
            || (batch.Transaction is { } transaction && !ReferenceEquals(transaction, npgsql.NpgsqlTransaction)))
            ThrowHelper.ThrowArgumentException(nameof(batch), "The batch has another connection or transaction than the session. Leave them unset: the writer sets the session's.");
        return WriteAsync(npgsql.Connection, npgsql.NpgsqlTransaction, batch, messages, npgsql, ct);
    }

    private static NpgsqlInboxRepository.ProcessingSession NpgsqlSession(IInboxProcessingSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session as NpgsqlInboxRepository.ProcessingSession
            ?? ThrowHelper.ThrowArgumentException<NpgsqlInboxRepository.ProcessingSession>(nameof(session),
                "Only a session of the Npgsql inbox repository wakes the dispatcher after its commit. With the EF Core session, add the events to its context; with another session, use the overload with connection and transaction, and call NotifyCommitted after the commit.");
    }

    /// <summary>
    /// Inserts with the pooled command, or appends the insert to the caller's <paramref name="batch"/>. A session wakes the
    /// dispatcher after its commit when the call inserted events.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, NpgsqlBatch? batch,
        IReadOnlyCollection<IOutboxEvent> messages, NpgsqlInboxRepository.ProcessingSession? session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(messages);
        ct.ThrowIfCancellationRequested();
        // Refuses an ended transaction before anything is serialized, an empty collection too. Binding the command would
        // refuse it as well, but only after serialization.
        _ = transaction.IsolationLevel;
        // Npgsql hands the same transaction object to the next BeginTransaction on the physical connection, so a reference
        // kept after its disposal can belong to another caller; that caller's connection is not this one.
        if (!ReferenceEquals(transaction.Connection, connection))
            ThrowHelper.ThrowArgumentException(batch is null ? nameof(transaction) : nameof(batch), "Pass an active transaction from the supplied connection.");
        var commands = batch?.BatchCommands;
        if (commands is not null)
        {
            for (var i = 0; i < commands.Count; i++)
                if (commands[i] is null) ThrowHelper.ThrowArgumentException(nameof(batch), "The batch holds a null command.");
            // Npgsql reads the batch's commands while it sends them, so an insert added to a batch that another call is
            // running could go out with that call.
            if ((connection.FullState & (ConnectionState.Executing | ConnectionState.Fetching)) != 0)
                ThrowHelper.ThrowInvalidOperationException("The batch's connection is running another command.");
            if (messages.Count == 0 && commands.Count == 0)
                return;
        }
        else if (messages.Count == 0)
            return;

        NpgsqlArrayWriteBuffer? buffer = null;
        if (messages.Count > 0)
        {
            buffer = _buffers.Get();
            try { Serialize(buffer, messages); }
            catch
            {
                _buffers.Return(buffer);
                throw;
            }
        }
        if (commands is not null)
        {
            await ExecuteBatchAsync(connection, transaction, batch!, buffer, session, true, ct);
            return;
        }
        // Taken before anything is sent: the caller may change its collection once the events are serialized.
        var count = buffer!.Count;
        try
        {
            var command = buffer.Bind(connection, transaction, buffer.Payload.WrittenMemory, end: false);
            await command.EnsurePreparedAsync(ct);
            await command.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _buffers.Return(buffer);
        }
        OutboxInstrumentation.CountEnqueued(count);
        if (session is not null)
            session.Inserted = this;
    }

    /// <summary>
    /// Appends the insert of the serialized events in <paramref name="buffer"/>, if any, to the caller's <paramref name="batch"/>,
    /// sends it, and returns <paramref name="result"/>. Takes the buffer back whatever the outcome. A session wakes the dispatcher
    /// after its commit when the call inserted events.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<TResult> ExecuteBatchAsync<TResult>(NpgsqlConnection connection, NpgsqlTransaction transaction,
        NpgsqlBatch batch, NpgsqlArrayWriteBuffer? buffer, NpgsqlInboxRepository.ProcessingSession? session, TResult result,
        CancellationToken ct)
    {
        var commands = batch.BatchCommands;
        NpgsqlBatchCommand? insert = null;
        var count = buffer?.Count ?? 0;
        try
        {
            if (session is not null)
                (batch.Connection, batch.Transaction) = (connection, transaction);
            Unprepare(commands);
            // Npgsql registers a command's statement on the connection before it checks the next command's parameters,
            // and a parameter error leaves the earlier statements registered but never sent, so every later call with
            // their texts fails there. Prepared one at a time, a command with an error registers nothing.
            if (commands.Count > 1)
            {
                await using var one = new NpgsqlBatch(connection, transaction);
                for (var i = 0; i < commands.Count; i++)
                {
                    one.BatchCommands.Add(commands[i]);
                    try { await one.PrepareAsync(ct); }
                    finally { one.BatchCommands.Clear(); }
                }
            }
            if (buffer is not null)
            {
                insert = buffer.BindBatchCommand(buffer.Payload.WrittenMemory);
                commands.Add(insert);
            }
            await batch.PrepareAsync(ct);
            // Reads every result and throws the insert's error or timeout, which disposing a reader would not.
            await batch.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            // After the commands have finished with the payloads: the caller's batch lets go of the insert, and the reset
            // unbinds the pooled command, before their memory goes back. The caller's commands leave unprepared, so a
            // command run later in a batch of its own does not carry this connection's statement name to another one, and
            // a batch passed with a session leaves without the session's connection, so it can be passed in the next one.
            if (insert is not null) commands.Remove(insert);
            Unprepare(commands);
            if (session is not null) (batch.Connection, batch.Transaction) = (null, null);
            if (buffer is not null) _buffers.Return(buffer);
        }
        if (count == 0)
            return result;
        OutboxInstrumentation.CountEnqueued(count);
        if (session is not null)
            session.Inserted = this;
        return result;
    }

    // A command prepared on another physical connection keeps the statement name of that connection, which can name another
    // statement there; assigning its text drops that statement (NpgsqlPreparation).
    internal static void Unprepare(NpgsqlBatchCommandCollection commands)
    {
#pragma warning disable S1656 // Deliberate: the setter is what drops the prepared statement.
        for (var i = 0; i < commands.Count; i++)
            commands[i].CommandText = commands[i].CommandText;
#pragma warning restore S1656
    }

    private void Serialize(NpgsqlArrayWriteBuffer buffer, IReadOnlyCollection<IOutboxEvent> messages)
    {
        var writer = buffer.Payload;
        long idUpperMs = 0;
        foreach (var message in messages)
        {
            if (message is null) ThrowHelper.ThrowArgumentNullException(nameof(messages), "The collection holds a null event.");
            var type = message.GetType();
            var typeId = MessageTypeHelper.GetIdFromType(type);
            var id = OutboxEventId.ForEnqueue(message, timeProvider, _maxIdClockSkew, maxIdAge, ref idUpperMs);
            var offset = writer.WrittenCount;
            var typeSerializer = serializer.For(type);
            var encoding = typeSerializer.Serialize(message, type, writer);
            buffer.Add(id, typeId, offset, writer.WrittenCount - offset, encoding, typeSerializer.Format,
                OutboxEventId.CurrentTraceParent(), OutboxEventId.CorrelationOf(message, typeSerializer),
                OutboxEventId.MetadataOf(message, typeSerializer));
        }
    }

    /// <summary>
    /// Serializes one message of any registered type and inserts it, for <see cref="TransactionOutbox"/>. Its id is
    /// <paramref name="eventId"/>, the id of an <see cref="IOutboxEvent"/>, or a new one; <paramref name="options"/> holds what else
    /// the call sets, if anything. Every mistake is thrown before there is
    /// a task; cancellation and database errors arrive through it.
    /// </summary>
    internal ValueTask<Guid> InsertOneAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction,
        NpgsqlInboxRepository.ProcessingSession? session, T message, Guid? eventId, OutboxPublishOptions? options, CancellationToken ct) where T : notnull
    {
        // Not ThrowIfNull, which takes an object and could box a struct message.
        if (message is null) ThrowHelper.ThrowArgumentNullException(nameof(message));
        EnsureActive(connection, transaction);
        var buffer = SerializeOne(message, eventId, options, "InsertManyAsync", out var id);
        if (ct.IsCancellationRequested)
        {
            _buffers.Return(buffer);
            return ValueTask.FromCanceled<Guid>(ct);
        }
        return SendAsync(connection, transaction, buffer, session, id, ct);
    }

    /// <summary>
    /// Serializes messages of any registered types and inserts them with one statement, for <see cref="TransactionOutbox"/>. Each
    /// gets the id of its <see cref="IOutboxEvent"/> or a new one. An empty collection sends nothing. Errors as for
    /// <see cref="InsertOneAsync{T}"/>.
    /// </summary>
    internal ValueTask<Guid[]> InsertManyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        NpgsqlInboxRepository.ProcessingSession? session, IReadOnlyCollection<object> messages, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messages);
        EnsureActive(connection, transaction);
        if (messages.Count == 0)
            return ct.IsCancellationRequested ? ValueTask.FromCanceled<Guid[]>(ct) : new([]);
        var buffer = SerializeMany(messages, out var ids);
        if (ct.IsCancellationRequested)
        {
            _buffers.Return(buffer);
            return ValueTask.FromCanceled<Guid[]>(ct);
        }
        return SendAsync(connection, transaction, buffer, session, ids, ct);
    }

    /// <summary>
    /// Serializes one message of any registered type and sends it with the commands of <paramref name="batch"/>, for
    /// <see cref="BatchOutbox"/>, as <see cref="InsertAsync(NpgsqlBatch, IReadOnlyCollection{IOutboxEvent}, CancellationToken)"/>
    /// does. With a <paramref name="session"/>, its connection and transaction are set on the batch for the call. Ids and errors as
    /// for <see cref="InsertOneAsync{T}"/>.
    /// </summary>
    internal ValueTask<Guid> ExecuteAndInsertOneAsync<T>(NpgsqlBatch batch, NpgsqlInboxRepository.ProcessingSession? session,
        T message, Guid? eventId, OutboxPublishOptions? options, CancellationToken ct) where T : notnull
    {
        if (message is null) ThrowHelper.ThrowArgumentNullException(nameof(message));
        var (connection, transaction) = EnsureBatch(batch, session);
        var buffer = SerializeOne(message, eventId, options, "ExecuteAndInsertManyAsync", out var id);
        if (ct.IsCancellationRequested)
        {
            _buffers.Return(buffer);
            return ValueTask.FromCanceled<Guid>(ct);
        }
        return ExecuteBatchAsync(connection, transaction, batch, buffer, session, id, ct);
    }

    /// <summary>
    /// Serializes messages of any registered types and sends their insert with the commands of <paramref name="batch"/>, for
    /// <see cref="BatchOutbox"/>. An empty collection still runs the commands. Ids and errors as for <see cref="InsertManyAsync"/>.
    /// </summary>
    internal ValueTask<Guid[]> ExecuteAndInsertManyAsync(NpgsqlBatch batch, NpgsqlInboxRepository.ProcessingSession? session,
        IReadOnlyCollection<object> messages, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var (connection, transaction) = EnsureBatch(batch, session);
        if (messages.Count == 0 && batch.BatchCommands.Count == 0)
            return ct.IsCancellationRequested ? ValueTask.FromCanceled<Guid[]>(ct) : new([]);
        Guid[] ids = [];
        var buffer = messages.Count == 0 ? null : SerializeMany(messages, out ids);
        if (ct.IsCancellationRequested)
        {
            if (buffer is not null) _buffers.Return(buffer);
            return ValueTask.FromCanceled<Guid[]>(ct);
        }
        return ExecuteBatchAsync(connection, transaction, batch, buffer, session, ids, ct);
    }

    // Every check of InsertAsync(batch, ...) and InsertAsync(session, batch, ...), before there is a task.
    private static (NpgsqlConnection Connection, NpgsqlTransaction Transaction) EnsureBatch(NpgsqlBatch batch,
        NpgsqlInboxRepository.ProcessingSession? session)
    {
        NpgsqlConnection connection;
        NpgsqlTransaction transaction;
        if (session is null)
        {
            if (batch.Connection is null || batch.Transaction is null)
                ThrowHelper.ThrowArgumentException(nameof(batch), "Set the batch's Connection to an open connection and its Transaction to that connection's active transaction.");
            (connection, transaction) = (batch.Connection, batch.Transaction);
        }
        else
        {
            (connection, transaction) = (session.Connection, session.NpgsqlTransaction);
            if ((batch.Connection is { } own && !ReferenceEquals(own, connection))
                || (batch.Transaction is { } ownTransaction && !ReferenceEquals(ownTransaction, transaction)))
                ThrowHelper.ThrowArgumentException(nameof(batch), "The batch has another connection or transaction than the session. Leave them unset: the call sets the session's.");
        }
        _ = transaction.IsolationLevel;
        if (!ReferenceEquals(transaction.Connection, connection))
            ThrowHelper.ThrowArgumentException(nameof(batch), "Pass an active transaction from the supplied connection.");
        var commands = batch.BatchCommands;
        for (var i = 0; i < commands.Count; i++)
            if (commands[i] is null) ThrowHelper.ThrowArgumentException(nameof(batch), "The batch holds a null command.");
        if ((connection.FullState & (ConnectionState.Executing | ConnectionState.Fetching)) != 0)
            ThrowHelper.ThrowInvalidOperationException("The batch's connection is running another command.");
        return (connection, transaction);
    }

    // A pooled buffer that holds the one message, or none when a check throws.
    private NpgsqlArrayWriteBuffer SerializeOne<T>(T message, Guid? eventId, OutboxPublishOptions? options, string callForMany, out Guid id) where T : notnull
    {
        var buffer = _buffers.Get();
        try
        {
            id = Append(buffer, message, eventId, options, callForMany);
            return buffer;
        }
        catch
        {
            _buffers.Return(buffer);
            throw;
        }
    }

    /// <summary>Checks and serializes one message into <paramref name="buffer"/> and returns its id. When it throws, the buffer has no row more.</summary>
    internal Guid Append<T>(NpgsqlArrayWriteBuffer buffer, T message, Guid? eventId, OutboxPublishOptions? options, string callForMany) where T : notnull =>
        Append(buffer, message, eventId, options, callForMany, OutboxEventId.CurrentTraceParent(), null);

    /// <summary>As above, with a trace that need not be the current one.</summary>
    /// <param name="correlationId">For a message that has none and a call that gives none.</param>
    internal Guid Append<T>(NpgsqlArrayWriteBuffer buffer, T message, Guid? eventId, OutboxPublishOptions? options, string callForMany,
        string? traceParent, Guid? correlationId) where T : notnull
    {
        var type = message.GetType();
        EnsureRegistered(type, message, callForMany);
        var id = EventId(message, eventId);
        var typeSerializer = serializer.For(type);
        var metadata = OutboxEventId.MetadataOf(message, typeSerializer, options, RegistersNamedMessages);
        correlationId = OutboxEventId.CorrelationOf(message, typeSerializer, options) ?? correlationId;
        OutboxMessageIds.EnsureTimeOrdered(id, timeProvider.GetUtcNow(), _maxIdClockSkew, maxIdAge);
        var writer = buffer.Payload;
        var offset = writer.WrittenCount;
        // Serialize<T> only for the exact type: a message held as an interface keeps all its fields. No box for a struct.
        var encoding = typeof(T) == type ? typeSerializer.Serialize(message, writer) : typeSerializer.Serialize(message, type, writer);
        buffer.Add(id, MessageTypeHelper.GetIdFromType(type), offset, writer.WrittenCount - offset, encoding, typeSerializer.Format,
            traceParent, correlationId, metadata);
        return id;
    }

    /// <summary>An empty buffer outside the pool, for a <see cref="NpgsqlRecordedBatch"/>, which keeps it.</summary>
    internal NpgsqlArrayWriteBuffer CreateBuffer() => new(_sql);

    /// <summary>A pooled buffer for <see cref="Append"/>. It ends with <see cref="InsertAndCommitAsync"/>
    /// or <see cref="ReturnBuffer"/>.</summary>
    internal NpgsqlArrayWriteBuffer RentBuffer() => _buffers.Get();

    internal void ReturnBuffer(NpgsqlArrayWriteBuffer buffer) => _buffers.Return(buffer);

    /// <summary>Inserts the events of <paramref name="buffer"/>, at least one, and commits, in one round trip. Takes the buffer back whatever
    /// the outcome. Errors as for <see cref="NpgsqlOutboxCommit.CommitAsync"/>.</summary>
    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder))]
    internal async ValueTask InsertAndCommitAsync(NpgsqlTransaction transaction, NpgsqlArrayWriteBuffer buffer, CancellationToken ct)
    {
        var count = buffer.Count;
        try { await NpgsqlOutboxCommit.CommitAsync(transaction, ct, buffer.BindRecorded()); }
        finally { _buffers.Return(buffer); }
        OutboxInstrumentation.CountEnqueued(count);
    }

    internal string Schema => schema;

    // A pooled buffer that holds the messages of a collection that is not empty, or none when a check throws.
    private NpgsqlArrayWriteBuffer SerializeMany(IReadOnlyCollection<object> messages, out Guid[] ids)
    {
        ids = new Guid[messages.Count];
        var buffer = _buffers.Get();
        try
        {
            var writer = buffer.Payload;
            var now = timeProvider.GetUtcNow();
            var count = 0;
            foreach (var message in messages)
            {
                if (message is null) ThrowHelper.ThrowArgumentNullException(nameof(messages), "The collection holds a null message.");
                if (count == ids.Length) ThrowHelper.ThrowArgumentException(nameof(messages), "The collection holds more messages than its Count.");
                var type = message.GetType();
                EnsureRegistered(type, message, null);
                var id = EventId(message, null);
                OutboxMessageIds.EnsureTimeOrdered(id, now, _maxIdClockSkew, maxIdAge);
                var typeSerializer = serializer.For(type);
                var offset = writer.WrittenCount;
                var encoding = typeSerializer.Serialize(message, type, writer);
                buffer.Add(id, MessageTypeHelper.GetIdFromType(type), offset, writer.WrittenCount - offset, encoding,
                    typeSerializer.Format, OutboxEventId.CurrentTraceParent(), OutboxEventId.CorrelationOf(message, typeSerializer),
                    OutboxEventId.MetadataOf(message, typeSerializer));
                ids[count++] = id;
            }
            if (count != ids.Length) ThrowHelper.ThrowArgumentException(nameof(messages), "The collection holds fewer messages than its Count.");
            return buffer;
        }
        catch
        {
            _buffers.Return(buffer);
            throw;
        }
    }

    private static void EnsureActive(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        _ = transaction.IsolationLevel;
        if (!ReferenceEquals(transaction.Connection, connection))
            ThrowHelper.ThrowArgumentException(nameof(transaction), "Pass an active transaction from the supplied connection.");
    }

    private void EnsureRegistered<T>(Type type, T message, string? callForMany) where T : notnull
    {
        if (MessageTypeHelper.IsRegistered(type))
            return;
        if (RegistersNamedMessages && type.IsDefined(typeof(MessageAttribute), inherit: false))
        {
            new OutboxWireFormats().Named(type);
            return;
        }
        ThrowHelper.ThrowInvalidOperationException(message is System.Collections.IEnumerable and not string
            ? $"{type.FullName} is a collection, not a registered message type." + (callForMany is null ? "" : $" Pass several messages to {callForMany}.")
            : $"The message type {type.FullName} is not registered. Register it with AddType<{type.Name}>(id); a derived type needs a "
                + "registration of its own.");
    }

    // Optimized from the first call, as OutboxEventId.CorrelationOf: unoptimized code would box a struct message here.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Guid EventId<T>(T message, Guid? eventId) where T : notnull
    {
        if (eventId == Guid.Empty)
            ThrowHelper.ThrowArgumentException(nameof(eventId), "The event id is empty.");
        if (message is not IOutboxEvent)
            return eventId ?? OutboxMessageIds.New();
        var own = ((IOutboxEvent)message).OutboxMessageId;
        if (own == Guid.Empty)
            ThrowHelper.ThrowArgumentException(nameof(message), $"{message.GetType().Name}.{nameof(IOutboxEvent.OutboxMessageId)} is not set. "
                + "Give every event its own id, for example OutboxMessageIds.New().");
        if (eventId is { } id && id != own)
            ThrowHelper.ThrowArgumentException(nameof(eventId), $"{message.GetType().Name} carries its own id, which differs from {id}.");
        return own;
    }

    /// <summary>Inserts the serialized messages with the pooled command and returns <paramref name="result"/>.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<TResult> SendAsync<TResult>(NpgsqlConnection connection, NpgsqlTransaction transaction,
        NpgsqlArrayWriteBuffer buffer, NpgsqlInboxRepository.ProcessingSession? session, TResult result, CancellationToken ct)
    {
        var count = buffer.Count;
        try
        {
            var command = buffer.Bind(connection, transaction, buffer.Payload.WrittenMemory, end: false);
            await command.EnsurePreparedAsync(ct);
            await command.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _buffers.Return(buffer);
        }
        OutboxInstrumentation.CountEnqueued(count);
        if (session is not null)
            session.Inserted = this;
        return result;
    }

    /// <summary>
    /// Wakes the dispatcher. Call it after the caller's transaction has committed; called before, it is harmless, and the
    /// dispatcher's polling still finds the rows. An exception of the notifier is swallowed.
    /// </summary>
    public void NotifyCommitted()
    {
        if (notifier is null)
            return;
        try { notifier.SignalNewMessages(); }
        catch (Exception)
        {
            // The rows are committed. A notification failure must not make the caller retry; polling finds them.
        }
    }
}
