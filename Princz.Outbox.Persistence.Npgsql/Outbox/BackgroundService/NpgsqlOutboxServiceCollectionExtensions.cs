using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>Registrations of the PostgreSQL storage (Princz.Outbox.Persistence.Npgsql). The EF Core package builds on the internal helpers.</summary>
public static class NpgsqlOutboxServiceCollectionExtensions
{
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
    /// <param name="channel">The notify channel: a lowercase identifier. Null, the default, is the name of the schema of the
    /// library's tables (<see cref="AddOutboxSchema"/>), so that services on one database do not wake each other.</param>
    public static IServiceCollection AddOutboxListenNotify(this IServiceCollection services, NpgsqlDataSource listenDataSource,
        string? channel = null)
    {
        ArgumentNullException.ThrowIfNull(listenDataSource);
        if (channel is not null) NpgsqlOutboxNotifier.ValidateChannel(channel);
        // Asked for at the first use: the schema can come from the store, whose context can have an interceptor with this notifier.
        services.Replace(ServiceDescriptor.Singleton<IOutboxNotifier, NpgsqlOutboxNotifier>(sp => new NpgsqlOutboxNotifier(listenDataSource, () => channel ?? Schema(sp),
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
    /// <param name="publication">The publication on the outbox table, created when missing: a lowercase identifier. Null, the
    /// default, is the name of the schema of the library's tables (<see cref="AddOutboxSchema"/>) and <c>_wal</c>.</param>
    public static IServiceCollection AddOutboxWalWatcher(this IServiceCollection services, string connectionString,
        string? publication = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        if (publication is not null) NpgsqlWalOutboxNotifier.ValidatePublication(publication);
        // The store knows the layout and schema of an EF model; without one, the registered ones apply. Asked for at the first use,
        // as for AddOutboxListenNotify.
        services.Replace(ServiceDescriptor.Singleton<IOutboxNotifier, NpgsqlWalOutboxNotifier>(sp => new NpgsqlWalOutboxNotifier(connectionString,
            () => (sp.GetService<IOutboxStore>() as NpgsqlOutboxStore)?.Sql ?? OutboxLayoutSql.For(Layout(sp), Schema(sp)), publication,
            sp.GetService<ILoggerFactory>()?.CreateLogger<NpgsqlWalOutboxNotifier>(), Clock(sp))));
        return services;
    }

    /// <summary>
    /// Registers a transaction-bound Npgsql writer, <see cref="NpgsqlOutboxWriter"/> for transactions the application owns,
    /// and the row-locking dispatcher.
    /// </summary>
    /// <remarks>The caller owns the data sources. Configure the serializer and MassTransit separately. The first registration of
    /// a store, by this method or <c>AddOutboxServices</c>, decides which outbox the host dispatches, and the first call of this
    /// method decides where <see cref="IOutboxUnitOfWorkProvider"/> saves; a later call adds neither. A host that runs the
    /// worker logs an Error at start when that writer, or an <c>AddOutboxServices</c> context, is on another database or layout
    /// than the dispatched outbox, because nothing in that host sends its messages. A writer you register yourself is
    /// compared when it is an <see cref="NpgsqlOutboxUnitOfWorkProvider"/> and an <see cref="IOutboxSerializer"/> is registered.</remarks>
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
        AddNpgsqlOutboxServicesOver(services, _ => dataSource, writerMode, dispatchDataSource, connections);
        // Only a call of the application asks for a database of its own.
        return services.AddSingleton(new RequestedOutboxSource(dataSource));
    }

    /// <summary>The same for a data source that belongs to the container. It is asked for when a service that needs it is made.</summary>
    internal static IServiceCollection AddNpgsqlOutboxServicesOver(this IServiceCollection services, Func<IServiceProvider, NpgsqlDataSource> dataSource,
        OutboxWriterMode writerMode = OutboxWriterMode.Array, NpgsqlDataSource? dispatchDataSource = null,
        OutboxDispatchConnections connections = OutboxDispatchConnections.Pooled)
    {
        if (!Enum.IsDefined(writerMode)) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(writerMode));
        if (dispatchDataSource is not null && services.Any(service => service.ServiceType == typeof(IOutboxStore)))
            ThrowHelper.ThrowInvalidOperationException($"{nameof(dispatchDataSource)} cannot apply because an {nameof(IOutboxStore)} is already registered. Register it once, on the first call.");
        // The startup check compares the writer the container resolves, not this call's data source: another writer may have
        // been registered first, or replace this one. Without a registered serializer this method's writer cannot be built, so
        // nothing is compared; a writer the application built with a serializer of its own is then not checked either.
        OutboxRegistration.Add(services, new(nameof(IOutboxUnitOfWorkProvider), typeof(IOutboxUnitOfWorkProvider), static sp =>
            sp.GetService<IOutboxSerializer>() is not null && sp.GetService<IOutboxUnitOfWorkProvider>() is NpgsqlOutboxUnitOfWorkProvider writer
                ? (writer.DataSource.CreateConnection(), writer.Sql)
                : null));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IOutbox>(static sp => new OutboxService(sp));
#pragma warning disable CS0618 // Keep existing Lanes configurations working during deprecation.
        services.TryAddSingleton<IOutboxStore>(sp => Configure(connections == OutboxDispatchConnections.Lanes
            ? new NpgsqlLaneOutboxStore(dispatchDataSource ?? dataSource(sp), Lanes(sp))
            : new NpgsqlPooledOutboxStore(dispatchDataSource ?? dataSource(sp)), sp,
                OutboxLayoutSql.For(Layout(sp), RegisteredSchema(sp) ?? OutboxSchemaName.Default)));
#pragma warning restore CS0618
        services.TryAddSingleton<IOutboxUnitOfWorkProvider>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<OutboxOptions>>().Value;
            return new NpgsqlOutboxUnitOfWorkProvider(dataSource(sp), sp.GetRequiredService<IOutboxSerializer>(),
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IOutboxNotifier>(), writerMode,
                options.CommitWithInsert, Layout(sp), options.MaxIdClockSkew, options.MaxIdAge, Schema(sp));
        });
        services.TryAddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<OutboxOptions>>().Value;
            return new NpgsqlOutboxWriter(sp.GetRequiredService<IOutboxSerializer>(), sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<IOutboxNotifier>(), Layout(sp), options.MaxIdClockSkew, options.MaxIdAge, Schema(sp));
        });
        AddRetention(services);
        return services.AddOutboxDispatcher();
    }

    /// <summary>
    /// Registers <see cref="IStandaloneOutbox"/>, the one-line call for a message without business data, on
    /// <paramref name="dataSource"/>. It works alone, also in a job process without a dispatcher; it needs a registered
    /// <see cref="IOutboxSerializer"/> and message types. With <c>Split</c> tables call <see cref="AddOutboxStorageLayout"/> too,
    /// and with a schema of its own <see cref="AddOutboxSchema"/>.
    /// An application with EF Core can use <c>AddStandaloneOutbox&lt;TContext&gt;()</c> instead.
    /// </summary>
    /// <remarks>The database role needs INSERT and SELECT on the outbox tables. A host that runs the worker logs an Error at start
    /// when this database or layout is not the one that it dispatches.</remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="dataSource">Opens a connection for each call. The caller owns it. Do not pass a dispatch data source with
    /// <c>synchronous_commit=off</c>: a crash of PostgreSQL could then lose a message that was reported as stored.</param>
    /// <exception cref="InvalidOperationException">An <see cref="IStandaloneOutbox"/> is already registered.</exception>
    public static IServiceCollection AddStandaloneOutbox(this IServiceCollection services, NpgsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return AddStandaloneOutbox(services, nameof(AddStandaloneOutbox),
            sp => new NpgsqlStandaloneOutbox(dataSource, OutboxService.NewWriter(sp, OutboxLayoutSql.For(Layout(sp), Schema(sp)))),
            sp => (dataSource.CreateConnection(), OutboxLayoutSql.For(Layout(sp), Schema(sp))));
    }

    // Both registrations: refused twice, and compared at the start with the outbox that the host dispatches.
    internal static IServiceCollection AddStandaloneOutbox(IServiceCollection services, string name,
        Func<IServiceProvider, IStandaloneOutbox> create, Func<IServiceProvider, (NpgsqlConnection, OutboxLayoutSql)?> target)
    {
        if (services.Any(static d => d.ServiceType == typeof(IStandaloneOutbox) && !d.IsKeyedService))
            ThrowHelper.ThrowInvalidOperationException($"An {nameof(IStandaloneOutbox)} is already registered. It publishes to one database, so "
                + "a second registration would be ignored. Call AddStandaloneOutbox once.");
        OutboxRegistration.Add(services, new(name, typeof(IStandaloneOutbox), target));
        return services.AddSingleton(create);
    }

    // One held lane per fresh batch, plus one for the retry lane's single batch, so it never opens and drops a connection
    // per poll, and one for the early claim when destinations are isolated. Fresh batches never wait for a lane (a busy
    // store opens another), so the retry lane cannot starve them.
    internal static int Lanes(IServiceProvider sp) => sp.GetRequiredService<IOptions<OutboxOptions>>().Value is var options && options.IsolatesDestinations
        ? options.ConcurrentBatches + 2 : options.ConcurrentBatches + 1;

    /// <summary>
    /// Selects what the dispatcher does with a published message (<see cref="OutboxCompletion"/>; default MarkProcessed, which
    /// keeps published rows, with processed_on_utc set, until <see cref="OutboxOptions.ProcessedRetentionDuration"/>).
    /// MarkProcessed is the default because the library targets 4-8 KB messages, where its complete is about 1.5x faster than
    /// DeleteMessage's (which must delete the TOAST chunks too). <c>AddOutboxCompletion(OutboxCompletion.DeleteMessage)</c>
    /// deletes the whole message: about 1.7x faster at 512 B, and E12 measured 38-47% less WAL than MarkProcessed under
    /// SingleTable below 64 KiB, but it keeps no history of published messages, so ProcessedRetentionDuration deletes nothing. DeleteInline deletes a message stored in its row and marks
    /// one whose content is stored out of line (TOAST, above about 2 KB once compressed), so large messages keep their history
    /// until retention; not measured yet. Retries, dead letters and replay are the same in every mode, and inbox deduplication
    /// does not depend on outbox rows. The first call wins. Applies to the
    /// store that <c>AddOutboxServices</c> or <c>AddNpgsqlOutboxServices</c> builds, in either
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

    /// <summary>The layout <see cref="AddOutboxStorageLayout"/> registered, or null when it was not called.</summary>
    internal static OutboxStorageLayout? RegisteredLayout(IServiceProvider sp) => sp.GetService<LayoutMarker>()?.Layout;

    /// <summary>
    /// Sets the schema of every library table of this service (outbox and inbox), for the store, the writers, the inbox, the
    /// cleanup, the partition maintenance and the names of the notify channel and the WAL publication. The default is
    /// <c>outbox</c>. Give each service on a shared database a schema of its own: two services must never share an inbox table,
    /// because one would take an event that only the other has processed for a duplicate and skip it. Call it before or after the
    /// other registrations.
    /// </summary>
    /// <remarks>
    /// <para>The tables must exist in the schema already (<see cref="OutboxSchema.CreateSql"/>, or the EF Core migrations). The setting
    /// moves no table and no row. All processes of the service need the same value: no process can see that another one has a
    /// different value, whose events would then wait unseen.</para>
    /// <para>On the EF path (<c>AddOutboxServices</c>) the model has the schema (<c>UseOutboxSchema</c> or
    /// <c>AddOutboxEntities</c>), and this call is needed only in a host that has an EF writer but no <c>AddOutboxServices</c>. A
    /// different value here throws. A store you build yourself takes <see cref="NpgsqlOutboxStore.Schema"/> instead.</para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="schema">A lowercase identifier (<c>[a-z_][a-z0-9_]*</c>) of at most 59 characters that does not start with
    /// <c>pg_</c> and is not a keyword that PostgreSQL would quote, <c>public</c> or <c>information_schema</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="schema"/> breaks these rules.</exception>
    /// <exception cref="InvalidOperationException">An earlier call set another schema.</exception>
    public static IServiceCollection AddOutboxSchema(this IServiceCollection services, string schema)
    {
        OutboxSchemaName.Validate(schema);
        if (services.FirstOrDefault(static d => d.ServiceType == typeof(SchemaMarker))?.ImplementationInstance is SchemaMarker known && known.Schema != schema)
        {
            ThrowHelper.ThrowInvalidOperationException($"This service already uses the schema {known.Schema} for its library tables, so it "
                + $"cannot use {schema} too. One service has one schema.");
        }
        services.TryAddSingleton(new SchemaMarker(schema));
        return services;
    }

    private sealed record SchemaMarker(string Schema);

    /// <summary>The schema <see cref="AddOutboxSchema"/> registered, or null when it was not called.</summary>
    internal static string? RegisteredSchema(IServiceProvider sp) => sp.GetService<SchemaMarker>()?.Schema;

    /// <summary>The registered schema, or else that of the store, which can come from an EF model; null when neither exists or the
    /// store cannot be built, whose cause the start check of the store reports. Never called while the store is built.</summary>
    internal static string? KnownSchema(IServiceProvider sp)
    {
        if (RegisteredSchema(sp) is { } registered) return registered;
        try { return (sp.GetService<IOutboxStore>() as NpgsqlOutboxStore)?.Schema; }
        catch (Exception) { return null; }
    }

    internal static string Schema(IServiceProvider sp) => KnownSchema(sp) ?? OutboxSchemaName.Default;

    // The built-in stores are their own retention. A custom IOutboxStore registered first must bring its own retention,
    // or cleanup fails at resolve. The schema check compares the store's partitioning with the catalog at startup.
    internal static void AddRetention(IServiceCollection services)
    {
        services.TryAddSingleton<IOutboxRetention>(static sp => sp.GetRequiredService<IOutboxStore>() as IOutboxRetention
            ?? ThrowHelper.ThrowInvalidOperationException<IOutboxRetention>(
                $"The registered {nameof(IOutboxStore)} does not implement {nameof(IOutboxRetention)}; register one."));
        services.TryAddSingleton(new OutboxSchemaCheck.Registrations(services));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, OutboxSchemaCheck>());
    }

    /// <summary>
    /// Registers the service that puts scheduled messages
    /// (<see cref="TransactionOutbox.ScheduleAsync{T}(T, DateTimeOffset, CancellationToken)"/>) into the outbox when they are due,
    /// from where the dispatcher sends them. Without it in at least one process of the service they stay where they are. Call it
    /// beside <c>AddNpgsqlOutboxServices</c> or <c>AddOutboxServices</c>, in as many processes as you like: one works at a time.
    /// </summary>
    /// <remarks>
    /// <para>The start fails when the table <c>scheduled_messages</c> is missing (<see cref="OutboxSchema.ScheduledMessagesSql"/>).
    /// The clock of the database decides what is due. The service looks every <see cref="OutboxOptions.RetryPollInterval"/>,
    /// and at the time of the next message that it knows.</para>
    /// <para>Messages that fall due together enter the outbox in parts: a part fills it up to 500 waiting messages, so that other
    /// messages do not wait behind all of them. While the outbox stays fuller than that, 50 of them enter each second.</para>
    /// <para>It uses the data source of the dispatcher, with one more connection at a time. Its role also needs <c>SELECT</c>,
    /// <c>UPDATE</c> and <c>DELETE</c> on <c>scheduled_messages</c> and <c>INSERT</c> on the tables of the outbox.</para>
    /// </remarks>
    public static IServiceCollection AddOutboxScheduleService(this IServiceCollection services)
    {
        services.TryAddSingleton(new OutboxScheduleMarker());
        services.TryAddSingleton<IOutboxNotifier, OutboxNotifier>();
        services.AddOptions<OutboxOptions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>, OutboxOptionsValidator>());
        services.AddHostedService<OutboxScheduleService>();
        return services;
    }

    /// <summary>
    /// Turns on partition maintenance for the stores the outbox registrations build (<c>AddOutboxServices</c>,
    /// <c>AddNpgsqlOutboxServices</c>; call before or after them). The schema must have been created with
    /// <see cref="OutboxPartitioning.EnableSql"/> using the same <paramref name="interval"/>. Also sets
    /// <see cref="OutboxOptions.MaxIdAge"/> to 1 day when it is null, and validates the options against the partitioning.
    /// A store you build yourself takes <see cref="NpgsqlOutboxStore.Partitioning"/> instead. To set
    /// <see cref="OutboxPartitioning.DetachTimeout"/> or <see cref="OutboxPartitioning.MaxPartitions"/>, pass the whole record to
    /// <see cref="AddOutboxPartitioning(IServiceCollection, OutboxPartitioning, bool)"/>.
    /// Experimental: partitioning has no measured verdict yet (docs/storage-layouts.md).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="interval">Partition width. Default 1 day.</param>
    /// <param name="ahead">Intervals kept ready beyond now. Default 7.</param>
    /// <param name="runCleanupService">
    /// False means another process runs cleanup (and with it partition maintenance) for this database, so this call does not
    /// add the cleanup service. The startup check then does not log that nothing maintains the partitions; it still logs
    /// Critical when the newest partition ends less than one interval ahead. Everything else this method sets still applies.
    /// </param>
    public static IServiceCollection AddOutboxPartitioning(this IServiceCollection services, TimeSpan? interval = null, int ahead = 7,
        bool runCleanupService = true) =>
        services.AddOutboxPartitioning(new OutboxPartitioning { Interval = interval ?? TimeSpan.FromDays(1), Ahead = ahead }, runCleanupService);

    /// <summary>
    /// <see cref="AddOutboxPartitioning(IServiceCollection, TimeSpan?, int, bool)"/> with every value of
    /// <paramref name="partitioning"/>, such as <see cref="OutboxPartitioning.DetachTimeout"/> and
    /// <see cref="OutboxPartitioning.MaxPartitions"/>. Registration still raises DetachTimeout to what the dispatch timeouts need.
    /// Experimental: partitioning has no measured verdict yet (docs/storage-layouts.md).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="partitioning">The partitioning; null means <see cref="OutboxPartitioning.Default"/>. Its Interval must match
    /// <see cref="OutboxPartitioning.EnableSql"/>.</param>
    /// <param name="runCleanupService">As in the other overload.</param>
    /// <exception cref="ArgumentOutOfRangeException">DetachTimeout is not positive or exceeds what Npgsql takes as a command timeout.</exception>
    public static IServiceCollection AddOutboxPartitioning(this IServiceCollection services, OutboxPartitioning? partitioning,
        bool runCleanupService)
    {
        partitioning ??= OutboxPartitioning.Default;
        if (OutboxPartitioning.DetachTimeoutProblem(partitioning.DetachTimeout) is { } problem)
            ThrowHelper.ThrowArgumentOutOfRangeException(nameof(partitioning), partitioning, problem);
        services.TryAddSingleton(new OutboxPartitioningMarker(partitioning));
        services.AddOptions<OutboxOptions>().PostConfigure(static o => o.MaxIdAge ??= TimeSpan.FromDays(1));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>, OutboxPartitioningValidator>());
        return runCleanupService ? services.AddOutboxCleanupService() : services;
    }

    // The marker's value, with DetachTimeout raised to what the dispatch timeouts need: a DETACH waits for every claim to end.
    private static OutboxPartitioning? Partitioning(IServiceProvider sp) =>
        sp.GetService<OutboxPartitioningMarker>()?.Value.WithDetachTimeout(sp.GetRequiredService<IOptions<OutboxOptions>>().Value);

    private static TimeProvider Clock(IServiceProvider sp) => sp.GetService<TimeProvider>() ?? TimeProvider.System;

    internal static NpgsqlOutboxStore Configure(NpgsqlOutboxStore store, IServiceProvider sp, OutboxLayoutSql sql)
    {
        var options = sp.GetRequiredService<IOptions<OutboxOptions>>().Value;
        return store.Configure(Completion(sp), sql, Partitioning(sp), Clock(sp), StoreLogger(sp), options.StrictContentLeases,
            options.EffectiveReplayWindow, options.MaxAttempts);
    }

    private static ILogger? StoreLogger(IServiceProvider sp) => sp.GetService<ILoggerFactory>()?.CreateLogger<NpgsqlOutboxStore>();
}
