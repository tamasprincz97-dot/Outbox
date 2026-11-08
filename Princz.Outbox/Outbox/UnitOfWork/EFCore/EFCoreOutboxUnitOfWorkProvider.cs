using Princz.Outbox.Outbox.Database;
using System.Runtime.CompilerServices;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Serialization;
using Microsoft.EntityFrameworkCore;
using Princz.Outbox.Outbox.BackgroundService;

namespace Princz.Outbox.Outbox.UnitOfWork.EFCore
{
    public sealed class EFCoreOutboxUnitOfWorkProvider<T> : IOutboxUnitOfWorkProvider
        where T : DbContext, IOutboxDbContext
    {
        private readonly IDbContextFactory<T> _dbFactory;
        private readonly IOutboxSerializer _serializer;
        private readonly TimeProvider _timeProvider;
        private readonly IOutboxNotifier? _notifier;

        [Obsolete("Row ids are the event's OutboxMessageId. Use the constructor without a generator; this one is removed in 2.0.")]
        public EFCoreOutboxUnitOfWorkProvider(IDbContextFactory<T> dbFactory, IOutboxSerializer serializer,
            IOutboxMessageIdGenerator outboxMessageIdGenerator, TimeProvider timeProvider, IOutboxNotifier? notifier = null)
            : this(dbFactory, serializer, timeProvider, notifier) { }

        public EFCoreOutboxUnitOfWorkProvider(
            IDbContextFactory<T> dbFactory,
            IOutboxSerializer serializer,
            TimeProvider timeProvider,
            IOutboxNotifier? notifier = null)
        {
            _dbFactory = dbFactory;
            _serializer = serializer;
            _timeProvider = timeProvider;
            _notifier = notifier;
        }
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

        public async ValueTask<IOutboxUnitOfWork> CreateUnitOfWork()
        {
            var context = await _dbFactory.CreateDbContextAsync();
            try
            {
                var transaction = await context.Database.BeginTransactionAsync();
                return new EFCoreOutboxUnitOfWork<T>(context, transaction, _serializer,
                    _timeProvider, _notifier);
            }
            catch
            {
                await context.DisposeAsync();
                throw;
            }
        }
    }
}
