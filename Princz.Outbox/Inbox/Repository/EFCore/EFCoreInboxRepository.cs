using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using Princz.Outbox.Outbox.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;

namespace Princz.Outbox.Inbox.Repository.EFCore
{
    internal sealed class EFCoreInboxRepository<T>(T dbContext, bool ownsContext = true) : IInboxRepository, IDisposable, IAsyncDisposable
        where T : DbContext, IOutboxDbContext
    {
        public async Task<IInboxProcessingSession?> BeginProcessingAsync(string messageId, string consumerType, CancellationToken ct = default)
        {
            var transaction = await dbContext.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            try
            {
                // A conflicting unfinished insert waits. Rollback lets this insert succeed;
                // commit makes it return zero, which is a completed duplicate.
                if (await InsertAsync(messageId, consumerType, ct).ConfigureAwait(false))
                    return new ProcessingSession(dbContext, transaction);

                await transaction.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            catch
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        // A retrying strategy rejects a save inside a transaction opened outside it. After a commit whose
        // outcome is unknown, the retried insert finds the marker and reports a completed duplicate.
        public Task ExecuteProcessingAsync(Func<CancellationToken, Task> attempt, CancellationToken ct = default)
        {
            var strategy = dbContext.Database.CreateExecutionStrategy();
            return strategy.RetriesOnFailure ? strategy.ExecuteAsync(attempt, ct) : attempt(ct);
        }

        public Task<bool> TryAddAsync(string messageId, string consumerType, CancellationToken ct = default)
            => InsertAsync(messageId, consumerType, ct);

        private async Task<bool> InsertAsync(string messageId, string consumerType, CancellationToken ct)
            => await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO outbox.inbox_messages (message_id, consumer_type, processed_on_utc)
                VALUES ({messageId}, {consumerType}, {DateTime.UtcNow})
                ON CONFLICT (message_id, consumer_type) DO NOTHING
                """, ct).ConfigureAwait(false) > 0;

        public async Task RemoveAsync(string messageId, string consumerType, CancellationToken ct = default)
        {
            await dbContext.InboxMessages
                .Where(m => m.MessageId == messageId && m.ConsumerType == consumerType)
                .ExecuteDeleteAsync(ct);
        }

        public void Dispose()
        {
            if (ownsContext)
                dbContext.Dispose();
        }

        public ValueTask DisposeAsync() => ownsContext ? dbContext.DisposeAsync() : ValueTask.CompletedTask;

        private sealed class ProcessingSession(T context, IDbContextTransaction transaction) : IInboxProcessingSession
        {
            private bool _committed;
            private bool _disposed;
            public DbContext DbContext => context;
            public DbTransaction Transaction => transaction.GetDbTransaction();

            public async Task CommitAsync(CancellationToken ct = default)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_committed)
                    ThrowHelper.ThrowInvalidOperationException("The inbox session has already committed.");
                await context.SaveChangesAsync(ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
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
                    await transaction.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    // Failed attempts must not replay rolled-back tracked business writes in
                    // a later delivery/retry using this repository's dedicated context.
                    if (!_committed)
                        context.ChangeTracker.Clear();
                }
            }
        }
    }
}
