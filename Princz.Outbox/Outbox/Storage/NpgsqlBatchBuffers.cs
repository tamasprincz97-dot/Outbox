using System.Runtime.CompilerServices;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>
/// Everything one batch needs that can be reused by the next: message descriptors and the payload slab, plus the outcome
/// statements with their parameter lists. A store pools these, so a warm store reads and saves without allocating them.
/// </summary>
/// <remarks>Owned by exactly one batch at a time. After a failed save its driver objects are dropped, never pooled.</remarks>
internal sealed class NpgsqlBatchBuffers : IDisposable
{
    private const int RetainedListCapacity = 4096;

    private readonly NpgsqlBatch _save = new();
    private readonly NpgsqlBatchCommand _complete = new(NpgsqlOutboxReadBatch.CompleteSql);
    private readonly NpgsqlBatchCommand _retry = new(NpgsqlOutboxReadBatch.RetrySql);
    private readonly NpgsqlBatchCommand _probe = new("SELECT 1");
    private readonly NpgsqlBatchCommand _commit = new("COMMIT");
    private readonly List<Guid> _completed = [];
    private readonly List<Guid> _retryIds = [];
    private readonly List<int> _retryCounts = [];
    private readonly List<string> _retryErrors = [];
    private readonly List<TimeSpan> _retryDelays = [];
    private readonly NpgsqlParameter<int> _maxRetries = new() { NpgsqlDbType = NpgsqlDbType.Integer };

    internal NpgsqlBatchBuffers()
    {
        _complete.Parameters.Add(new NpgsqlParameter<List<Guid>> { DataTypeName = "uuid[]", TypedValue = _completed });
        _retry.Parameters.Add(new NpgsqlParameter<List<Guid>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = _retryIds });
        _retry.Parameters.Add(new NpgsqlParameter<List<int>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, TypedValue = _retryCounts });
        _retry.Parameters.Add(new NpgsqlParameter<List<string>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, TypedValue = _retryErrors });
        _retry.Parameters.Add(new NpgsqlParameter<List<TimeSpan>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Interval, TypedValue = _retryDelays });
        _retry.Parameters.Add(_maxRetries);
    }

    internal OutboxMessageBatch Messages { get; } = new(capacity: 1, reusable: true);

    /// <summary>Saves the outcomes and commits in one round trip on the batch's own connection and transaction.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ReadOnlyMemory<Guid> confirmed,
        ReadOnlyMemory<OutboxRetry> failures, TimeSpan[] retryIntervals, CancellationToken ct)
    {
        Stage(confirmed.Span, failures.Span, retryIntervals);
        _save.Connection = connection;
        _save.Transaction = transaction;
        try
        {
            await _save.PrepareAsync(ct).ConfigureAwait(false);
            await _save.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            // Runs only after the round trip finished, so no value is cleared while Npgsql still writes it.
            _save.Connection = null;
            _save.Transaction = null;
            _completed.Clear();
            _retryIds.Clear();
            _retryCounts.Clear();
            _retryErrors.Clear();
            _retryDelays.Clear();
        }
    }

    private void Stage(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures, TimeSpan[] retryIntervals)
    {
        var commands = _save.BatchCommands;
        commands.Clear();
        if (!confirmed.IsEmpty)
        {
            _completed.AddRange(confirmed);
            commands.Add(_complete);
        }
        if (!failures.IsEmpty)
        {
            foreach (var failure in failures)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(failure.RetryCount);
                ArgumentNullException.ThrowIfNull(failure.Error);
                _retryIds.Add(failure.Id);
                _retryCounts.Add(failure.RetryCount);
                _retryErrors.Add(OutboxErrorText.ForStorage(failure.Error));
                _retryDelays.Add(retryIntervals[Math.Min(failure.RetryCount, retryIntervals.Length - 1)]);
            }
            _maxRetries.TypedValue = retryIntervals.Length;
            commands.Add(_retry);
        }
        // Without an outcome statement, probe first so an aborted transaction cannot silently roll back at COMMIT.
        if (commands.Count == 0) commands.Add(_probe);
        commands.Add(_commit);
    }

    public void Dispose()
    {
        _save.Dispose();
        Messages.ReleaseArrays();
    }

    /// <summary>Bounded per store: at most this many batches are in flight in one process anyway.</summary>
    internal static ObjectPool<NpgsqlBatchBuffers> CreatePool() =>
        new DefaultObjectPool<NpgsqlBatchBuffers>(new Policy(), maximumRetained: Math.Max(4, Environment.ProcessorCount));

    private sealed class Policy : PooledObjectPolicy<NpgsqlBatchBuffers>
    {
        public override NpgsqlBatchBuffers Create() => new();

        public override bool Return(NpgsqlBatchBuffers buffers)
        {
            buffers.Messages.Recycle();
            if (buffers._completed.Capacity <= RetainedListCapacity && buffers._retryIds.Capacity <= RetainedListCapacity) return true;
            buffers.Dispose();
            return false;
        }
    }
}
