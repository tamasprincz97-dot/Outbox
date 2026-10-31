using Princz.Outbox.Inbox.Repository;
using Princz.Outbox.Inbox.Repository.EFCore;
using Princz.Outbox.Outbox.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RedLockNet;
using RedLockNet.SERedis;
using StackExchange.Redis;

namespace Princz.Outbox.Inbox
{
    public static class ServiceCollectionExtensions
    {
        /// <summary>
        /// Registers inbox services using a non-generic <see cref="OutboxDbContext"/>.
        /// Safe to call multiple times — uses <c>TryAdd*</c> semantics.
        /// Prefer <see cref="AddInboxServices{TDbContext}(IServiceCollection, IConnectionMultiplexer)"/>
        /// when a concrete DbContext factory is available.
        /// <para>
        /// Bring-your-own-DbContext consumers (a context that implements <see cref="IOutboxDbContext"/>
        /// without deriving from <see cref="OutboxDbContext"/>) MUST use the generic
        /// <see cref="AddInboxServices{TDbContext}(IServiceCollection, IConnectionMultiplexer)"/> overload.
        /// This non-generic overload hard-wires the durable dedup repository to <see cref="OutboxDbContext"/>.
        /// </para>
        /// </summary>
        public static void AddInboxServices(this IServiceCollection services, IConnectionMultiplexer connectionMultiplexer)
        {
            // TryAdd: if IConnectionMultiplexer is already registered, the passed instance is ignored.
            services.TryAddSingleton<IConnectionMultiplexer>(connectionMultiplexer);
            services.TryAddSingleton<IDistributedLockFactory>((IServiceProvider _) => RedLockFactoryHelper.CreateRedLockFactory(connectionMultiplexer));
            services.TryAddSingleton<IInboxRedisClient, InboxRedisClient>();
            services.TryAddSingleton<IInboxService, InboxService>();

            // Durable dedup repository — scoped so it shares the caller's DbContext lifetime.
            services.TryAddScoped<IInboxRepository, EFCoreInboxRepository<OutboxDbContext>>();
        }

        /// <summary>
        /// Registers inbox services including durable DB dedup via <typeparamref name="TDbContext"/>.
        /// Preferred over the non-generic overload when a DbContext factory is available.
        /// Safe to call multiple times — uses <c>TryAdd*</c> semantics.
        /// </summary>
        public static void AddInboxServices<TDbContext>(
            this IServiceCollection services,
            IConnectionMultiplexer connectionMultiplexer)
            where TDbContext : DbContext, IOutboxDbContext
        {
            // TryAdd: if IConnectionMultiplexer is already registered, the passed instance is ignored.
            services.TryAddSingleton<IConnectionMultiplexer>(connectionMultiplexer);
            services.TryAddSingleton<IDistributedLockFactory>(
                _ => RedLockFactoryHelper.CreateRedLockFactory(connectionMultiplexer));
            services.TryAddSingleton<IInboxRedisClient, InboxRedisClient>();
            services.TryAddSingleton<IInboxService, InboxService>();

            // Factory-based: creates a dedicated DbContext per scope so the DbContext
            // does not need to be registered separately in the consuming app's DI container.
            services.TryAddScoped<IInboxRepository>(sp =>
            {
                var factory = sp.GetRequiredService<IDbContextFactory<TDbContext>>();
                return new EFCoreInboxRepository<TDbContext>(factory.CreateDbContext());
            });
        }
    }
}
