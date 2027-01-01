using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Compares the registered store's configuration with the catalog once, at startup. A schema the store cannot
/// serve (a missing table, half-partitioned Split, a DEFAULT partition, a Split schema without PostCreateSql, AddOutboxPartitioning on plain
/// tables) fails startup; partitioned tables
/// that nobody maintains, or whose newest partition is less than one Interval ahead, log Critical. An unreachable database
/// logs a warning and lets the host start; the check then runs when the database answers, and logs Critical what would have
/// failed the start. A registration with another schema than the store also fails the start. In a host that runs the worker, a
/// check that passed is followed by one that compares every outbox registration with the outbox the store reads
/// (<see cref="OutboxRegistration"/>). Once the host has started, one Information entry names
/// the settings it runs with, and one names its tables.
/// </summary>
internal sealed class OutboxSchemaCheck(IServiceProvider services, ILogger<OutboxSchemaCheck> logger, OutboxSchemaCheck.Registrations registrations)
    : Microsoft.Extensions.Hosting.BackgroundService, IHostedLifecycleService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private NpgsqlOutboxStore? _store;

    /// <summary>The host's registrations, so that the settings entry can name a service without building it.</summary>
    internal sealed record Registrations(IServiceCollection Services);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<IOutboxStore>() is not NpgsqlOutboxStore store) return;
        _store = store;
        await OutboxRegistration.CheckSchemasAsync(services, store);
        if (await store.CheckSchemaAsync(MaintainedOrDeclared, logger, cancellationToken, schedules: Schedules)) await CheckRegistrationsAsync(store, cancellationToken);
        else await base.StartAsync(cancellationToken);
    }

    // Without the worker another process may dispatch the other outbox, so only a dispatching host can tell.
    private Task CheckRegistrationsAsync(NpgsqlOutboxStore store, CancellationToken ct) =>
        services.GetService<OutboxWorkerMarker>() is null ? Task.CompletedTask : OutboxRegistration.CheckAsync(services, store, logger, ct);

    private bool Schedules => services.GetService<OutboxScheduleMarker>() is not null;

    private bool MaintainedOrDeclared => services.GetService<OutboxCleanupMarker>() is not null
        || services.GetService<OutboxPartitioningMarker>() is not null;

    /// <summary>
    /// Logs the active settings. The host waits for this method and stops when it throws, so it builds no service, because a
    /// factory can block or throw, and it lets no exception out.
    /// </summary>
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        try { if (_store is { } store && logger.IsEnabled(LogLevel.Information)) LogSettings(store); }
        catch (Exception) { } // a log entry is not worth a host
        return Task.CompletedTask;
    }

    private void LogSettings(NpgsqlOutboxStore store)
    {
        var worker = services.GetService<OutboxWorkerMarker>() is not null;
        var cleanup = services.GetService<OutboxCleanupMarker>() is not null;
        // The worker and the cleanup have read the options already. In another host with a store of its own, the first read would
        // run the application's configuration and validation here, for values that nothing uses.
        var options = worker || cleanup ? services.GetRequiredService<IOptions<OutboxOptions>>().Value : null;
        OutboxLogger.LogSettings(logger, typeof(OutboxOptions).Assembly.GetName().Version?.ToString(3) ?? "unknown", worker,
            Registered(typeof(IOutboxNotifier)), Used(options?.PollInterval), worker ? Registered(typeof(IOutboxPublisher)) : "not used",
            $"{store.Completion}", $"{store.Layout}", store.Partitioning is not null, cleanup, Used(options?.CleanupInterval),
            Used(options?.ProcessedRetentionDuration), Used(options?.FailedRetentionDuration), Used(options?.InboxRetentionDuration));
        OutboxLogger.LogTables(logger, string.Join(", ", store.Sql.Tables.Append("inbox_messages")
            .Concat(Schedules ? [OutboxScheduleSql.TableName] : Array.Empty<string>()).Select(t => store.Sql.Prefix + t)));

        static string Used(TimeSpan? value) => value?.ToString() ?? "not used";
    }

    /// <summary>The type a service is registered with. A factory is known by its return type, which can be the interface only.</summary>
    private string Registered(Type service)
    {
        var last = registrations.Services.LastOrDefault(d => d.ServiceType == service && !d.IsKeyedService);
        if (last is null) return "none";
        var type = last.ImplementationInstance?.GetType() ?? last.ImplementationType ?? last.ImplementationFactory!.GetType().GenericTypeArguments[1];
        return type.IsInterface || type == typeof(object) ? "from a factory" : type.Name;
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Runs only when the start could not reach the database, until the check has run once.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var store = (NpgsqlOutboxStore)services.GetRequiredService<IOutboxStore>();
        try
        {
            do await Task.Delay(RetryDelay, store.TimeProvider, stoppingToken);
            while (!await ReachedAsync());
            await CheckRegistrationsAsync(store, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        // The host already runs and may serve requests, so this reports and does not stop it.
        catch (Exception e) { OutboxLogger.LogLateSchemaCheckFailed(logger, e.Message, e); }

        async Task<bool> ReachedAsync()
        {
            try { return await store.CheckSchemaAsync(MaintainedOrDeclared, logger, stoppingToken, logUnreachable: false, Schedules); }
            // Lost again during the check.
            catch (Exception e) when (e is NpgsqlException { IsTransient: true } or TimeoutException or SocketException) { return false; }
        }
    }
}
