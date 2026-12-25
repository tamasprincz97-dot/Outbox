using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Compares the registered store's partitioning configuration with the catalog once, at startup. A schema the store cannot
/// serve (half-partitioned Split, a DEFAULT partition, a Split schema without PostCreateSql, AddOutboxPartitioning on plain
/// tables) fails startup; partitioned tables
/// that nobody maintains, or whose newest partition is less than one Interval ahead, log Critical. An unreachable database
/// logs a warning and is left to the first batch. In a host that runs the worker, it then compares every outbox registration
/// with the outbox the store reads (<see cref="OutboxRegistration"/>).
/// </summary>
internal sealed class OutboxSchemaCheck(IServiceProvider services, ILogger<OutboxSchemaCheck> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<IOutboxStore>() is not NpgsqlOutboxStore store) return;
        var maintainedOrDeclared = services.GetService<OutboxCleanupMarker>() is not null
            || services.GetService<OutboxPartitioningMarker>() is not null;
        await store.CheckSchemaAsync(maintainedOrDeclared, logger, cancellationToken);
        // Without the worker another process may dispatch the other outbox, so only a dispatching host can tell.
        if (services.GetService<OutboxWorkerMarker>() is not null)
            await OutboxRegistration.CheckAsync(services, store, logger, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
