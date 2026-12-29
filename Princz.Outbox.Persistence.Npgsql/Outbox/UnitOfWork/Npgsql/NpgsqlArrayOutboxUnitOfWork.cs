using System.Data;
using System.Runtime.CompilerServices;
using DotNext.Buffers;
using Microsoft.Extensions.ObjectPool;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>Writes a transaction's messages with one typed, positional UNNEST insert.</summary>
public sealed class NpgsqlArrayOutboxUnitOfWork : INpgsqlOutboxUnitOfWork
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;
    private readonly IOutboxSerializer _serializer;
    // The pooled buffer's: it holds the payloads, so a unit allocates no writer of its own.
    private readonly BufferWriter<byte> _writer;
    private readonly TimeProvider _timeProvider;
    private readonly IOutboxNotifier? _notifier;
    private readonly TimeSpan _maxIdClockSkew;
    private readonly TimeSpan? _maxIdAge;
    // Null when the caller passes no pool; the buffer is then disposed with the unit.
    private readonly ObjectPool<NpgsqlArrayWriteBuffer>? _pool;
    private readonly NpgsqlArrayWriteBuffer _buffer;
    private readonly OutboxWriterLifetime _lifetime = new();
    private long _idUpperMs;

    /// <summary>Sends COMMIT in the insert's round trip. See <see cref="OutboxOptions.CommitWithInsert"/>.</summary>
    internal bool CommitWithInsert { get; init; }

    public NpgsqlConnection Connection { get { _lifetime.EnsureActive(); return _connection; } }
    public NpgsqlTransaction Transaction { get { _lifetime.EnsureActive(); return _transaction; } }

    internal NpgsqlArrayOutboxUnitOfWork(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IOutboxSerializer serializer,
        TimeProvider timeProvider, IOutboxNotifier? notifier, ObjectPool<NpgsqlArrayWriteBuffer>? pool, OutboxLayoutSql sql,
        TimeSpan? maxIdClockSkew = null, TimeSpan? maxIdAge = null)
    {
        _connection = connection;
        _transaction = transaction;
        _serializer = serializer;
        _timeProvider = timeProvider;
        _notifier = notifier;
        _pool = pool;
        _maxIdClockSkew = maxIdClockSkew ?? OutboxOptions.DefaultMaxIdClockSkew;
        _maxIdAge = maxIdAge;
        // The pool, when given, builds buffers for the same layout.
        _buffer = pool?.Get() ?? new NpgsqlArrayWriteBuffer(sql);
        _writer = _buffer.Payload;
    }

    public void AddOutboxMessage<T>(T message) where T : IOutboxEvent
    {
        _lifetime.EnsureActive();
        MessageTypeHelper.EnsureExactType(message);
        var id = OutboxEventId.ForEnqueue(message, _timeProvider, _maxIdClockSkew, _maxIdAge, ref _idUpperMs);
        var offset = _writer.WrittenCount;
        var serializer = _serializer.For(typeof(T));
        var encoding = serializer.Serialize(message, _writer);
        _buffer.Add(id, MessageTypeHelper.GetIdFromType<T>(),
            offset, _writer.WrittenCount - offset, encoding, serializer.Format, OutboxEventId.CurrentTraceParent(),
            OutboxEventId.CorrelationOf(message, serializer), OutboxEventId.MetadataOf(message, serializer));
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask CommitAsync(CancellationToken ct = default)
    {
        // A canceled token leaves the unit active, as it did when commits waited on a semaphore.
        ct.ThrowIfCancellationRequested();
        var started = _lifetime.BeginCommit();
        try
        {
            if (_buffer.Count > 0)
            {
                var command = _buffer.Bind(_connection, _transaction, _writer.WrittenMemory, CommitWithInsert);
                await command.EnsurePreparedAsync(ct);
                try
                {
                    // The insert and any combined COMMIT return no rows, so Npgsql reads both before returning the reader.
                    await using (await command.ExecuteReaderAsync(ct)) { }
                }
                catch (Exception ex) when (CommitWithInsert && NpgsqlOutboxCommit.IsUnknown(ex, _transaction))
                {
                    throw new OutboxCommitUnknownException([], ex);
                }
            }
            // An insert fails by itself in a transaction that PostgreSQL has aborted; without one the commit needs the check.
            if (_buffer.Count == 0 || !CommitWithInsert) await NpgsqlOutboxCommit.CommitAsync(_transaction, ct);
            _lifetime.Committed(_notifier, _buffer.Count, started);
        }
        catch { _lifetime.CommitFailed(); throw; }
    }

    /// <summary>
    /// Runs <paramref name="business"/> and the outbox insert in one round trip, checks that the command affected
    /// <paramref name="expectedRows"/> rows, and then commits: two round trips in all, where running the command on
    /// <see cref="Connection"/> before <see cref="CommitAsync(CancellationToken)"/> takes three by default. Commands run on
    /// <see cref="Connection"/> and <see cref="Transaction"/> before this call stay in the transaction.
    /// </summary>
    /// <remarks>
    /// <para>The command text must be constant: each text stays prepared on its connection, so put the values in parameters.
    /// Rows the command returns cannot be read; run such a command on <see cref="Connection"/> and <see cref="Transaction"/>
    /// instead. A SELECT, or a WITH that ends in SELECT, counts as -1: Npgsql reports no affected rows for it.</para>
    /// <para>When the count differs, nothing is committed and <see cref="DBConcurrencyException"/> names both numbers;
    /// disposing the unit rolls the transaction back. The same command object may be passed again to a later unit.</para>
    /// <para><see cref="OutboxOptions.CommitWithInsert"/> does not apply here: COMMIT is sent on its own, after the check, so a
    /// connection lost during the batch leaves nothing committed. A connection lost during COMMIT leaves the outcome unknown,
    /// as with <see cref="CommitAsync(CancellationToken)"/>.</para>
    /// <para>The unit is this type when the provider writes with <see cref="OutboxWriterMode.Array"/>, the default: cast the
    /// unit that <see cref="IOutboxUnitOfWorkProvider.CreateUnitOfWorkAsync"/> returns.</para>
    /// </remarks>
    /// <exception cref="DBConcurrencyException">The command affected another number of rows than
    /// <paramref name="expectedRows"/>.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask CommitAsync(NpgsqlBatchCommand business, int expectedRows, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(business);
        ct.ThrowIfCancellationRequested();
        var started = _lifetime.BeginCommit();
        try
        {
            // A command prepared in an earlier unit keeps the statement name of that unit's connection, which can name another
            // statement here; assigning its text drops that statement (NpgsqlPreparation).
#pragma warning disable S1656 // Deliberate: the setter is what drops the prepared statement.
            business.CommandText = business.CommandText;
#pragma warning restore S1656
            int rows;
            await using (var batch = new NpgsqlBatch(_connection, _transaction) { BatchCommands = { business } })
            {
                if (_buffer.Count > 0) batch.BatchCommands.Add(_buffer.BindBatchCommand(_writer.WrittenMemory));
                await batch.PrepareAsync(ct);
                // Reads every result and throws the insert's error or timeout. Disposing a reader is not enough after a command
                // that returns rows: the dispose reads the insert's result too, but it swallows a timeout and a cancellation.
                await batch.ExecuteNonQueryAsync(ct);
                rows = business.RecordsAffected;
            }
            if (rows != expectedRows)
                throw new DBConcurrencyException($"The business command affected {rows} row(s), not the {expectedRows} expected. Nothing was committed.");
            await NpgsqlOutboxCommit.CommitAsync(_transaction, ct);
            _lifetime.Committed(_notifier, _buffer.Count, started);
        }
        catch { _lifetime.CommitFailed(); throw; }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask DisposeAsync()
    {
        // Waits for a commit in progress, which still writes the payloads.
        if (!await _lifetime.BeginDisposeAsync()) return;
        try { await _transaction.DisposeAsync(); }
        finally
        {
            try { await _connection.DisposeAsync(); }
            finally
            {
                // The reset drops the command's hold on the payloads before it returns their memory.
                if (_pool is null) _buffer.Dispose();
                else _pool.Return(_buffer);
            }
        }
    }
}

