using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The dispatch read: locks and reads up to a batch of eligible rows of one lane. One command per lane SQL, built on first
/// use, so a connection that only ever reads fresh rows never prepares the due claim. Pooled; bound per batch.
/// </summary>
internal sealed class NpgsqlOutboxReadCommand : IPooledResettable
{
    // Indexed by OutboxReadLane, then the fresh claim with a lower id bound (FreshReadFrom).
    private const int FreshFrom = 2;
    private readonly NpgsqlCommand?[] _lanes = new NpgsqlCommand?[3];
    private NpgsqlCommand? _bound;

    // sql is the owning store's layout: constant per instance, since a read command belongs to one store. freshBound is the
    // fresh claim's lower id bound; null, and always for the due claim, sends the text without one.
    internal NpgsqlCommand Bind(NpgsqlConnection connection, NpgsqlTransaction transaction, OutboxLayoutSql sql, OutboxReadLane lane, int batchSize,
        Guid? freshBound = null)
    {
        if (lane == OutboxReadLane.Fresh && freshBound is { } from)
        {
            _bound = _lanes[FreshFrom] ??= new NpgsqlCommand(sql.FreshReadFrom)
            {
                Parameters = { new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer }, new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid } },
            };
            ((NpgsqlParameter<Guid>)_bound.Parameters[1]).TypedValue = from;
        }
        else
        {
            _bound = _lanes[(int)lane] ??= new NpgsqlCommand(sql.ReadSql(lane))
            {
                Parameters = { new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer } },
            };
        }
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
/// Saves a batch's outcomes and ends its transaction in one round trip. One <see cref="NpgsqlBatch"/> per shape (which outcome
/// statements it carries), each statement a positional batch command, then COMMIT. A pooled instance moves between connections
/// at the cost of a prepared-statement lookup, since positional commands are never rewritten. An error skips the rest of the
/// batch (one Sync), so a 1/CASE guard still stops the COMMIT.
/// </summary>
internal sealed class NpgsqlOutboxSaveCommand : IPooledResettable
{
    private const int RetainedListCapacity = 4096;

    // Without an outcome statement, probe first so an aborted transaction cannot silently roll back at COMMIT. Also the chained
    // save's marker.
    private const string ProbeSql = "SELECT 1";

    // Shape bits: the completion statement, DeleteInline's mark of the rows stored out of line, the retries. 0 is the probe.
    private const int Completes = 1, Marks = 2, Retries = 4, Shapes = 8;

    // Fixed per instance, so a pooled command never mixes layouts or completion modes. The statements are in OutboxLayoutSql.
    private readonly string _completeSql;
    // DeleteInline only: Complete, for the confirmed rows stored out of line, so their TOAST chunks stay until retention.
    private readonly string? _markSql;
    private readonly string _retrySql;
    // Partitioned tables only: partprune cannot prune id = ANY($1) in a generic plan, which would lock and probe every
    // partition; a custom plan prunes at plan time and locks only the partitions holding the batch's ids.
    private readonly bool _customPlans;
    // The fresh claims that a chained save runs after its COMMIT: without and with a lower id bound ($2); the limit is $1.
    private readonly string _nextClaimSql, _nextClaimFromSql;
    private readonly List<Guid> _completed = [];
    private readonly List<Guid> _marked = [];
    private readonly List<Guid> _retryIds = [];
    private readonly List<int> _retryCounts = [];
    private readonly List<string> _retryErrors = [];
    // Null dead-letters the row.
    private readonly List<TimeSpan?> _retryDelays = [];
    // One batch per shape, built on first use (most batches only complete); the chained shapes (SaveAndReadNextAsync) at
    // Shapes + shape, and those whose claim has a lower id bound at 2 * Shapes + shape, so a bound that comes and goes
    // never re-prepares a batch. A chained probe is never built: a save without outcomes is not followed by a read.
    private readonly NpgsqlBatch?[] _batches = new NpgsqlBatch?[3 * Shapes];
    // The connection each batch was last prepared on. Npgsql 10.0.3 keeps a prepared batch command's statement name, which
    // fails with 26000 on another connection, until its text is set again (NpgsqlBatchResetTests), so Bind resets a batch that
    // moved. ponytail: compares connection objects, and a pooled store opens a new one per batch, so its batches reset every
    // time: a prepared-statement lookup per command, no round trip. Only a lane retains the connection reference.
    private readonly NpgsqlConnection?[] _preparedOn = new NpgsqlConnection?[3 * Shapes];
    private readonly bool _keepConnection;
    private int _bound = -1;
    private NpgsqlConnection? _boundTo;

    internal const string CustomPlansSql = "SET LOCAL plan_cache_mode = force_custom_plan";

    internal NpgsqlOutboxSaveCommand(OutboxLayoutSql sql, OutboxCompletion completion = OutboxCompletion.MarkProcessed, bool customPlans = false, bool keepConnection = false)
    {
        _completeSql = sql.CompleteSql(completion);
        _markSql = completion == OutboxCompletion.DeleteInline ? sql.Complete : null;
        _retrySql = sql.Retry;
        _customPlans = customPlans;
        _keepConnection = keepConnection;
        _nextClaimSql = sql.FreshRead;
        _nextClaimFromSql = sql.FreshReadFrom;
    }

    /// <summary>The batch of one shape (tests).</summary>
    internal NpgsqlBatch BatchOf(bool complete, bool retry, bool chained = false, bool mark = false, bool from = false)
    {
        var shape = (complete ? Completes : 0) | (mark ? Marks : 0) | (retry ? Retries : 0);
        return _batches[(from ? 2 * Shapes : chained ? Shapes : 0) + shape] ??= Create(shape, chained || from, from);
    }

    /// <summary>The statements of one shape, joined (tests).</summary>
    internal string TextOf(bool complete, bool retry, bool chained = false, bool mark = false, bool from = false)
    {
        var commands = BatchOf(complete, retry, chained, mark, from).BatchCommands;
        return string.Join(";\n", Enumerable.Range(0, commands.Count).Select(i => commands[i].CommandText));
    }

    // A parameter belongs to one batch command, so each command has its own; all of them share the value lists.
    // from: the chained claim has a lower id bound.
    private NpgsqlBatch Create(int shape, bool chained, bool from = false)
    {
        var batch = new NpgsqlBatch();
        var commands = batch.BatchCommands;
        if (_customPlans) commands.Add(new NpgsqlBatchCommand(CustomPlansSql));
        if ((shape & Completes) != 0) commands.Add(Ids(_completeSql, _completed));
        if ((shape & Marks) != 0)
        {
            // ! Only DeleteInline produces the Marks shape, and it sets the mark statement.
            commands.Add(Ids(_markSql!, _marked));
        }
        if ((shape & Retries) != 0)
        {
            commands.Add(new NpgsqlBatchCommand(_retrySql)
            {
                Parameters =
                {
                    new NpgsqlParameter<List<Guid>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = _retryIds },
                    new NpgsqlParameter<List<int>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, TypedValue = _retryCounts },
                    new NpgsqlParameter<List<string>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, TypedValue = _retryErrors },
                    new NpgsqlParameter<List<TimeSpan?>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Interval, TypedValue = _retryDelays },
                },
            });
        }

        if (shape == 0) commands.Add(new NpgsqlBatchCommand(ProbeSql));
        commands.Add(new NpgsqlBatchCommand("COMMIT"));
        if (chained)
        {
            // A new transaction, a one-row marker, the claim. A reader that stands on the marker's result has seen the COMMIT
            // succeed, so a failure after it is the claim's and never the save's. BEGIN must precede the transaction's first
            // query to set its isolation level.
            commands.Add(new NpgsqlBatchCommand("BEGIN ISOLATION LEVEL READ COMMITTED"));
            commands.Add(new NpgsqlBatchCommand(ProbeSql));
            // Last, so Bind finds its limit and bound without a lookup.
            var claim = new NpgsqlBatchCommand(from ? _nextClaimFromSql : _nextClaimSql) { Parameters = { new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer } } };
            if (from) claim.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid });
            commands.Add(claim);
        }
        return batch;
    }

    private static NpgsqlBatchCommand Ids(string sql, List<Guid> ids) =>
        new(sql) { Parameters = { new NpgsqlParameter<List<Guid>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = ids } } };

    /// <summary>Takes the outcomes into the value lists and binds the batch of their shape to the connection and transaction.</summary>
    /// <param name="connection">The connection the save runs on.</param>
    /// <param name="transaction">The read batch's transaction, which the save commits.</param>
    /// <param name="confirmed">The ids of the published messages.</param>
    /// <param name="failures">The failed publishes to record.</param>
    /// <param name="nextBatchSize">Above zero, the batch also claims that many fresh rows after its COMMIT.</param>
    /// <param name="freshBound">The lower id bound of that claim; null reads everything.</param>
    /// <param name="messages">DeleteInline: the read batch whose messages <paramref name="confirmed"/> belong to.</param>
    /// <param name="external">DeleteInline: per message of <paramref name="messages"/>, whether its content is stored out of line.</param>
    internal NpgsqlBatch Bind(NpgsqlConnection connection, NpgsqlTransaction transaction, ReadOnlySpan<Guid> confirmed,
        ReadOnlySpan<OutboxRetry> failures, int nextBatchSize = 0, OutboxMessageBatch? messages = null, ReadOnlySpan<bool> external = default,
        Guid? freshBound = null)
    {
        // DeleteInline marks the rows stored out of line and deletes the rest; a batch of one kind needs no lookup.
        if (_markSql is null || !external.Contains(true))
        {
            _completed.AddRange(confirmed);
        }
        else if (!external.Contains(false))
        {
            _marked.AddRange(confirmed);
        }
        else
        {
            // ! Flags of both kinds come only with the read batch they describe.
            Route(confirmed, messages!, external);
        }
        foreach (ref readonly var failure in failures)
        {
            // -1 is a deferral: the stored count + 1 leaves the row's count as it was.
            ArgumentOutOfRangeException.ThrowIfLessThan(failure.RetryCount, -1);
            ArgumentNullException.ThrowIfNull(failure.Error);
            if (failure.RetryAfter < TimeSpan.Zero) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(failures), "A retry delay must not be negative.");
            _retryIds.Add(failure.Id);
            _retryCounts.Add(failure.RetryCount);
            _retryErrors.Add(OutboxErrorText.ForStorage(failure.Error));
            _retryDelays.Add(failure.RetryAfter);
        }
        var shape = (_completed.Count > 0 ? Completes : 0) | (_marked.Count > 0 ? Marks : 0) | (failures.IsEmpty ? 0 : Retries);
        var from = nextBatchSize > 0 && freshBound is not null;
        _bound = (from ? 2 * Shapes : nextBatchSize > 0 ? Shapes : 0) + shape;
        var batch = _batches[_bound] ??= Create(shape, chained: nextBatchSize > 0, from);
        var commands = batch.BatchCommands;
        if (nextBatchSize > 0)
        {
            var claim = commands[commands.Count - 1].Parameters;
            ((NpgsqlParameter<int>)claim[0]).TypedValue = nextBatchSize;
            if (from) ((NpgsqlParameter<Guid>)claim[1]).TypedValue = freshBound.GetValueOrDefault();
        }
        if (!ReferenceEquals(_preparedOn[_bound], connection))
        {
            // Setting the text drops the statement prepared on the previous connection (a for loop: foreach would box).
#pragma warning disable S1656 // Deliberate: the setter is what drops the prepared statement.
            for (var i = 0; i < commands.Count; i++)
            {
                commands[i].CommandText = commands[i].CommandText;
                commands[i].Parameters.MeasureListsAgain();
            }
#pragma warning restore S1656
            _preparedOn[_bound] = null;
        }
        _boundTo = connection;
        return batch.Bind(connection, transaction);
    }

    // 4 KB of stack, as the ownership check uses: a batch above that rents its scratch space on the first miss.
    private const int StackScratchGuids = 256;

    // The dispatcher confirms in batch order, so the message after the last one routed is usually the next. On a miss the ids
    // are copied once into scratch space and searched there as a span, from that message on, then from the start.
    [SkipLocalsInit]
    private void Route(ReadOnlySpan<Guid> confirmed, OutboxMessageBatch messages, ReadOnlySpan<bool> external)
    {
        var count = messages.Count;
        Guid[]? rented = null;
        // Not read before CopyIdsTo fills it, so it needs no zeroing.
        var ids = count <= StackScratchGuids ? stackalloc Guid[count] : default;
        var copied = false;
        try
        {
            for (int i = 0, next = 0; i < confirmed.Length; i++)
            {
                var id = confirmed[i];
                int index;
                if (next < count && messages.GetId(next) == id)
                {
                    index = next;
                }
                else
                {
                    if (!copied)
                    {
                        if (count > StackScratchGuids) ids = (rented = ArrayPool<Guid>.Shared.Rent(count)).AsSpan(0, count);
                        messages.CopyIdsTo(ids);
                        copied = true;
                    }
                    index = IndexOf(ids, id, next);
                }
                (external[index] ? _marked : _completed).Add(id);
                next = index + 1;
            }
        }
        finally
        {
            if (rented is not null) ArrayPool<Guid>.Shared.Return(rented);
        }
    }

    private static int IndexOf(ReadOnlySpan<Guid> ids, Guid id, int next)
    {
        var index = ids[next..].IndexOf(id);
        if (index >= 0) return next + index;
        index = ids[..next].IndexOf(id);
        return index >= 0 ? index : ThrowHelper.ThrowInvalidOperationException<int>("An outbox outcome does not belong to this batch.");
    }

    /// <summary>Prepares the bound batch on its connection, unless it is already prepared there.</summary>
    internal Task EnsurePreparedAsync(CancellationToken ct)
    {
        if (ReferenceEquals(_preparedOn[_bound], _boundTo)) return Task.CompletedTask;
        if (_keepConnection) _preparedOn[_bound] = _boundTo;
        // ! Bind created the bound batch.
        return _batches[_bound]!.PrepareAsync(ct);
    }

    /// <summary>How many outcome statements the bound batch carries: a chained save's reader steps past their results.</summary>
    internal int Outcomes => BitOperations.PopCount((uint)(_bound & (Shapes - 1)));

    public bool TryReset()
    {
        if (_bound >= 0)
        {
            // ! Bind created the bound batch.
            _batches[_bound]!.Unbind();
        }
        _bound = -1;
        _boundTo = null;
        _completed.Clear();
        _marked.Clear();
        _retryIds.Clear();
        _retryCounts.Clear();
        _retryErrors.Clear();
        _retryDelays.Clear();
        return _completed.Capacity <= RetainedListCapacity && _marked.Capacity <= RetainedListCapacity &&
            _retryIds.Capacity <= RetainedListCapacity;
    }

    public void Dispose()
    {
        foreach (var batch in _batches) batch?.Dispose();
    }
}
