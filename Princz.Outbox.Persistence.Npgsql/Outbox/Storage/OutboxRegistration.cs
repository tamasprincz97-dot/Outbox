using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Where an <c>AddOutboxServices</c> context or the host's <see cref="IOutboxUnitOfWorkProvider"/> saves: an unopened
/// connection, a layout and a schema. The store is registered once, so a host dispatches one outbox, the one its store reads.
/// <see cref="CheckAsync"/> logs an Error for a registration that saves elsewhere, because nothing in this host sends those
/// messages. <see cref="CheckSchemasAsync"/> stops the start for one with another schema.
/// </summary>
/// <param name="Name">What is registered, for the log.</param>
/// <param name="Key">The context type, or the writer's service type; one record per key.</param>
/// <param name="Target">The unopened connection, and the layout and schema, or null when there is nothing to compare.</param>
internal sealed record OutboxRegistration(string Name, object Key,
    Func<IServiceProvider, (NpgsqlConnection Connection, OutboxLayoutSql Sql)?> Target)
{
    // For all questions to the servers together: a startup check must not hold the host for long.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    internal static void Add(IServiceCollection services, OutboxRegistration registration)
    {
        // Equal keys read the same service at the check, so the first record is enough.
        if (!services.Any(d => d.ImplementationInstance is OutboxRegistration known && known.Key.Equals(registration.Key)))
            services.AddSingleton(registration);
    }

    /// <summary>
    /// Stops the start of any host, also one without the worker, when a registration or <c>AddOutboxSchema</c> names another schema
    /// than the store reads. One service has one schema; two would leave events, or duplicates, in tables that nobody looks at.
    /// </summary>
    internal static async Task CheckSchemasAsync(IServiceProvider services, NpgsqlOutboxStore store)
    {
        if (NpgsqlOutboxServiceCollectionExtensions.RegisteredSchema(services) is { } registered) Check("AddOutboxSchema", registered);
        var worker = services.GetService<OutboxWorkerMarker>() is not null;
        foreach (var registration in services.GetServices<OutboxRegistration>())
        {
            // This writer takes the schema of the store. Without the worker nothing has built it yet, and a check should not.
            if (!worker && registration.Key is Type key && key == typeof(IOutboxUnitOfWorkProvider)) continue;
            string schema;
            try
            {
                await using var scope = services.CreateAsyncScope();
                if (registration.Target(scope.ServiceProvider) is not { } target) continue;
                await using var written = target.Connection;
                schema = target.Sql.Schema;
            }
            // Not a conflict: CheckAsync, or the first use of the service, reports it.
            catch (Exception) { continue; }
            Check(registration.Name, schema);
        }

        void Check(string name, string schema)
        {
            if (schema == store.Schema) return;
            ThrowHelper.ThrowInvalidOperationException($"{name} uses the schema {schema}, but the outbox store of this host uses {store.Schema}. "
                + "One service has one schema for all its library tables: set the same one in both places.");
        }
    }

    /// <summary>
    /// Compares each registration with what <paramref name="store"/> reads, which may be a store the application built or a
    /// separate dispatch source. Equal layout, host, port and database: nothing is opened. Different text proves nothing (a
    /// pooler beside a direct connection, a DNS alias), so both servers are asked for their start time and database oid.
    /// A failure to ask logs a warning and never stops the host; only the host's own cancellation passes through.
    /// </summary>
    internal static async Task CheckAsync(IServiceProvider services, NpgsqlOutboxStore store, ILogger logger, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var limited = false;
        string? dispatched = null;
        foreach (var registration in services.GetServices<OutboxRegistration>())
        {
            try
            {
                // A scope, for a factory registered as scoped (AddDbContextFactory with ServiceLifetime.Scoped). Inside the
                // try, because a scoped service of the application may throw when it is disposed.
                await using var scope = services.CreateAsyncScope();
                if (registration.Target(scope.ServiceProvider) is not { } target) continue;
                await using var written = target.Connection;
                await using var read = store.CreateUnopenedConnection();
                var (registered, reading) = (Address(written), Address(read));
                if (target.Sql.Layout == store.Layout)
                {
                    if (registered == reading) continue;
                    // The limit starts at the first question: building a factory's context or model may take long itself.
                    if (!limited) limit.CancelAfter(Limit);
                    limited = true;
                    if ((dispatched ??= await IdentityAsync(read, limit.Token)) == await IdentityAsync(written, limit.Token)) continue;
                }
                OutboxLogger.LogOutboxNotDispatched(logger, registration.Name, $"{registered} ({target.Sql.Layout})", $"{reading} ({store.Layout})");
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                OutboxLogger.LogOutboxTargetCheckSkipped(logger, e, registration.Name);
            }
        }
    }

    // Host, port and database only, also for the log: never the user name, password or connection string. DataSource is
    // tcp://host:port or a socket path, and the same for Host=h:p as for Host=h;Port=p. Several hosts leave it empty, so
    // their text is read from the connection string; hosts that each carry a port get no default port added. Database falls
    // back to the user name, as the server's does. Text that differs only in case is asked, which answers the same.
    internal static string Address(NpgsqlConnection connection)
    {
        var server = connection.DataSource.Replace("tcp://", "", StringComparison.Ordinal);
        if (server.Length == 0)
        {
            var settings = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
            var hosts = settings.Host
                ?? throw new InvalidOperationException("The context has no connection string at startup, so its outbox cannot be compared.");
            // host:port or [IPv6]:port; a bare IPv6 address has several colons and no port.
            server = hosts.Split(',').All(static host => host.Contains("]:", StringComparison.Ordinal) || host.Split(':').Length == 2)
                ? hosts : $"{hosts}:{settings.Port}";
        }
        return $"{server}/{connection.Database}";
    }

    // The same server and database, whichever address reached it. Npgsql does not cancel a startup that the server never
    // answers, so the wait is given up instead: the abandoned ask disposes its own clone once the open ends, which the
    // connection's Timeout bounds.
    private static Task<string> IdentityAsync(NpgsqlConnection template, CancellationToken ct)
    {
        var ask = AskAsync(template, ct);
        // The ask may still fault after the wait ended; observe it so the fault is not reported as unobserved.
        _ = ask.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return ask.WaitAsync(ct);
    }

    private static async Task<string> AskAsync(NpgsqlConnection template, CancellationToken ct)
    {
        await using var connection = (NpgsqlConnection)((ICloneable)template).Clone();
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            "SELECT extract(epoch FROM pg_postmaster_start_time())::text || '/' || oid FROM pg_database WHERE datname = current_database()", connection);
        // ! current_database() is always in pg_database.
        return (string)(await command.ExecuteScalarAsync(ct))!;
    }
}
