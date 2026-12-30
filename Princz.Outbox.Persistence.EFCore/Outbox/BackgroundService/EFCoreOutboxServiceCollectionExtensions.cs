using CommunityToolkit.Diagnostics;
using System.Diagnostics.CodeAnalysis;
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
    /// a registered <see cref="IDbContextFactory{TContext}"/> (AddDbContext or AddDbContextPool only) is not checked. A context on another schema stops the start.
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
            return (EFCoreOutboxStores.ConnectionTemplate(factory.CreateDbContext)(), OutboxModelLayout.SqlOf(context));
        }));
        // Connections cloned from a context of the singleton factory are independent of any application-layer DbContext,
        // and let one store and dispatcher serve every batch.
        services.TryAddSingleton<IOutboxStore>(sp =>
        {
            var factory = sp.GetRequiredService<IDbContextFactory<T>>();
            var sql = ModelSql(sp, factory);
#pragma warning disable CS0618 // Keep existing Lanes configurations working during deprecation.
            return Configure(connections == OutboxDispatchConnections.Lanes
                ? new NpgsqlLaneOutboxStore(EFCoreOutboxStores.ConnectionTemplate(factory.CreateDbContext), Lanes(sp))
                : new NpgsqlPooledOutboxStore(EFCoreOutboxStores.ConnectionTemplate(factory.CreateDbContext)), sp, sql);
#pragma warning restore CS0618
        });
        AddRetention(services);
        return services.AddOutboxDispatcher();
    }

    private static OutboxLayoutSql ModelSql<T>(IServiceProvider sp, IDbContextFactory<T> factory) where T : DbContext
    {
        using var context = factory.CreateDbContext(); // the connection is never opened
        var sql = RegisteredSql(sp, context);
        if (RegisteredLayout(sp) is { } registered && registered != sql.Layout)
            ThrowHelper.ThrowInvalidOperationException($"AddOutboxStorageLayout({registered}) does not match {typeof(T).Name}'s model ({sql.Layout}).");
        return sql;
    }

    /// <summary>The layout and schema of the context's model. Throws when <c>AddOutboxSchema</c> names another schema.</summary>
    internal static OutboxLayoutSql RegisteredSql(IServiceProvider sp, DbContext context)
    {
        var sql = OutboxModelLayout.SqlOf(context);
        if (RegisteredSchema(sp) is { } registered && registered != sql.Schema) ThrowOtherSchema(context, sql.Schema, registered);
        return sql;
    }

    /// <summary>The schema of the context's inbox table. Throws when the rest of the host uses another.</summary>
    internal static string InboxSchema(IServiceProvider sp, DbContext context)
    {
        var schema = OutboxModelLayout.InboxSchemaOf(context.Model);
        if (KnownSchema(sp) is { } known && known != schema) ThrowOtherSchema(context, schema, known);
        return schema;
    }

    [DoesNotReturn]
    internal static void ThrowOtherSchema(DbContext context, string schema, string known) =>
        ThrowHelper.ThrowInvalidOperationException($"The model of {context.GetType().Name} has the library's tables in the schema {schema}, but "
            + $"this host uses {known}. One service has one schema for all its library tables: set the same one in both places "
            + "(UseOutboxSchema or AddOutboxEntities for a context, AddOutboxSchema for the services).");
}
