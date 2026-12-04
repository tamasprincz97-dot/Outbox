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
        return InboxRepositoryRegistration.Add(services, typeof(NpgsqlInboxRepository), dataSource, milliseconds,
            ServiceDescriptor.Singleton<IInboxRepository>(_ => new NpgsqlInboxRepository(dataSource, milliseconds)));
    }
}
