using CommunityToolkit.Diagnostics;
using Princz.Outbox.Outbox.Cleanup;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Repository;
using Princz.Outbox.Outbox.Repository.EFCore;
using Princz.Outbox.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Npgsql;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.UnitOfWork;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;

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
            services.TryAddSingleton<OutboxNotifier>();
            services.TryAddSingleton<IOutboxNotifier>(sp => sp.GetRequiredService<OutboxNotifier>());
            services.AddHostedService<OutboxBackgroundService>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>, OutboxOptionsValidator>());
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
            services.TryAddSingleton<OutboxNotifier>();
            services.TryAddSingleton<IOutboxNotifier>(sp => sp.GetRequiredService<OutboxNotifier>());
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

            services.TryAddScoped<IOutboxStore>(sp =>
            {
                var context = sp.GetRequiredService<IDbContextFactory<T>>().CreateDbContext();
                try
                {
                    var connection = context.Database.GetDbConnection() as NpgsqlConnection
                        ?? ThrowHelper.ThrowNotSupportedException<NpgsqlConnection>("The outbox store requires a PostgreSQL DbContext.");
                    return new NpgsqlOutboxStore(connection, context);
                }
                catch { context.Dispose(); throw; }
            });
            services.AddOutboxDispatcher();
        }

        /// <summary>Registers a transaction-bound Npgsql writer and the pooled atomic claim/read dispatcher.</summary>
        /// <remarks>The caller owns the data sources. Configure the serializer and MassTransit separately.</remarks>
        /// <param name="services">The service collection.</param>
        /// <param name="dataSource">Saves messages, and dispatches them too unless <paramref name="dispatchDataSource"/> is given.</param>
        /// <param name="useArrayInsert">Selects the reusable typed UNNEST writer.</param>
        /// <param name="useBinaryCopy">Selects the binary COPY writer.</param>
        /// <param name="dispatchDataSource">
        /// Claims, completes, retries and releases messages, never saves them. Set <c>synchronous_commit=off</c> on it to stop these writes
        /// waiting for the disk. A PostgreSQL crash can then forget recent ones, which sends those messages again. Saved messages are unaffected,
        /// and a replay still waits for the disk.
        /// </param>
        /// <param name="singleDispatcher">
        /// Runs one active dispatcher per database, reading without a claim commit: see <see cref="NpgsqlSingleDispatcherOutboxStore"/>.
        /// Every instance must set this, and its dispatch connection cannot go through a transaction-mode pooler.
        /// </param>
        /// <exception cref="InvalidOperationException"><paramref name="dispatchDataSource"/> or <paramref name="singleDispatcher"/> is given, but an <see cref="IOutboxStore"/> is already registered and would win.</exception>
        /// <exception cref="ArgumentException"><paramref name="singleDispatcher"/> is set and the dispatch data source's pool allows only one connection.</exception>
        public static void AddNpgsqlOutboxServices(this IServiceCollection services, NpgsqlDataSource dataSource,
            bool useArrayInsert = false, bool useBinaryCopy = false, NpgsqlDataSource? dispatchDataSource = null, bool singleDispatcher = false)
            => AddNpgsqlOutboxServices(services, dataSource, OutboxWriterMode.Compatibility, useArrayInsert, useBinaryCopy, dispatchDataSource, singleDispatcher);

        /// <summary>Selects an explicit producer mode while preserving the original registration overload.</summary>
        public static void AddNpgsqlOutboxServices(this IServiceCollection services, NpgsqlDataSource dataSource,
            OutboxWriterMode writerMode, bool useArrayInsert = false, bool useBinaryCopy = false,
            NpgsqlDataSource? dispatchDataSource = null, bool singleDispatcher = false)
        {
            ArgumentNullException.ThrowIfNull(dataSource);
            if (!Enum.IsDefined(writerMode) || (useArrayInsert && useBinaryCopy) ||
                (writerMode != OutboxWriterMode.Compatibility && (useArrayInsert || useBinaryCopy)))
                ThrowHelper.ThrowArgumentException(null, "Select one writer using writerMode or the compatibility flags.");
            if (writerMode == OutboxWriterMode.PublishAfterCommit)
            {
                if (singleDispatcher) ThrowHelper.ThrowArgumentException(null, "Publish-after-commit leases require the claiming store.");
                if (services.Any(service => service.ServiceType is var type && (type == typeof(IOutboxStore) || type == typeof(IOutboxUnitOfWorkProvider))))
                    ThrowHelper.ThrowInvalidOperationException("Publish-after-commit must be selected on the first outbox registration.");
                services.TryAddSingleton<OutboxCommittedBatchQueue>();
            }
            if ((dispatchDataSource is not null || singleDispatcher) && services.Any(service => service.ServiceType == typeof(IOutboxStore)))
                ThrowHelper.ThrowInvalidOperationException($"{nameof(dispatchDataSource)} and {nameof(singleDispatcher)} cannot apply because an {nameof(IOutboxStore)} is already registered. Register them once, on the first call.");
            // The store is created when dispatch first runs, which is too late to fail clearly.
            if (singleDispatcher) NpgsqlSingleDispatcherOutboxStore.RequireHeadroom(dispatchDataSource ?? dataSource);
            // Options are configured after this call, so this fails when the worker reads them at host startup, not in every dispatch cycle.
            if (singleDispatcher) services.AddOptions<OutboxOptions>().Validate(static o => o.ConcurrentBatches == 1, $"Single-dispatcher mode requires {nameof(OutboxOptions.ConcurrentBatches)}=1.");
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IOutboxMessageIdGenerator, CysharpUlidMessageIdGenerator>();
            services.TryAddSingleton<IOutboxStore>(sp => singleDispatcher
                ? new NpgsqlSingleDispatcherOutboxStore(dispatchDataSource ?? dataSource, sp.GetService<ILogger<NpgsqlSingleDispatcherOutboxStore>>())
                : new NpgsqlOutboxStore(dispatchDataSource ?? dataSource));
            services.TryAddSingleton<IOutboxUnitOfWorkProvider>(sp => new NpgsqlOutboxUnitOfWorkProvider(dataSource,
                sp.GetRequiredService<IOutboxSerializer>(), sp.GetRequiredService<IOutboxMessageIdGenerator>(),
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IOutboxNotifier>(), useArrayInsert, useBinaryCopy,
                writerMode, sp.GetService<OutboxCommittedBatchQueue>(), sp.GetRequiredService<IOptions<OutboxOptions>>().Value.LeaseDuration,
                sp.GetRequiredService<IOptions<OutboxOptions>>().Value.CommitWithInsert));
            services.AddOutboxDispatcher();
        }

        /// <summary>Registers dispatch over the application's selected <see cref="IOutboxStore"/>.</summary>
        public static void AddOutboxDispatcher(this IServiceCollection services)
        {
            services.AddOptions<OutboxOptions>();
            services.TryAddSingleton<OutboxNotifier>();
            services.TryAddSingleton<IOutboxNotifier>(sp => sp.GetRequiredService<OutboxNotifier>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>, OutboxOptionsValidator>());
            services.TryAddScoped<IOutboxPublisher, MassTransitOutboxPublisher>();
            services.TryAddScoped<OutboxDispatcher>();
            services.TryAddSingleton<OutboxPipeline>();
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

