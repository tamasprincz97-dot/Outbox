using System.Runtime.CompilerServices;
using Microsoft.Extensions.ObjectPool;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Ends the transaction of an inbox session or a unit of work, or fails when PostgreSQL has aborted it. After an SQL error that
/// the application caught, PostgreSQL answers COMMIT with a rollback, and Npgsql reports that as success: a delivery would be
/// acknowledged with nothing stored. A statement in front of the COMMIT fails there (SQLSTATE 25P02), in the same round trip.
/// </summary>
/// <remarks>
/// Prepared, as the marker insert without a lock-wait limit is: the first use on a physical connection takes one more round trip. A preparation that fails
/// in the aborted transaction leaves nothing behind on the connection (InboxFailedAttemptTests).
/// </remarks>
internal sealed class NpgsqlCheckedCommit : IPooledResettable
{
    // Reads no table and returns no row.
    private const string CheckSql = "SELECT 1 WHERE false";

    // One Sync covers both statements, so a failed check skips the COMMIT. Two commands and not one text, because Npgsql splits a
    // text only while its SQL rewriting is on. Batches hold no connection while pooled, so the process-wide pools serve every
    // data source.
    private static readonly ObjectPool<NpgsqlCheckedCommit> Commits = NpgsqlCommandPool.Create(static () => new NpgsqlCheckedCommit());

    internal const string CommitSql = "COMMIT";

    private readonly NpgsqlBatchCommand _check = new(CheckSql);
    private readonly NpgsqlBatch _batch;

    private NpgsqlCheckedCommit() => _batch = new() { BatchCommands = { _check, new(CommitSql) } };

    // The time limit of a preparation on a connection without a command timeout; reset after each use.
    private CancellationTokenSource? _limit;

    /// <summary>Commits the transaction in one round trip.</summary>
    /// <param name="transaction">The transaction to commit.</param>
    /// <param name="ct">Cancels the round trip; with <paramref name="reportUnknown"/> only the preparation before it.</param>
    /// <param name="timeout">The time limit in seconds; null for the command timeout of the connection.</param>
    /// <param name="reportUnknown">Throw <see cref="OutboxCommitUnknownException"/> when the round trip that carries the COMMIT
    /// leaves the outcome unknown (<see cref="NpgsqlOutboxCommit.IsUnknown"/>), and do not let the token cancel that round trip.
    /// The preparation before it is not classified, because no COMMIT was sent then; it gets <paramref name="timeout"/> when the
    /// connection has no command timeout.</param>
    /// <param name="last">A statement that returns no rows and runs before the COMMIT, in the same round trip. It takes the place of the
    /// check, because it fails in an aborted transaction as well. Null for the check.</param>
    /// <exception cref="InvalidOperationException">PostgreSQL has aborted the transaction, or the application has ended it.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask CommitAsync(NpgsqlTransaction transaction, CancellationToken ct, int? timeout = null,
        bool reportUnknown = false, NpgsqlBatchCommand? last = null)
    {
        // Throws when the application ended the transaction itself: outside one, both statements would succeed.
        _ = transaction.IsolationLevel;
        // ! An active transaction has its connection.
        var connection = transaction.Connection!;
        var commit = Commits.Get();
        try
        {
            var batch = commit._batch.Bind(connection, transaction);
            // Set on every use: the batch is pooled, and a limit of an earlier use must not stay.
            batch.Timeout = timeout ?? connection.CommandTimeout;
            // A prepared batch command keeps the statement name of the connection it was prepared on, until its text is set again
            // (NpgsqlPreparation). Without a round trip when this connection has the statements.
            var commands = batch.BatchCommands;
            if (last is not null) commands[0] = last;
#pragma warning disable S1656 // Deliberate: the setter is what drops the prepared statement.
            for (var i = 0; i < commands.Count; i++) commands[i].CommandText = commands[i].CommandText;
#pragma warning restore S1656
            // The preparation sends no COMMIT, so the token may cancel it. It has the command timeout of the connection and not
            // the batch's; without one (0) it gets the batch's limit here.
            if (reportUnknown && connection.CommandTimeout == 0 && batch.Timeout > 0)
                await commit.PrepareWithinAsync(batch.Timeout, ct);
            else
                await batch.PrepareAsync(ct);
            // Nothing was sent yet, and from here on the token no longer counts. A preparation without a round trip ignores it.
            if (reportUnknown) ct.ThrowIfCancellationRequested();
            // With reportUnknown the token does not reach the round trip that carries the COMMIT: canceling it could only turn a
            // known answer into an unknown one. The batch's time limit still ends it.
            var send = reportUnknown ? CancellationToken.None : ct;
            // ExecuteNonQuery wraps this reader in one more Task. Read to the last result: the COMMIT's comes after the check's,
            // and disposing the reader earlier would swallow its timeout or cancellation.
            try
            {
                await using var reader = await batch.ExecuteReaderAsync(send);
                while (await reader.NextResultAsync(send)) { }
            }
            catch (Exception ex) when (reportUnknown && NpgsqlOutboxCommit.IsUnknown(ex, transaction))
            {
                throw new OutboxCommitUnknownException([], ex);
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InFailedSqlTransaction)
        {
            throw Aborted(ex);
        }
        finally { Commits.Return(commit); }
    }

    // Prepares within a time limit and the token. The source stays with the pooled commit, so a later use allocates nothing.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PrepareWithinAsync(int seconds, CancellationToken ct)
    {
#pragma warning disable ZA1102 // The field owns it: disposed below when it cannot be reset, or in Dispose.
        var limit = _limit ??= new CancellationTokenSource();
#pragma warning restore ZA1102
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            using (ct.UnsafeRegister(static source => (source as CancellationTokenSource)?.Cancel(), limit))
                await _batch.PrepareAsync(limit.Token);
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested)
        {
            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ex.Message, ex, ct);
            throw new NpgsqlException("The COMMIT was not sent: preparing it exceeded the time limit.",
                new TimeoutException($"Preparing the COMMIT took longer than {seconds} s.", ex));
        }
        finally
        {
            if (!limit.TryReset())
            {
                limit.Dispose();
                _limit = null;
            }
        }
    }

    /// <summary>What a commit throws when PostgreSQL has aborted its transaction.</summary>
    internal static InvalidOperationException Aborted(PostgresException ex) =>
        new("An SQL statement had failed in this transaction and its error was ignored, so PostgreSQL had aborted the transaction and "
            + "nothing can be committed. The work is rolled back; an inbox delivery fails. Let the SQL error leave the handler or the "
            + "operation, or avoid it with ON CONFLICT, or set a savepoint before the statement and roll back to it.", ex);

    public bool TryReset()
    {
        _batch.Unbind();
        _batch.BatchCommands[0] = _check;
        return true;
    }

    public void Dispose()
    {
        _batch.Dispose();
        _limit?.Dispose();
    }
}
