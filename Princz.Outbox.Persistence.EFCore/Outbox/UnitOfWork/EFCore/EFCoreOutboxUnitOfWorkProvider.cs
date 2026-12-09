using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace Princz.Outbox.Persistence.EFCore;

public sealed class EFCoreOutboxUnitOfWorkProvider<T>(
    IDbContextFactory<T> dbFactory,
    IOutboxSerializer serializer,
    TimeProvider timeProvider,
    IOutboxNotifier? notifier = null,
    TimeSpan? maxIdClockSkew = null,
    TimeSpan? maxIdAge = null) : IOutboxUnitOfWorkProvider
    where T : DbContext, IOutboxDbContext
{
    private readonly IDbContextFactory<T> _dbFactory = dbFactory;
    private readonly IOutboxSerializer _serializer = serializer;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly IOutboxNotifier? _notifier = notifier;
    private readonly TimeSpan? _maxIdClockSkew = maxIdClockSkew;
    private readonly TimeSpan? _maxIdAge = maxIdAge;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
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
