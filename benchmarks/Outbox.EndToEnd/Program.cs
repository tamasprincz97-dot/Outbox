using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Serialization.MessagePack;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    private const int ConsumerId = 1;

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--help"])
        {
            Console.WriteLine("Outbox.EndToEnd [--broker rabbitmq|kafka] [--codec json|messagepack] [--bytes 512..16384] "
                + "[--messages 1000] [--warmup 100] [--producer-batch 100] [--publish-parallelism 16] [--consumers 1] "
                + "[--inbox-batch 1] [--prefetch n] [--concurrent-batches 1] [--batch-size 100] [--batch-publish 0|1] "
                + "[--claim-with-save 0|1] [--producers 1] [--channels 4] [--separate-connection 0|1] [--output path]");
            return 0;
        }

        var settings = Settings.Parse(args);
        IOutboxSerializer serializer = settings.Codec == "json"
            ? SystemTextJsonOutboxSerializer.CreateSourceGenerated(new JsonSerializerOptions(JsonSerializerDefaults.Web),
                BenchmarkJsonContext.Default)
            : MessagePackOutboxSerializer.CreateRabbitMqDefault();

        // The size target is the complete, encoded event. A fixed seed keeps the payload reproducible.
        var text = MakeText(serializer, settings.Bytes);
        var databaseName = "outbox_e2e_" + Guid.NewGuid().ToString("N");
        var target = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION")
            ?? "Host=127.0.0.1;Port=55432;Username=postgres;Password=outbox_compare");
        var admin = new NpgsqlConnectionStringBuilder(target.ConnectionString) { Database = "postgres", Pooling = false };
        target.Database = databaseName;
        await using var control = new NpgsqlConnection(admin.ConnectionString);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        await control.OpenAsync(limit.Token);
        await ExecuteAsync(control, $"CREATE DATABASE {databaseName}", limit.Token);
        try
        {
            await using var source = NpgsqlDataSource.Create(target.ConnectionString);
            await VerifySynchronousPostgresAsync(source, limit.Token);
            var ddl = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "outbox.sql"), limit.Token);
            await using (var setup = source.CreateCommand(ddl + "\n"
                + "CREATE TABLE bench_business (message_id uuid PRIMARY KEY, payload_length integer NOT NULL);"))
                await setup.ExecuteNonQueryAsync(limit.Token);

            var workload = new Workload(serializer, settings.Bytes, text, settings.Warmup, settings.Messages,
                settings.InboxBatch);
            if (settings.Broker == "rabbitmq")
                await RunRabbitAsync(source, workload, settings, databaseName, limit.Token);
            else
                await RunKafkaAsync(source, workload, settings, databaseName, limit.Token);
        }
        finally
        {
            // The name is generated here and never taken from the connection string.
            await ExecuteAsync(control, $"DROP DATABASE {databaseName} WITH (FORCE)", CancellationToken.None);
        }

        return 0;
    }

    private static async Task VerifySynchronousPostgresAsync(NpgsqlDataSource source, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT current_setting('fsync'), current_setting('synchronous_commit')");
        await using var result = await command.ExecuteReaderAsync(ct);
        if (!await result.ReadAsync(ct) || result.GetString(0) != "on" || result.GetString(1) != "on")
            throw new InvalidOperationException("The end-to-end benchmark requires PostgreSQL fsync=on and synchronous_commit=on.");
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static string MakeText(IOutboxSerializer serializer, int targetBytes)
    {
        var entropy = new byte[targetBytes];
        new Random(0xBEEF).NextBytes(entropy);
        var text = Convert.ToBase64String(entropy).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var length = targetBytes;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var candidate = text[..length];
            var encoded = serializer.Serialize(new BenchmarkEvent(OutboxMessageIds.New(), candidate)).Content.Length;
            if (encoded == targetBytes)
                return candidate;
            length += targetBytes - encoded;
        }

        throw new InvalidOperationException($"Could not create an encoded event of exactly {targetBytes} bytes.");
    }

    private static async Task MeasureAsync(NpgsqlDataSource source, Workload workload, Settings settings, string resourceName,
        IOutboxPublisher publisher, Func<IInboxRepository, CancellationToken, Task> receive, CancellationToken ct)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddSimpleConsole();
        builder.Services.AddSingleton(workload.Serializer);
        builder.Services.AddSingleton(publisher);
        builder.Services.AddNpgsqlInboxServices(source);
        builder.Services.AddNpgsqlOutboxServices(source);
        builder.Services.AddOutboxProcessorBackgroundService();
        builder.Services.Configure<OutboxOptions>(options =>
        {
            options.PublishParallelism = settings.PublishParallelism;
            options.ConcurrentBatches = settings.ConcurrentBatches;
            options.BatchSize = settings.BatchSize;
            options.BatchPublish = settings.BatchPublish;
            options.ClaimWithSave = settings.ClaimWithSave;
        });
        MessageTypeHelper.Add(1, typeof(BenchmarkEvent));

        using var host = builder.Build();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await host.StartAsync(stop.Token);
        var receiver = receive(host.Services.GetRequiredService<IInboxRepository>(), stop.Token);
        long startedAt, lastBusinessCommit, lastAck, lastProducerCommit;
        try
        {
            var producer = host.Services.GetRequiredService<IOutboxUnitOfWorkProvider>();
            if (settings.Warmup > 0)
            {
                await WaitOrThrowAsync(ProduceAndDrainAsync(producer, workload.Warmup, workload.WarmupDone.Task,
                    settings.ProducerBatch, settings.Producers, stop.Token), receiver, stop);
                await CheckDatabaseAsync(source, workload.Warmup, settings.Warmup, stop.Token);
            }

            startedAt = Stopwatch.GetTimestamp();
            await WaitOrThrowAsync(ProduceAndDrainAsync(producer, workload.Measured, workload.MeasuredDone.Task,
                settings.ProducerBatch, settings.Producers, stop.Token), receiver, stop);
            lastBusinessCommit = workload.Measured.Max(static row => row.BusinessCommitAt);
            lastAck = workload.Measured.Max(static row => row.AcknowledgedAt);
            lastProducerCommit = workload.Measured.Max(static row => row.ProducerCommitAt);

            await CheckDatabaseAsync(source, workload.All, workload.All.Length, stop.Token);
        }
        finally
        {
            await stop.CancelAsync();
            try { await receiver; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await host.StopAsync(shutdown.Token);
            }
        }

        var results = workload.Measured.Select(static row => new
        {
            messageId = row.Message.OutboxMessageId,
            insertToBusinessCommitMs = Elapsed(row.InsertStartedAt, row.BusinessCommitAt),
            producerTransactionMs = Elapsed(row.InsertStartedAt, row.ProducerCommitAt),
            insertToAckMs = Elapsed(row.InsertStartedAt, row.AcknowledgedAt)
        }).ToArray();
        var latency = results.Select(static row => row.insertToBusinessCommitMs).Order().ToArray();
        var report = new
        {
            resourceName,
            broker = settings.Broker,
            codec = settings.Codec,
            encodedBodyBytes = settings.Bytes,
            payloadProfile = "deterministic base64url text with a distinct ULID per message",
            messages = settings.Messages,
            warmup = settings.Warmup,
            producerBatch = settings.ProducerBatch,
            publishParallelism = settings.PublishParallelism,
            consumers = settings.Consumers,
            inboxBatch = settings.InboxBatch,
            prefetch = settings.Prefetch,
            concurrentBatches = settings.ConcurrentBatches,
            batchSize = settings.BatchSize,
            batchPublish = settings.BatchPublish,
            claimWithSave = settings.ClaimWithSave,
            producers = settings.Producers,
            channels = settings.Channels,
            separateConnection = settings.SeparateConnection,
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            serverGc = GCSettings.IsServerGC,
            postgresFsync = "on",
            postgresSynchronousCommit = "on",
            businessCommitted = results.Length,
            producerMessagesPerSecond = settings.Messages / Stopwatch.GetElapsedTime(startedAt, lastProducerCommit).TotalSeconds,
            businessCommittedMessagesPerSecond = settings.Messages / Stopwatch.GetElapsedTime(startedAt, lastBusinessCommit).TotalSeconds,
            ackBoundary = settings.Broker == "rabbitmq" ? "consumer ack submission" : "offset commit reply",
            acknowledgedMessagesPerSecond = settings.Messages / Stopwatch.GetElapsedTime(startedAt, lastAck).TotalSeconds,
            insertToBusinessCommitMs = new { p50 = Percentile(latency, .50), p95 = Percentile(latency, .95), p99 = Percentile(latency, .99) },
            duplicateDeliveriesObservedThroughLastAck = workload.DuplicateDeliveriesObservedThroughLastAck
        };
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        if (settings.Output is { } path)
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { report, results }), ct);
    }

    private static async Task WaitOrThrowAsync(Task producer, Task receiver, CancellationTokenSource stop)
    {
        if (await Task.WhenAny(producer, receiver) == producer)
        {
            await producer;
            return;
        }

        await stop.CancelAsync();
        try { await producer; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        await receiver;
        throw new InvalidOperationException("The consumer stopped before receiving the expected messages.");
    }

    private static async Task ProduceAndDrainAsync(IOutboxUnitOfWorkProvider provider, Observation[] rows,
        Task drained, int batchSize, int producers, CancellationToken ct)
    {
        // Closed loop: each of the producers commits its next unit of work as soon as the previous one returns.
        await Parallel.ForEachAsync(rows.Chunk(batchSize),
            new ParallelOptions { MaxDegreeOfParallelism = producers, CancellationToken = ct }, async (group, token) =>
            {
                var started = Stopwatch.GetTimestamp();
                await using var unit = await provider.CreateUnitOfWorkAsync(token);
                foreach (var row in group)
                {
                    row.InsertStartedAt = started;
                    unit.AddOutboxMessage(row.Message);
                }

                await unit.CommitAsync(token);
                var committed = Stopwatch.GetTimestamp();
                foreach (var row in group)
                    row.ProducerCommitAt = committed;
            });

        await drained.WaitAsync(ct);
    }

    private static async Task CheckDatabaseAsync(NpgsqlDataSource source, Observation[] rows, int expected, CancellationToken ct)
    {
        var ids = rows.Select(static row => row.Message.OutboxMessageId).ToArray();
        // Wait for the worker's own MarkProcessed save after the last broker delivery. Outside the measured path.
        await using var check = source.CreateCommand("""
            SELECT (SELECT count(*) FROM bench_business),
                   (SELECT count(*) FROM outbox.inbox_messages WHERE consumer_id = $2),
                   (SELECT count(*) FROM bench_business b
                    JOIN outbox.inbox_messages i ON i.message_id = b.message_id AND i.consumer_id = $2
                    JOIN outbox.outbox_messages o ON o.id = b.message_id
                    WHERE b.message_id = ANY($1) AND o.processed_on_utc IS NOT NULL)
            """);
        check.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = ids });
        check.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = ConsumerId });
        while (true)
        {
            await using (var reader = await check.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct) || reader.GetInt64(0) != expected || reader.GetInt64(1) != expected)
                    throw new InvalidOperationException("The durable inbox and business row counts did not match the benchmark input.");
                if (reader.GetInt64(2) == expected)
                    return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
        }
    }

    private static double Elapsed(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;

    private static double Percentile(double[] sorted, double p) => sorted[(int)Math.Ceiling(sorted.Length * p) - 1];

    private sealed class Observation(BenchmarkEvent message, bool measured)
    {
        public BenchmarkEvent Message { get; } = message;
        public bool Measured { get; } = measured;
        public long InsertStartedAt;
        public long ProducerCommitAt;
        public long BusinessCommitAt;
        public long AcknowledgedAt;
    }

    private sealed class Workload
    {
        private readonly Dictionary<Guid, Observation> _expected;
        private readonly int _inboxBatch;
        private readonly Lock _ackLock = new();
        private int _warmupAcks;
        private int _measuredAcks;
        private int _measuredDeliveries;
        public IOutboxSerializer Serializer { get; }
        public string ContentType => Serializer.GetContentType(Serializer.Format);
        public int Bytes { get; }
        public Observation[] Warmup { get; }
        public Observation[] Measured { get; }
        public Observation[] All { get; }
        public TaskCompletionSource WarmupDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource MeasuredDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DuplicateDeliveriesObservedThroughLastAck { get; private set; }

        public Workload(IOutboxSerializer serializer, int bytes, string text, int warmup, int measured, int inboxBatch)
        {
            _inboxBatch = inboxBatch;
            Serializer = serializer;
            Bytes = bytes;
            All = [.. Enumerable.Range(0, warmup + measured)
                .Select(index => new Observation(new BenchmarkEvent(OutboxMessageIds.New(), text), index >= warmup))];
            Warmup = All[..warmup];
            Measured = All[warmup..];
            _expected = All.ToDictionary(static row => row.Message.OutboxMessageId);
        }

        /// <summary>Decodes and checks one delivery. Not timed apart: it runs on the receiving thread.</summary>
        public Observation Validate(Guid transportId, string? contentType, ReadOnlyMemory<byte> body)
        {
            if (!_expected.TryGetValue(transportId, out var row) || contentType != ContentType || body.Length != Bytes)
                throw new InvalidDataException($"Unexpected broker delivery {transportId} ({contentType}, {body.Length} bytes).");
            if (Serializer.DeserializeMemory(body, typeof(BenchmarkEvent), Serializer.Format, OutboxContentEncoding.None)
                is not BenchmarkEvent message || message != row.Message)
                throw new InvalidDataException($"Delivered payload does not match the event {transportId}.");
            return row;
        }

        /// <summary>One inbox transaction for the group: the library path for --inbox-batch 1, the batch prototype above it.</summary>
        public Task HandleAsync(IInboxRepository inbox, IReadOnlyList<Observation> group, CancellationToken ct) =>
            _inboxBatch == 1 ? ProcessAsync(inbox, group[0], ct) : ProcessBatchAsync(inbox, group, ct);

        private static NpgsqlCommand BusinessInsert(NpgsqlTransaction transaction, BenchmarkEvent message)
        {
            var insert = new NpgsqlCommand(
                "INSERT INTO bench_business (message_id, payload_length) VALUES ($1, $2)", transaction.Connection, transaction);
            insert.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = message.OutboxMessageId });
            insert.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = message.Text.Length });
            return insert;
        }

        private async Task ProcessAsync(IInboxRepository inbox, Observation row, CancellationToken ct)
        {
            // This business insert enlists on the inbox transaction. Its durability is checked separately.
            await InboxProcessor.ProcessAsync(inbox, row.Message.OutboxMessageId, ConsumerId,
                static async (eventMessage, session, token) =>
                {
                    await using var insert = BusinessInsert((NpgsqlTransaction)session.Transaction, eventMessage);
                    await insert.ExecuteNonQueryAsync(token);
                }, row.Message, NullLogger.Instance, ct);
            if (row.BusinessCommitAt == 0)
                row.BusinessCommitAt = Stopwatch.GetTimestamp();
        }

        // The batch inbox: one statement claims every marker of the group, the business code runs once per new message
        // (one round trip each), and one commit covers the group.
        private async Task ProcessBatchAsync(IInboxRepository inbox, IReadOnlyList<Observation> group, CancellationToken ct)
        {
            await InboxProcessor.ProcessBatchAsync(inbox, [.. group.Select(static row => row.Message.OutboxMessageId)], ConsumerId,
                static async (rows, session, token) =>
                {
                    foreach (var row in rows)
                    {
                        if (!session.NewMessageIds.Contains(row.Message.OutboxMessageId))
                            continue;
                        await using var insert = BusinessInsert((NpgsqlTransaction)session.Transaction, row.Message);
                        await insert.ExecuteNonQueryAsync(token);
                    }
                }, group, ct);
            var committed = Stopwatch.GetTimestamp();
            foreach (var row in group)
            {
                if (row.BusinessCommitAt == 0)
                    row.BusinessCommitAt = committed;
            }
        }

        public void Acknowledged(Observation row)
        {
            using var held = _ackLock.EnterScope();
            if (row.Measured)
                _measuredDeliveries++;
            if (row.AcknowledgedAt != 0)
                return;

            row.AcknowledgedAt = Stopwatch.GetTimestamp();
            if (row.Measured)
            {
                if (++_measuredAcks == Measured.Length)
                {
                    DuplicateDeliveriesObservedThroughLastAck = _measuredDeliveries - _measuredAcks;
                    MeasuredDone.TrySetResult();
                }
            }
            else if (++_warmupAcks == Warmup.Length)
            {
                WarmupDone.TrySetResult();
            }
        }
    }

    private sealed record Settings(string Broker, string Codec, int Bytes, int Messages, int Warmup, int ProducerBatch,
        int PublishParallelism, int Consumers, int InboxBatch, int Prefetch, int ConcurrentBatches, int BatchSize,
        bool BatchPublish, bool ClaimWithSave, int Producers, int Channels, bool SeparateConnection, string? Output)
    {
        public static Settings Parse(string[] args)
        {
            var names = new HashSet<string>(StringComparer.Ordinal)
                {
                    "--broker", "--codec", "--bytes", "--messages", "--warmup", "--producer-batch", "--publish-parallelism",
                    "--consumers", "--inbox-batch", "--prefetch", "--concurrent-batches", "--batch-size", "--batch-publish",
                    "--claim-with-save", "--producers", "--channels", "--separate-connection", "--output"
                };
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i += 2)
            {
                if (i + 1 == args.Length || !names.Contains(args[i]) || !values.TryAdd(args[i], args[i + 1]))
                    throw new ArgumentException($"Missing, unknown or repeated option near {args[i]}. Use --help.");
            }

            int Number(string name, int fallback, int minimum, int maximum)
            {
                if (!values.TryGetValue(name, out var raw))
                    return fallback;
                if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < minimum || value > maximum)
                    throw new ArgumentException($"{name} must be a whole number from {minimum} to {maximum}.");
                return value;
            }

            var broker = values.GetValueOrDefault("--broker", "rabbitmq");
            var codec = values.GetValueOrDefault("--codec", broker == "kafka" ? "messagepack" : "json");
            if (broker is not ("rabbitmq" or "kafka") || codec is not ("json" or "messagepack"))
                throw new ArgumentException("Choose rabbitmq or kafka and json or messagepack. Use --help.");

            var consumers = Number("--consumers", 1, 1, 256);
            var inboxBatch = Number("--inbox-batch", 1, 1, 1000);
            return new Settings(broker, codec, Number("--bytes", broker == "kafka" ? 4096 : 8192, 512, 16_384),
                Number("--messages", 1000, 1, 1_000_000), Number("--warmup", 100, 0, 10_000),
                Number("--producer-batch", 100, 1, 1000), Number("--publish-parallelism", 16, 1, 256),
                consumers, inboxBatch, Number("--prefetch", Math.Max(100, 2 * consumers * inboxBatch), 1, 65_535),
                Number("--concurrent-batches", 1, 1, 64), Number("--batch-size", 100, 1, 10_000),
                Number("--batch-publish", 0, 0, 1) == 1, Number("--claim-with-save", 0, 0, 1) == 1,
                Number("--producers", 1, 1, 256), Number("--channels", 4, 1, 64), Number("--separate-connection", 0, 0, 1) == 1,
                values.GetValueOrDefault("--output"));
        }
    }
}

// Public so MessagePack's contractless resolver can use the same event shape as JSON.
public sealed record BenchmarkEvent(Guid OutboxMessageId, string Text) : IOutboxEvent;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(BenchmarkEvent))]
internal partial class BenchmarkJsonContext : JsonSerializerContext;
