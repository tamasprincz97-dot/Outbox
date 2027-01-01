using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>
/// The library's own save and commit, for an inbox session and a unit of work. It returns only when the context's changes and
/// events were written and PostgreSQL had not aborted the transaction before EF sent the commit.
/// </summary>
/// <remarks>
/// The number that a save returns is no proof: an interceptor can answer a save (<c>SuppressWithResult</c>), and EF then writes
/// nothing, or run a failing statement after the rows were written. Not detected: an interceptor that also accepts or clears the
/// changes, because one that writes the rows itself does the same; a plain property that is changed after the save; and an SQL
/// error that a transaction interceptor causes and ignores while EF is already committing.
/// </remarks>
internal static class EFCoreCheckedSave
{
    private const string CheckName = "outbox_commit_check";

    /// <exception cref="InvalidOperationException">PostgreSQL has aborted the transaction, or the save left work unsaved.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask SaveAndCommitAsync(DbContext context, IDbContextTransaction transaction, CancellationToken ct)
    {
        await SaveAsync(context, ct);
        await CheckWithNextCommandAsync(transaction, ct);
        try { await transaction.CommitAsync(ct); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InFailedSqlTransaction) { throw NpgsqlCheckedCommit.Aborted(ex); }
    }

    /// <summary>The last save before the commit of the transaction that the context is in.</summary>
    /// <exception cref="InvalidOperationException">The save left work unsaved.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask SaveAsync(DbContext context, CancellationToken ct)
    {
        // The commit follows. If the save fails, the owner rolls the transaction back, so EF's savepoint around the save would
        // protect nothing and cost a round trip. Saves that the application makes keep the context's own policy.
        var database = context.Database;
        var savepoints = database.AutoSavepointsEnabled;
        database.AutoSavepointsEnabled = false;
        try { await context.SaveChangesAsync(ct); }
        finally { database.AutoSavepointsEnabled = savepoints; }
        ThrowIfUnsaved(context);
    }

    /// <summary>For the time between the last save and the commit.</summary>
    /// <exception cref="InvalidOperationException">The save left work unsaved.</exception>
    internal static void ThrowIfUnsaved(DbContext context)
    {
        // What the save wrote is accepted by now, so only the states count and no second search for changes is needed.
        var tracker = context.ChangeTracker;
        var detect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        bool left;
        try { left = tracker.HasChanges() || OutboxSaveChangesInterceptor.HasPendingMessages(context); }
        finally { tracker.AutoDetectChangesEnabled = detect; }
        if (left)
            throw new InvalidOperationException("The save before the commit left changes or events unsaved, so nothing is committed. "
                + "Probably an EF Core interceptor answered the save (SuppressWithResult), or added changes after it.");
    }

    /// <summary>Makes the next command, the commit, fail when PostgreSQL has aborted the transaction.</summary>
    internal static Task CheckWithNextCommandAsync(IDbContextTransaction transaction, CancellationToken ct) =>
        // PostgreSQL answers the COMMIT of an aborted transaction with a rollback, and Npgsql reports that as success. EF must send
        // the COMMIT, because its interceptors wake the dispatcher. A savepoint costs no round trip: Npgsql sends it in front of
        // the next command, and an aborted transaction refuses it (SQLSTATE 25P02). Npgsql then closes that connection.
        // A transaction that the library did not begin itself may be of another type, and has then no such check.
        transaction is IInfrastructure<DbTransaction> { Instance: NpgsqlTransaction npgsql } ? npgsql.SaveAsync(CheckName, ct) : Task.CompletedTask;
}
