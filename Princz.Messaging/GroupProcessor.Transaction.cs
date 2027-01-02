using System.Data;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Messaging;

// Handlers with IHandleInTransaction<T>: each message in a transaction of its own, which claims the marker first. What is not decided here
// is settled as for recorded groups.
internal sealed partial class GroupProcessor
{
    private readonly TransactionContext _transactional;
    private readonly NpgsqlTransactionClaim _claim;

    private enum Step
    {
        Claim,
        Handle,
        // The insert of the events and the commit, in one batch.
        Insert,
        Commit,
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask TryInTransactionsAsync(List<Delivery> group, CancellationToken ct)
    {
        var first = true;
        foreach (var delivery in group)
        {
            if (!IsOpen(delivery)) continue;
            if (!first && IsOverTime)
            {
                GoBack(null, outage: false);
                return;
            }
            first = false;
            var repeats = 0;
            while (await TryInTransactionAsync(delivery, ct) is { } conflict)
            {
                if (++repeats <= Repeats && !IsOverTime) continue;
                GoBack(conflict, outage: false);
                break;
            }
            if (_returned) return;
        }
    }

    /// <summary>Handles one message and commits it, or decides why not.</summary>
    /// <returns>The deadlock or serialization failure after which it must be tried again, or null.</returns>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<Exception?> TryInTransactionAsync(Delivery delivery, CancellationToken ct)
    {
        _current = delivery;
        var step = Step.Claim;
        NpgsqlConnection? connection = null;
        NpgsqlTransaction? transaction = null;
        try
        {
            connection = await _source.OpenConnectionAsync(ct);
            transaction = await connection.BeginTransactionAsync(((TransactionRoute)delivery.Route).IsolationLevel, ct);
            if (!await _claim.TryClaimAsync(connection, transaction, delivery.MessageId, delivery.Key, ct))
            {
                SetDone(delivery);
                return null;
            }

            step = Step.Handle;
            var error = await HandleInTransactionAsync(delivery, connection, transaction, ct);
            // Left behind: somebody else has settled the delivery, and it may serve another message.
            if (_returned) return null;
            if (IsEnded(connection, transaction))
            {
                delivery.Failure = new TransactionEndedException(delivery.Route.HandlerType, error);
                return null;
            }
            if (error is not null) return Decide(delivery, step, error, connection, ct);

            var events = _transactional.TakeEvents();
            step = events is null ? Step.Commit : Step.Insert;
            if (events is null) await NpgsqlOutboxCommit.CommitAsync(transaction, ct);
            else await _writer.InsertAndCommitAsync(transaction, events, ct);
            delivery.Settlement = Settlement.Acknowledge;
            if (_transactional.TakeStoredEvents() || events is not null) _writer.NotifyCommitted();
            return null;
        }
        catch (Exception e)
        {
            return Decide(delivery, step, e, connection, ct);
        }
        finally
        {
            if (_transactional.TakeEvents() is { } unused) _writer.ReturnBuffer(unused);
            _transactional.EndEnlisted();
            // First the services, which can use the connection. What did not commit is rolled back before the message is settled.
            if (_scope is not null) await EndScopeAsync();
            await EndAsync(transaction);
            await EndAsync(connection);
        }
    }

    // An error here changes nothing: the transaction is committed, or it never will be.
    private static async ValueTask EndAsync(IAsyncDisposable? used)
    {
        if (used is null) return;
        try { await used.DisposeAsync(); }
        catch (Exception) { /* See above. */ }
    }

    /// <returns>Why the handler failed, or null.</returns>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<Exception?> HandleInTransactionAsync(Delivery delivery, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        _transactional.Open(delivery.MessageId, connection, transaction, delivery);
        var handling = _watch.Begin(ct);
        Exception? error = null;
        try
        {
            _transactional.BeginFlow();
            if (_scopes is not null)
            {
                _transactional.Services = BeginScope(_scopes);
                _transactional.EnlistAll();
            }
            await ((TransactionRoute)delivery.Route).HandleAsync(delivery, _transactional, handling);
            // Its own mistake, and Npgsql would refuse the commit in a way that looks like a fault of the connection.
            if ((connection.FullState & (ConnectionState.Executing | ConnectionState.Fetching)) != 0)
                throw new InvalidOperationException("The handler returned while a command or a reader of its transaction was still open. Await and dispose everything that uses the connection.");
            // Without the transaction, each statement of the save would commit by itself.
            if (_transactional.HasEnlisted && !IsEnded(connection, transaction)) await _transactional.SaveEnlistedAsync(handling);
        }
        catch (Exception e)
        {
            error = e;
        }
        _transactional.Close();
        if (!_watch.End(out var canceled))
        {
            _returned = true;
            return null;
        }
        if (delivery.Route.Filters is not null) delivery.SkipReason = _transactional.Filtering.SkipReason;
        if (canceled && !NpgsqlOutage.IsDatabaseAway(error)) return OverTime(error);
        return error;
    }

    private IServiceProvider BeginScope(IServiceScopeFactory scopes)
    {
        var scope = scopes.CreateAsyncScope();
        _scope = scope;
        return scope.ServiceProvider;
    }

    // A broken connection ended it as well, and that is no mistake of the handler.
    private static bool IsEnded(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        if ((connection.FullState & ConnectionState.Broken) != 0) return false;
        try
        {
            _ = transaction.IsolationLevel;
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>What an error means for the message.</summary>
    /// <returns>The error, when it only says that two transactions met.</returns>
    private Exception? Decide(Delivery delivery, Step step, Exception error, NpgsqlConnection? connection, CancellationToken ct)
    {
        var answer = AnswerIn(error);
        if (ct.IsCancellationRequested) GoBack(error, outage: false);
        else if (answer is not null && IsConflict(answer)) return error;
        else if (NpgsqlOutage.IsDatabaseAway(error) || answer?.SqlState.StartsWith("53", StringComparison.Ordinal) == true) GoBack(error, outage: true);
        // As for the insert of the events below: the handler did not write this statement. Also when it caught the error, which aborted
        // the transaction.
        else if (answer is not null && _transactional.ScheduleError is { } own && IsDeploymentFault(own)
            && (ReferenceEquals(answer, own) || answer.SqlState == PostgresErrorCodes.InFailedSqlTransaction)) GoBack(error, outage: true);
        else if (step == Step.Handle) delivery.Failure = error;
        // A busy key is normal, and each of its messages would write the line of GoBack. A table that a migration locks gives the same error.
        else if (step == Step.Claim && _keyWaits is not null && error is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable })
        {
            (_returned, _error) = (true, _error ?? error);
            LogWaited(delivery);
        }
        // It has only ids: it waited too long, or the inbox table itself is the problem.
        else if (step == Step.Claim) GoBack(error, outage: error is not PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable });
        // The handler caught an SQL error, and PostgreSQL has aborted the transaction.
        else if (error is PostgresException { SqlState: PostgresErrorCodes.InFailedSqlTransaction } aborted) delivery.Failure = NpgsqlCheckedCommit.Aborted(aborted);
        else if ((connection!.FullState & ConnectionState.Broken) != 0) GoBack(error, outage: true);
        // The insert of the events has a fixed text, so these come from the deployment.
        else if (step == Step.Insert && error is PostgresException fault && fault.BatchCommand?.CommandText != NpgsqlCheckedCommit.CommitSql && IsDeploymentFault(fault)) GoBack(error, outage: true);
        // A value that is refused, a constraint that is checked at the commit, or a transaction that was aborted.
        else if (error is PostgresException or InvalidOperationException) delivery.Failure = error;
        // Also an OutboxCommitUnknownException: the marker knows.
        else GoBack(error, outage: true);
        return null;
    }

    private void LogWaited(Delivery delivery)
    {
        if (!_keyWaits!.Allows(_time)) return;
        try { LogKeyWait(_logger, delivery.MessageId, delivery.Route.HandlerType, _limits.MarkerWait); }
        catch (Exception) { /* As for the other lines. */ }
    }

    [LoggerMessage(7, LogLevel.Warning, "Message {MessageId} of {Handler} waited {Wait} for its key or for the inbox table, and goes back to the broker, which does not count the attempt. This is logged at most once a minute for each queue.")]
    private static partial void LogKeyWait(ILogger logger, Guid messageId, Type handler, TimeSpan wait);

    // EF Core wraps it. Not below a timeout: that is why the handler failed.
    private static PostgresException? AnswerIn(Exception? error)
    {
        while (error is not (null or PostgresException or TimeoutException)) error = error.InnerException;
        return error as PostgresException;
    }
}

/// <summary>A handler committed or rolled back the transaction of the runtime. When it committed, its marker is stored without its events, so
/// a repeated delivery would be acknowledged and hide the loss.</summary>
internal sealed class TransactionEndedException(Type handler, Exception? inner)
    : Exception($"{handler} ended the transaction of the runtime. What it wrote may be committed, and its events are not. Correct the handler, which must neither commit nor roll back nor dispose the transaction, and compare the data before the message is sent again.", inner);
