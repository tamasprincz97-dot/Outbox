using Princz.Outbox.Outbox.Database;
using System.Runtime.CompilerServices;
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
        private readonly TimeSpan? _maxIdClockSkew;
        private readonly TimeSpan? _maxIdAge;

        public EFCoreOutboxUnitOfWorkProvider(
            IDbContextFactory<T> dbFactory,
            IOutboxSerializer serializer,
            TimeProvider timeProvider,
            IOutboxNotifier? notifier = null,
            TimeSpan? maxIdClockSkew = null,
            TimeSpan? maxIdAge = null)
        {
            _dbFactory = dbFactory;
            _serializer = serializer;
            _timeProvider = timeProvider;
            _notifier = notifier;
            _maxIdClockSkew = maxIdClockSkew;
            _maxIdAge = maxIdAge;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public async ValueTask<IOutboxUnitOfWork> CreateUnitOfWorkAsync(CancellationToken ct = default)
        {
            var context = await _dbFactory.CreateDbContextAsync(ct);
            try
            {
                var transaction = await context.Database.BeginTransactionAsync(ct);
                return new EFCoreOutboxUnitOfWork<T>(context, transaction, _serializer,
                    _timeProvider, _notifier, _maxIdClockSkew, _maxIdAge);
            }
            catch
            {
                await context.DisposeAsync();
                throw;
            }
        }
    }
}
