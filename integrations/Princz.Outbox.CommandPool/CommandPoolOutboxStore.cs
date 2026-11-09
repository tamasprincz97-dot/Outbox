using System.Buffers;
using System.Data;
using System.Runtime.CompilerServices;
using global::NpgsqlCommandPool;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>
/// Optional prepared-slot adapter for short, independently committed dispatch operations.
/// The caller owns the data source. Producer and inbox business transactions use their own paths.
/// </summary>
public sealed class CommandPoolOutboxStore : IOutboxStore, IDisposable, IAsyncDisposable
{
    private readonly PreparedCommandPool<ClaimSlot> _claim;
    private readonly PreparedCommandPool<CompleteSlot> _complete;
    private readonly PreparedCommandPool<RetrySlot> _retry;
    private readonly PreparedCommandPool<RenewSlot> _renew;
    private readonly NpgsqlPooledOutboxStore _administration;
    private int _disposed;

    public CommandPoolOutboxStore(NpgsqlDataSource dataSource, CommandPoolOutboxStoreOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        options ??= new CommandPoolOutboxStoreOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxRetainedPerCommand);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MinRetainedPerCommand);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxRetainedBatchCapacity);
        var maxConnections = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).MaxPoolSize;
        var budget = options.RetentionBudget ?? (maxConnections == 1 ? new RetentionBudget(0) : RetentionBudget.For(dataSource));
        if (budget.Capacity >= maxConnections)
            CommunityToolkit.Diagnostics.ThrowHelper.ThrowArgumentOutOfRangeException(nameof(options), "The retention budget must leave at least one connection available for business work.");

        PreparedCommandPoolOptions PoolOptions() => new()
        {
            MaxRetained = options.MaxRetainedPerCommand,
            MinRetained = options.MinRetainedPerCommand,
            RetentionBudget = budget,
            IdleTimeout = options.IdleTimeout,
            MaxBrokenConnectionRetries = 0,
            ClearReferenceValuesOnReturn = true
        };

        var maxCapacity = options.MaxRetainedBatchCapacity;
        _claim = new(dataSource, static () => new ClaimSlot(), PoolOptions());
        _complete = new(dataSource, () => new CompleteSlot(maxCapacity), PoolOptions());
        _retry = new(dataSource, () => new RetrySlot(maxCapacity), PoolOptions());
        _renew = new(dataSource, static () => new RenewSlot(), PoolOptions());
        _administration = new NpgsqlPooledOutboxStore(dataSource);
    }

    /// <summary>Currently idle prepared connections owned by this adapter, for diagnostics.</summary>
    public int RetainedConnectionCount => _claim.RetainedCount + _complete.RetainedCount + _retry.RetainedCount + _renew.RetainedCount;

    /// <summary>Opens the configured minimum slots. With the default zero minimum, calls prepare on demand.</summary>
    public async ValueTask WarmUpAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await _claim.RefillAsync(ct).ConfigureAwait(false);
        await _complete.RefillAsync(ct).ConfigureAwait(false);
        await _retry.RefillAsync(ct).ConfigureAwait(false);
        await _renew.RefillAsync(ct).ConfigureAwait(false);
    }

    public ValueTask<OutboxMessageBatch> ClaimAsync(int batchSize, string claimToken, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        ValidateLease(claimToken, leaseDuration);
        return _claim.ExecuteAsync((batchSize, claimToken, leaseDuration),
            static (slot, state, token) => ReadClaimAsync(slot, state.batchSize, state.claimToken, state.leaseDuration, token), ct);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<OutboxMessageBatch> ReadClaimAsync(ClaimSlot slot, int size, string claimToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        slot.Bind(claimToken, leaseDuration, size);
        var batch = new OutboxMessageBatch(size);
        try
        {
            // Read payloads sequentially into caller-owned pooled buffers. No reader, slot or
            // transaction escapes this callback; broker publication happens after it returns.
            await using var reader = await slot.Command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetGuid(0);
                var type = reader.GetInt32(1);
                var length = reader.GetInt32(2);
                var payload = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    await using (var stream = reader.GetStream(3))
                        await stream.ReadExactlyAsync(payload.AsMemory(0, length), ct).ConfigureAwait(false);
                    batch.Add(id, type, payload, length, reader.GetInt32(4));
                }
                catch { ArrayPool<byte>.Shared.Return(payload); throw; }
            }
            // Consume completion while exceptions can propagate, before returning a claim.
            while (await reader.NextResultAsync(ct).ConfigureAwait(false)) { }
            return batch;
        }
        catch { batch.Dispose(); throw; }
    }

    public ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (messageIds.IsEmpty) return ValueTask.FromResult(0);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        return _complete.ExecuteAsync((messageIds, claimToken), static (slot, state, token) => CompleteCoreAsync(slot, state.messageIds, state.claimToken, token), ct);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> CompleteCoreAsync(CompleteSlot slot, ReadOnlyMemory<Guid> ids, string token, CancellationToken ct)
    {
        try
        {
            slot.Bind(ids, token);
            return await slot.Command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { slot.ClearBatch(); }
    }

    public ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string claimToken, TimeSpan[] retryIntervals, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (failures.IsEmpty) return ValueTask.FromResult(0);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        ArgumentNullException.ThrowIfNull(retryIntervals);
        ArgumentOutOfRangeException.ThrowIfZero(retryIntervals.Length);
        return _retry.ExecuteAsync((failures, claimToken, retryIntervals),
            static (slot, state, token) => RetryCoreAsync(slot, state.failures, state.claimToken, state.retryIntervals, token), ct);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> RetryCoreAsync(RetrySlot slot, ReadOnlyMemory<OutboxRetry> failures, string token, TimeSpan[] intervals, CancellationToken ct)
    {
        try
        {
            slot.Bind(failures, token, intervals);
            return await slot.Command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { slot.ClearBatch(); }
    }

    public ValueTask<int> RenewAsync(string claimToken, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateLease(claimToken, leaseDuration);
        return _renew.ExecuteNonQueryAsync((claimToken, leaseDuration), static (slot, state) => slot.Bind(state.claimToken, state.leaseDuration), ct);
    }

    public ValueTask<int> RenewAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        return _administration.RenewAsync(messageIds, claimToken, leaseDuration, ct);
    }

    public ValueTask<int> ReleaseAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        return _administration.ReleaseAsync(messageIds, claimToken, ct);
    }

    public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        return _administration.GetDeadLettersAsync(limit, ct);
    }

    public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        return _administration.ReplayAsync(id, ct);
    }

    public ValueTask<DateTime?> GetOldestPendingAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        return _administration.GetOldestPendingAsync(ct);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private static void ValidateLease(string claimToken, TimeSpan duration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        if (duration <= TimeSpan.Zero) CommunityToolkit.Diagnostics.ThrowHelper.ThrowArgumentOutOfRangeException(nameof(duration));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _claim.Dispose(); _complete.Dispose(); _retry.Dispose(); _renew.Dispose();
        _administration.Dispose();
    }

    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }

    private static void ClearAndBound<T>(List<T> list, int capacity)
    {
        list.Clear();
        if (list.Capacity > capacity) list.Capacity = capacity;
    }

    private sealed class ClaimSlot : PreparedCommandSlot
    {
        private readonly NpgsqlParameter<string> _token;
        private readonly NpgsqlParameter<TimeSpan> _lease;
        private readonly NpgsqlParameter<int> _size;
        public ClaimSlot() : base(NpgsqlOutboxStore.ClaimSql)
        {
            _token = Add<string>(NpgsqlDbType.Text);
            _lease = Add<TimeSpan>(NpgsqlDbType.Interval);
            _size = Add<int>(NpgsqlDbType.Integer);
        }
        public void Bind(string token, TimeSpan lease, int size) { _token.TypedValue = token; _lease.TypedValue = lease; _size.TypedValue = size; }
    }

    private sealed class CompleteSlot : PreparedCommandSlot
    {
        private readonly int _maxCapacity;
        private readonly List<Guid> _ids;
        private readonly NpgsqlParameter<List<Guid>> _idsParameter;
        private readonly NpgsqlParameter<string> _token;
        public CompleteSlot(int maxCapacity) : base(NpgsqlOutboxStore.CompleteSql)
        {
            _maxCapacity = maxCapacity;
            _ids = new List<Guid>(Math.Min(128, maxCapacity));
            _idsParameter = Add<List<Guid>>(NpgsqlDbType.Array | NpgsqlDbType.Uuid);
            _token = Add<string>(NpgsqlDbType.Text);
        }
        public void Bind(ReadOnlyMemory<Guid> ids, string token)
        {
            _ids.EnsureCapacity(ids.Length);
            foreach (var id in ids.Span) _ids.Add(id);
            _idsParameter.TypedValue = _ids;
            _token.TypedValue = token;
        }
        public void ClearBatch() => ClearAndBound(_ids, _maxCapacity);
    }

    private sealed class RetrySlot : PreparedCommandSlot
    {
        private readonly int _maxCapacity;
        private readonly List<Guid> _ids;
        private readonly List<int> _counts;
        private readonly List<string> _errors;
        private readonly List<TimeSpan> _delays;
        private readonly NpgsqlParameter<List<Guid>> _idsParameter;
        private readonly NpgsqlParameter<List<int>> _countsParameter;
        private readonly NpgsqlParameter<List<string>> _errorsParameter;
        private readonly NpgsqlParameter<List<TimeSpan>> _delaysParameter;
        private readonly NpgsqlParameter<string> _token;
        private readonly NpgsqlParameter<int> _maxRetries;
        public RetrySlot(int maxCapacity) : base(NpgsqlOutboxStore.RetrySql)
        {
            _maxCapacity = maxCapacity;
            var initialCapacity = Math.Min(128, maxCapacity);
            _ids = new(initialCapacity); _counts = new(initialCapacity); _errors = new(initialCapacity); _delays = new(initialCapacity);
            _idsParameter = Add<List<Guid>>(NpgsqlDbType.Array | NpgsqlDbType.Uuid);
            _countsParameter = Add<List<int>>(NpgsqlDbType.Array | NpgsqlDbType.Integer);
            _errorsParameter = Add<List<string>>(NpgsqlDbType.Array | NpgsqlDbType.Text);
            _delaysParameter = Add<List<TimeSpan>>(NpgsqlDbType.Array | NpgsqlDbType.Interval);
            _token = Add<string>(NpgsqlDbType.Text);
            _maxRetries = Add<int>(NpgsqlDbType.Integer);
        }
        public void Bind(ReadOnlyMemory<OutboxRetry> failures, string token, TimeSpan[] intervals)
        {
            _ids.EnsureCapacity(failures.Length); _counts.EnsureCapacity(failures.Length);
            _errors.EnsureCapacity(failures.Length); _delays.EnsureCapacity(failures.Length);
            foreach (var failure in failures.Span)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(failure.RetryCount);
                ArgumentNullException.ThrowIfNull(failure.Error);
                _ids.Add(failure.Id);
                _counts.Add(failure.RetryCount);
                _errors.Add(OutboxErrorText.ForStorage(failure.Error));
                _delays.Add(intervals[Math.Min(failure.RetryCount, intervals.Length - 1)]);
            }
            _idsParameter.TypedValue = _ids; _countsParameter.TypedValue = _counts;
            _errorsParameter.TypedValue = _errors; _delaysParameter.TypedValue = _delays;
            _token.TypedValue = token; _maxRetries.TypedValue = intervals.Length;
        }
        public void ClearBatch()
        {
            ClearAndBound(_ids, _maxCapacity); ClearAndBound(_counts, _maxCapacity);
            ClearAndBound(_errors, _maxCapacity); ClearAndBound(_delays, _maxCapacity);
        }
    }

    private sealed class RenewSlot : PreparedCommandSlot
    {
        private readonly NpgsqlParameter<string> _token;
        private readonly NpgsqlParameter<TimeSpan> _lease;
        public RenewSlot() : base(NpgsqlOutboxStore.RenewSql) { _token = Add<string>(NpgsqlDbType.Text); _lease = Add<TimeSpan>(NpgsqlDbType.Interval); }
        public void Bind(string token, TimeSpan lease) { _token.TypedValue = token; _lease.TypedValue = lease; }
    }
}
