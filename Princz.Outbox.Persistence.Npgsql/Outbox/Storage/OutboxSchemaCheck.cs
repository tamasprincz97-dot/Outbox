using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Compares the registered store's configuration with the catalog once, at startup. A schema the store cannot
/// serve (a missing table, half-partitioned Split, a DEFAULT partition, a Split schema without PostCreateSql, AddOutboxPartitioning on plain
/// tables) fails startup; partitioned tables
/// that nobody maintains, or whose newest partition is less than one Interval ahead, log Critical. An unreachable database
/// logs a warning and lets the host start; the check then runs when the database answers, and logs Critical what would have
/// failed the start. In a host that runs the worker, a check that passed is followed by one that compares every outbox registration
/// with the outbox the store reads (<see cref="OutboxRegistration"/>).
/// </summary>
internal sealed class OutboxSchemaCheck(IServiceProvider services, ILogger<OutboxSchemaCheck> logger)
    : Microsoft.Extensions.Hosting.BackgroundService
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
