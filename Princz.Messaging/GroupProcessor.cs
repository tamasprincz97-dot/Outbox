using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Messaging;

/// <summary>The limits of a <see cref="GroupProcessor"/>.</summary>
internal sealed record GroupLimits
{
    /// <summary>How long a marker in another open transaction is waited for.</summary>
    internal TimeSpan MarkerWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>After this time a group is not sent again, and no further message is tried alone; the rest goes back to the broker.
    /// It ends no step that runs: the command timeout does that, and a handler has its own limits.</summary>
    internal TimeSpan Group { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>The wait before a group goes back because the database is away.</summary>
    internal TimeSpan Outage { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a handler may take for one message. Then its token is canceled, and the attempt counts. Without a limit for
    /// <see cref="Timeout.InfiniteTimeSpan"/>.</summary>
    internal TimeSpan HandlerTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a canceled handler may still take before it is left behind.</summary>
    internal TimeSpan HandlerAbort { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Runs the handlers of a group of deliveries of one consumer, commits what they recorded in one round trip, and decides how each
/// delivery is settled. It knows no broker. For one worker, which uses it for every group.
/// </summary>
/// <remarks>
/// <para>A handler runs once for each delivery. When a message fails, or was done before, it leaves the recording, and the rest is sent
/// again. A handler runs a second time, and then alone, in three cases: an error that names no statement, an error after
/// which Npgsql cannot use the recording again, and a failed <see cref="MessageContext.ExecuteOne"/>.</para>
/// <para>A failed message counts only when it has no marker: a repeated delivery of a finished message can fail, for example
/// because it finds the row that it inserted.</para>
/// <para>A handler that is over its time is canceled, and counts as failed also when it then returns. One that ignores this is left behind:
/// <see cref="LeftBehind"/> ends, this processor is lost, and another one settles the group.</para>
/// </remarks>
internal sealed partial class GroupProcessor : IDisposable
{
    // For deadlocks and serialization failures of one recording, and for the new reads of ExecuteOne.
    private const int Repeats = 3;

    private readonly NpgsqlDataSource _source;
    private readonly NpgsqlOutboxWriter _writer;
    private readonly GroupLimits _limits;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly NpgsqlRecordedBatch _batch;
    private readonly RecordedSqlPool _pool = new();
    private MessageContext _context;
    private readonly List<Guid> _ids = new(16);
    private readonly IServiceScopeFactory? _scopes;
    private readonly HandlerWatch _watch;
    private AsyncServiceScope? _scope;
    // Why the group goes back to the broker, once that is decided, and whether to wait before it does.
    private bool _returned, _outage;
    private DateTimeOffset _startedAt;
    private long _started;
    private Delivery? _current;

    /// <summary>Creates the processor of one worker.</summary>
    /// <param name="source">Needs <c>Include Failed Batched Command=true</c>: without it no error names its message.</param>
    /// <param name="writer">Serializes the events and wakes the dispatcher.</param>
    /// <param name="consumerId">The consumer half of the inbox marker.</param>
    /// <param name="limits">Null for the defaults.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">Gets each failed message and each returned group.</param>
    /// <param name="scopes">For handlers that need a scope: one for each group, and a new one when a message is tried alone.</param>
    /// <param name="enlistments">What can join the transaction of <see cref="IHandleInTransaction{T}"/>.</param>
    internal GroupProcessor(NpgsqlDataSource source, NpgsqlOutboxWriter writer, int consumerId, GroupLimits? limits, TimeProvider time, ILogger logger,
        IServiceScopeFactory? scopes = null, TransactionEnlistments? enlistments = null)
    {
        EnsureNamesFailedCommands(source, nameof(source));
        _scopes = scopes;
        _source = source;
        _writer = writer;
        _limits = limits ?? new();
        _time = time;
        _logger = logger;
        var markerWait = checked((int)_limits.MarkerWait.TotalMilliseconds);
        _batch = new(writer, consumerId, markerWait);
        _context = new(_batch, _pool);
        _transactional = new(writer, enlistments?.All ?? [], enlistments is null ? null : () => BeginScope(enlistments.Scopes));
        // PostgreSQL ends the transaction of a handler that was left behind.
        _claim = new(writer.Schema, consumerId, markerWait, _limits.HandlerTimeout == Timeout.InfiniteTimeSpan ? null
            : (int)Math.Min(int.MaxValue, (_limits.HandlerTimeout + _limits.HandlerAbort).TotalMilliseconds));
        _watch = new(_limits.HandlerTimeout, _limits.HandlerAbort, time);
    }

    /// <summary>Ends when a handler ignores that it was canceled. Nobody else may then use this processor except
    /// <see cref="SettleLeftBehindAsync"/> of another one.</summary>
    internal Task LeftBehind => _watch.LeftBehind;

    /// <summary>The delivery whose handler was left behind. The handler can still read its body.</summary>
    internal Delivery Current => _current!;

    /// <exception cref="ArgumentException">An error of this data source does not name the command that failed.</exception>
    internal static void EnsureNamesFailedCommands(NpgsqlDataSource source, string parameter)
    {
        if (!new NpgsqlConnectionStringBuilder(source.ConnectionString).IncludeFailedBatchedCommand)
            throw new ArgumentException("The data source needs Include Failed Batched Command=true: without it a failed statement does not name its message.", parameter);
    }

    /// <summary>Decides the <see cref="Delivery.Settlement"/> of each delivery. Never throws.</summary>
    /// <param name="group">At least one delivery, all of this consumer.</param>
    /// <param name="ct">Canceled when the service no longer waits for its handlers; what is not committed then goes back.</param>
    /// <returns>False when a handler was left behind and has ended now. The group belongs to somebody else since.</returns>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<bool> ProcessAsync(List<Delivery> group, CancellationToken ct)
    {
        _startedAt = _time.GetUtcNow();
        _started = Stopwatch.GetTimestamp();
        (_returned, _outage) = (false, false);
        _faultStorageOutage = null;
        for (var i = 0; i < group.Count; i++) group[i].Begin(FirstCopy(group, i));
        // Its handler does not run: it may be what ends the process.
        foreach (var delivery in group)
            if (delivery is { IsSpare: true, Original: null }) delivery.Failure = new ConnectionLostException();
        StartActivity(group);
        try
        {
            if (group[0].Route is TransactionRoute)
            {
                await TryInTransactionsAsync(group, ct);
            }
            else
            {
                await TryTogetherAsync(group, ct);
                if (!_returned) await TryAloneAsync(group, ct);
            }
            // Also when the rest goes back: what failed is known, and a message that uses up the time must be counted.
            if (!LeftBehind.IsCompleted && !_outage && !ct.IsCancellationRequested) await SettleFailedAsync(group, ct);
        }
        catch (Exception e)
        {
            // The steps handle what they know. Nothing is lost by a return: a marker shows what was committed.
            GoBack(e, outage: !ct.IsCancellationRequested);
        }
        EndRecording();
        if (_scope is not null) await EndScopeAsync();
        if (LeftBehind.IsCompleted) return false;
        Finish(group, _startedAt, _started);
        EndActivity(_activity, group, ct.IsCancellationRequested);
        if (_outage)
        {
            _faultStorageOutage = null;
            if (!ct.IsCancellationRequested) await PauseAsync(ct);
        }
        return true;
    }

    /// <summary>Decides the settlements of a group whose handler was left behind with its processor: the message of the handler counts, what is
    /// committed stays, and the others go back. Never throws.</summary>
    /// <param name="lost">The processor of the handler. Its recording is never sent.</param>
    /// <param name="group">The group.</param>
    /// <param name="ct">As for <see cref="ProcessAsync"/>.</param>
    internal async Task SettleLeftBehindAsync(GroupProcessor lost, List<Delivery> group, CancellationToken ct)
    {
        (_returned, _outage) = (false, false);
        _faultStorageOutage = null;
        // From now on the handler gets an error when it uses its context, which may end it.
        lost._context.Abandon();
        lost._transactional.Close();
        lost.Current.Failure = OverTime(null);
        try
        {
            if (!ct.IsCancellationRequested) await SettleFailedAsync(group, ct);
        }
        catch (Exception e)
        {
            GoBack(e, outage: !ct.IsCancellationRequested);
        }
        Finish(group, lost._startedAt, lost._started);
        EndActivity(lost._activity, group, ct.IsCancellationRequested);
        if (_outage)
        {
            _faultStorageOutage = null;
            if (!ct.IsCancellationRequested) await PauseAsync(ct);
        }
    }

    private HandlerTimeoutException OverTime(Exception? end) => new($"The handler was not done after {_limits.HandlerTimeout}.", end);

    // A spare delivery runs no handler, so one that does stands before it, wherever it is in the group.
    private static Delivery? FirstCopy(List<Delivery> group, int index)
    {
        Delivery? spare = null;
        for (var i = 0; i < group.Count; i++)
        {
            if (i == index)
            {
                if (!group[index].IsSpare) return null;
            }
            else if (group[i].MessageId == group[index].MessageId)
            {
                if (!group[i].IsSpare) return group[i];
                if (i < index) spare ??= group[i];
            }
        }
        return spare;
    }

    private bool IsOverTime => Stopwatch.GetElapsedTime(_started) > _limits.Group;

    private static bool IsOpen(Delivery delivery) =>
        delivery.Settlement == Settlement.Pending && delivery.Original is null && delivery.Failure is null;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask TryTogetherAsync(List<Delivery> group, CancellationToken ct)
    {
        foreach (var delivery in group)
        {
            if (!IsOpen(delivery)) continue;
            await RecordAsync(delivery, ct);
            if (_returned) return;
        }
        await SendAsync(group, ct);
    }

    // What the group left open: each message with a recording of its own.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask TryAloneAsync(List<Delivery> group, CancellationToken ct)
    {
        var first = true;
        foreach (var delivery in group)
        {
            if (!IsOpen(delivery)) continue;
            // One at least, or a group that is slow every time would never get on.
            if (!first && IsOverTime)
            {
                GoBack(null, outage: false);
                return;
            }
            first = false;
            var attempt = 0;
            while (IsOpen(delivery) && !_returned)
            {
                EndRecording();
                // What it read is out of date, and a context of EF Core would answer from its memory.
                if (_scope is not null) await EndScopeAsync();
                await RecordAsync(delivery, ct);
                attempt++;
                if (!_returned) await SendAsync(group, ct, attempt >= Repeats);
            }
            if (_returned) return;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask RecordAsync(Delivery delivery, CancellationToken ct)
    {
        _current = delivery;
        if (MessageContext.Mode >= 3) _context = new(_batch, _pool) { Services = _context.Services };
        _context.Open(delivery.MessageId, delivery);
        var handling = _watch.Begin(ct);
        Exception? error = null;
        try
        {
            if (_scopes is not null && _scope is null)
            {
                var scope = _scopes.CreateAsyncScope();
                _scope = scope;
                _context.Services = scope.ServiceProvider;
            }
            await delivery.Route.HandleAsync(delivery, _context, handling);
        }
        catch (Exception e)
        {
            error = e;
        }
        // A call that is still running ends first. One that never does is left behind with its handler.
        while (!_context.TryClose() && !LeftBehind.IsCompleted) await Task.Delay(1, CancellationToken.None);
        if (!_watch.End(out var canceled))
        {
            // The delivery is settled, and may serve another message.
            _returned = true;
            return;
        }
        // Also when it returned: it can have stopped in the middle because of its token.
        if (canceled && !NpgsqlOutage.IsDatabaseAway(error)) error = OverTime(error);
        if (delivery.Route.Filters is not null) delivery.SkipReason = _context.Filtering.SkipReason;
        if (error is null)
        {
            try
            {
                _batch.Keep(delivery.MessageId);
                return;
            }
            catch (Exception e)
            {
                error = e;
            }
        }
        _batch.Forget();
        // What the failure left in a scoped service must not fail the next message.
        if (_scope is not null) await EndScopeAsync();
        // A handler that reads finds an outage first. That is no fault of its message.
        if (ct.IsCancellationRequested) GoBack(error, outage: false);
        else if (NpgsqlOutage.IsDatabaseAway(error)) GoBack(error, outage: true);
        else delivery.Failure = error;
    }

    // A service that cannot be disposed changes nothing for the messages.
    private async Task EndScopeAsync()
    {
        var scope = _scope!.Value;
        (_scope, _context.Services, _transactional.Services) = (null, null, null);
        try { await scope.DisposeAsync(); }
        catch (Exception e) { LogScope(e); }
    }

    private void LogScope(Exception reason)
    {
        try { LogNotDisposed(_logger, reason); }
        catch (Exception) { /* As for the other lines. */ }
    }

    /// <summary>Sends the recording until what is left of it is committed. A message stays open when it must be tried alone.</summary>
    /// <param name="group">The deliveries of the recording, and others.</param>
    /// <param name="ct">Cancels the batch.</param>
    /// <param name="last">Whether a failed <see cref="MessageContext.ExecuteOne"/> now counts as a failed attempt.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendAsync(List<Delivery> group, CancellationToken ct, bool? last = null)
    {
        var alone = _batch.Count == 1;
        for (var repeats = 0; _batch.Count > 0 && !_returned;)
        {
            Exception error;
            try
            {
                _batch.CopyMessagesTo(_ids);
                await _batch.SendAsync(_source, ct);
                foreach (var id in _ids) Find(group, id).Settlement = Settlement.Acknowledge;
                return;
            }
            catch (PostgresException e) when (_batch.IsMarkerConflict(e))
            {
                await RemoveStoredAsync(group, ct);
                // None found: it was removed in between.
                if (_ids.Count == 0 && ++repeats > Repeats) GoBack(e, outage: false);
                ReturnIfOverTime();
                continue;
            }
            catch (Exception e)
            {
                error = e;
                // As the batch does: Npgsql can leave the commands marked as being prepared.
                if (_batch.Connected && e is not PostgresException) _pool.Return(reusable: false);
            }

            if (ct.IsCancellationRequested)
            {
                GoBack(error, outage: false);
            }
            else if (!_batch.Connected || IsAway(error))
            {
                GoBack(error, outage: true);
            }
            else if (error is PostgresException answer)
            {
                if (IsConflict(answer))
                {
                    if (++repeats > Repeats) GoBack(answer, outage: false);
                }
                // The insert has only ids: it waited too long, or the inbox table itself is the problem.
                else if (_batch.IsMarkerError(answer))
                {
                    GoBack(answer, outage: answer.SqlState != PostgresErrorCodes.LockNotAvailable);
                }
                // Every message that publishes meets it, so trying each alone would count it for all of them.
                else if (_batch.IsOutboxError(answer) && IsDeploymentFault(answer))
                {
                    GoBack(answer, outage: true);
                }
                else if (_batch.OwnerOf(answer) is var owner and >= 0)
                {
                    var delivery = Find(group, _batch.RemoveAt(owner));
                    // Out of date is what it read, so its handler must read again.
                    var readAgain = last != true && _pool.IsNotOneRow(answer);
                    if (!readAgain) delivery.Failure = answer;
                }
                // The error names nobody: what an event holds, or a constraint that is checked at the commit.
                else if (alone)
                {
                    FailOnly(group, answer);
                }
                else
                {
                    return;
                }
            }
            // Npgsql gave the recording up. With one message there is no other to suspect.
            else if (_batch.Count == 0)
            {
                if (alone) FailOnly(group, error);
                return;
            }
            // Committed, or not: the markers know.
            else
            {
                GoBack(error, outage: true);
            }

            ReturnIfOverTime();
        }
    }

    // Before each new send of the recording.
    private void ReturnIfOverTime()
    {
        if (!_returned && _batch.Count > 0 && IsOverTime) GoBack(null, outage: false);
    }

    private void FailOnly(List<Delivery> group, Exception error)
    {
        Find(group, _ids[0]).Failure = error;
        _batch.Clear();
    }

    private static Delivery Find(List<Delivery> group, Guid id)
    {
        foreach (var delivery in group)
            if (delivery.MessageId == id && delivery.Original is null) return delivery;
        throw new UnreachableException();
    }

    private async Task RemoveStoredAsync(List<Delivery> group, CancellationToken ct)
    {
        _ids.Clear();
        await _batch.RemoveStoredAsync(_source, _ids, ct);
        foreach (var id in _ids) SetDone(Find(group, id));
    }

    private static void SetDone(Delivery delivery)
    {
        delivery.Settlement = Settlement.Acknowledge;
        delivery.Duplicate = true;
        delivery.Failure = null;
    }

    // A failed message with a marker is a repeated delivery of a finished one.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SettleFailedAsync(List<Delivery> group, CancellationToken ct)
    {
        _ids.Clear();
        foreach (var delivery in group)
            // The marker of a handler that ended its transaction does not say that the message is done.
            if (delivery.Failure is not (null or TransactionEndedException)) _ids.Add(delivery.MessageId);
        if (_ids.Count > 0)
        {
            Guid[] failed = [.. _ids];
            _ids.Clear();
            await _batch.FindStoredAsync(_source, failed, _ids, ct);
            foreach (var id in _ids) SetDone(Find(group, id));
        }
        foreach (var delivery in group)
        {
            // Copies fail together, but the broker counts each of them.
            if ((delivery.Original ?? delivery).Failure is not { } failure) continue;
            _error ??= failure;
            delivery.Settlement = delivery.IsLast || failure is UnreadableMessageException or TransactionEndedException ? await EndMessageAsync(delivery, failure, ct) : Settlement.Reject;
            if (delivery.Settlement != Settlement.Return) Log(delivery, failure);
        }
    }

    // Class 53 is a server without connections, memory or disk; class 08 is what PgBouncer answers for a server that it lost.
    // A statement with the wrong number of values is 08P01 as well, but that error names the statement.
    private bool IsAway(Exception error) => NpgsqlOutage.IsDatabaseAway(error)
        || (error is PostgresException answer && (answer.SqlState.StartsWith("53", StringComparison.Ordinal)
            || (answer.SqlState.StartsWith("08", StringComparison.Ordinal) && _batch.OwnerOf(answer) < 0)));

    // The text of the outbox insert is fixed, so these cannot come from what a message published: a missing right, table, column or
    // partition, a lock, a read-only or stopped server, a prepared statement that a pooler lost, a full or broken disk. What is left,
    // such as a value that is refused, can be the fault of one message.
    private static bool IsDeploymentFault(PostgresException error) =>
        error.SqlState[..2] is "25" or "26" or "28" or "3D" or "3F" or "42" or "55" or "57" or "58"
        // "No partition of relation found for row" is a check violation without a constraint.
        || (error.SqlState == PostgresErrorCodes.CheckViolation && error.ConstraintName is null);

    private static bool IsConflict(PostgresException error) =>
        error.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure
        // "Cached plan must not change result type": a migration changed a table after this connection prepared the statement. Npgsql
        // forgets the statement, so the next try succeeds. The text is translated, and the code alone stands for other errors too.
        || (error.SqlState == PostgresErrorCodes.FeatureNotSupported && error.Routine == "RevalidateCachedQuery");

    private void GoBack(Exception? reason, bool outage)
    {
        (_returned, _outage) = (true, outage);
        _error ??= reason;
        Log(reason);
    }

    private void EndRecording()
    {
        _batch.Clear();
        _pool.Return(reusable: true);
    }

    private void Finish(List<Delivery> group, DateTimeOffset startedAt, long started)
    {
        Span<Guid> newIds = group.Count <= 128 ? stackalloc Guid[group.Count] : new Guid[group.Count];
        var (count, duplicates) = (0, 0);
        foreach (var delivery in group)
        {
            if (delivery is { Original: { } original, Settlement: Settlement.Pending })
                (delivery.Settlement, delivery.Duplicate) = (original.Settlement, original.Settlement == Settlement.Acknowledge);
            else if (delivery.Settlement == Settlement.Pending) delivery.Settlement = Settlement.Return;
            if (delivery is { SkipReason: { } reason, Settlement: Settlement.Acknowledge, Duplicate: false, Failure: null }) CountSkipped(delivery, reason);
            delivery.Failure = null;
            if (delivery.Duplicate) duplicates++;
            else if (delivery.Settlement != Settlement.Return && delivery.Original is null && !delivery.IsSpare) newIds[count++] = delivery.MessageId;
        }
        InboxProcessor.CountRecordedGroup(newIds[..count], duplicates, startedAt, started);
    }

    private void CountSkipped(Delivery delivery, string reason)
    {
        OutboxInstrumentation.InboxMessagesSkipped.Add(1, new KeyValuePair<string, object?>("messaging.destination.name", delivery.Route.Filters!.Queue));
        try { LogSkipped(_logger, delivery.MessageId, delivery.Route.HandlerType, reason); }
        catch (Exception) { /* As for the other lines. */ }
    }

    private async Task PauseAsync(CancellationToken ct)
    {
        try { await Task.Delay(_limits.Outage, _time, ct); }
        catch (OperationCanceledException) { /* The group goes back at once. */ }
    }

    // A logger that throws must not decide what happens to a committed message.
    private void Log(Delivery delivery, Exception failure)
    {
        try { LogFailed(_logger, failure, delivery.MessageId, delivery.Route.HandlerType, delivery.Settlement); }
        catch (Exception) { /* See above. */ }
    }

    private void Log(Exception? reason)
    {
        try { LogReturned(_logger, reason); }
        catch (Exception) { /* See above. */ }
    }

    [LoggerMessage(1, LogLevel.Warning, "Message {MessageId} failed in {Handler}: {Settlement}.")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid messageId, Type handler, Settlement settlement);

    [LoggerMessage(2, LogLevel.Warning, "The messages of a group that are not committed go back to the broker, which does not count the attempt.")]
    private static partial void LogReturned(ILogger logger, Exception? exception);

    [LoggerMessage(3, LogLevel.Warning, "A service of the scope of a group cannot be disposed. Its messages are not affected.")]
    private static partial void LogNotDisposed(ILogger logger, Exception exception);

    [LoggerMessage(6, LogLevel.Information, "Message {MessageId} was skipped before {Handler}: {Reason}")]
    private static partial void LogSkipped(ILogger logger, Guid messageId, Type handler, string reason);

    public void Dispose()
    {
        _watch.Dispose();
        _batch.Dispose();
        _claim.Dispose();
    }
}
