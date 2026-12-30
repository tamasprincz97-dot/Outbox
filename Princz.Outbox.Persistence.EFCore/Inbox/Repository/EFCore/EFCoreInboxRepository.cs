using System.Collections.Frozen;
using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

internal sealed class EFCoreInboxRepository<T>(T dbContext, bool ownsContext = true, int? lockWaitMilliseconds = null,
    bool refuseUsedContext = false, string? schema = null) : IInboxRepository, IDisposable, IAsyncDisposable
    where T : DbContext, IOutboxDbContext
{
    private readonly NpgsqlInboxCommands _commands = NpgsqlInboxCommands.For(schema ?? OutboxModelLayout.InboxSchemaOf(dbContext.Model));

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<IInboxProcessingSession?> BeginProcessingAsync(Guid messageId, int consumerId, CancellationToken ct = default)
    {
        EnsureOwnTransaction();
        var transaction = await dbContext.Database.BeginTransactionAsync(ct);
        try
        {
            // A conflicting unfinished insert waits. Rollback lets this insert succeed;
            // commit makes it return zero, which is a completed duplicate.
            if (await NpgsqlInboxInsert.TryInsertAsync(_commands, (NpgsqlConnection)dbContext.Database.GetDbConnection(),
                    (NpgsqlTransaction)transaction.GetDbTransaction(), messageId, consumerId, lockWaitMilliseconds, ct))
            {
                return new ProcessingSession(dbContext, transaction);
            }

            await transaction.DisposeAsync();
            return null;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<IInboxBatchProcessingSession?> BeginBatchProcessingAsync(Guid[] messageIds, int consumerId,
        CancellationToken ct = default)
    {
        EnsureOwnTransaction();
        var transaction = await dbContext.Database.BeginTransactionAsync(ct);
        try
        {
            var claimed = await NpgsqlInboxInsertMany.InsertAsync(_commands, (NpgsqlConnection)dbContext.Database.GetDbConnection(),
                (NpgsqlTransaction)transaction.GetDbTransaction(), messageIds, consumerId, lockWaitMilliseconds, ct);
            if (claimed.Count > 0)
                return new ProcessingSession(dbContext, transaction, claimed);

            await transaction.DisposeAsync();
            return null;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    // A retrying strategy rejects a save inside a transaction opened outside it. After a commit whose
    // outcome is unknown, the retried insert finds the marker and reports a completed duplicate.
    public ValueTask ExecuteProcessingAsync<TState>(Func<TState, CancellationToken, ValueTask> attempt, TState state,
        CancellationToken ct = default)
    {
        EnsureOwnTransaction();
        var strategy = dbContext.Database.CreateExecutionStrategy();
        // A scope used for several deliveries reads stale entities, and a failed attempt clears the context: a retry would then lose
        // a change to an entity loaded earlier, but send its event.
        if (refuseUsedContext
            && (dbContext.ChangeTracker.Entries().Any() || OutboxSaveChangesInterceptor.HasPendingMessages(dbContext)))
        {
            throw new InvalidOperationException($"{typeof(T).Name} already tracks entities or holds events before the claim. They can "
                + "be out of date, and a failed attempt would lose them without an error. Use a new scope for each delivery, and load, change "
                + "and stage only in the handler.");
        }

        return strategy.RetriesOnFailure
            ? new ValueTask(strategy.ExecuteAsync((Attempt: attempt, State: state),
                static (operation, token) => operation.Attempt(operation.State, token).AsTask(), ct))
            : attempt(state, ct);
    }

    private void EnsureOwnTransaction()
    {
        if (dbContext.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("The inbox processor owns its transaction. Use ProcessInboxInTransactionAsync for an existing EF transaction.");
    }

    public void Dispose()
    {
        if (ownsContext)
            dbContext.Dispose();
    }

    public ValueTask DisposeAsync() => ownsContext ? dbContext.DisposeAsync() : ValueTask.CompletedTask;

    private sealed class ProcessingSession(T context, IDbContextTransaction transaction, IReadOnlySet<Guid>? newMessageIds = null)
        : IEFCoreInboxProcessingSession, IInboxBatchProcessingSession
    {
        public IReadOnlySet<Guid> NewMessageIds => newMessageIds ?? FrozenSet<Guid>.Empty;
        private bool _committed;
        private bool _disposed;
        public DbContext DbContext => context;
        public DbTransaction Transaction => transaction.GetDbTransaction();

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        public async ValueTask CommitAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_committed)
                ThrowHelper.ThrowInvalidOperationException("The inbox session has already committed.");
            await EFCoreCheckedSave.SaveAndCommitAsync(context, transaction, ct);
            _committed = true;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;
            try
            {
                await transaction.DisposeAsync();
            }
            finally
            {
                // Failed attempts must not replay rolled-back tracked business writes in a later delivery/retry, nor the events
                // added for them, which wait beside the tracker.
                // The context may be the scope's shared one (AddInboxServices()): what it held before the session goes too.
                if (!_committed)
                {
                    // First: it cannot throw, while Clear can on a context that the handler disposed.
                    OutboxSaveChangesInterceptor.DropPendingMessages(context);
                    context.ChangeTracker.Clear();
                }
            }
        }
    }
}
