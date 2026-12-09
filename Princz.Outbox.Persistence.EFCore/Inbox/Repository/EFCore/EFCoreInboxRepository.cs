using System.Collections.Frozen;
using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

internal sealed class EFCoreInboxRepository<T>(T dbContext, bool ownsContext = true, int? lockWaitMilliseconds = null) : IInboxRepository, IDisposable, IAsyncDisposable
    where T : DbContext, IOutboxDbContext
{
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    public async ValueTask<IInboxProcessingSession?> BeginProcessingAsync(Guid messageId, int consumerId, CancellationToken ct = default)
    {
        EnsureOwnTransaction();
        var transaction = await dbContext.Database.BeginTransactionAsync(ct);
        try
        {
            // A conflicting unfinished insert waits. Rollback lets this insert succeed;
            // commit makes it return zero, which is a completed duplicate.
            if (await NpgsqlInboxInsert.TryInsertAsync((NpgsqlConnection)dbContext.Database.GetDbConnection(),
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
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    public async ValueTask<IInboxBatchProcessingSession?> BeginBatchProcessingAsync(Guid[] messageIds, int consumerId,
        CancellationToken ct = default)
    {
        EnsureOwnTransaction();
        var transaction = await dbContext.Database.BeginTransactionAsync(ct);
        try
        {
            var claimed = await NpgsqlInboxInsertMany.InsertAsync((NpgsqlConnection)dbContext.Database.GetDbConnection(),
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
        [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
        public async ValueTask CommitAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_committed)
                ThrowHelper.ThrowInvalidOperationException("The inbox session has already committed.");
            // This save is followed by the commit. If it fails, session disposal rolls back the transaction.
            // Handler-initiated saves keep the context's own savepoint policy.
            var database = context.Database;
            var savepoints = database.AutoSavepointsEnabled;
            database.AutoSavepointsEnabled = false;
            try
            {
                await context.SaveChangesAsync(ct);
            }
            finally
            {
                database.AutoSavepointsEnabled = savepoints;
            }
            await transaction.CommitAsync(ct);
            _committed = true;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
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
                // Failed attempts must not replay rolled-back tracked business writes in a later delivery/retry.
                // The context may be the scope's shared one (AddInboxServices()), whose tracker is cleared too.
                if (!_committed)
                    context.ChangeTracker.Clear();
            }
        }
    }
}
