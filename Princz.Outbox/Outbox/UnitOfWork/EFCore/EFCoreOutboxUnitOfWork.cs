using CommunityToolkit.Diagnostics;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Princz.Outbox.Outbox.UnitOfWork.EFCore
{
    public sealed class EFCoreOutboxUnitOfWork<T> : IOutboxUnitOfWork
        where T : DbContext, IOutboxDbContext
    {
        private readonly IDbContextTransaction _dbTransaction;
        private readonly T _context;
        private readonly IOutboxSerializer _outboxSerializer;
        private readonly IOutboxMessageIdGenerator _outboxMessageIdGenerator;
        private readonly TimeProvider _timeProvider;

        // State tracking
        private bool _committed;

        public EFCoreOutboxUnitOfWork(
            T dbContext,
            IDbContextTransaction dbTransaction,
            IOutboxSerializer serializer,
            IOutboxMessageIdGenerator idGenerator,
            TimeProvider timeProvider)
        {
            _context = dbContext;
            _dbTransaction = dbTransaction;
            _outboxSerializer = serializer;
            _outboxMessageIdGenerator = idGenerator;
            _timeProvider = timeProvider;
        }

        public void AddOutboxMessage<TK>(TK message) where TK : IOutboxEvent
        {
            var outboxMessage = CreateOutboxMessageObject(message);
            _context.OutboxMessages.Add(outboxMessage);
        }

        public OutboxMessageEntity CreateOutboxMessageObject<TK>(TK message) where TK : IOutboxEvent
        {
            return new OutboxMessageEntity()
            {
                Id = _outboxMessageIdGenerator.GenerateNewMessageId(),
                OccurredOnUtc = _timeProvider.GetUtcNow().UtcDateTime,
                TypeId = MessageTypeHelper.GetIdFromType<TK>(),
                Content = _outboxSerializer.Serialize(message)
            };
        }

        public async Task CommitAsync(CancellationToken ct = default)
        {
            if (_committed)
                ThrowHelper.ThrowInvalidOperationException("Transaction already committed.");

            // 1. Flush changes to DB
            await _context.SaveChangesAsync(ct);

            // 2. Commit the physical transaction
            await _dbTransaction.CommitAsync(ct);

            // 3. Mark as success so Dispose knows not to Rollback
            _committed = true;
        }

        public async ValueTask DisposeAsync()
        {
            // If we are disposing but CommitAsync was never called (or failed),
            // we effectively roll back by disposing the transaction without committing.
            if (_dbTransaction is not null)
            {
                await _dbTransaction.DisposeAsync();
            }

            if (_context is not null)
            {
                await _context.DisposeAsync();
            }
        }
    }
}
