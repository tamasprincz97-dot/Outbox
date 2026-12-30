using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox;
using RabbitMQ.Client;

namespace Outbox.FrameworkComparison;

/// <summary>What the process of every framework does alike around its own registrations.</summary>
public static class ArmHost
{
    public static HostApplicationBuilder CreateBuilder(ConsumerTimes times)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss.fff "; o.UseUtcTimestamp = true; });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services.AddSingleton(times);
        return builder;
    }

    /// <summary>Says what is active in the started host and stays until the stop signal. A producer first runs its load.</summary>
    public static async Task RunAsync(IHost host, RoleSettings settings, Dictionary<string, object?> active, ProducerLoop.WriteAsync? write, ConsumerTimes times)
    {
        await RoleProcess.ReadyAsync(settings, active);
        if (write is not null)
            await new ProducerLoop(settings, write).RunAsync(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        await host.WaitForShutdownAsync();
        if (settings.Role == "consumer") times.Write(settings.OutputFile);
    }

    public static async Task CreateSchemaAsync(RoleSettings settings)
    {
        await using var db = new SchemaDb(new DbContextOptionsBuilder<SchemaDb>().UseNpgsql(settings.Database).Options);
        await db.CreateAsync();
    }

    public static Task<IConnection> ConnectAsync(RoleSettings settings, CancellationToken ct) => new ConnectionFactory
    {
        HostName = settings.BrokerHost, Port = settings.BrokerPort, VirtualHost = settings.VirtualHost,
        UserName = settings.BrokerUser, Password = settings.BrokerPassword,
        RequestedHeartbeat = TimeSpan.FromSeconds(10) // docs/guide.md, "Direct RabbitMQ publishing"
    }.CreateConnectionAsync(ct);

    /// <summary>The event's exchange without a queue behind it, for the test of a message without a route.</summary>
    public static async Task DeclareExchangeAsync(RoleSettings settings, string exchange, string type)
    {
        await using var connection = await ConnectAsync(settings, CancellationToken.None);
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeclareAsync(exchange, type, durable: true);
    }

    /// <summary>The errors of a database that restarts. What a consumer does with them is a setting of the application, not of the
    /// inbox, so every arm of a framework has the same one.</summary>
    public static bool IsDatabaseOutage(Exception? error) =>
        error is NpgsqlException { InnerException: System.Net.Sockets.SocketException or IOException }
            or PostgresException { SqlState: "57P01" or "57P02" or "57P03" }
        || error?.InnerException is { } inner && IsDatabaseOutage(inner);

    /// <summary>The start of the active settings: what is loaded in this process and which services the host runs.</summary>
    public static Dictionary<string, object?> Active(IServiceProvider sp, RoleSettings settings, params (string Name, Type Type)[] framework) => new()
    {
        ["role"] = settings.Role, ["system"] = settings.System, ["tuned"] = settings.Tuned,
        ["versions"] = framework.Concat(
        [
            ("Princz.Outbox", typeof(OutboxOptions)), ("Npgsql", typeof(NpgsqlConnection)), ("RabbitMQ.Client", typeof(IConnection)),
            ("Microsoft.EntityFrameworkCore", typeof(DbContext))
        ]).ToDictionary(static p => p.Item1, static p => p.Item2.Assembly.GetName().Version?.ToString()).Append(new(".NET", Environment.Version.ToString())).ToDictionary(),
        ["hostedServices"] = sp.GetServices<IHostedService>().Select(static s => s.GetType().Name).ToArray()
    };
}

/// <summary>
/// Calls back right after a commit on the context, whoever asks for it. For the consumers it takes the time of the effect's
/// commit. A framework that commits and then sends within one call has no other place to take the time of the commit.
/// </summary>
public sealed class CommitWatch(Action<DbContext> committed) : DbTransactionInterceptor
{
    public static CommitWatch Effects(ConsumerTimes times) => new(context =>
    {
        foreach (var effect in ((AppDb)context).Effects.Local) times.Add(effect.MessageId);
    });

    public override void TransactionCommitted(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData) => committed(eventData.Context!);

    public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        committed(eventData.Context!);
        return Task.CompletedTask;
    }
}
