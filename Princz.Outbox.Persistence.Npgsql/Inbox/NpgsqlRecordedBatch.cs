using System.Runtime.CompilerServices;
using System.Transactions;
using CommunityToolkit.Diagnostics;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// What the handlers of a group of deliveries recorded: SQL statements and events. <see cref="SendAsync"/> commits them with the
/// dedup markers of the group in one round trip, or keeps nothing. For one worker, which reuses it for every group.
/// </summary>
/// <remarks>
/// <para>For each message, record with <see cref="Execute"/> and <see cref="Publish{T}"/>, then call <see cref="Keep"/>, or
/// <see cref="Forget"/> when its handler threw. A message id is kept once; the caller drops a second copy in the group.</para>
/// <para>There is no BEGIN and no COMMIT: one Sync ends the batch, so PostgreSQL runs it as one implicit transaction. This class
/// takes a connection of its own for each send, so no other transaction can be open on it, and <see cref="Execute"/> takes only
/// statements that cannot end one. What a transaction does not undo stays the caller's concern: a function that changes the
/// session, a sequence, or another system.</para>
/// <para>The markers go first and without ON CONFLICT, so an existing one fails the whole batch. A marker in another open
/// transaction makes the batch wait for that one's outcome. The ids go in order, so two groups cannot deadlock on their markers.</para>
/// <para>After a <see cref="PostgresException"/> the recording is complete: take a message out with <see cref="RemoveAt"/> or
/// <see cref="RemoveStoredAsync"/> and send again. After any other error of the batch (a lost connection, a timeout, a cancellation,
/// a parameter that Npgsql cannot send) the recording is empty, because Npgsql can leave its commands marked as being prepared:
/// record the messages again.</para>
/// <para>The connection needs <c>Include Failed Batched Command=true</c>; without it no error names its message. Every send drops
/// the prepared statements of the commands, whose names belong to one connection; <c>Max Auto Prepare</c> finds them again there.</para>
/// </remarks>
/// <param name="writer">Serializes the events, and wakes the dispatcher after the commit.</param>
/// <param name="consumerId">The consumer half of the dedup key.</param>
/// <param name="markerWaitMilliseconds">How long a marker in another open transaction is waited for, as <c>lock_timeout</c> of the
/// marker insert alone; the error then names it (<see cref="IsMarkerError"/>). Null keeps the setting of the connection.</param>
internal sealed class NpgsqlRecordedBatch(NpgsqlOutboxWriter writer, int consumerId, int? markerWaitMilliseconds = null) : IDisposable
{
    /// <summary>The marker insert, for the default schema. The same key as <see cref="NpgsqlInboxInsertMany.Sql"/>, and a conflict is an error.</summary>
    private const string MarkerSql = """
        INSERT INTO outbox.inbox_messages (message_id, consumer_id)
        SELECT id, $2 FROM unnest($1) AS recorded(id) ORDER BY id
        """;

    // Without the array of the insert above, which costs an allocation in Npgsql.
    private const string OneMarkerSql = "INSERT INTO outbox.inbox_messages (message_id, consumer_id) VALUES ($1, $2)";

    private const string StoredSql = "SELECT message_id FROM outbox.inbox_messages WHERE message_id = ANY($1) AND consumer_id = $2";

    private readonly List<Guid> _messages = new(16);
    // Where each message ends in the two lists below.
    private readonly List<(int Commands, int Events)> _ends = new(16);
    private readonly List<NpgsqlBatchCommand> _commands = new(16);
    private readonly NpgsqlBatch _batch = new();
    // The inserts and deletes of scheduled messages, of which the recording uses the first ones. An insert with its nine parameters takes 2 KB.
    private readonly List<NpgsqlBatchCommand> _schedules = [], _cancels = [];
    private int _scheduled, _cancelled;
    private NpgsqlArrayWriteBuffer _events = writer.CreateBuffer();
    private readonly NpgsqlParameter<Guid> _oneMarkerId = new();
    private NpgsqlBatchCommand? _manyMarkers, _oneMarker;
    // The one of them that was sent last.
    private NpgsqlBatchCommand? _markers;
    private NpgsqlBatchCommand? _limit, _restore, _outbox;

    // As many as the statements of a handler (RecordedSqlPool).
    private const int MaxIdle = 256;

    /// <summary>The messages that were kept and have not left.</summary>
    internal int Count => _messages.Count;

    /// <summary>Replaces the content of <paramref name="ids"/> with the messages that were kept, in their order.</summary>
    internal void CopyMessagesTo(List<Guid> ids)
    {
        ids.Clear();
        ids.AddRange(_messages);
    }

    /// <summary>What is recorded, for a test of a handler. The messages are copies; the commands belong to the recording.</summary>
    internal (NpgsqlBatchCommand[] Commands, NpgsqlArrayWriteBuffer.Row[] Events, (DateTime DueAt, NpgsqlArrayWriteBuffer.Row Row)[] Scheduled, Guid[] Cancelled)
        Snapshot() => (
            [.. _commands.Where(command => !writer.IsScheduleInsert(command) && !writer.IsScheduleCancel(command))],
            _events.CopyRows(),
            [.. _commands.Where(writer.IsScheduleInsert).Select(NpgsqlOutboxWriter.ReadScheduled)],
            [.. _commands.Where(writer.IsScheduleCancel).Select(static command => ((NpgsqlParameter<Guid>)command.Parameters[0]).TypedValue)]);

    /// <summary>Whether the last <see cref="SendAsync"/> got a connection. Without one its error is no message's fault.</summary>
    internal bool Connected { get; private set; }

    // Anything else can end the transaction, or needs to run outside one. PostgreSQL and Npgsql refuse a second statement in one command.
    private static readonly string[] Allowed = ["INSERT", "UPDATE", "DELETE", "MERGE", "SELECT", "WITH"];

    /// <summary>Records a statement of the present message. The command belongs to the recording until <see cref="Clear"/>: one
    /// object for each statement, and its values do not change.</summary>
    /// <exception cref="ArgumentException">The text does not begin with INSERT, UPDATE, DELETE, MERGE, SELECT or WITH, the command is
    /// no text command, it has an error barrier, or it is recorded already.</exception>
    internal void Execute(NpgsqlBatchCommand command)
    {
        // The text is then a name, which Npgsql calls; a procedure can commit.
        if (command.CommandType != System.Data.CommandType.Text)
            ThrowHelper.ThrowArgumentException(nameof(command), "A recorded statement is SQL text. A procedure could commit a part of the group.");
        var text = command.CommandText.AsSpan().TrimStart();
        var end = text.IndexOfAnyExcept(Letters);
        var word = end < 0 ? text : text[..end];
        var allowed = false;
        foreach (var verb in Allowed) allowed |= word.Equals(verb, StringComparison.OrdinalIgnoreCase);
        if (!allowed)
            ThrowHelper.ThrowArgumentException(nameof(command), "A recorded statement begins with INSERT, UPDATE, DELETE, MERGE, SELECT or WITH, without a comment before it. The runtime commits it with the group.");
        if (command.AppendErrorBarrier == true)
            ThrowHelper.ThrowArgumentException(nameof(command), "An error barrier would commit a part of the group.");
        if (_commands.IndexOf(command) >= 0)
            ThrowHelper.ThrowArgumentException(nameof(command), "This command object is recorded already. Use one object for each statement.");
        _commands.Add(command);
    }

    private static readonly System.Buffers.SearchValues<char> Letters =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz_");

    /// <summary>Records an event of the present message and returns its id: <paramref name="eventId"/>, its own, or a new one.</summary>
    internal Guid Publish<T>(T message, Guid? eventId = null, OutboxPublishOptions? options = null) where T : notnull =>
        Publish(message, eventId, options, OutboxEventId.CurrentTraceParent(), null);

    /// <summary>As above, with the trace and, for an event without a correlation id, the correlation id of the present message.</summary>
    internal Guid Publish<T>(T message, Guid? eventId, OutboxPublishOptions? options, string? traceParent, Guid? correlationId) where T : notnull =>
        writer.Append(_events, message, eventId, options, nameof(Publish) + " one by one", traceParent, correlationId);

    /// <summary>Records a scheduled message of the present message, in the order of its statements, and returns its id.</summary>
    internal Guid Schedule<T>(T message, DateTimeOffset dueAt, OutboxPublishOptions? options, string? traceParent, Guid? correlationId) where T : notnull
    {
        if (_scheduled == _schedules.Count) _schedules.Add(new(writer.Sql.Schedule.Insert));
        var insert = _schedules[_scheduled];
        var id = writer.RecordScheduled(insert, message, dueAt, options, traceParent, correlationId);
        _scheduled++;
        _commands.Add(insert);
        return id;
    }

    /// <summary>Records that a scheduled message is cancelled if it is still there.</summary>
    internal void CancelScheduled(Guid id)
    {
        if (_cancelled == _cancels.Count) _cancels.Add(writer.RecordCancelScheduled(id));
        else ((NpgsqlParameter<Guid>)_cancels[_cancelled].Parameters[0]).TypedValue = id;
        _commands.Add(_cancels[_cancelled++]);
    }

    /// <summary>The handler of <paramref name="messageId"/> has returned: what was recorded since the last message belongs to it.</summary>
    /// <exception cref="ArgumentException">The id is empty, or was kept before: its marker would fail every send.</exception>
    internal void Keep(Guid messageId)
    {
        if (messageId == Guid.Empty || _messages.Contains(messageId))
            ThrowHelper.ThrowArgumentException(nameof(messageId), $"Message id {messageId} is empty or already in the group.");
        _messages.Add(messageId);
        _ends.Add((_commands.Count, _events.Count));
    }

    /// <summary>Drops what was recorded since the last message that was kept.</summary>
    internal void Forget()
    {
        var (commands, events) = End(_messages.Count - 1);
        _commands.RemoveRange(commands, _commands.Count - commands);
        _events.RemoveRange(events, _events.Count - events);
    }

    private (int Commands, int Events) End(int message) => message < 0 ? default : _ends[message];

    /// <summary>Commits every kept message. Without one it sends nothing. When it throws, nothing was kept, or the outcome is not
    /// known because the connection was lost; then the markers decide at the next delivery.</summary>
    /// <param name="source">Gives the connection. It needs <c>Include Failed Batched Command=true</c>.</param>
    /// <param name="ct">Cancels the batch.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask SendAsync(NpgsqlDataSource source, CancellationToken ct)
    {
        // A statement without a marker would run again at every delivery.
        Forget();
        if (_messages.Count == 0) return;
        Connected = false;
        await using (var connection = await OpenAsync(source, ct))
        {
            Connected = true;
            try
            {
                await ExecuteAsync(connection, ct);
            }
            catch (Exception e) when (e is not PostgresException)
            {
                await RetireAsync(source, connection);
                throw;
            }
        }
        if (_events.Count == 0) return;
        OutboxInstrumentation.CountEnqueued(_events.Count);
        writer.NotifyCommitted();
    }

    private static ValueTask<NpgsqlConnection> OpenAsync(NpgsqlDataSource source, CancellationToken ct) => Transaction.Current is null
        ? source.OpenConnectionAsync(ct)
        : ThrowHelper.ThrowInvalidOperationException<ValueTask<NpgsqlConnection>>("A recorded batch commits by itself and cannot run in a TransactionScope.");

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ExecuteAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var commands = _batch.BatchCommands;
        if (markerWaitMilliseconds is { } wait)
        {
            commands.Add(_limit ??= new(NpgsqlLockLimitedInsert<Guid>.LimitSql) { Parameters = { new NpgsqlParameter<int> { TypedValue = wait } } });
        }
        commands.Add(_markers = _messages.Count == 1 ? BindOneMarker() : BindMarkers());
        if (_limit is not null) commands.Add(_restore ??= new(NpgsqlLockLimitedInsert<Guid>.RestoreSql));
        foreach (var command in _commands) commands.Add(command);
        if (_events.Count > 0) commands.Add(_outbox = _events.BindRecorded());
        NpgsqlOutboxWriter.Unprepare(commands);
        _batch.Connection = connection;
        try
        {
            // Every result and the answer to the commit: disposing a reader would not throw all their errors. ExecuteNonQueryAsync does
            // the same, with one state machine more.
            await using var reader = await _batch.ExecuteReaderAsync(ct);
            while (await reader.NextResultAsync(ct)) { }
        }
        finally
        {
            _batch.Connection = null;
            commands.Clear();
        }
    }

    private NpgsqlBatchCommand BindOneMarker()
    {
        _oneMarkerId.TypedValue = _messages[0];
        return _oneMarker ??= new(OutboxSchemaName.In(OneMarkerSql, writer.Schema))
        {
            Parameters = { _oneMarkerId, new NpgsqlParameter<int> { TypedValue = consumerId } },
        };
    }

    private NpgsqlBatchCommand BindMarkers()
    {
        _manyMarkers ??= new(OutboxSchemaName.In(MarkerSql, writer.Schema))
        {
            Parameters =
            {
                new NpgsqlParameter<List<Guid>> { TypedValue = _messages, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid },
                new NpgsqlParameter<int> { TypedValue = consumerId },
            },
        };
        // Npgsql reads while it still sends, so an error of the server can come before a long list is sent.
        _manyMarkers.Parameters.MeasureListsAgain();
        return _manyMarkers;
    }

    // Npgsql 10.0.3 can leave the commands, and on an open connection also the statement, marked as being prepared; both then fail
    // for ever. So the commands go, and the server ends that one connection: Npgsql has no call for it but clearing the whole pool.
    private async Task RetireAsync(NpgsqlDataSource source, NpgsqlConnection connection)
    {
        Clear();
        _schedules.Clear();
        _cancels.Clear();
        _events.Dispose();
        _events = writer.CreateBuffer();
        _oneMarker?.Parameters.Clear(); // The next one takes the parameter of the id.
        _markers = _manyMarkers = _oneMarker = _limit = _restore = _outbox = null;
        if (connection.State != System.Data.ConnectionState.Open) return;
        try
        {
            await using var end = new NpgsqlCommand("SELECT pg_terminate_backend(pg_backend_pid())", connection) { CommandTimeout = 5 };
            await end.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            // The answer is the end of the connection.
        }
        // The server refused, or did not answer in time. Then the other idle connections go too.
        if (connection.State == System.Data.ConnectionState.Open) source.Clear();
    }

    /// <summary>Whether a message of the group was processed before.</summary>
    internal bool IsMarkerConflict(PostgresException error) =>
        error.SqlState == PostgresErrorCodes.UniqueViolation && IsMarkerError(error);

    /// <summary>Whether the marker insert failed, for any reason. Only its ids come from the messages.</summary>
    internal bool IsMarkerError(PostgresException error) => error.BatchCommand is { } failed && ReferenceEquals(failed, _markers);

    /// <summary>Whether a statement of the library on an outbox table failed. The insert of the events holds those of the whole group, so
    /// its error names no message; <see cref="OwnerOf"/> finds the one of a scheduled message.</summary>
    internal bool IsOutboxError(PostgresException error) => error.BatchCommand is NpgsqlBatchCommand failed
        && (ReferenceEquals(failed, _outbox) || writer.IsScheduleInsert(failed) || writer.IsScheduleCancel(failed));

    /// <summary>The position of the message whose statement failed, or -1 when the error names none.</summary>
    internal int OwnerOf(PostgresException error)
    {
        var command = error.BatchCommand is NpgsqlBatchCommand failed ? _commands.IndexOf(failed) : -1;
        return command < 0 ? -1 : _ends.FindIndex(end => end.Commands > command);
    }

    /// <summary>Takes a message out with its statements and events, and returns its id.</summary>
    internal Guid RemoveAt(int message)
    {
        var id = _messages[message];
        var (start, end) = (End(message - 1), _ends[message]);
        var (commands, events) = (end.Commands - start.Commands, end.Events - start.Events);
        _commands.RemoveRange(start.Commands, commands);
        _events.RemoveRange(start.Events, events);
        _messages.RemoveAt(message);
        _ends.RemoveAt(message);
        for (var i = message; i < _ends.Count; i++)
            _ends[i] = (_ends[i].Commands - commands, _ends[i].Events - events);
        return id;
    }

    /// <summary>After <see cref="IsMarkerConflict"/>: takes out every message that has a marker, and adds its id to <paramref name="stored"/>.</summary>
    internal async Task RemoveStoredAsync(NpgsqlDataSource source, List<Guid> stored, CancellationToken ct)
    {
        var before = stored.Count;
        await FindStoredAsync(source, [.. _messages], stored, ct);
        for (var i = before; i < stored.Count; i++) RemoveAt(_messages.IndexOf(stored[i]));
    }

    /// <summary>Adds each of <paramref name="messages"/> that has a marker to <paramref name="stored"/>.</summary>
    internal async Task FindStoredAsync(NpgsqlDataSource source, Guid[] messages, List<Guid> stored, CancellationToken ct)
    {
        await using var connection = await OpenAsync(source, ct);
        await using var select = new NpgsqlCommand(OutboxSchemaName.In(StoredSql, writer.Schema), connection)
        {
            Parameters = { new NpgsqlParameter<Guid[]> { TypedValue = messages }, new NpgsqlParameter<int> { TypedValue = consumerId } },
        };
        await using var reader = await select.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) stored.Add(reader.GetGuid(0));
    }

    /// <summary>Empties the recording for the next group.</summary>
    internal void Clear()
    {
        _messages.Clear();
        _ends.Clear();
        _commands.Clear();
        for (; _scheduled > 0; _scheduled--) NpgsqlOutboxWriter.ReleaseScheduled(_schedules[_scheduled - 1].Parameters);
        _cancelled = 0;
        foreach (var idle in (ReadOnlySpan<List<NpgsqlBatchCommand>>)[_schedules, _cancels])
            if (idle.Count > MaxIdle) idle.RemoveRange(MaxIdle, idle.Count - MaxIdle);
        if (_events.TryReset()) return;
        // Grown by one huge group.
        _events.Dispose();
        _events = writer.CreateBuffer();
    }

    public void Dispose()
    {
        _events.Dispose();
        _batch.Dispose();
    }
}
