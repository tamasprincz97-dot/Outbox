using Princz.Outbox.Inbox.Repository;
using Princz.Outbox.Inbox.Repository.EFCore;
using Princz.Outbox.Inbox.Repository.Npgsql;
using Princz.Outbox.Outbox.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Princz.Outbox.Inbox
{
    public static class InboxServiceCollectionExtensions
    {
        /// <summary>
        /// Registers durable inbox processing with a scoped <see cref="OutboxDbContext"/>.
        /// A context that implements <see cref="IOutboxDbContext"/> without deriving from
        /// <see cref="OutboxDbContext"/> must use <see cref="AddInboxServices{TDbContext}(IServiceCollection)"/>.
        /// The repository shares the scope's context, so a failed attempt clears that context's change tracker, including
        /// entities the caller tracked; use <see cref="AddInboxServices{TDbContext}(IServiceCollection)"/> for a dedicated context.
        /// </summary>
        /// <remarks>
        /// The inbox shares the scope's context with the handler. A failed attempt (handler or commit) clears that context's change
        /// tracker, so entities the scope tracked before the delivery are detached too. Use
        /// <see cref="AddInboxServices{TDbContext}(IServiceCollection)"/> for a dedicated context.
        /// </remarks>
        public static IServiceCollection AddInboxServices(this IServiceCollection services)
        {
            services.TryAddScoped<IInboxRepository>(sp =>
                new EFCoreInboxRepository<OutboxDbContext>(sp.GetRequiredService<OutboxDbContext>(), ownsContext: false));
            return services;
        }

        /// <summary>
        /// Registers durable inbox processing through a dedicated factory-created context.
        /// </summary>
        public static IServiceCollection AddInboxServices<TDbContext>(this IServiceCollection services)
            where TDbContext : DbContext, IOutboxDbContext
        {
            services.TryAddScoped<IInboxRepository>(sp =>
            {
                var factory = sp.GetRequiredService<IDbContextFactory<TDbContext>>();
                return new EFCoreInboxRepository<TDbContext>(factory.CreateDbContext());
            });
            return services;
        }

        /// <summary>
        /// Registers direct Npgsql inbox processing. Connections are held only for an operation
        /// or active processing session. The caller retains ownership of the data source.
        /// </summary>
        public static IServiceCollection AddNpgsqlInboxServices(this IServiceCollection services, NpgsqlDataSource dataSource)
        {
            // An explicitly supplied source is this repository's storage boundary. Another
            // subsystem may already have registered a different source for its own work.
            services.TryAddScoped<IInboxRepository>(_ => new NpgsqlInboxRepository(dataSource));
            return services;
        }
    }
}
