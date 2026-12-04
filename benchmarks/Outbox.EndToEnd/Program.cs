using System.Diagnostics;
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
            Console.WriteLine(Settings.Help);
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
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(settings.RunTimeoutSeconds));

        await control.OpenAsync(limit.Token);
        await ExecuteAsync(control, $"CREATE DATABASE {databaseName}", limit.Token);
        try
        {
            await using var source = NpgsqlDataSource.Create(target.ConnectionString);
            await VerifySynchronousPostgresAsync(source, limit.Token);
            var schema = settings.OutboxLayout == "split" ? "outbox-split.sql" : "outbox.sql";
            var ddl = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, schema), limit.Token);
            await using (var setup = source.CreateCommand(ddl + """

                CREATE TABLE bench_producer (message_id uuid PRIMARY KEY, payload_length integer NOT NULL);
                CREATE TABLE bench_business (message_id uuid PRIMARY KEY, payload_length integer NOT NULL);
                """))
                await setup.ExecuteNonQueryAsync(limit.Token);

            var workload = new Workload(serializer, text, settings);
            try
            {
                await (settings.Broker switch
                {
                    "rabbitmq" or "rabbitmq-amqp10" => RunRabbitAsync(source, workload, settings, databaseName, limit.Token),
                    "jetstream" => RunJetStreamAsync(source, workload, settings, databaseName, limit.Token),
                    _ => RunKafkaAsync(source, workload, settings, databaseName, limit.Token)
                });
            }
            catch (Exception ex) when (settings.Output is not null)
            {
                await SaveIncompleteReportAsync(workload, settings, databaseName, ex);
                throw;
            }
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
        IOutboxPublisher publisher, Func<IServiceProvider, CancellationToken, Task> receive, CancellationToken ct)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddSimpleConsole();
        builder.Services.AddSingleton(workload.Serializer);
        builder.Services.AddSingleton(publisher);
        ConfigureInbox(builder.Services, source, settings);
        builder.Services.AddOutboxStorageLayout(settings.OutboxLayout == "split" ? OutboxStorageLayout.Split : OutboxStorageLayout.SingleTable);
        builder.Services.AddNpgsqlOutboxServices(source, writerMode: settings.OutboxWriter);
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
        var receiver = receive(host.Services, stop.Token);
        long startedAt;
        ProducerRun producerRun;
        try
        {
            var producer = host.Services.GetRequiredService<IOutboxUnitOfWorkProvider>();
            if (settings.ProbeProducerRollback)
                await ProbeProducerRollbackAsync(source, producer, workload.All[0].Message.Text, settings, stop.Token);

            if (settings.Warmup > 0)
            {
                await WaitOrThrowAsync(ProduceWarmupAsync(producer, workload, settings, stop.Token), receiver, stop);
                await CheckDatabaseAsync(source, workload.Warmup, settings, stop.Token);
            }

            startedAt = Stopwatch.GetTimestamp();
            var measured = ProduceMeasuredAsync(producer, workload, settings, startedAt, stop.Token);
            await WaitOrThrowAsync(measured, receiver, stop);
            producerRun = await measured;
            await CheckDatabaseAsync(source, workload.All.Where(static row => row.ProducerCommitAt != 0).ToArray(),
                settings, stop.Token);
            if (settings.ProbeInboxReplay)
                await ProbeInboxReplayAsync(source, host.Services, workload, stop.Token);
            if (settings.ProbeBrokerRedelivery)
                workload.VerifyBrokerReplay();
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

        await WriteReportAsync(workload, settings, resourceName, startedAt, producerRun, ct);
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

    private static async Task CheckDatabaseAsync(NpgsqlDataSource source, Observation[] rows, Settings settings, CancellationToken ct)
    {
        var ids = rows.Select(static row => row.Message.OutboxMessageId).ToArray();
        // Wait for the worker's own MarkProcessed save after the last broker delivery. Outside the measured path.
        var stateTable = settings.OutboxLayout == "split" ? "outbox.outbox_message_state" : "outbox.outbox_messages";
        await using var check = source.CreateCommand($"""
            SELECT (SELECT count(*) FROM bench_producer),
                   (SELECT count(*) FROM bench_business),
                   (SELECT count(*) FROM outbox.inbox_messages WHERE consumer_id = $2),
                   (SELECT count(*) FROM bench_business b
                    JOIN bench_producer p ON p.message_id = b.message_id AND p.payload_length = b.payload_length
                    JOIN outbox.inbox_messages i ON i.message_id = b.message_id AND i.consumer_id = $2
                    JOIN {stateTable} o ON o.id = b.message_id
                    WHERE b.message_id = ANY($1) AND o.processed_on_utc IS NOT NULL)
            """);
        check.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = ids });
        check.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = ConsumerId });
        while (true)
        {
            await using (var reader = await check.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct) || reader.GetInt64(0) != rows.Length
                    || reader.GetInt64(1) != rows.Length || reader.GetInt64(2) != rows.Length)
                    throw new InvalidOperationException("The producer, inbox and business row counts did not match the committed cohort.");
                if (reader.GetInt64(3) == rows.Length)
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
        public long ScheduledAt;
        public long OfferedAt;
        public long ProducerAdmittedAt;
        public long InsertStartedAt;
        public long ProducerCommitAt;
        public long BrokerReceivedAt;
        public long DecodeFinishedAt;
        public long FirstHandlerAt;
        public long BusinessCommitAt;
        public long AcknowledgedAt;
        public int HandlerAttempts;

        public void EnterHandler()
        {
            Interlocked.CompareExchange(ref FirstHandlerAt, Stopwatch.GetTimestamp(), 0);
            Interlocked.Increment(ref HandlerAttempts);
        }
    }

    private sealed class Workload
    {
        private readonly Dictionary<Guid, Observation> _expected;
        private readonly Settings _settings;
        private readonly Lock _ackLock = new();
        private int _warmupAcks;
        private int _measuredAcks;
        private int _measuredDeliveries;
        private int _expectedMeasuredAcks = -1;
        private Observation? _brokerReplayRow;
        private int _brokerReplayHandlerAttempts;
        private int _brokerReplayObserved;
        public IOutboxSerializer Serializer { get; }
        public string ContentType => Serializer.GetContentType(Serializer.Format);
        public int Bytes => _settings.Bytes;
        public Observation[] Warmup { get; }
        public Observation[] Measured { get; }
        public Observation[] All { get; }
        public int[] InboxGroupSizes { get; }
        public TaskCompletionSource WarmupDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource MeasuredDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DuplicateDeliveriesObservedThroughLastAck { get; private set; }

        public Workload(IOutboxSerializer serializer, string messageText, Settings settings)
        {
            _settings = settings;
            Serializer = serializer;
            InboxGroupSizes = new int[settings.InboxBatch + 1];
            All = [.. Enumerable.Range(0, settings.Warmup + settings.Messages).Select(index =>
                new Observation(new BenchmarkEvent(OutboxMessageIds.New(), messageText), index >= settings.Warmup))];
            Warmup = All[..settings.Warmup];
            Measured = All[settings.Warmup..];
            _expected = All.ToDictionary(static row => row.Message.OutboxMessageId);
        }

        public Observation Validate(Guid transportId, string? contentType, ReadOnlyMemory<byte> body)
        {
            var received = Stopwatch.GetTimestamp();
            if (!_expected.TryGetValue(transportId, out var row) || contentType != ContentType || body.Length != Bytes)
                throw new InvalidDataException($"Unexpected broker delivery {transportId} ({contentType}, {body.Length} bytes).");
            if (Serializer.DeserializeMemory(body, typeof(BenchmarkEvent), Serializer.Format, OutboxContentEncoding.None)
                is not BenchmarkEvent message || message != row.Message)
                throw new InvalidDataException($"Delivered payload does not match the event {transportId}.");
            if (row.Measured)
                Interlocked.Increment(ref _measuredDeliveries);
            if (Interlocked.CompareExchange(ref row.BrokerReceivedAt, received, 0) == 0)
                row.DecodeFinishedAt = Stopwatch.GetTimestamp();
            else if (ReferenceEquals(row, Volatile.Read(ref _brokerReplayRow)))
                Interlocked.Increment(ref _brokerReplayObserved);
            return row;
        }

        public bool TryRequestBrokerReplay(Observation row)
        {
            if (!_settings.ProbeBrokerRedelivery || !row.Measured
                || Interlocked.CompareExchange(ref _brokerReplayRow, row, null) is not null)
                return false;
            _brokerReplayHandlerAttempts = Volatile.Read(ref row.HandlerAttempts);
            return true;
        }

        public void VerifyBrokerReplay()
        {
            var row = Volatile.Read(ref _brokerReplayRow);
            if (row is null || _brokerReplayObserved == 0 || row.HandlerAttempts != _brokerReplayHandlerAttempts)
                throw new InvalidOperationException("The broker redelivery probe failed to replay a committed delivery without re-entering the handler.");
        }

        public Task HandleAsync(IServiceProvider services, IReadOnlyList<Observation> group, CancellationToken ct)
        {
            if (group[0].Measured)
                Interlocked.Increment(ref InboxGroupSizes[group.Count]);
            return _settings.Inbox == "npgsql"
                ? HandleGroupAsync(services.GetRequiredService<IInboxRepository>(), group, ct)
                : HandleScopedAsync(services, group, ct);
        }

        public Task ReplayAsync(IServiceProvider services, Observation row, CancellationToken ct) =>
            _settings.Inbox == "npgsql"
                ? HandleGroupAsync(services.GetRequiredService<IInboxRepository>(), [row], ct)
                : HandleScopedAsync(services, [row], ct);

        public async Task ProbeDuplicateGroupAsync(IServiceProvider services, Observation row, CancellationToken ct)
        {
            await using var scope = services.CreateAsyncScope();
            await ProcessBatchAsync(scope.ServiceProvider.GetRequiredService<IInboxRepository>(), [row, row], ct);
        }

        private async Task HandleScopedAsync(IServiceProvider services, IReadOnlyList<Observation> group, CancellationToken ct)
        {
            await using var scope = services.CreateAsyncScope();
            await HandleGroupAsync(scope.ServiceProvider.GetRequiredService<IInboxRepository>(), group, ct);
        }

        private Task HandleGroupAsync(IInboxRepository inbox, IReadOnlyList<Observation> group, CancellationToken ct) =>
            _settings.InboxBatch == 1 ? ProcessAsync(inbox, group[0], ct) : ProcessBatchAsync(inbox, group, ct);

        private async Task ProcessAsync(IInboxRepository inbox, Observation row, CancellationToken ct)
        {
            var handled = false;
            await InboxProcessor.ProcessAsync(inbox, row.Message.OutboxMessageId, ConsumerId,
                (observation, session, token) =>
                {
                    observation.EnterHandler();
                    handled = true;
                    return WriteInboxBusinessAsync(session, observation.Message, _settings.Inbox, token);
                }, row, NullLogger.Instance, ct);
            if (handled)
                Interlocked.CompareExchange(ref row.BusinessCommitAt, Stopwatch.GetTimestamp(), 0);
        }

        private async Task ProcessBatchAsync(IInboxRepository inbox, IReadOnlyList<Observation> group, CancellationToken ct)
        {
            IReadOnlySet<Guid>? handled = null;
            await InboxProcessor.ProcessBatchAsync(inbox, [.. group.Select(static row => row.Message.OutboxMessageId)], ConsumerId,
                async (rows, session, token) =>
                {
                    handled = session.NewMessageIds;
                    var remaining = handled.Count < rows.Count ? new HashSet<Guid>(handled) : null;
                    foreach (var row in rows)
                    {
                        var id = row.Message.OutboxMessageId;
                        if (remaining is null ? !handled.Contains(id) : !remaining.Remove(id))
                            continue;
                        row.EnterHandler();
                        await WriteInboxBusinessAsync(session, row.Message, _settings.Inbox, token);
                    }
                }, group, ct);
            if (handled is null)
                return;

            var committed = Stopwatch.GetTimestamp();
            foreach (var row in group)
            {
                if (handled.Contains(row.Message.OutboxMessageId))
                    Interlocked.CompareExchange(ref row.BusinessCommitAt, committed, 0);
            }
        }

        public void ExpectMeasuredAcks(int admitted)
        {
            lock (_ackLock)
            {
                _expectedMeasuredAcks = admitted;
                FinishMeasuredIfReady();
            }
        }

        public void Acknowledged(Observation row)
        {
            lock (_ackLock)
            {
                if (row.AcknowledgedAt != 0)
                    return;
                row.AcknowledgedAt = Stopwatch.GetTimestamp();
                if (row.Measured)
                {
                    _measuredAcks++;
                    FinishMeasuredIfReady();
                }
                else if (++_warmupAcks == Warmup.Length)
                    WarmupDone.TrySetResult();
            }
        }

        private void FinishMeasuredIfReady()
        {
            if (_measuredAcks != _expectedMeasuredAcks)
                return;
            DuplicateDeliveriesObservedThroughLastAck = Volatile.Read(ref _measuredDeliveries) - _measuredAcks;
            MeasuredDone.TrySetResult();
        }
    }
}

// Public so MessagePack's contractless resolver can use the same event shape as JSON.
public sealed record BenchmarkEvent(Guid OutboxMessageId, string Text) : IOutboxEvent;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(BenchmarkEvent))]
internal partial class BenchmarkJsonContext : JsonSerializerContext;
