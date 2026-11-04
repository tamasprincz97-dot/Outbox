using System.Data;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;

namespace Outbox.Tuning;

/// <summary>Benchmark-only, single-use batch. The original connection and transaction own every outcome.</summary>
internal sealed class RowLockOutboxStore : IOutboxStore, IAsyncDisposable
{
    private const string ReadSql = """
        SELECT id, type_id, octet_length(content), content, retry_count
        FROM outbox.outbox_messages
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
          AND (leased_until IS NULL OR leased_until < clock_timestamp())
          AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
        ORDER BY occurred_on_utc, id LIMIT $1 FOR UPDATE SKIP LOCKED
        """;
    private readonly NpgsqlDataSource _source;
    private readonly HashSet<Guid> _owned = [];
    private readonly HashSet<Guid> _recorded = [];
    private readonly List<(NpgsqlBatchCommand Command, int Expected)> _outcomes = [];
    private NpgsqlConnection? _connection;
    private NpgsqlTransaction? _transaction;
    private string? _token;
    private bool _finished;

    internal RowLockOutboxStore(NpgsqlDataSource source, OutboxOptions options,
        bool publishAfterCommit = false, bool singleDispatcher = false)
    {
        if (publishAfterCommit || singleDispatcher || options.ConcurrentBatches != 1)
            throw new ArgumentException("Row-lock prototype requires polling, singleDispatcher=false and ConcurrentBatches=1.");
        _source = source;
    }

    public async ValueTask<OutboxMessageBatch> ClaimAsync(int batchSize, string claimToken, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        if (_token is not null || _finished) throw new InvalidOperationException("Use one row-lock store per batch.");
        _token = claimToken;
        _connection = await _source.OpenConnectionAsync(ct);
        _transaction = await _connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var batch = new OutboxMessageBatch(batchSize);
        try
        {
            await using var command = new NpgsqlCommand(ReadSql, _connection, _transaction);
            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = batchSize });
            await command.PrepareAsync(ct);
            await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct))
                await NpgsqlOutboxStore.ReadBatchAsync(reader, batch, ct);
            for (var i = 0; i < batch.Count; i++) _owned.Add(batch[i].Id);
            return batch;
        }
        catch { batch.Dispose(); throw; }
    }

    public ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default)
    {
        Record(messageIds.Span, claimToken, ct);
        if (!messageIds.IsEmpty)
        {
            var command = new NpgsqlBatchCommand("""
                UPDATE outbox.outbox_messages
                SET processed_on_utc = clock_timestamp(), locked_by = NULL, leased_until = NULL
                WHERE id = ANY($1) AND processed_on_utc IS NULL
                """);
            // Dispatcher returns its scratch arrays before finalization: every deferred parameter owns a copy.
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = messageIds.ToArray() });
            _outcomes.Add((command, messageIds.Length));
        }
        return ValueTask.FromResult(messageIds.Length); // Provisional until CommitAsync succeeds.
    }

    public ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string claimToken, TimeSpan[] retryIntervals, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(retryIntervals);
        ArgumentOutOfRangeException.ThrowIfZero(retryIntervals.Length);
        ValidateToken(claimToken, ct);
        var command = new NpgsqlBatchCommand("""
            UPDATE outbox.outbox_messages m
            SET retry_count = r.count + 1, error = r.error,
                next_retry_at = CASE WHEN r.count + 1 >= $5 THEN NULL ELSE clock_timestamp() + r.delay END,
                failed_permanently_on_utc = CASE WHEN r.count + 1 >= $5 THEN clock_timestamp() ELSE NULL END,
                locked_by = NULL, leased_until = NULL
            FROM unnest($1::uuid[], $2::integer[], $3::text[], $4::interval[]) AS r(id, count, error, delay)
            WHERE m.id = r.id AND m.processed_on_utc IS NULL
            """);
        var ids = new Guid[failures.Length];
        var counts = new int[failures.Length];
        var errors = new string[failures.Length];
        var delays = new TimeSpan[failures.Length];
        for (var i = 0; i < failures.Length; i++)
        {
            var failure = failures.Span[i];
            ArgumentOutOfRangeException.ThrowIfNegative(failure.RetryCount);
            ArgumentNullException.ThrowIfNull(failure.Error);
            ids[i] = failure.Id;
            counts[i] = failure.RetryCount;
            errors[i] = OutboxErrorText.ForStorage(failure.Error);
            delays[i] = retryIntervals[Math.Min(failure.RetryCount, retryIntervals.Length - 1)];
        }
        Record(ids, claimToken, ct);
        if (ids.Length > 0)
        {
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = ids });
            command.Parameters.Add(new NpgsqlParameter<int[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, TypedValue = counts });
            command.Parameters.Add(new NpgsqlParameter<string[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, TypedValue = errors });
            command.Parameters.Add(new NpgsqlParameter<TimeSpan[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Interval, TypedValue = delays });
            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = retryIntervals.Length });
            _outcomes.Add((command, ids.Length));
        }
        return ValueTask.FromResult(ids.Length);
    }

    public ValueTask<int> ReleaseAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default)
    {
        Record(messageIds.Span, claimToken, ct);
        return ValueTask.FromResult(messageIds.Length); // Ending the transaction releases these unchanged rows.
    }

    public async ValueTask<int> RenewAsync(string claimToken, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        ValidateToken(claimToken, ct);
        await using var command = new NpgsqlCommand("SELECT 1", _connection, _transaction);
        await command.ExecuteScalarAsync(ct);
        return _owned.Count;
    }

    internal async Task CommitAsync(CancellationToken ct = default)
    {
        ValidateToken(_token!, ct);
        if (_recorded.Count != _owned.Count) throw new InvalidOperationException("Every acquired row needs an outcome before commit.");
        if (_owned.Count == 0)
        {
            await _transaction!.RollbackAsync(ct);
            _finished = true;
            return;
        }
        await using var batch = new NpgsqlBatch(_connection, _transaction);
        foreach (var outcome in _outcomes) batch.BatchCommands.Add(outcome.Command);
        // An aborted transaction must throw before COMMIT can silently become ROLLBACK,
        // including a release-only batch with no UPDATE commands.
        batch.BatchCommands.Add(new NpgsqlBatchCommand("SELECT 1"));
        batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
        await batch.ExecuteNonQueryAsync(ct);
        foreach (var (command, expected) in _outcomes)
            if (command.RecordsAffected != expected)
                throw new InvalidOperationException($"Row-lock outcome affected {command.RecordsAffected} rows; expected {expected}. No acknowledgements are returned.");
        _finished = true;
    }

    // Used only by the failure checks: it never replaces or reconnects the owning session.
    internal NpgsqlConnection Connection => _connection ?? throw new InvalidOperationException("No acquired batch.");
    internal NpgsqlTransaction Transaction => _transaction ?? throw new InvalidOperationException("No acquired batch.");

    private void Record(ReadOnlySpan<Guid> ids, string token, CancellationToken ct)
    {
        ValidateToken(token, ct);
        foreach (var id in ids)
            if (!_owned.Contains(id) || !_recorded.Add(id)) throw new InvalidOperationException("Outcome does not uniquely belong to this batch.");
    }

    private void ValidateToken(string token, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_finished || _transaction is null || _token != token)
            throw new InvalidOperationException("The original row-lock transaction does not own this outcome.");
    }

    public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException("Benchmark-only dispatch store.");
    public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException("Benchmark-only dispatch store.");

    public async ValueTask DisposeAsync()
    {
        try
        {
            // Npgsql rolls an unfinished transaction back; disposal never commits provisional outcomes.
            if (_transaction is not null) await _transaction.DisposeAsync();
        }
        finally { if (_connection is not null) await _connection.DisposeAsync(); }
        _finished = true;
    }
}
