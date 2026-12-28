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

    private readonly NpgsqlBatch _batch = new() { BatchCommands = { new(CheckSql), new("COMMIT") } };

    /// <summary>Commits the transaction in one round trip.</summary>
    /// <param name="transaction">The transaction to commit.</param>
    /// <param name="ct">Cancels the round trip.</param>
    /// <param name="timeout">The time limit in seconds; null for the command timeout of the connection.</param>
    /// <param name="reportUnknown">Throw <see cref="OutboxCommitUnknownException"/> when the round trip that carries the COMMIT
    /// leaves the outcome unknown (<see cref="NpgsqlOutboxCommit.IsUnknown"/>). The preparation before it is not classified,
    /// because no COMMIT was sent then.</param>
    /// <exception cref="InvalidOperationException">PostgreSQL has aborted the transaction, or the application has ended it.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask CommitAsync(NpgsqlTransaction transaction, CancellationToken ct, int? timeout = null,
        bool reportUnknown = false)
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
#pragma warning disable S1656 // Deliberate: the setter is what drops the prepared statement.
            for (var i = 0; i < commands.Count; i++) commands[i].CommandText = commands[i].CommandText;
#pragma warning restore S1656
            await batch.PrepareAsync(ct);
            // ExecuteNonQuery wraps this reader in one more Task. Read to the last result: the COMMIT's comes after the check's,
            // and disposing the reader earlier would swallow its timeout or cancellation.
            try
            {
                await using var reader = await batch.ExecuteReaderAsync(ct);
                while (await reader.NextResultAsync(ct)) { }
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

    /// <summary>What a commit throws when PostgreSQL has aborted its transaction.</summary>
    internal static InvalidOperationException Aborted(PostgresException ex) =>
        new("An SQL statement had failed in this transaction and its error was ignored, so PostgreSQL had aborted the transaction and "
            + "nothing can be committed. The work is rolled back; an inbox delivery fails. Let the SQL error leave the handler or the "
            + "operation, or avoid it with ON CONFLICT, or set a savepoint before the statement and roll back to it.", ex);

    public bool TryReset()
    {
        _batch.Unbind();
        return true;
    }

    public void Dispose() => _batch.Dispose();
}
