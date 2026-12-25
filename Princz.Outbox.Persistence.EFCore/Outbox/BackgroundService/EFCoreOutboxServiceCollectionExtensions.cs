using CommunityToolkit.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Princz.Outbox.Persistence.Npgsql;
using static Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxServiceCollectionExtensions;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>Registrations of the EF Core integration (Princz.Outbox.Persistence.EFCore).</summary>
public static class EFCoreOutboxServiceCollectionExtensions
{
    /// <summary>
    /// Registers outbox processing services. Call after registering your EF Core DbContext
    /// (which must implement <see cref="IOutboxDbContext"/> — either by deriving from
    /// <see cref="OutboxDbContext"/> or by implementing the interface and calling
    /// <c>modelBuilder.AddOutboxEntities()</c>) and its <see cref="IDbContextFactory{TContext}"/>.
    /// Safe to call multiple times — uses <c>TryAdd*</c> semantics, so the first registration of a store, by this method or
    /// <c>AddNpgsqlOutboxServices</c>, decides which outbox the host dispatches. A host that runs the worker logs an Error at
    /// start for a context on another database or layout, because nothing in that host sends its messages. A context without
    /// a registered <see cref="IDbContextFactory{TContext}"/> (AddDbContext or AddDbContextPool only) is not checked.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connections">Pooled per batch (the default), or held per lane. Lanes clears its data source's pool when a lane breaks,
    /// so give it a dedicated dispatch data source rather than the business one.</param>
    public static IServiceCollection AddOutboxServices<T>(this IServiceCollection services,
        OutboxDispatchConnections connections = OutboxDispatchConnections.Pooled) where T : DbContext, IOutboxDbContext
    {
        // Without a factory there is nothing to compare; the store, if it is this one, fails at resolve instead.
        OutboxRegistration.Add(services, new($"{nameof(AddOutboxServices)}<{typeof(T).Name}>", typeof(T), static sp =>
        {
            if (sp.GetService<IDbContextFactory<T>>() is not { } factory) return null;
            using var context = factory.CreateDbContext(); // the connection is never opened
            return (EFCoreOutboxStores.ConnectionTemplate(factory.CreateDbContext)(), OutboxModelLayout.Of(context.Model));
        }));
        // Connections cloned from a context of the singleton factory are independent of any application-layer DbContext,
        // and let one store and dispatcher serve every batch.
        services.TryAddSingleton<IOutboxStore>(sp =>
        {
            var factory = sp.GetRequiredService<IDbContextFactory<T>>();
            var layout = ModelLayout(sp, factory);
#pragma warning disable CS0618 // Keep existing Lanes configurations working during deprecation.
            return Configure(connections == OutboxDispatchConnections.Lanes
                ? new NpgsqlLaneOutboxStore(EFCoreOutboxStores.ConnectionTemplate(factory.CreateDbContext), Lanes(sp))
                : new NpgsqlPooledOutboxStore(EFCoreOutboxStores.ConnectionTemplate(factory.CreateDbContext)), sp, layout);
#pragma warning restore CS0618
        });
        AddRetention(services);
        return services.AddOutboxDispatcher();
    }

    private static OutboxStorageLayout ModelLayout<T>(IServiceProvider sp, IDbContextFactory<T> factory) where T : DbContext
    {
        using var context = factory.CreateDbContext(); // the connection is never opened
        var layout = OutboxModelLayout.Of(context.Model);
        if (RegisteredLayout(sp) is { } registered && registered != layout)
            ThrowHelper.ThrowInvalidOperationException($"AddOutboxStorageLayout({registered}) does not match {typeof(T).Name}'s model ({layout}).");
        return layout;
    }
}
