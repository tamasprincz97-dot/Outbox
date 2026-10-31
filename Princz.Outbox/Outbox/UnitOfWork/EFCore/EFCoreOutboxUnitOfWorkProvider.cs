using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Princz.Outbox.Outbox.UnitOfWork.EFCore
{
    public class EFCoreOutboxUnitOfWorkProvider<T> : IOutboxUnitOfWorkProvider
        where T : DbContext, IOutboxDbContext
    {
        private readonly IDbContextFactory<T> _dbFactory;
        private readonly IOutboxSerializer _serializer;
        private readonly TimeProvider _timeProvider;
        private readonly IOutboxMessageIdGenerator _outboxMessageIdGenerator;

        public EFCoreOutboxUnitOfWorkProvider(
            IDbContextFactory<T> dbFactory,
            IOutboxSerializer serializer,
            IOutboxMessageIdGenerator outboxMessageIdGenerator,
            TimeProvider timeProvider)
        {
            _dbFactory = dbFactory;
            _serializer = serializer;
            _outboxMessageIdGenerator = outboxMessageIdGenerator;
            _timeProvider = timeProvider;
        }

        public async ValueTask<IOutboxUnitOfWork> CreateUnitOfWork()
        {
            // 1. Create a fresh DbContext instance (scoped to this UoW)
            var context = await _dbFactory.CreateDbContextAsync();

            // 2. Start the transaction asynchronously
            var transaction = await context.Database.BeginTransactionAsync();

            // 3. Return the specific UoW implementation
            return new EFCoreOutboxUnitOfWork<T>(
                context,
                transaction,
                _serializer,
                _outboxMessageIdGenerator,
                _timeProvider
            );
        }
    }
}
