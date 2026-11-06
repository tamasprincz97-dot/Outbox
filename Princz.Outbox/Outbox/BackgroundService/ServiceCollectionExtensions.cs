using CommunityToolkit.Diagnostics;
using MassTransit;
using Princz.Outbox.Outbox.Cleanup;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

            // A fresh DbContext per scope gives each batch's transaction a dedicated connection,
            // independent of any application-layer DbContext registered in the same scope.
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

        /// <summary>Registers a transaction-bound Npgsql writer and the row-locking dispatcher.</summary>
        /// <remarks>The caller owns the data sources. Configure the serializer and MassTransit separately.</remarks>
        /// <param name="services">The service collection.</param>
        /// <param name="dataSource">Saves messages, and dispatches them too unless <paramref name="dispatchDataSource"/> is given.</param>
        /// <param name="useArrayInsert">Selects the reusable typed UNNEST writer.</param>
        /// <param name="useBinaryCopy">Selects the binary COPY writer.</param>
        /// <param name="dispatchDataSource">
        /// Reads messages and saves their outcomes, and holds one connection per active batch while publishing. Use a separate source so this
        /// cannot exhaust the connections of business writes. Set <c>synchronous_commit=off</c> on it to stop outcome commits waiting for the disk.
        /// A PostgreSQL crash can then forget recent ones, which sends those messages again. Saved messages are unaffected, and a replay still waits for the disk.
        /// </param>
        /// <param name="singleDispatcher">Retired, because row locks already let several workers run safely. Passing <c>true</c> throws.</param>
        /// <exception cref="InvalidOperationException"><paramref name="dispatchDataSource"/> is given, but an <see cref="IOutboxStore"/> is already registered and would win.</exception>
        /// <exception cref="ArgumentException"><paramref name="singleDispatcher"/> is set, or <paramref name="writerMode"/> is the retired publish-after-commit mode.</exception>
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
#pragma warning disable CS0618 // Rejecting the retired mode has to name it.
            if (writerMode == OutboxWriterMode.PublishAfterCommit)
                ThrowHelper.ThrowArgumentException(nameof(writerMode), "Publish-after-commit needed persisted leases and has been removed. Select OutboxWriterMode.Array.");
#pragma warning restore CS0618
            if (singleDispatcher)
                ThrowHelper.ThrowArgumentException(nameof(singleDispatcher), "Single-dispatcher mode has been removed. Row locks let several workers run safely, so remove this argument and set ConcurrentBatches as needed.");
            if (dispatchDataSource is not null && services.Any(service => service.ServiceType == typeof(IOutboxStore)))
                ThrowHelper.ThrowInvalidOperationException($"{nameof(dispatchDataSource)} cannot apply because an {nameof(IOutboxStore)} is already registered. Register it once, on the first call.");
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IOutboxMessageIdGenerator, CysharpUlidMessageIdGenerator>();
            services.TryAddSingleton<IOutboxStore>(_ => new NpgsqlOutboxStore(dispatchDataSource ?? dataSource));
            services.TryAddSingleton<IOutboxUnitOfWorkProvider>(sp => new NpgsqlOutboxUnitOfWorkProvider(dataSource,
                sp.GetRequiredService<IOutboxSerializer>(), sp.GetRequiredService<IOutboxMessageIdGenerator>(),
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IOutboxNotifier>(), useArrayInsert, useBinaryCopy,
                writerMode, sp.GetRequiredService<IOptions<OutboxOptions>>().Value.CommitWithInsert));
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
        /// Registers a singleton publisher that delivers directly through MassTransit's <see cref="IBus"/>.
        /// Call before registering dispatch and use a singleton <see cref="IOutboxSerializer"/>.
        /// </summary>
        /// <remarks>This bypasses the scoped publish endpoint, including MassTransit's Bus Outbox.</remarks>
        public static void AddOutboxMassTransitBusPublisher(this IServiceCollection services)
        {
            services.TryAddSingleton<IOutboxPublisher>(sp =>
                new MassTransitOutboxPublisher(sp.GetRequiredService<IBus>(), sp.GetRequiredService<IOutboxSerializer>()));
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
        /// Call after AddOutboxServices&lt;T&gt; and register the DbContext factory as a singleton.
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

