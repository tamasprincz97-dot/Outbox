// E15: managed bytes allocated per message along the whole pipeline, one stage at a time.
// Stages: write (a unit of work with --per-tx messages: array, batch or copy writer), dispatch-noop (read a batch, publish to a
// publisher that does nothing, save), dispatch-rabbit (the same through RabbitMqOutboxPublisher to a real broker, with
// confirms), inbox (claim and commit one delivery through the Npgsql inbox).
// Each stage warms up, then runs --iterations operations between two GC.GetTotalAllocatedBytes(precise: true) readings.
// The counter is process-wide, so driver and client-library allocations on other threads are included; the harness itself
// reuses its event objects and allocates nothing per operation.
// Run a stage under a profiler to see where its bytes come from:
//   asynkron-profiler --memory -- dotnet bin/Release/net10.0/E15.PipelineAllocations.dll --stage dispatch-rabbit
using CommunityToolkit.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MemoryPack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Serialization.MemoryPack;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;

namespace E15.PipelineAllocations;

[MemoryPackable]
public sealed partial class Event : IOutboxEvent
{
    public Guid OutboxMessageId { get; set; }
    public string Text { get; set; } = string.Empty;
}

internal sealed class NoopPublisher : IOutboxPublisher
{
    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);
}

internal static class Program
{
    private const int TypeId = 9115;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static async Task<int> Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 ? args[i + 1] : fallback;
        int IntArg(string name, int fallback) => int.Parse(Arg(name, fallback.ToString(Inv)), Inv);
        var stages = Arg("--stage", "write-array,write-batch,write-copy,dispatch-noop,dispatch-rabbit,inbox").Split(',');
        var (iterations, warmup, perTx, payload, batch) = (IntArg("--iterations", 2000), IntArg("--warmup", 300), IntArg("--per-tx", 3), IntArg("--payload", 200), IntArg("--batch", 100));
        var memoryPack = Arg("--serializer", "json") == "memorypack";

        await using var postgres = new PostgreSqlBuilder(Arg("--image", "postgres:17.11-alpine")).Build();
        await postgres.StartAsync();
        await using var source = NpgsqlDataSource.Create(postgres.GetConnectionString());
        // The schema script, not the EF migrations: nothing of EF is loaded into the measured process.
        await using (var schema = source.CreateCommand(await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "Princz.Outbox.Persistence.Npgsql", "outbox.sql"))))
            await schema.ExecuteNonQueryAsync();
        await using (var type = source.CreateCommand($"INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ({TypeId}, 'E15.PipelineAllocations.Event')"))
            await type.ExecuteNonQueryAsync();
        MessageTypeHelper.Add(TypeId, typeof(Event));
        var text = string.Concat(Enumerable.Repeat("order-product-customer-", payload / 23 + 1))[..payload];
        Console.WriteLine(string.Create(Inv, $"serializer {(memoryPack ? "MemoryPack" : "System.Text.Json")}, payload text {payload} chars, {perTx} messages per commit, dispatch batch {batch}, {iterations} iterations after {warmup}"));

        foreach (var stage in stages)
        {
            await using (var truncate = source.CreateCommand("TRUNCATE outbox.outbox_messages, outbox.inbox_messages")) await truncate.ExecuteNonQueryAsync();
            var (bytes, operations, messages) = stage switch
            {
                "write-array" => await Write(source, OutboxWriterMode.Array, memoryPack, text, perTx, iterations, warmup),
                "write-batch" => await Write(source, OutboxWriterMode.Batch, memoryPack, text, perTx, iterations, warmup),
                "write-copy" => await Write(source, OutboxWriterMode.Copy, memoryPack, text, perTx, iterations, warmup),
                "dispatch-noop" => await Dispatch(source, null, memoryPack, text, batch, iterations, warmup),
                "dispatch-rabbit" => await Dispatch(source, Arg("--rabbit-image", "rabbitmq:4.4-alpine"), memoryPack, text, batch, iterations, warmup),
                "inbox" => await Inbox(source, iterations, warmup),
                _ => ThrowHelper.ThrowArgumentException<(long Bytes, long Operations, long Messages)>($"Unknown stage {stage}."),
            };
            Console.WriteLine(string.Create(Inv, $"{stage,-16} {(double)bytes / operations,9:F1} B/operation  {(double)bytes / messages,8:F1} B/message  ({operations} operations, {messages} messages)"));
        }
        return 0;
    }

    private static ServiceProvider Services(NpgsqlDataSource source, OutboxWriterMode mode, bool memoryPack, IOutboxPublisher? publisher, int batch)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory, NullLoggerFactory>().AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        if (memoryPack) services.AddMemoryPackSerializer();
        else services.AddSystemTextJsonSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (publisher is not null) services.AddSingleton(publisher);
        services.Configure<OutboxOptions>(o => o.BatchSize = batch);
        services.AddNpgsqlOutboxServices(source, mode);
        services.AddNpgsqlInboxServices(source);
        return services.BuildServiceProvider();
    }

    private static async Task<(long Bytes, long Operations, long Messages)> Write(NpgsqlDataSource source, OutboxWriterMode mode, bool memoryPack,
        string text, int perTx, int iterations, int warmup)
    {
        await using var provider = Services(source, mode, memoryPack, null, 100);
        var units = provider.GetRequiredService<IOutboxUnitOfWorkProvider>();
        var events = Enumerable.Range(0, perTx).Select(_ => new Event { Text = text }).ToArray();

        // One state machine for the whole loop, so the harness adds nothing per commit.
        async Task Commit(int count)
        {
            for (var i = 0; i < count; i++)
            {
                await using var unit = await units.CreateUnitOfWorkAsync();
                foreach (var e in events)
                {
                    e.OutboxMessageId = OutboxMessageIds.New();
                    unit.AddOutboxMessage(e);
                }
                await unit.CommitAsync();
            }
        }

        await Commit(warmup);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        await Commit(iterations);
        return (GC.GetTotalAllocatedBytes(precise: true) - before, iterations, (long)iterations * perTx);
    }

    private static async Task<(long Bytes, long Operations, long Messages)> Dispatch(NpgsqlDataSource source, string? rabbitImage, bool memoryPack,
        string text, int batch, int iterations, int warmup)
    {
        // One iteration is one batch. Fill the table first (through the library, in commits of one batch).
        var batches = Math.Max(1, iterations / 20);
        var warmBatches = Math.Max(1, warmup / 20);
        RabbitMqContainer? rabbit = null;
        IConnection? connection = null;
        IOutboxPublisher publisher = new NoopPublisher();
        if (rabbitImage is not null)
        {
            rabbit = new RabbitMqBuilder(rabbitImage).Build();
            await rabbit.StartAsync();
            connection = await new ConnectionFactory { Uri = new Uri(rabbit.GetConnectionString()) }.CreateConnectionAsync();
            await using var topology = await connection.CreateChannelAsync();
            // No consumer: the queue keeps at most 200 messages and drops the oldest; confirms are unaffected.
            var queue = (await topology.QueueDeclareAsync("e15", durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?> { ["x-max-length"] = 200, ["x-overflow"] = "drop-head" })).QueueName;
            publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = queue });
        }
        try
        {
            await using var provider = Services(source, OutboxWriterMode.Array, memoryPack, publisher, batch);
            var units = provider.GetRequiredService<IOutboxUnitOfWorkProvider>();
            for (var b = 0; b < batches + warmBatches; b++)
            {
                await using var unit = await units.CreateUnitOfWorkAsync();
                for (var m = 0; m < batch; m++) unit.AddOutboxMessage(new Event { OutboxMessageId = OutboxMessageIds.New(), Text = text });
                await unit.CommitAsync();
            }
            var dispatcher = provider.GetRequiredService<OutboxDispatcher>();

            async Task Drain(int count)
            {
                for (var b = 0; b < count; b++)
                {
                    var result = await dispatcher.DispatchAsync();
                    if (result.Acquired != batch || result.Acknowledged != batch) ThrowHelper.ThrowInvalidOperationException($"Dispatch broke the workload: {result}.");
                }
            }

            await Drain(warmBatches);
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            await Drain(batches);
            var bytes = GC.GetTotalAllocatedBytes(precise: true) - before;
            Console.WriteLine(string.Create(Inv, $"                 {batches * batch / System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds:F0} messages/s (one dispatcher, sequential batches)"));
            return (bytes, batches, (long)batches * batch);
        }
        finally
        {
            if (publisher is IAsyncDisposable disposable) await disposable.DisposeAsync();
            if (connection is not null) await connection.DisposeAsync();
            if (rabbit is not null) await rabbit.DisposeAsync();
        }
    }

    private static async Task<(long Bytes, long Operations, long Messages)> Inbox(NpgsqlDataSource source, int iterations, int warmup)
    {
        await using var provider = Services(source, OutboxWriterMode.Array, false, null, 100);
        await using var scope = provider.CreateAsyncScope();
        var inbox = scope.ServiceProvider.GetRequiredService<IInboxRepository>();
        const int consumer = 15;

        async Task Deliver(int count)
        {
            for (var i = 0; i < count; i++)
            {
                await using var session = await inbox.BeginProcessingAsync(OutboxMessageIds.New(), consumer);
                if (session is null) ThrowHelper.ThrowInvalidOperationException("A new delivery was reported as a duplicate.");
                await session.CommitAsync();
            }
        }

        await Deliver(warmup);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        await Deliver(iterations);
        return (GC.GetTotalAllocatedBytes(precise: true) - before, iterations, iterations);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Princz.Outbox.sln"))) directory = directory.Parent;
        return directory?.FullName ?? ThrowDirectoryNotFound("Princz.Outbox.sln was not found above the binary.");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string ThrowDirectoryNotFound(string message)
    {
        DirectoryNotFoundException failure = new(message);
        throw failure;
    }
}
