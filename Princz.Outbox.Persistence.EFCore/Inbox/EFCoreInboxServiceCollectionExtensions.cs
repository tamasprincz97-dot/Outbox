using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>Inbox registrations of the EF Core integration (Princz.Outbox.Persistence.EFCore).</summary>
public static class EFCoreInboxServiceCollectionExtensions
{
    /// <summary>
    /// Registers durable inbox processing with a scoped <see cref="OutboxDbContext"/>.
    /// A context that implements <see cref="IOutboxDbContext"/> without deriving from
    /// <see cref="OutboxDbContext"/> must use <see cref="AddInboxServices{TDbContext}(IServiceCollection)"/>.
    /// The repository shares the scope's context, so a failed attempt clears that context's change tracker and drops the
    /// events added to it, including entities the caller tracked and events the caller added before; use
    /// <see cref="AddInboxServices{TDbContext}(IServiceCollection)"/> for a dedicated context.
    /// </summary>
    public static IServiceCollection AddInboxServices(this IServiceCollection services) => AddInboxServices(services, null);

    /// <summary>Registers a shared EF context inbox with an optional lock-wait timeout for claiming a marker.</summary>
    public static IServiceCollection AddInboxServices(this IServiceCollection services, TimeSpan? lockWaitTimeout)
    {
        var milliseconds = NpgsqlInboxInsert.ValidateLockWaitTimeout(lockWaitTimeout);
        return InboxRepositoryRegistration.Add(services, typeof(EFCoreInboxServiceCollectionExtensions), null, milliseconds,
            ServiceDescriptor.Scoped<IInboxRepository>(sp =>
                new EFCoreInboxRepository<OutboxDbContext>(sp.GetRequiredService<OutboxDbContext>(), ownsContext: false, milliseconds)));
    }

    /// <summary>
    /// Registers durable inbox processing through a dedicated factory-created context.
    /// </summary>
    /// <remarks>
    /// Each scope takes one context from the registered <see cref="IDbContextFactory{TContext}"/> and disposes it with the scope.
    /// <c>AddDbContextFactory</c> builds a new context every time. <c>AddPooledDbContextFactory</c> is an opt-in that reuses
    /// instances; it reduced whole-process allocation per admitted message in one measured workload. <c>AddDbContextPool</c>
    /// alone does not register the factory. EF Core resets its own state between leases, but not fields of the context (such as
    /// a tenant), interceptor state or a connection the handler opened and did not close, so set or release those in every delivery.
    /// <para>
    /// With either factory only writes through the session join the marker's transaction. A plain MassTransit consumer behind
    /// <c>InboxFilter&lt;T&gt;</c> that saves through its own injected context commits separately and can write twice after a
    /// redelivery; use <see cref="AddInboxServices(IServiceCollection)"/> for it. See "Pooled EF inbox context" in
    /// docs/performance/options.md.
    /// </para>
    /// </remarks>
    public static IServiceCollection AddInboxServices<TDbContext>(this IServiceCollection services)
        where TDbContext : DbContext, IOutboxDbContext =>
        AddInboxServices<TDbContext>(services, null);

    /// <summary>Registers a factory-created EF context inbox with an optional lock-wait timeout for claiming a marker.</summary>
    public static IServiceCollection AddInboxServices<TDbContext>(this IServiceCollection services, TimeSpan? lockWaitTimeout)
        where TDbContext : DbContext, IOutboxDbContext
    {
        var milliseconds = NpgsqlInboxInsert.ValidateLockWaitTimeout(lockWaitTimeout);
        return InboxRepositoryRegistration.Add(services, typeof(EFCoreInboxRepository<TDbContext>), null, milliseconds,
            ServiceDescriptor.Scoped<IInboxRepository>(sp =>
            {
                var factory = sp.GetRequiredService<IDbContextFactory<TDbContext>>();
                return new EFCoreInboxRepository<TDbContext>(factory.CreateDbContext(), lockWaitMilliseconds: milliseconds);
            }));
    }
}
