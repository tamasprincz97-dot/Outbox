using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Princz.Outbox.Persistence.EFCore
{
    /// <summary>Inbox registrations of the EF Core integration (Princz.Outbox.Persistence.EFCore).</summary>
    public static class EFCoreInboxServiceCollectionExtensions
    {
        /// <summary>
        /// Registers durable inbox processing with a scoped <see cref="OutboxDbContext"/>.
        /// A context that implements <see cref="IOutboxDbContext"/> without deriving from
        /// <see cref="OutboxDbContext"/> must use <see cref="AddInboxServices{TDbContext}(IServiceCollection)"/>.
        /// The repository shares the scope's context, so a failed attempt clears that context's change tracker, including
        /// entities the caller tracked; use <see cref="AddInboxServices{TDbContext}(IServiceCollection)"/> for a dedicated context.
        /// </summary>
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
    }
}
