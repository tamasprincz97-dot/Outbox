using Princz.Outbox.Outbox.Cleanup;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Repository;
using Princz.Outbox.Outbox.Repository.EFCore;
using Princz.Outbox.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace Princz.Outbox.Outbox.BackgroundService
{
    public static class ServiceCollectionExtensions
    {
        /// <summary>
        /// Registers the outbox background processor hosted service and options validation.
        /// Safe to call multiple times — uses <c>TryAdd*</c> semantics.
        /// </summary>
        public static void AddOutboxProcessorBackgroundService(this IServiceCollection services)
        {
            services.AddHostedService<OutboxBackgroundService>();
            services.TryAddSingleton<IValidateOptions<OutboxOptions>, OutboxOptionsValidator>();
        }

        /// <summary>
        /// Registers outbox processing services. Call after registering your EF Core DbContext
        /// (which must implement <see cref="IOutboxDbContext"/> — either by deriving from
        /// <see cref="OutboxDbContext"/> or by implementing the interface and calling
        /// <c>modelBuilder.AddOutboxEntities()</c>) and its <see cref="IDbContextFactory{TContext}"/>.
        /// Safe to call multiple times — uses <c>TryAdd*</c> semantics.
        /// </summary>
        public static void AddOutboxServices<T>(this IServiceCollection services) where T : DbContext, IOutboxDbContext
        {
            services.TryAddSingleton<IOutboxDbService<T>, OutboxDbService<T>>();

            // Create a fresh DbContext per scope via IDbContextFactory<T> so the
            // repository owns a dedicated connection/lifetime independent of any
            // application-layer DbContext that may be registered in the same scope.
            services.TryAddScoped<IOutboxRepository>(sp =>
            {
                var factory = sp.GetRequiredService<IDbContextFactory<T>>();
                var dbContext = factory.CreateDbContext();
                return new EFCoreOutboxRepository<T>(dbContext);
            });

            services.TryAddScoped<OutboxProcessor>();
        }

        /// <summary>
        /// Registers a <see cref="System.Text.Json"/>-based outbox serializer.
        /// Safe to call multiple times — first registration wins.
        /// </summary>
        public static void AddSystemTextJsonSerializer(this IServiceCollection services, JsonSerializerOptions jsonSerializerOptions)
        {
            var serializer = new SystemTextJsonOutboxSerializer(jsonSerializerOptions);
            services.TryAddSingleton<IOutboxSerializer>(serializer);
        }

        /// <summary>
        /// Registers a MemoryPack-based outbox serializer.
        /// Safe to call multiple times — first registration wins.
        /// </summary>
        public static void AddMemoryPackSerializer(this IServiceCollection services)
        {
            services.TryAddSingleton<IOutboxSerializer, MemoryPackOutboxSerializer>();
        }

        /// <summary>
        /// Registers the background cleanup service that purges old outbox and inbox records.
        /// Call after AddOutboxServices&lt;T&gt;.
        /// </summary>
        public static void AddOutboxCleanupService<T>(this IServiceCollection services)
            where T : DbContext, IOutboxDbContext
        {
            // Fallback so consumers aren't forced to register a TimeProvider; an explicit
            // registration (e.g. a fake clock in tests) wins because of TryAdd semantics.
            services.TryAddSingleton(TimeProvider.System);
            services.AddHostedService<OutboxCleanupService<T>>();
        }
    }
}
