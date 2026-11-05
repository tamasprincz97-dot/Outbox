using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using Princz.Outbox.Logging;
using System.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>
/// One active dispatcher per database: the holder of a session advisory lock reads with a plain SELECT, so a claim commits nothing.
/// </summary>
/// <remarks>
/// The holder keeps one connection for as long as it holds the lock and runs every read and write on it. A lost session
/// therefore loses the lock and fails those writes together, so a replaced holder cannot complete rows. Other instances
/// read nothing until the lock frees. Rows sent but not completed when a holder is lost are sent again by the next one.
/// A read proves nothing about writes, so an outcome that fails to save is kept and saved before the next read, which stops
/// a database that rejects writes from causing endless republishing.
/// Needs a direct or session-pooled connection, because a transaction-mode pooler does not keep the session. Every
/// instance must use this store: a claiming dispatcher takes no lock, so running both can send a row twice.
/// ponytail: one dispatch at a time per store, which the background worker does. Concurrent dispatches read the same rows.
/// </remarks>
public sealed class NpgsqlSingleDispatcherOutboxStore(NpgsqlDataSource dataSource, ILogger<NpgsqlSingleDispatcherOutboxStore>? logger = null)
    : IOutboxStore, IDisposable, IAsyncDisposable
{
    private const string LockKey = "7203114";
    private const string ReadSql = """
        SELECT id, type_id, octet_length(content), content, retry_count
        FROM outbox.outbox_messages
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
          AND (leased_until IS NULL OR leased_until < clock_timestamp())
          AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
        ORDER BY occurred_on_utc, id LIMIT $1
        """;
    // The lease conditions leave a claiming dispatcher's live lease alone during a rolling deployment.
    private const string CompleteSql = """
        UPDATE outbox.outbox_messages SET processed_on_utc = clock_timestamp(), locked_by = NULL, leased_until = NULL
        WHERE id = ANY($1) AND processed_on_utc IS NULL AND (leased_until IS NULL OR leased_until < clock_timestamp())
        """;
    private const string RetrySql = """
        UPDATE outbox.outbox_messages m
        SET retry_count = r.count + 1, error = r.error,
            next_retry_at = CASE WHEN r.count + 1 >= $5 THEN NULL ELSE clock_timestamp() + r.delay END,
            failed_permanently_on_utc = CASE WHEN r.count + 1 >= $5 THEN clock_timestamp() ELSE NULL END,
            locked_by = NULL, leased_until = NULL
        FROM unnest($1::uuid[], $2::integer[], $3::text[], $4::interval[]) AS r(id, count, error, delay)
        WHERE m.id = r.id AND m.processed_on_utc IS NULL AND (m.leased_until IS NULL OR m.leased_until < clock_timestamp())
        """;
    // Without the keepalives the server only notices a client whose host died after its default of about two hours, which holds the lock that long.
    // These are one command so a failing SET cannot leave the lock taken.
    private const string AcquireSql = $"SET tcp_keepalives_idle = 30; SET tcp_keepalives_interval = 5; SET tcp_keepalives_count = 3; SELECT pg_try_advisory_lock({LockKey})";

    private readonly ILogger _logger = logger ?? NullLogger<NpgsqlSingleDispatcherOutboxStore>.Instance;
    private readonly NpgsqlOutboxStore _administration = new(RequireHeadroom(dataSource));
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly NpgsqlCommand _read = NpgsqlOutboxStore.Command(ReadSql, NpgsqlOutboxStore.Integer());
    private readonly NpgsqlCommand _complete = NpgsqlOutboxStore.Command(CompleteSql, NpgsqlOutboxStore.GuidList());
    private readonly NpgsqlCommand _retry = NpgsqlOutboxStore.Command(RetrySql, NpgsqlOutboxStore.GuidList(), NpgsqlOutboxStore.IntList(), NpgsqlOutboxStore.StringList(), NpgsqlOutboxStore.IntervalList(), NpgsqlOutboxStore.Integer());
    private NpgsqlConnection? _holder;
    private Guid[]? _unsavedCompletions;
    private (OutboxRetry[] Failures, TimeSpan[] Intervals)? _unsavedRetries;
    private int _claimed;
    private int _disposed;

    /// <summary>The holder keeps one connection indefinitely, so a pool of one leaves none for dead-letter reads, replay or a writer sharing the source.</summary>
    internal static NpgsqlDataSource RequireHeadroom(NpgsqlDataSource dataSource)
    {
        var settings = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString);
        if (settings.Pooling && settings.MaxPoolSize < 2)
            ThrowHelper.ThrowArgumentException(nameof(dataSource), $"Single-dispatcher mode needs a Maximum Pool Size of at least 2, because the lock holder keeps one connection. This data source has {settings.MaxPoolSize}.");
        return dataSource;
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

    public async ValueTask<OutboxMessageBatch> ClaimAsync(int batchSize, string claimToken, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            var batch = new OutboxMessageBatch(batchSize);
            try
            {
                if (_holder is null && !await TryAcquireAsync(ct).ConfigureAwait(false)) return batch;
                await SaveUnsavedOutcomesAsync(ct).ConfigureAwait(false);
                _read.Connection = _holder;
                ((NpgsqlParameter<int>)_read.Parameters[0]).TypedValue = batchSize;
                await _read.PrepareAsync(ct).ConfigureAwait(false);
                await using var reader = await _read.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
                await NpgsqlOutboxStore.ReadBatchAsync(reader, batch, ct).ConfigureAwait(false);
                _claimed = batch.Count;
                return batch;
            }
            catch { batch.Dispose(); throw; }
        }
        catch (Exception ex) { DropIfLost(ex); throw; }
        finally { _gate.Release(); }
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

    public async ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default)
    {
        if (messageIds.IsEmpty) { ThrowIfDisposed(); return 0; }
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            RequireHolder();
            return await SaveCompletionsAsync(messageIds, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!DropIfLost(ex) && _holder is not null) _unsavedCompletions = [.. _unsavedCompletions ?? [], .. messageIds.Span];
            throw;
        }
        finally { _gate.Release(); }
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

    public async ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string claimToken, TimeSpan[] retryIntervals, CancellationToken ct = default)
    {
        if (failures.IsEmpty) { ThrowIfDisposed(); return 0; }
        ArgumentNullException.ThrowIfNull(retryIntervals);
        ArgumentOutOfRangeException.ThrowIfZero(retryIntervals.Length);
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            RequireHolder();
            return await SaveRetriesAsync(failures, retryIntervals, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!DropIfLost(ex) && _holder is not null) _unsavedRetries = (failures.ToArray(), retryIntervals);
            throw;
        }
        finally { _gate.Release(); }
    }

    /// <summary>A live session is what ownership means here, so this proves the session and reports the batch it read.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> RenewAsync(string claimToken, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            if (_holder is null) return 0;
            await using var ping = new NpgsqlCommand("SELECT 1", _holder);
            await ping.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return _claimed;
        }
        catch (Exception ex) { DropIfLost(ex); throw; }
        finally { _gate.Release(); }
    }

    /// <summary>A read leaves no mark on a row, so there is nothing to undo: the next read returns it.</summary>
    public ValueTask<int> ReleaseAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default) => ValueTask.FromResult(messageIds.Length);

    public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => _administration.GetDeadLettersAsync(limit, ct);

    /// <summary>Works on any instance, holding the lock or not.</summary>
    public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => _administration.ReplayAsync(id, ct);
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

    private async ValueTask<int> SaveCompletionsAsync(ReadOnlyMemory<Guid> messageIds, CancellationToken ct)
    {
        var ids = ((NpgsqlParameter<List<Guid>>)_complete.Parameters[0]).TypedValue!;
        try
        {
            _complete.Connection = _holder;
            foreach (var id in messageIds.Span) ids.Add(id);
            await _complete.PrepareAsync(ct).ConfigureAwait(false);
            return await _complete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { ids.Clear(); }
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

    private async ValueTask<int> SaveRetriesAsync(ReadOnlyMemory<OutboxRetry> failures, TimeSpan[] retryIntervals, CancellationToken ct)
    {
        try
        {
            _retry.Connection = _holder;
            NpgsqlOutboxStore.AddRetries(_retry, failures, retryIntervals);
            ((NpgsqlParameter<int>)_retry.Parameters[4]).TypedValue = retryIntervals.Length;
            await _retry.PrepareAsync(ct).ConfigureAwait(false);
            return await _retry.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ((NpgsqlParameter<List<Guid>>)_retry.Parameters[0]).TypedValue!.Clear();
            ((NpgsqlParameter<List<int>>)_retry.Parameters[1]).TypedValue!.Clear();
            ((NpgsqlParameter<List<string>>)_retry.Parameters[2]).TypedValue!.Clear();
            ((NpgsqlParameter<List<TimeSpan>>)_retry.Parameters[3]).TypedValue!.Clear();
        }
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]

    private async ValueTask SaveUnsavedOutcomesAsync(CancellationToken ct)
    {
        if (_unsavedCompletions is { } completions)
        {
            await SaveCompletionsAsync(completions, ct).ConfigureAwait(false);
            _unsavedCompletions = null;
        }
        if (_unsavedRetries is { } retries)
        {
            await SaveRetriesAsync(retries.Failures, retries.Intervals, ct).ConfigureAwait(false);
            _unsavedRetries = null;
        }
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

    private async ValueTask<bool> TryAcquireAsync(CancellationToken ct)
    {
        var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var held = false;
        try
        {
            await using var acquire = new NpgsqlCommand(AcquireSql, connection);
            held = (bool)(await acquire.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
            if (held)
            {
                _holder = connection;
                OutboxLogger.LogDispatchLockAcquired(_logger);
            }
            return held;
        }
        catch
        {
            // Cancelling can abandon a command the server still ran, so the lock may be taken.
            await UnlockAsync(connection).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (!held) await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>A pooled connection resets only when reused, so closing alone would keep the lock.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask UnlockAsync(NpgsqlConnection connection)
    {
        try
        {
            await using var unlock = new NpgsqlCommand($"SELECT pg_advisory_unlock({LockKey})", connection);
            await unlock.ExecuteScalarAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException) { OutboxLogger.LogDispatchLockEnded(_logger, ex); }
    }

    private void RequireHolder()
    {
        if (_holder is null) ThrowHelper.ThrowInvalidOperationException("The outbox dispatch lock was lost, so another instance may be sending these messages.");
    }

    private bool DropIfLost(Exception ex)
    {
        if (_holder is null || _holder.FullState is not (ConnectionState.Broken or ConnectionState.Closed)) return false;
        OutboxLogger.LogDispatchLockLost(_logger, ex);
        _holder.Dispose();
        _holder = null;
        _claimed = 0;
        // The next holder reads these rows again, so their old outcomes no longer apply.
        _unsavedCompletions = null;
        _unsavedRetries = null;
        return true;
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]

    private async ValueTask EnterAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        // A caller queued behind Dispose would otherwise take the lock after it finished.
        if (Volatile.Read(ref _disposed) != 0) { _gate.Release(); ThrowIfDisposed(); }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_holder is { } holder)
            {
                _holder = null;
                await UnlockAsync(holder).ConfigureAwait(false);
                await holder.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
        _read.Dispose(); _complete.Dispose(); _retry.Dispose();
        await _administration.DisposeAsync().ConfigureAwait(false);
    }
}
