using CommunityToolkit.Diagnostics;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>
/// The dispatch read: locks and reads up to a batch of eligible rows of one lane. One command per lane SQL, built on first
/// use, so a connection that only ever reads fresh rows never prepares the due claim. Pooled; bound per batch.
/// </summary>
internal sealed class NpgsqlOutboxReadCommand : IPooledResettable
{
    // Indexed by OutboxReadLane.
    private readonly NpgsqlCommand?[] _lanes = new NpgsqlCommand?[2];
    private NpgsqlCommand? _bound;

    /// <param name="sql">The owning store's layout; constant per instance, since a read command belongs to one store.</param>
    internal NpgsqlCommand Bind(NpgsqlConnection connection, NpgsqlTransaction transaction, OutboxLayoutSql sql, OutboxReadLane lane, int batchSize)
    {
        _bound = _lanes[(int)lane] ??= new NpgsqlCommand(sql.ReadSql(lane))
        {
            Parameters = { new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer } },
        };
        ((NpgsqlParameter<int>)_bound.Parameters[0]).TypedValue = batchSize;
        return _bound.Bind(connection, transaction);
    }

    public bool TryReset()
    {
        _bound?.Unbind();
        _bound = null;
        return true;
    }

    public void Dispose()
    {
        foreach (var command in _lanes) command?.Dispose();
    }
}

/// <summary>
/// Saves a batch's outcomes and ends its transaction in one round trip. One command per shape (completions, retries, both,
/// neither), each a multi-statement command with named parameters, so a pooled instance can move between connections.
/// </summary>
internal sealed class NpgsqlOutboxSaveCommand : IPooledResettable
{
    private const int RetainedListCapacity = 4096;

    // Without an outcome statement, probe first so an aborted transaction cannot silently roll back at COMMIT.
    private const string ProbeSql = "SELECT 1";

    // Fixed per instance, so a pooled command never mixes layouts or completion modes. The statements are in OutboxLayoutSql;
    // their 1/CASE guard raises an error inside the transaction, so the COMMIT later in the same command never runs.
    private readonly string _completeSql;
    private readonly string _retrySql;
    // Partitioned tables only: partprune cannot prune id = ANY($1) in a generic plan, which would lock and probe every
    // partition; a custom plan prunes at plan time and locks only the partitions holding the batch's ids.
    private readonly string _prefix;
    private readonly List<Guid> _completed = [];
    private readonly List<Guid> _retryIds = [];
    private readonly List<int> _retryCounts = [];
    private readonly List<string> _retryErrors = [];
    // Null dead-letters the row.
    private readonly List<TimeSpan?> _retryDelays = [];
    // One per shape, indexed by (complete ? 1 : 0) | (retry ? 2 : 0), so 0 is the probe. Built on first use: most batches
    // only complete, so most instances never build the other shapes.
    private readonly NpgsqlCommand?[] _shapes = new NpgsqlCommand?[4];
    // The same shapes followed by the fresh lane's next claim (IOutboxReadBatch.SaveAndReadNextAsync). Index 0 is never
    // built: a save without outcomes is not followed by a read.
    private readonly NpgsqlCommand?[] _chained = new NpgsqlCommand?[4];
    // The fresh claim with its limit as a named parameter, since a multi-statement command cannot use $1.
    private readonly string _nextClaimSql;
    private NpgsqlCommand? _bound;

    private const string NextBatchSize = "next_batch_size";

    /// <summary>
    /// What follows the outcomes when the save also claims the next batch: COMMIT, a new transaction, a one-row marker, the
    /// claim. A reader that stands on the marker's result has seen the COMMIT succeed, so a failure after it is the claim's
    /// and never the save's. The marker comes after BEGIN, which must precede the transaction's first query to set its
    /// isolation level.
    /// </summary>
    private const string ChainSql = ";\nCOMMIT;\nBEGIN ISOLATION LEVEL READ COMMITTED;\nSELECT 1;\n";

    internal const string CustomPlansSql = "SET LOCAL plan_cache_mode = force_custom_plan";

    internal NpgsqlOutboxSaveCommand(OutboxLayoutSql sql, OutboxCompletion completion = OutboxCompletion.MarkProcessed, bool customPlans = false)
    {
        _completeSql = sql.CompleteSql(completion);
        _retrySql = sql.Retry;
        _prefix = customPlans ? CustomPlansSql + ";\n" : "";
        _nextClaimSql = sql.FreshRead.Replace("$1", "@" + NextBatchSize, StringComparison.Ordinal);
    }

    /// <summary>The statement text of one shape (tests).</summary>
    internal string TextOf(bool complete, bool retry, bool chained = false) =>
        ((chained ? _chained : _shapes)[(complete ? 1 : 0) | (retry ? 2 : 0)] ??= Create(complete, retry, chained)).CommandText;

    // A parameter belongs to one command, so each shape has its own; all shapes share the value lists.
    private NpgsqlCommand Create(bool complete, bool retry, bool chained)
    {
        var outcomes = (complete, retry) switch
        {
            (true, false) => _completeSql,
            (false, true) => _retrySql,
            (true, true) => $"{_completeSql};\n{_retrySql}",
            _ => ProbeSql,
        };
        var command = new NpgsqlCommand(chained ? $"{_prefix}{outcomes}{ChainSql}{_nextClaimSql}" : $"{_prefix}{outcomes};\nCOMMIT");
        var parameters = command.Parameters;
        if (complete)
            parameters.Add(new NpgsqlParameter<List<Guid>>("completed", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = _completed });
        if (retry)
        {
            parameters.Add(new NpgsqlParameter<List<Guid>>("retry_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = _retryIds });
            parameters.Add(new NpgsqlParameter<List<int>>("retry_counts", NpgsqlDbType.Array | NpgsqlDbType.Integer) { TypedValue = _retryCounts });
            parameters.Add(new NpgsqlParameter<List<string>>("retry_errors", NpgsqlDbType.Array | NpgsqlDbType.Text) { TypedValue = _retryErrors });
            parameters.Add(new NpgsqlParameter<List<TimeSpan?>>("retry_delays", NpgsqlDbType.Array | NpgsqlDbType.Interval) { TypedValue = _retryDelays });
        }
        // Last, so Bind finds it without a lookup.
        if (chained) parameters.Add(new NpgsqlParameter<int>(NextBatchSize, NpgsqlDbType.Integer));
        return command;
    }

    /// <param name="nextBatchSize">Above zero, the command also claims that many fresh rows after its COMMIT.</param>
    internal NpgsqlCommand Bind(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures, int nextBatchSize = 0)
    {
        _completed.AddRange(confirmed);
        foreach (var failure in failures)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(failure.RetryCount);
            ArgumentNullException.ThrowIfNull(failure.Error);
            if (failure.RetryAfter < TimeSpan.Zero) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(failures), "A retry delay must not be negative.");
            _retryIds.Add(failure.Id);
            _retryCounts.Add(failure.RetryCount);
            _retryErrors.Add(OutboxErrorText.ForStorage(failure.Error));
            _retryDelays.Add(failure.RetryAfter);
        }
        bool complete = !confirmed.IsEmpty, retry = !failures.IsEmpty;
        var shape = (complete ? 1 : 0) | (retry ? 2 : 0);
        if (nextBatchSize > 0)
        {
            _bound = _chained[shape] ??= Create(complete, retry, chained: true);
            ((NpgsqlParameter<int>)_bound.Parameters[_bound.Parameters.Count - 1]).TypedValue = nextBatchSize;
        }
        else
        {
            _bound = _shapes[shape] ??= Create(complete, retry, chained: false);
        }
        return _bound.Bind(connection, transaction);
    }

    public bool TryReset()
    {
        _bound?.Unbind();
        _bound = null;
        _completed.Clear();
        _retryIds.Clear();
        _retryCounts.Clear();
        _retryErrors.Clear();
        _retryDelays.Clear();
        return _completed.Capacity <= RetainedListCapacity && _retryIds.Capacity <= RetainedListCapacity;
    }

    public void Dispose()
    {
        foreach (var shape in _shapes) shape?.Dispose();
        foreach (var shape in _chained) shape?.Dispose();
    }
}
