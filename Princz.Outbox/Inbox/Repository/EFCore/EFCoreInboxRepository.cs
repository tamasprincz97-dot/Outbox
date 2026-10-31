using Princz.Outbox.Outbox.Database;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Princz.Outbox.Inbox.Repository.EFCore
{
    internal sealed class EFCoreInboxRepository<T>(T dbContext) : IInboxRepository, IDisposable, IAsyncDisposable
        where T : DbContext, IOutboxDbContext
    {
        public async Task<bool> TryAddAsync(string messageId, string consumerType, CancellationToken ct = default)
        {
            try
            {
                dbContext.InboxMessages.Add(new InboxMessageEntity
                {
                    MessageId = messageId,
                    ConsumerType = consumerType,
                    ProcessedOnUtc = DateTime.UtcNow
                });
                await dbContext.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Duplicate — already processed. Drop the failed-to-insert entity from the tracker.
                dbContext.ChangeTracker.Clear();
                return false;
            }
        }

        public async Task RemoveAsync(string messageId, string consumerType, CancellationToken ct = default)
        {
            await dbContext.InboxMessages
                .Where(m => m.MessageId == messageId && m.ConsumerType == consumerType)
                .ExecuteDeleteAsync(ct);
        }

        // This repository owns the DbContext handed to it by the factory registration, so it is
        // responsible for disposing it. Both sync and async are implemented so disposal works
        // whether the DI scope is torn down synchronously (using var scope) or asynchronously.
        public void Dispose() => dbContext.Dispose();

        public ValueTask DisposeAsync() => dbContext.DisposeAsync();
    }
}
