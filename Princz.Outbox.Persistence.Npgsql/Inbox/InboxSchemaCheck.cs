using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Runs once at the start of a host with an inbox: it stops the start when the inbox reads another schema than the rest of the
/// host, and names the inbox table in a log entry, also in a host that only consumes. It asks nothing of the database.
/// </summary>
internal sealed class InboxSchemaCheck(IServiceProvider services, InboxSchemaCheck.Target target, ILogger<InboxSchemaCheck> logger) : IHostedService
{
    /// <summary>What is registered, for the messages, and the schema of its inbox table, read in a scope of its own.</summary>
    internal sealed record Target(string Name, Func<IServiceProvider, string> Schema);

    // A host has one inbox repository (InboxRepositoryRegistration refuses another), so the first target is the only one.
    internal static IServiceCollection Add(IServiceCollection services, string name, Func<IServiceProvider, string> schema)
    {
        services.TryAddSingleton(new Target(name, schema));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, InboxSchemaCheck>());
        return services;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        string schema;
        try
        {
            await using var scope = services.CreateAsyncScope();
            schema = target.Schema(scope.ServiceProvider);
        }
        // A context that needs a request, for example for its tenant, cannot be built here. Its first delivery checks it.
        catch (Exception e)
        {
            OutboxLogger.LogInboxSchemaCheckSkipped(logger, e, target.Name);
            return;
        }
        if (NpgsqlOutboxServiceCollectionExtensions.KnownSchema(services) is { } known && known != schema)
        {
            ThrowHelper.ThrowInvalidOperationException($"{target.Name} reads the inbox table {schema}.inbox_messages, but this host uses the "
                + $"schema {known}. One service has one schema for all its library tables: set the same one in both places.");
        }
        // With an outbox store OutboxSchemaCheck names all tables.
        if (services.GetService<IOutboxStore>() is not NpgsqlOutboxStore) OutboxLogger.LogTables(logger, $"{schema}.inbox_messages");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
