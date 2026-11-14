using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql
{
    /// <summary>Inbox registrations of the PostgreSQL storage (Princz.Outbox.Persistence.Npgsql).</summary>
    public static class NpgsqlInboxServiceCollectionExtensions
    {
        /// <summary>
        /// Registers direct Npgsql inbox processing as one shared, stateless repository. Connections are held only for an
        /// operation or active processing session. The caller retains ownership of the data source.
        /// </summary>
        public static IServiceCollection AddNpgsqlInboxServices(this IServiceCollection services, NpgsqlDataSource dataSource)
        {
            // An explicitly supplied source is this repository's storage boundary. Another
            // subsystem may already have registered a different source for its own work.
            // A singleton: it holds only the source, so a consumer resolved per message does not build one each time.
            services.TryAddSingleton<IInboxRepository>(_ => new NpgsqlInboxRepository(dataSource));
            return services;
        }
    }
}
