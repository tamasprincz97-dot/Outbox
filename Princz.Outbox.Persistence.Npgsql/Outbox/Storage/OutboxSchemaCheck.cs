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
/// failed the start. In a host that runs the worker, a check that passed is followed by one that compares every outbox registration
/// with the outbox the store reads (<see cref="OutboxRegistration"/>). Once the host has started, one Information entry names
/// the settings it runs with.
/// </summary>
internal sealed class OutboxSchemaCheck(IServiceProvider services, ILogger<OutboxSchemaCheck> logger)
    : Microsoft.Extensions.Hosting.BackgroundService, IHostedLifecycleService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<IOutboxStore>() is not NpgsqlOutboxStore store) return;
        if (await store.CheckSchemaAsync(MaintainedOrDeclared, logger, cancellationToken)) await CheckRegistrationsAsync(store, cancellationToken);
        else await base.StartAsync(cancellationToken);
    }

    // Without the worker another process may dispatch the other outbox, so only a dispatching host can tell.
    private Task CheckRegistrationsAsync(NpgsqlOutboxStore store, CancellationToken ct) =>
        services.GetService<OutboxWorkerMarker>() is null ? Task.CompletedTask : OutboxRegistration.CheckAsync(services, store, logger, ct);

    private bool MaintainedOrDeclared => services.GetService<OutboxCleanupMarker>() is not null
        || services.GetService<OutboxPartitioningMarker>() is not null;

    /// <summary>
    /// Logs the active settings. After the start, not in it: building the publisher earlier could reach a bus that the host has
    /// not started yet.
    /// </summary>
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        if (!logger.IsEnabled(LogLevel.Information) || services.GetService<IOutboxStore>() is not NpgsqlOutboxStore store) return Task.CompletedTask;
        var options = services.GetRequiredService<IOptions<OutboxOptions>>().Value;
        var worker = services.GetService<OutboxWorkerMarker>() is not null;
        OutboxLogger.LogSettings(logger, typeof(OutboxOptions).Assembly.GetName().Version?.ToString(3) ?? "unknown", worker,
            services.GetService<IOutboxNotifier>()?.GetType().Name ?? "none", options.PollInterval,
            worker ? PublisherName() : "not used", $"{store.Completion}", $"{store.Layout}", store.Partitioning is not null,
            services.GetService<OutboxCleanupMarker>() is not null, options.CleanupInterval,
            options.ProcessedRetentionDuration, options.FailedRetentionDuration, options.InboxRetentionDuration);
        return Task.CompletedTask;
    }

    private string PublisherName()
    {
        // The worker logs why its publisher cannot be built, and retries; this entry must not stop the host for it.
        try { return services.GetService<IOutboxPublisher>()?.GetType().Name ?? "none"; }
        catch (Exception) { return "not available"; }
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
            try { return await store.CheckSchemaAsync(MaintainedOrDeclared, logger, stoppingToken, logUnreachable: false); }
            // Lost again during the check.
            catch (Exception e) when (e is NpgsqlException { IsTransient: true } or TimeoutException or SocketException) { return false; }
        }
    }
}
