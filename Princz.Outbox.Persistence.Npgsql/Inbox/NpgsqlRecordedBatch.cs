using System.Runtime.CompilerServices;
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
/// <para>There is no BEGIN and no COMMIT: one Sync ends the batch, so PostgreSQL runs it as one implicit transaction. The
/// markers go first and without ON CONFLICT, so an existing one fails the whole batch. A marker in another open transaction makes
/// the batch wait for that one's outcome. The ids go in order, so two groups cannot deadlock on their markers.</para>
/// <para>After a <see cref="PostgresException"/> of a statement the recording is complete: take a message out with
/// <see cref="RemoveAt"/> or <see cref="RemoveStoredAsync"/> and send again. After a lost connection dispose this object and its
/// commands, which Npgsql can leave marked as being prepared (<see cref="NpgsqlLockLimitedInsert{TKey}"/>).</para>
/// <para>The connection needs <c>Include Failed Batched Command=true</c>; without it no error names its message. Nothing is
/// prepared explicitly, so the commands move between connections; <c>Max Auto Prepare</c> prepares them.</para>
/// </remarks>
/// <param name="writer">Serializes the events, and wakes the dispatcher after the commit.</param>
/// <param name="consumerId">The consumer half of the dedup key.</param>
internal sealed class NpgsqlRecordedBatch(NpgsqlOutboxWriter writer, int consumerId) : IDisposable
{
    /// <summary>The marker insert, for the default schema. The same key as <see cref="NpgsqlInboxInsertMany.Sql"/>, and a conflict is an error.</summary>
    private const string MarkerSql = """
        INSERT INTO outbox.inbox_messages (message_id, consumer_id)
        SELECT id, $2 FROM unnest($1) AS recorded(id) ORDER BY id
        """;

    private const string StoredSql = "SELECT message_id FROM outbox.inbox_messages WHERE message_id = ANY($1) AND consumer_id = $2";

    private readonly List<Guid> _messages = new(16);
    // Where each message ends in the two lists below.
    private readonly List<(int Commands, int Events)> _ends = new(16);
    private readonly List<NpgsqlBatchCommand> _commands = new(16);
    private readonly NpgsqlBatch _batch = new();
    private NpgsqlArrayWriteBuffer _events = writer.CreateBuffer();
    private NpgsqlBatchCommand? _markers;

    /// <summary>The messages that were kept and have not left.</summary>
    internal int Count => _messages.Count;

    /// <summary>Records a statement of the present message. The command is the caller's, unchanged until <see cref="Clear"/>.</summary>
    internal void Execute(NpgsqlBatchCommand command) => _commands.Add(command);

    /// <summary>Records an event of the present message and returns its id: <paramref name="eventId"/>, its own, or a new one.</summary>
    internal Guid Publish<T>(T message, Guid? eventId = null, OutboxPublishOptions? options = null) where T : notnull =>
        writer.Append(_events, message, eventId, options, nameof(Publish) + " one by one");

    /// <summary>The handler of <paramref name="messageId"/> has returned: what was recorded since the last message belongs to it.</summary>
    internal void Keep(Guid messageId)
    {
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
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask SendAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        // A statement without a marker would run again at every delivery.
        Forget();
        if (_messages.Count == 0) return;
        var commands = _batch.BatchCommands;
        commands.Add(_markers ??= new(OutboxSchemaName.In(MarkerSql, writer.Schema))
        {
            Parameters =
            {
                new NpgsqlParameter<List<Guid>> { TypedValue = _messages, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid },
                new NpgsqlParameter<int> { TypedValue = consumerId },
            },
        });
        foreach (var command in _commands) commands.Add(command);
        if (_events.Count > 0) commands.Add(_events.BindRecorded());
        _batch.Connection = connection;
        try
        {
            // Reads every result and the answer to the commit; disposing a reader would not throw all their errors.
            await _batch.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _batch.Connection = null;
            commands.Clear();
        }
        if (_events.Count == 0) return;
        OutboxInstrumentation.CountEnqueued(_events.Count);
        writer.NotifyCommitted();
    }

    /// <summary>Whether a message of the group was processed before.</summary>
    internal bool IsMarkerConflict(PostgresException error) =>
        error.SqlState == PostgresErrorCodes.UniqueViolation && error.BatchCommand is { } failed && ReferenceEquals(failed, _markers);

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
    internal async Task RemoveStoredAsync(NpgsqlConnection connection, List<Guid> stored, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand(OutboxSchemaName.In(StoredSql, writer.Schema), connection)
        {
            Parameters = { new NpgsqlParameter<Guid[]> { TypedValue = [.. _messages] }, new NpgsqlParameter<int> { TypedValue = consumerId } },
        };
        await using var reader = await select.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            stored.Add(RemoveAt(_messages.IndexOf(reader.GetGuid(0))));
    }

    /// <summary>Empties the recording for the next group.</summary>
    internal void Clear()
    {
        _messages.Clear();
        _ends.Clear();
        _commands.Clear();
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
