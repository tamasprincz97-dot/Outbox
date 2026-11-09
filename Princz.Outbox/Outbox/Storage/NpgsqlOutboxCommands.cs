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

    internal NpgsqlCommand Bind(NpgsqlConnection connection, NpgsqlTransaction transaction, OutboxReadLane lane, int batchSize)
    {
        _bound = _lanes[(int)lane] ??= new NpgsqlCommand(lane == OutboxReadLane.Due ? NpgsqlOutboxStore.DueReadSql : NpgsqlOutboxStore.FreshReadSql)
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

    // Dividing by zero raises an error inside the transaction, so the COMMIT later in the same command never runs.
    internal const string CompleteSql = """
        WITH updated AS (
            UPDATE outbox.outbox_messages SET processed_on_utc = clock_timestamp()
            WHERE id = ANY(@completed::uuid[]) AND processed_on_utc IS NULL
            RETURNING id
        )
        SELECT 1 / CASE WHEN count(*) = cardinality(@completed::uuid[]) THEN 1 ELSE 0 END FROM updated
        """;
    // The opt-in alternative (AddOutboxDeleteOnComplete): same guard, but the row is gone instead of waiting for cleanup.
    internal const string DeleteCompleteSql = """
        WITH deleted AS (
            DELETE FROM outbox.outbox_messages
            WHERE id = ANY(@completed::uuid[]) AND processed_on_utc IS NULL
            RETURNING id
        )
        SELECT 1 / CASE WHEN count(*) = cardinality(@completed::uuid[]) THEN 1 ELSE 0 END FROM deleted
        """;
    internal const string RetrySql = """
        WITH updated AS (
            UPDATE outbox.outbox_messages m
            SET retry_count = r.count + 1, error = r.error,
                next_retry_at = CASE WHEN r.count + 1 >= @max_retries THEN NULL ELSE clock_timestamp() + r.delay END,
                failed_permanently_on_utc = CASE WHEN r.count + 1 >= @max_retries THEN clock_timestamp() ELSE NULL END
            FROM unnest(@retry_ids::uuid[], @retry_counts::integer[], @retry_errors::text[], @retry_delays::interval[]) AS r(id, count, error, delay)
            WHERE m.id = r.id AND m.processed_on_utc IS NULL
            RETURNING m.id
        )
        SELECT 1 / CASE WHEN count(*) = cardinality(@retry_ids::uuid[]) THEN 1 ELSE 0 END FROM updated
        """;
    // Without an outcome statement, probe first so an aborted transaction cannot silently roll back at COMMIT.
    private const string ProbeSql = "SELECT 1";

    // Fixed per instance, so a pooled command never mixes completion modes.
    private readonly string _completeSql;
    private readonly List<Guid> _completed = [];
    private readonly List<Guid> _retryIds = [];
    private readonly List<int> _retryCounts = [];
    private readonly List<string> _retryErrors = [];
    private readonly List<TimeSpan> _retryDelays = [];
    // One per shape, indexed by (complete ? 1 : 0) | (retry ? 2 : 0), so 0 is the probe. Built on first use: most batches
    // only complete, so most instances never build the other shapes.
    private readonly NpgsqlCommand?[] _shapes = new NpgsqlCommand?[4];
    private NpgsqlCommand? _bound;

    internal NpgsqlOutboxSaveCommand(bool deleteOnComplete = false) => _completeSql = deleteOnComplete ? DeleteCompleteSql : CompleteSql;

    // A parameter belongs to one command, so each shape has its own; all shapes share the value lists.
    private NpgsqlCommand Create(bool complete, bool retry)
    {
        var command = new NpgsqlCommand((complete, retry) switch
        {
            (true, false) => $"{_completeSql};\nCOMMIT",
            (false, true) => $"{RetrySql};\nCOMMIT",
            (true, true) => $"{_completeSql};\n{RetrySql};\nCOMMIT",
            _ => $"{ProbeSql};\nCOMMIT",
        });
        var parameters = command.Parameters;
        if (complete)
            parameters.Add(new NpgsqlParameter<List<Guid>>("completed", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = _completed });
        if (retry)
        {
            parameters.Add(new NpgsqlParameter<List<Guid>>("retry_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = _retryIds });
            parameters.Add(new NpgsqlParameter<List<int>>("retry_counts", NpgsqlDbType.Array | NpgsqlDbType.Integer) { TypedValue = _retryCounts });
            parameters.Add(new NpgsqlParameter<List<string>>("retry_errors", NpgsqlDbType.Array | NpgsqlDbType.Text) { TypedValue = _retryErrors });
            parameters.Add(new NpgsqlParameter<List<TimeSpan>>("retry_delays", NpgsqlDbType.Array | NpgsqlDbType.Interval) { TypedValue = _retryDelays });
            parameters.Add(new NpgsqlParameter<int>("max_retries", NpgsqlDbType.Integer));
        }
        return command;
    }

    internal NpgsqlCommand Bind(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures, TimeSpan[] retryIntervals)
    {
        _completed.AddRange(confirmed);
        foreach (var failure in failures)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(failure.RetryCount);
            ArgumentNullException.ThrowIfNull(failure.Error);
            _retryIds.Add(failure.Id);
            _retryCounts.Add(failure.RetryCount);
            _retryErrors.Add(OutboxErrorText.ForStorage(failure.Error));
            _retryDelays.Add(retryIntervals[Math.Min(failure.RetryCount, retryIntervals.Length - 1)]);
        }
        bool complete = !confirmed.IsEmpty, retry = !failures.IsEmpty;
        _bound = _shapes[(complete ? 1 : 0) | (retry ? 2 : 0)] ??= Create(complete, retry);
        // max_retries is the last parameter of every shape with retries.
        if (retry) ((NpgsqlParameter<int>)_bound.Parameters[^1]).TypedValue = retryIntervals.Length;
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
    }
}
