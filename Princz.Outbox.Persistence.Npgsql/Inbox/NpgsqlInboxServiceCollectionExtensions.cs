using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>Inbox registrations of the PostgreSQL storage (Princz.Outbox.Persistence.Npgsql).</summary>
public static class NpgsqlInboxServiceCollectionExtensions
{
    /// <summary>
    /// Registers direct Npgsql inbox processing as one shared, stateless repository. Connections are held only for an
    /// operation or active processing session. The caller retains ownership of the data source.
    /// </summary>
    public static IServiceCollection AddNpgsqlInboxServices(this IServiceCollection services, NpgsqlDataSource dataSource) =>
        AddNpgsqlInboxServices(services, dataSource, null);

    /// <summary>
    /// Registers the inbox with an optional PostgreSQL lock-wait timeout for claiming a marker. A timeout throws
    /// <see cref="InboxClaimTimeoutException"/> so the caller can allow redelivery. Null uses the database's normal lock-wait settings.
    /// </summary>
    public static IServiceCollection AddNpgsqlInboxServices(this IServiceCollection services, NpgsqlDataSource dataSource,
        TimeSpan? lockWaitTimeout)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        var milliseconds = NpgsqlInboxInsert.ValidateLockWaitTimeout(lockWaitTimeout);
        InboxRepositoryRegistration.Add(services, typeof(NpgsqlInboxRepository), dataSource, milliseconds,
            ServiceDescriptor.Singleton<IInboxRepository>(sp =>
                new NpgsqlInboxRepository(dataSource, milliseconds, NpgsqlOutboxServiceCollectionExtensions.Schema(sp))));
        return InboxSchemaCheck.Add(services, nameof(AddNpgsqlInboxServices), NpgsqlOutboxServiceCollectionExtensions.Schema);
    }

    /// <summary>
    /// Registers the inbox of a service whose library tables are in <paramref name="schema"/>, such as a service that only
    /// consumes. The same as <c>AddOutboxSchema(schema)</c> beside the other overload: the schema counts for the whole service.
    /// Two services must never share an inbox table, because one would take an event that only the other has processed for a
    /// duplicate and skip it.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="schema"/> cannot be the schema of the library's tables.</exception>
    /// <exception cref="InvalidOperationException">The service already has another schema.</exception>
    public static IServiceCollection AddNpgsqlInboxServices(this IServiceCollection services, NpgsqlDataSource dataSource,
        TimeSpan? lockWaitTimeout, string schema) =>
        services.AddOutboxSchema(schema).AddNpgsqlInboxServices(dataSource, lockWaitTimeout);
}
