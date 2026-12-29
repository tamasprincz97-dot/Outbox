using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox.Persistence.Npgsql;
using static Princz.Outbox.Persistence.EFCore.EFCoreOutboxServiceCollectionExtensions;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>Inbox registrations of the EF Core integration (Princz.Outbox.Persistence.EFCore).</summary>
public static class EFCoreInboxServiceCollectionExtensions
{
    /// <summary>
    /// Registers durable inbox processing with a scoped <see cref="OutboxDbContext"/>.
    /// For a context that is registered under its own type, use
    /// <see cref="AddInboxServicesOnSharedContext{TContext}(IServiceCollection, TimeSpan?)"/>.
    /// The repository shares the scope's context, so a failed attempt clears that context's change tracker and drops the
    /// events added to it, including entities the caller tracked and events the caller added before; use
    /// <see cref="AddInboxServices{TDbContext}(IServiceCollection)"/> for a dedicated context.
    /// </summary>
    public static IServiceCollection AddInboxServices(this IServiceCollection services) => AddInboxServices(services, null);

    /// <summary>Registers a shared EF context inbox with an optional lock-wait timeout for claiming a marker.</summary>
    public static IServiceCollection AddInboxServices(this IServiceCollection services, TimeSpan? lockWaitTimeout)
    {
        var milliseconds = NpgsqlInboxInsert.ValidateLockWaitTimeout(lockWaitTimeout);
        InboxRepositoryRegistration.Add(services, typeof(EFCoreInboxServiceCollectionExtensions), null, milliseconds,
            ServiceDescriptor.Scoped<IInboxRepository>(sp =>
            {
                var context = sp.GetRequiredService<OutboxDbContext>();
                return new EFCoreInboxRepository<OutboxDbContext>(context, ownsContext: false, milliseconds, schema: InboxSchema(sp, context));
            }));
        return AddCheck<OutboxDbContext>(services, nameof(AddInboxServices), ownsContext: false);
    }

    // The start check only reads the model: the connection is never opened.
    private static IServiceCollection AddCheck<T>(IServiceCollection services, string name, bool ownsContext) where T : DbContext =>
        InboxSchemaCheck.Add(services, name, sp =>
        {
            var context = ownsContext ? sp.GetRequiredService<IDbContextFactory<T>>().CreateDbContext() : sp.GetRequiredService<T>();
            using (ownsContext ? context : null) return OutboxModelLayout.InboxSchemaOf(context.Model);
        });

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
    /// redelivery; use <see cref="AddInboxServicesOnSharedContext{TContext}(IServiceCollection, TimeSpan?)"/> for it. See "Pooled EF inbox context" in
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
        InboxRepositoryRegistration.Add(services, typeof(EFCoreInboxRepository<TDbContext>), null, milliseconds,
            ServiceDescriptor.Scoped<IInboxRepository>(sp =>
            {
                var context = sp.GetRequiredService<IDbContextFactory<TDbContext>>().CreateDbContext();
                try
                {
                    return new EFCoreInboxRepository<TDbContext>(context, lockWaitMilliseconds: milliseconds, schema: InboxSchema(sp, context));
                }
                catch
                {
                    context.Dispose();
                    throw;
                }
            }));
        return AddCheck<TDbContext>(services, $"{nameof(AddInboxServices)}<{typeof(TDbContext).Name}>", ownsContext: true);
    }

    /// <summary>
    /// Registers durable inbox processing on the <typeparamref name="TContext"/> of the scope, so that what a handler's injected
    /// services write and stage on that context commits with the inbox marker.
    /// <see cref="AddInboxServices{TDbContext}(IServiceCollection)"/> gives the inbox a context of its own instead.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Register the context as scoped, as <c>AddDbContext</c> does; resolving the inbox throws for a transient one. Use one scope for
    /// each delivery, and load, change and stage nothing on the context before the claim. The inbox saves and commits; the handler
    /// must not commit, and must not call <c>ChangeTracker.Clear()</c>, which drops the work of the other services while the marker
    /// still commits.
    /// </para>
    /// <para>
    /// A failed attempt clears the whole change tracker, and a retrying execution strategy (<c>EnableRetryOnFailure</c>) then runs the
    /// handler again in the same scope. A change to an entity of an earlier attempt is not saved, but its event is. So a delivery
    /// always throws <see cref="InvalidOperationException"/> before the claim when the context already tracks entities or holds
    /// events, also without such a strategy. No injected service may keep an entity in a field either, and nothing checks that. When
    /// one does, use a retry of the endpoint or a redelivery, with a new scope for each attempt, instead of <c>EnableRetryOnFailure</c>.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="lockWaitTimeout">How long a claim waits for another delivery of the same message; null sets no limit.</param>
    /// <exception cref="InvalidOperationException">Another inbox repository is already registered.</exception>
    public static IServiceCollection AddInboxServicesOnSharedContext<TContext>(this IServiceCollection services,
        TimeSpan? lockWaitTimeout = null) where TContext : DbContext, IOutboxDbContext
    {
        var milliseconds = NpgsqlInboxInsert.ValidateLockWaitTimeout(lockWaitTimeout);
        // The context type is the key beside the provider: a second call for another context is a conflict.
        InboxRepositoryRegistration.Add(services, typeof(EFCoreInboxServiceCollectionExtensions), typeof(TContext), milliseconds,
            ServiceDescriptor.Scoped<IInboxRepository>(sp =>
            {
                var context = sp.GetRequiredService<TContext>();
                if (!ReferenceEquals(context, sp.GetRequiredService<TContext>()))
                {
                    throw new InvalidOperationException($"{typeof(TContext).Name} is registered as transient, so the inbox and the "
                        + "handler would get different objects, and the handler's work would be lost. Register it as scoped.");
                }
                return new EFCoreInboxRepository<TContext>(context, ownsContext: false, milliseconds, refuseUsedContext: true, InboxSchema(sp, context));
            }));
        return AddCheck<TContext>(services, $"{nameof(AddInboxServicesOnSharedContext)}<{typeof(TContext).Name}>", ownsContext: false);
    }
}
