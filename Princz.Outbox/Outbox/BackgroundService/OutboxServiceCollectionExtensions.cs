using CommunityToolkit.Diagnostics;
using Princz.Outbox.Outbox.Cleanup;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Npgsql;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.UnitOfWork;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql;

namespace Princz.Outbox.Outbox.BackgroundService
{
    public static class OutboxServiceCollectionExtensions
    {
        /// <summary>
        /// Registers the outbox background processor: the fresh-lane drain and the retry lane
        /// (<see cref="OutboxOptions.RetryPollInterval"/>), as two hosted services, and options validation.
        /// Safe to call multiple times — uses <c>TryAdd*</c> semantics.
        /// </summary>
        public static IServiceCollection AddOutboxProcessorBackgroundService(this IServiceCollection services)
        {
            services.TryAddSingleton<IOutboxNotifier, OutboxNotifier>();
            services.TryAddSingleton<OutboxPipeline>();
            services.AddHostedService<OutboxBackgroundService>();
            services.AddHostedService<OutboxRetryService>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>, OutboxOptionsValidator>());
            return services;
        }

        /// <summary>
        /// Wakes the dispatcher through PostgreSQL LISTEN/NOTIFY (<see cref="NpgsqlOutboxNotifier"/>), for a dispatcher that
        /// runs in another process than the producers. Replaces the in-process notifier. Call it in the producer processes
        /// too: after a commit their writers signal the notifier, which sends one NOTIFY for all commits since its previous
        /// one, outside the producers' transactions (a producer-only process never opens the LISTEN connection). The worker
        /// keeps polling (<see cref="OutboxOptions.PollInterval"/>) as the fallback while a connection is down.
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <param name="listenDataSource">Opens the one LISTEN connection the dispatcher holds, and sends the producers' NOTIFY
        /// on a pooled connection. The caller owns it.</param>
        /// <param name="channel">The notify channel: a lowercase identifier.</param>
        public static IServiceCollection AddOutboxListenNotify(this IServiceCollection services, NpgsqlDataSource listenDataSource,
            string channel = NpgsqlOutboxNotifier.DefaultChannel)
        {
            ArgumentNullException.ThrowIfNull(listenDataSource);
            NpgsqlOutboxNotifier.ValidateChannel(channel);
            services.Replace(ServiceDescriptor.Singleton<IOutboxNotifier>(sp => new NpgsqlOutboxNotifier(listenDataSource, channel,
                sp.GetService<ILoggerFactory>()?.CreateLogger<NpgsqlOutboxNotifier>(), Clock(sp))));
            return services;
        }

        /// <summary>
        /// Wakes the dispatcher by watching PostgreSQL's write-ahead log (<see cref="NpgsqlWalOutboxNotifier"/>), for a
        /// dispatcher that runs in another process than the producers. Replaces the registered notifier. The producers need
        /// no change and send nothing. Remove the call to go back
        /// to in-process signals; the worker keeps polling (<see cref="OutboxOptions.PollInterval"/>) either way.
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <param name="connectionString">Opens the one replication connection the dispatcher holds: a direct connection
        /// (not through a transaction pooler), as a role with <c>REPLICATION</c>, to a server with <c>wal_level = logical</c>.</param>
        /// <param name="publication">The publication on the outbox table, created when missing: a lowercase identifier.</param>
        public static IServiceCollection AddOutboxWalWatcher(this IServiceCollection services, string connectionString,
            string publication = NpgsqlWalOutboxNotifier.DefaultPublication)
        {
            ArgumentException.ThrowIfNullOrEmpty(connectionString);
            NpgsqlWalOutboxNotifier.ValidatePublication(publication);
            // The store knows the layout of an EF model; without one, the registered layout applies.
            services.Replace(ServiceDescriptor.Singleton<IOutboxNotifier>(sp => new NpgsqlWalOutboxNotifier(connectionString,
                (sp.GetService<IOutboxStore>() as NpgsqlOutboxStore)?.Layout ?? Layout(sp), publication,
                sp.GetService<ILoggerFactory>()?.CreateLogger<NpgsqlWalOutboxNotifier>(), Clock(sp))));
            return services;
        }

        /// <summary>
        /// Registers outbox processing services. Call after registering your EF Core DbContext
        /// (which must implement <see cref="IOutboxDbContext"/> — either by deriving from
        /// <see cref="OutboxDbContext"/> or by implementing the interface and calling
        /// <c>modelBuilder.AddOutboxEntities()</c>) and its <see cref="IDbContextFactory{TContext}"/>.
        /// Safe to call multiple times — uses <c>TryAdd*</c> semantics.
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <param name="connections">Pooled per batch (the default), or held per lane. Lanes clears its data source's pool when a lane breaks,
        /// so give it a dedicated dispatch data source rather than the business one.</param>
        public static IServiceCollection AddOutboxServices<T>(this IServiceCollection services,
            OutboxDispatchConnections connections = OutboxDispatchConnections.Pooled) where T : DbContext, IOutboxDbContext
        {
            // Connections cloned from a context of the singleton factory are independent of any application-layer DbContext,
            // and let one store and dispatcher serve every batch.
            services.TryAddSingleton<IOutboxStore>(sp =>
            {
                var factory = sp.GetRequiredService<IDbContextFactory<T>>();
                var layout = ModelLayout(sp, factory);
                return Configure(connections == OutboxDispatchConnections.Lanes
                    ? new NpgsqlLaneOutboxStore(factory.CreateDbContext, Lanes(sp))
                    : new NpgsqlPooledOutboxStore(factory.CreateDbContext), sp, layout);
            });
            AddRetention(services);
            return services.AddOutboxDispatcher();
        }

        /// <summary>Registers a transaction-bound Npgsql writer and the row-locking dispatcher.</summary>
        /// <remarks>The caller owns the data sources. Configure the serializer and MassTransit separately.</remarks>
        /// <param name="services">The service collection.</param>
        /// <param name="dataSource">Saves messages, and dispatches them too unless <paramref name="dispatchDataSource"/> is given.</param>
        /// <param name="writerMode">The producer (<see cref="OutboxWriterMode"/>); default <see cref="OutboxWriterMode.Array"/>.</param>
        /// <param name="dispatchDataSource">
        /// Reads messages and saves their outcomes, and holds one connection per active batch while publishing. Use a separate source so this
        /// cannot exhaust the connections of business writes. Set <c>synchronous_commit=off</c> on it to stop outcome commits waiting for the disk.
        /// A PostgreSQL crash can then forget recent ones, which sends those messages again. Saved messages are unaffected, and a replay still waits for the disk.
        /// </param>
        /// <param name="connections">Pooled per batch (the default), or held per lane; see <see cref="OutboxDispatchConnections"/>. Lanes clears its
        /// data source's pool when a lane breaks, so use it with a dedicated <paramref name="dispatchDataSource"/>.</param>
        /// <exception cref="InvalidOperationException"><paramref name="dispatchDataSource"/> is given, but an <see cref="IOutboxStore"/> is already registered and would win.</exception>
        public static IServiceCollection AddNpgsqlOutboxServices(this IServiceCollection services, NpgsqlDataSource dataSource,
            OutboxWriterMode writerMode = OutboxWriterMode.Array, NpgsqlDataSource? dispatchDataSource = null,
            OutboxDispatchConnections connections = OutboxDispatchConnections.Pooled)
        {
            ArgumentNullException.ThrowIfNull(dataSource);
            if (!Enum.IsDefined(writerMode)) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(writerMode));
            if (dispatchDataSource is not null && services.Any(service => service.ServiceType == typeof(IOutboxStore)))
                ThrowHelper.ThrowInvalidOperationException($"{nameof(dispatchDataSource)} cannot apply because an {nameof(IOutboxStore)} is already registered. Register it once, on the first call.");
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IOutboxStore>(sp => Configure(connections == OutboxDispatchConnections.Lanes
                ? new NpgsqlLaneOutboxStore(dispatchDataSource ?? dataSource, Lanes(sp))
                : new NpgsqlPooledOutboxStore(dispatchDataSource ?? dataSource), sp, Layout(sp)));
            services.TryAddSingleton<IOutboxUnitOfWorkProvider>(sp =>
            {
                var options = sp.GetRequiredService<IOptions<OutboxOptions>>().Value;
                return new NpgsqlOutboxUnitOfWorkProvider(dataSource, sp.GetRequiredService<IOutboxSerializer>(),
                    sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IOutboxNotifier>(), writerMode,
                    options.CommitWithInsert, Layout(sp), options.MaxIdClockSkew, options.MaxIdAge);
            });
            AddRetention(services);
            return services.AddOutboxDispatcher();
        }

        // One held lane per fresh batch, plus one for the retry lane's single batch, so it never opens and drops a connection
        // per poll. Fresh batches never wait for a lane (a busy store opens another), so the retry lane cannot starve them.
        private static int Lanes(IServiceProvider sp) => sp.GetRequiredService<IOptions<OutboxOptions>>().Value.ConcurrentBatches + 1;

        /// <summary>
        /// Selects what the dispatcher does with a published message (<see cref="OutboxCompletion"/>; default MarkProcessed).
        /// DeleteMessage deletes the whole message: measured 35-47% less WAL at 512 B payloads under SingleTable and no payload
        /// rewrite, but no history of published messages, so <see cref="OutboxOptions.ProcessedRetentionDuration"/> has no
        /// effect. Retries, dead letters and replay are the same in every mode, and inbox deduplication does not depend on
        /// outbox rows. Applies to the store that <c>AddOutboxServices</c> or <c>AddNpgsqlOutboxServices</c> builds, in either
        /// connection mode; call it before or after them. A store you build yourself takes
        /// <see cref="NpgsqlOutboxStore.Completion"/> instead.
        /// </summary>
        public static IServiceCollection AddOutboxCompletion(this IServiceCollection services, OutboxCompletion completion)
        {
            OutboxLayoutSql.Validate(completion);
            services.TryAddSingleton(new CompletionMarker(completion));
            return services;
        }

        private sealed record CompletionMarker(OutboxCompletion Completion);

        private static OutboxCompletion Completion(IServiceProvider sp) =>
            sp.GetService<CompletionMarker>()?.Completion ?? OutboxCompletion.MarkProcessed;

        /// <summary>
        /// Selects the table layout for the store, writer and retention that the outbox registrations build. Call before or
        /// after them. On the EF path (<c>AddOutboxServices</c>) the layout comes from the DbContext model; a different value
        /// here throws at first resolve. A store you build yourself takes <see cref="NpgsqlOutboxStore.Layout"/> instead.
        /// </summary>
        public static IServiceCollection AddOutboxStorageLayout(this IServiceCollection services, OutboxStorageLayout layout)
        {
            if (!Enum.IsDefined(layout)) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(layout));
            services.TryAddSingleton(new LayoutMarker(layout));
            return services;
        }

        private sealed record LayoutMarker(OutboxStorageLayout Layout);

        private static OutboxStorageLayout Layout(IServiceProvider sp) => sp.GetService<LayoutMarker>()?.Layout ?? OutboxStorageLayout.SingleTable;

        private static OutboxStorageLayout ModelLayout<T>(IServiceProvider sp, IDbContextFactory<T> factory) where T : DbContext
        {
            using var context = factory.CreateDbContext(); // the connection is never opened
            var layout = OutboxLayoutSql.LayoutOf(context.Model);
            if (sp.GetService<LayoutMarker>() is { } marker && marker.Layout != layout)
                ThrowHelper.ThrowInvalidOperationException($"AddOutboxStorageLayout({marker.Layout}) does not match {typeof(T).Name}'s model ({layout}).");
            return layout;
        }

        // The built-in stores are their own retention. A custom IOutboxStore registered first must bring its own retention,
        // or cleanup fails at resolve. The schema check compares the store's partitioning with the catalog at startup.
        private static void AddRetention(IServiceCollection services)
        {
            services.TryAddSingleton<IOutboxRetention>(sp => sp.GetRequiredService<IOutboxStore>() as IOutboxRetention
                ?? ThrowHelper.ThrowInvalidOperationException<IOutboxRetention>(
                    $"The registered {nameof(IOutboxStore)} does not implement {nameof(IOutboxRetention)}; register one."));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, OutboxSchemaCheck>());
        }

        /// <summary>
        /// Turns on partition maintenance for the stores the outbox registrations build (<c>AddOutboxServices</c>,
        /// <c>AddNpgsqlOutboxServices</c>; call before or after them). The schema must have been created with
        /// <see cref="OutboxPartitioning.EnableSql"/> using the same <paramref name="interval"/>. Also sets
        /// <see cref="OutboxOptions.MaxIdAge"/> to 1 day when it is null, and validates the options against the partitioning.
        /// A store you build yourself takes <see cref="NpgsqlOutboxStore.Partitioning"/> instead.
        /// Experimental: partitioning has no measured verdict yet (docs/storage-layouts.md).
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <param name="interval">Partition width. Default 1 day.</param>
        /// <param name="ahead">Intervals kept ready beyond now. Default 7.</param>
        /// <param name="runCleanupService">
        /// False means another process runs cleanup (and with it partition maintenance) for this database; this process then
        /// only acknowledges partitioned mode (no Critical log at startup).
        /// </param>
        public static IServiceCollection AddOutboxPartitioning(this IServiceCollection services, TimeSpan? interval = null, int ahead = 7,
            bool runCleanupService = true)
        {
            services.TryAddSingleton(new OutboxPartitioningMarker(new OutboxPartitioning { Interval = interval ?? TimeSpan.FromDays(1), Ahead = ahead }));
            services.AddOptions<OutboxOptions>().PostConfigure(static o => o.MaxIdAge ??= TimeSpan.FromDays(1));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>, OutboxPartitioningValidator>());
            return runCleanupService ? services.AddOutboxCleanupService() : services;
        }

        // The marker's value, with DetachTimeout derived from the dispatch timeouts: a DETACH waits for every claim to end.
        private static OutboxPartitioning? Partitioning(IServiceProvider sp) =>
            sp.GetService<OutboxPartitioningMarker>()?.Value.WithDetachTimeout(sp.GetRequiredService<IOptions<OutboxOptions>>().Value);

        private static TimeProvider Clock(IServiceProvider sp) => sp.GetService<TimeProvider>() ?? TimeProvider.System;

        private static NpgsqlOutboxStore Configure(NpgsqlOutboxStore store, IServiceProvider sp, OutboxStorageLayout layout) =>
            store.Configure(Completion(sp), layout, Partitioning(sp), Clock(sp), StoreLogger(sp));

        private static ILogger? StoreLogger(IServiceProvider sp) => sp.GetService<ILoggerFactory>()?.CreateLogger<NpgsqlOutboxStore>();

        /// <summary>Registers dispatch over the application's selected <see cref="IOutboxStore"/>.</summary>
        public static IServiceCollection AddOutboxDispatcher(this IServiceCollection services)
        {
            services.AddOptions<OutboxOptions>();
            services.TryAddSingleton<IOutboxNotifier, OutboxNotifier>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>, OutboxOptionsValidator>());
            // IBus is MassTransit's singleton publish endpoint, so the default publisher can serve a singleton dispatcher.
            // A RabbitMqOutboxPublisher (or any other publisher) registered as a singleton replaces it.
            services.TryAddSingleton<IOutboxPublisher>(sp => new MassTransitOutboxPublisher(
                sp.GetRequiredService<MassTransit.IBus>(), sp.GetRequiredService<IOutboxSerializer>()));
            // One dispatcher serves every batch: it keeps no per-batch state. A registered store and publisher must be singletons.
            services.TryAddSingleton<OutboxDispatcher>();
            services.TryAddSingleton<OutboxPipeline>();
            return services;
        }

        /// <summary>
        /// Registers a <see cref="System.Text.Json"/>-based outbox serializer.
        /// Safe to call multiple times — first registration wins.
        /// </summary>
        public static IServiceCollection AddSystemTextJsonSerializer(this IServiceCollection services, JsonSerializerOptions jsonSerializerOptions)
        {
            var serializer = new SystemTextJsonOutboxSerializer(jsonSerializerOptions);
            services.TryAddSingleton<IOutboxSerializer>(serializer);
            return services;
        }

        /// <summary>
        /// Registers a MemoryPack-based outbox serializer.
        /// Safe to call multiple times — first registration wins.
        /// </summary>
        public static IServiceCollection AddMemoryPackSerializer(this IServiceCollection services)
        {
            services.TryAddSingleton<IOutboxSerializer, MemoryPackOutboxSerializer>();
            return services;
        }

        /// <summary>
        /// Registers the background cleanup service that purges old outbox and inbox records through whatever
        /// <see cref="IOutboxRetention"/> is registered. <c>AddOutboxServices</c> and <c>AddNpgsqlOutboxServices</c> register
        /// their built-in store as the retention; with a custom <see cref="IOutboxStore"/>, register an <see cref="IOutboxRetention"/> too.
        /// </summary>
        public static IServiceCollection AddOutboxCleanupService(this IServiceCollection services)
        {
            // Fallback so consumers aren't forced to register a TimeProvider; an explicit
            // registration (e.g. a fake clock in tests) wins because of TryAdd semantics.
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton(new OutboxCleanupMarker());
            services.AddHostedService<OutboxCleanupService>();
            return services;
        }
    }
}

