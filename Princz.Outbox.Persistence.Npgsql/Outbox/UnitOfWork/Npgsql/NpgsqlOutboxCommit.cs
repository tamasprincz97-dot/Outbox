using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The commits that the library sends through Npgsql for the units of work, <c>outbox.CommitAsync</c> and the one-line call
/// (<see cref="StandaloneOutbox"/>), and what their errors mean (Q10 of the adoption design). A commit that may have succeeded
/// throws <see cref="OutboxCommitUnknownException"/>; one that surely stored nothing throws its own error.
/// </summary>
/// <remarks>
/// <para>Once a statement that can commit was sent: an error of severity ERROR from PostgreSQL other than 57014 stored nothing,
/// also a 40001 or a deferred 23505 at the COMMIT, which end the transaction too. Every other error, 57014 included, stored
/// nothing while Npgsql still sees the transaction open, because the COMMIT has not run. When the transaction or the connection
/// has ended, the outcome is unknown: a lost answer, a silent server, a 57014 after the COMMIT had finished.</para>
/// <para>The inbox sessions and the EF Core unit of work keep their own errors (decision B5).</para>
/// </remarks>
internal static class NpgsqlOutboxCommit
{
    /// <summary>The time limit of a separate COMMIT when the connection has none (Command Timeout=0).</summary>
    internal const int DefaultTimeoutSeconds = 30;

    /// <summary>
    /// Sends a separate COMMIT, which fails when PostgreSQL has aborted the transaction (<see cref="NpgsqlCheckedCommit"/>). The
    /// token cancels only what comes before the COMMIT, including the preparation of the commit statements on a new physical
    /// connection: a COMMIT that was sent cannot be undone, and canceling it would only turn a known answer into an unknown one.
    /// The time limit, of the preparation as well, is the command timeout of the connection, or
    /// <see cref="DefaultTimeoutSeconds"/>.
    /// </summary>
    /// <param name="transaction">The transaction to commit.</param>
    /// <param name="ct">See above.</param>
    /// <param name="last">A statement without rows that goes with the COMMIT, in the place of the check.</param>
    /// <exception cref="OperationCanceledException">The token was canceled before the COMMIT; nothing is committed.</exception>
    /// <exception cref="NpgsqlException">The preparation failed or exceeded the time limit; nothing is committed.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended, or PostgreSQL has aborted it.</exception>
    /// <exception cref="OutboxCommitUnknownException">The outcome is unknown.</exception>
    internal static ValueTask CommitAsync(NpgsqlTransaction transaction, CancellationToken ct, NpgsqlBatchCommand? last = null)
    {
        if (ct.IsCancellationRequested)
            return ValueTask.FromCanceled(ct);
        // A transaction that the application ended is a certain error, not an unknown outcome.
        _ = transaction.IsolationLevel;
        // ! An active transaction has its connection.
        return NpgsqlCheckedCommit.CommitAsync(transaction, ct, TimeoutSeconds(transaction.Connection!), reportUnknown: true, last);
    }

    /// <summary>The time limit of a round trip that carries a commit: the command timeout of the connection, or
    /// <see cref="DefaultTimeoutSeconds"/> when that is 0.</summary>
    internal static int TimeoutSeconds(NpgsqlConnection connection) =>
        connection.CommandTimeout is > 0 and var seconds ? seconds : DefaultTimeoutSeconds;

    /// <summary>
    /// Whether <paramref name="ex"/>, thrown by a round trip that carried a COMMIT for <paramref name="transaction"/>, leaves the
    /// outcome unknown. Null for a statement that PostgreSQL commits by itself: there is no state to ask then, so everything but an
    /// ERROR other than 57014 is unknown.
    /// </summary>
    internal static bool IsUnknown(Exception ex, NpgsqlTransaction? transaction)
    {
        var postgres = ex as PostgresException ?? ex.InnerException as PostgresException;
        if (postgres is { InvariantSeverity: "ERROR" } && postgres.SqlState != PostgresErrorCodes.QueryCanceled)
            return false;
        if (transaction is null)
            return true;
        // Npgsql reads the state from the server's last answer, and throws once the transaction or the connection has ended.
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
}
