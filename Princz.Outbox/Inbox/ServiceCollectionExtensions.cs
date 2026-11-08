using Princz.Outbox.Inbox.Repository;
using Princz.Outbox.Inbox.Repository.EFCore;
using Princz.Outbox.Inbox.Repository.Npgsql;
using Princz.Outbox.Outbox.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RedLockNet;
using RedLockNet.SERedis;
using StackExchange.Redis;
using Npgsql;

namespace Princz.Outbox.Inbox
{
    public static class ServiceCollectionExtensions
    {
        /// <summary>Registers durable inbox processing with a scoped OutboxDbContext and no Redis dependency.</summary>
        public static void AddInboxServices(this IServiceCollection services)
        {
            services.TryAddSingleton<IInboxService, DatabaseOnlyInboxService>();
            services.TryAddScoped<IInboxRepository>(sp =>
                new EFCoreInboxRepository<OutboxDbContext>(sp.GetRequiredService<OutboxDbContext>(), ownsContext: false));
        }

        /// <summary>
        /// Registers durable inbox processing through a dedicated factory-created context.
        /// Redis is optional; this overload uses PostgreSQL alone for deduplication.
        /// </summary>
        public static void AddInboxServices<TDbContext>(this IServiceCollection services)
            where TDbContext : DbContext, IOutboxDbContext
        {
            services.TryAddSingleton<IInboxService, DatabaseOnlyInboxService>();
            services.TryAddScoped<IInboxRepository>(sp =>
            {
                var factory = sp.GetRequiredService<IDbContextFactory<TDbContext>>();
                return new EFCoreInboxRepository<TDbContext>(factory.CreateDbContext());
            });
        }

        /// <summary>
        /// Registers direct Npgsql inbox processing. Connections are held only for an operation
        /// or active processing session. The caller retains ownership of the data source.
        /// An optional Redis connection enables completed-delivery caching and advisory locks; that layer is obsolete and removed in 2.0.
        /// </summary>
        public static void AddNpgsqlInboxServices(this IServiceCollection services, NpgsqlDataSource dataSource,
            IConnectionMultiplexer? connectionMultiplexer = null)
        {
            if (connectionMultiplexer is not null)
                AddRedisServices(services, connectionMultiplexer);
            services.TryAddSingleton<IInboxService, DatabaseOnlyInboxService>();
            services.TryAddSingleton(dataSource);
            // An explicitly supplied source is this repository's storage boundary. Another
            // subsystem may already have registered a different source for its own work.
            services.TryAddScoped<IInboxRepository>(_ => new NpgsqlInboxRepository(dataSource));
        }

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
        [Obsolete("The Redis inbox layer adds no guarantee over the database transaction and is removed in 2.0.")]
        public static void AddInboxServices(this IServiceCollection services, IConnectionMultiplexer connectionMultiplexer)
        {
            AddRedisServices(services, connectionMultiplexer);
            services.AddInboxServices();
        }

        /// <summary>
        /// Registers inbox services including durable DB dedup via <typeparamref name="TDbContext"/>.
        /// Preferred over the non-generic overload when a DbContext factory is available.
        /// Safe to call multiple times — uses <c>TryAdd*</c> semantics.
        /// </summary>
        [Obsolete("The Redis inbox layer adds no guarantee over the database transaction and is removed in 2.0.")]
        public static void AddInboxServices<TDbContext>(
            this IServiceCollection services,
            IConnectionMultiplexer connectionMultiplexer)
            where TDbContext : DbContext, IOutboxDbContext
        {
            AddRedisServices(services, connectionMultiplexer);
            services.AddInboxServices<TDbContext>();
        }

#pragma warning disable CS0618 // Registers the obsolete Redis layer for its remaining 1.x callers.
        private static void AddRedisServices(IServiceCollection services, IConnectionMultiplexer connectionMultiplexer)
        {
            // When a multiplexer already exists, both the cache and advisory lock use it.
            services.TryAddSingleton(connectionMultiplexer);
            services.TryAddSingleton<IDistributedLockFactory>(sp =>
                RedLockFactoryHelper.CreateRedLockFactory(sp.GetRequiredService<IConnectionMultiplexer>()));
            services.TryAddSingleton<IInboxRedisClient, InboxRedisClient>();
            services.TryAddSingleton<IInboxService, InboxService>();
        }
#pragma warning restore CS0618
    }
}
