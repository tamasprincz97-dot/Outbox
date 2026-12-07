using CommunityToolkit.Diagnostics;
using System.Diagnostics;
using System.Text.Json;
using EricksonLopez.Outbox;
using EricksonLopez.Outbox.Hosting;
using EricksonLopez.Outbox.Idempotency;
using EricksonLopez.Outbox.Persistence;
using EricksonLopez.Outbox.Serialization;
using EricksonLopez.Outbox.Storage.PostgreSql;
using MassTransit;
using MassTransit.Context;
using MassTransit.EntityFrameworkCoreIntegration;
using MassTransit.Middleware;
using MassTransit.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using SlimMessageBus.Host;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Serialization;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.MassTransit;
using EricksonMessage = EricksonLopez.Outbox.OutboxMessage;
using MassTransitOutboxMessage = MassTransit.EntityFrameworkCoreIntegration.OutboxMessage;

namespace Outbox.Comparisons;

/// <summary>Collects the samples of one lane in the shape compare_results.py reads. environment.json marks the lane finished.</summary>
internal sealed class LaneRecorder(string directory, string boundary)
{
    private readonly List<object> _rows = [];

    internal void Add(string library, int payloadBytes, int batchSize, int sample, double[] times, double allocated)
    {
        Array.Sort(times);
        var row = new { Library = library, Boundary = boundary, PayloadBytes = payloadBytes, BatchSize = batchSize, SampleNumber = sample, Iterations = times.Length, MessagesPerSecond = times.Length * batchSize / (times.Sum() / 1000), MeanMilliseconds = times.Average(), P95Milliseconds = times[(int)Math.Ceiling(times.Length * .95) - 1], AllocatedBytesPerOperation = allocated / times.Length };
        _rows.Add(row);
        Console.WriteLine($"{Path.GetFileName(directory),-16} {library,-30} payload={payloadBytes,4} batch={batchSize,3} sample={sample} {row.MessagesPerSecond,10:N0} msg/s {row.MeanMilliseconds,9:N3} ms/op {row.AllocatedBytesPerOperation,12:N0} B/op");
    }

    internal async Task Finish(object environment)
    {
        Directory.CreateDirectory(directory);
        var options = new JsonSerializerOptions { WriteIndented = true };
        await File.WriteAllTextAsync(Path.Combine(directory, "samples.json"), JsonSerializer.Serialize(_rows, options));
        await File.WriteAllTextAsync(Path.Combine(directory, "environment.json"), JsonSerializer.Serialize(environment, options));
    }
}

/// <summary>Reading pending rows and completing them, each timed on its own. Saving the rows happens outside the clock.</summary>
internal static class StorageComparison
{
    internal static async Task Run(int samples, int iterations, string root)
    {
        // Read first, so a bad value fails before any database work.
        var payloads = ReadPayloads(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_STORAGE_PAYLOADS"));
        await using var db = NpgsqlDataSource.Create(Program.ConnectionString);
        await using var asyncDb = Program.CreateAsyncCommitSource();
        await Program.AssertCommitModes(db, asyncDb);
        // Decision O-2: Princz stores on the documented dispatch source, the Wolverine rows on their default, Princz-plainsource the control.
        await using var dispatchDb = await Program.CreateDispatchSource(asyncCommit: false);
        await using var asyncDispatchDb = await Program.CreateDispatchSource(asyncCommit: true);
        await using var readBufferDb = await Program.CreateDispatchSource(asyncCommit: false, readBufferSize: 65536);
        LaneRecorder read = new(Path.Combine(root, "read"), "stored-rows-read"), complete = new(Path.Combine(root, "complete"), "read-rows-completed");
        // Rows without "delete" in their name measure MarkProcessed, the library default since 0.1.1: pinned, so their cells and
        // base-against-head comparisons keep that meaning if the default moves. "Princz" is the default row.
        Adapter[] adapters = Program.FilterAdapters([new PrinczAdapter(db, customStore: new NpgsqlPooledOutboxStore(dispatchDb) { Completion = OutboxCompletion.MarkProcessed }), new PrinczAdapter(db, name: "Princz-plainsource"),
            new PrinczAdapter(db, customStore: new NpgsqlPooledOutboxStore(asyncDispatchDb) { Completion = OutboxCompletion.MarkProcessed }, name: "Princz-asynccommit"),
            new PrinczAdapter(db, customStore: new NpgsqlPooledOutboxStore(dispatchDb) { Completion = OutboxCompletion.DeleteMessage }, name: "Princz-delete"),
            new PrinczAdapter(db, customStore: new NpgsqlPooledOutboxStore(dispatchDb) { Layout = OutboxStorageLayout.Split, Completion = OutboxCompletion.MarkProcessed }, name: "Princz-split", layout: OutboxStorageLayout.Split),
            new PrinczAdapter(db, customStore: new NpgsqlPooledOutboxStore(dispatchDb) { Completion = OutboxCompletion.DeleteInline }, name: "Princz-deleteinline"),
            new PrinczAdapter(db, customStore: new NpgsqlPooledOutboxStore(readBufferDb) { Completion = OutboxCompletion.MarkProcessed }, name: "Princz-readbuffer"),
            new EricksonAdapter(db), new SlimAdapter(db), new WolverineAdapter(db, true), new WolverineAdapter(db, true, "Wolverine-asynccommit", asyncDb), new MassTransitAdapter(db)]);
        static string Library(Adapter adapter) => adapter is MassTransitAdapter ? "MassTransit-replica" : adapter.Name;
        // Every row stays initialized, so each sample can run the rows in a new order: no row always runs first, while the
        // Npgsql and serializer code the rows share is still tiering up. A fixed seed keeps the orders the same between runs.
        var order = new Random(20261114);
        try
        {
            foreach (var adapter in adapters) await adapter.Initialize();
            foreach (var payloadBytes in payloads)
                foreach (var batchSize in new[] { 1, 100 })
                {
                    foreach (var adapter in adapters)
                    {
                        await adapter.Reset();
                        for (var warm = 0; warm < 20; warm++) await Cycle(adapter, payloadBytes, batchSize);
                    }
                    for (var sample = 0; sample < samples; sample++)
                    {
                        var shuffled = adapters.ToArray(); order.Shuffle(shuffled);
                        foreach (var adapter in shuffled)
                        {
                            await adapter.Reset();
                            var readTimes = new double[iterations]; var completeTimes = new double[iterations]; long readAllocated = 0, completeAllocated = 0;
                            for (var i = 0; i < iterations; i++)
                            {
                                var (rt, ra, ct, ca) = await Cycle(adapter, payloadBytes, batchSize);
                                readTimes[i] = rt; readAllocated += ra; completeTimes[i] = ct; completeAllocated += ca;
                                await adapter.VerifyDispatched(batchSize);
                            }
                            read.Add(Library(adapter), payloadBytes, batchSize, sample, readTimes, readAllocated);
                            complete.Add(Library(adapter), payloadBytes, batchSize, sample, completeTimes, completeAllocated);
                        }
                    }
                }
        }
        finally { foreach (var adapter in adapters) await adapter.DisposeAsync(); }
        const string Limitations = "All rows stay initialized, and each sample runs them in an order shuffled with a fixed seed, after 20 warm-up cycles per row and cell. Princz, Princz-asynccommit, Princz-delete, Princz-deleteinline, Princz-split and Princz-readbuffer read and complete through a store on the dispatch data source README.md documents (UseOutboxDispatchSettings: No Reset On Close, a warm pool of its own; one source per commit mode, shared by these rows); their saving, outside the clock, stays on the shared source. Princz-plainsource is the control: the same store on the shared plain source, as before. Princz-readbuffer adds Read Buffer Size=65536 to that dispatch source, so an 8 KB payload fits one buffer. The Wolverine rows keep their default data source. Claims differ: Princz's read opens a transaction and locks the rows with FOR UPDATE SKIP LOCKED, committing nothing until its complete (which saves and commits), Erickson and Slim lease rows, Wolverine's LoadOutgoingAsync is an unclaimed read that also decodes envelopes, and Slim parses headers while reading. Slim runs LockAndSelect, not the LockTableAndSelect its default MaintainSequence selects. Completion differs: Princz and Slim update (every Princz row without delete in its name pins OutboxCompletion.MarkProcessed, the library default since 0.1.1), Erickson (DeleteOnDispatch default), Wolverine and MassTransit delete. Princz-delete is the same store with the opt-in OutboxCompletion.DeleteMessage, so it is the row that does what the deleting libraries do, and it keeps no processed history. Princz-deleteinline deletes rows up to 2,000 stored payload bytes and marks larger rows. Princz-split is OutboxStorageLayout.Split: the payload is written once to outbox_message_records and the update touches only the narrow outbox_message_state row; its saving, outside the clock, writes two rows per message. MassTransit-replica replays its delivery service's statements through public entities in one RepeatableRead transaction, without its compiled queries or scope and retry wrappers, because it has no public single poll. At batch 100, its default limit, the real service takes three further transactions to finish that this row omits, so see the endtoend lane for its full cost. Princz-asynccommit and Wolverine-asynccommit run their store on a source with synchronous_commit=off and keep saving on the durable source. Neither read commits, so only the complete lane can gain. A PostgreSQL crash can forget those writes: see --crash in README.md.";
        await read.Finish(new { completedAtUtc = DateTimeOffset.UtcNow, samples, iterations, payloads, limitations = Limitations });
        await complete.Finish(new { completedAtUtc = DateTimeOffset.UtcNow, samples, iterations, payloads, limitations = Limitations });
    }

    // OUTBOX_COMPARISON_STORAGE_PAYLOADS sets the read and complete lanes' payload sizes in bytes, comma-separated (1 to
    // 4,194,304 each); unset, 512 and 8192, the cells Outbox.Gates judges. Validated as the publishers lane's OUTBOX_COMPARISON_PAYLOADS.
    private static int[] ReadPayloads(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting)) return [512, 8192];
        var sizes = setting.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(value => int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size) ? size : 0)
            .ToArray();
        if (sizes.Length == 0 || sizes.Any(size => size is < 1 or > 4_194_304))
            throw new ArgumentException($"OUTBOX_COMPARISON_STORAGE_PAYLOADS={setting}: each size is a whole number of bytes from 1 to 4194304");
        return sizes;
    }

    private static async Task<(double, long, double, long)> Cycle(Adapter adapter, int payloadBytes, int batchSize)
    {
        await adapter.Write(Program.CreateMessages(batchSize, payloadBytes), true);
        var before = GC.GetTotalAllocatedBytes(true); var start = Stopwatch.GetTimestamp();
        var batch = await adapter.ReadBatch(batchSize, CancellationToken.None);
        var readTime = Stopwatch.GetElapsedTime(start).TotalMilliseconds; var readAllocated = GC.GetTotalAllocatedBytes(true) - before;
        before = GC.GetTotalAllocatedBytes(true); start = Stopwatch.GetTimestamp();
        await adapter.CompleteBatch(batch, CancellationToken.None);
        return (readTime, readAllocated, Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetTotalAllocatedBytes(true) - before);
    }
}

/// <summary>Each library's own work per message between reading and publishing, with no database or broker in the clock.</summary>
internal static class ProcessComparison
{
    private const int BatchSize = 100;

    internal static async Task Run(int samples, int iterations, string output)
    {
        await using var db = NpgsqlDataSource.Create(Program.ConnectionString);
        var recorder = new LaneRecorder(output, "stored-message-to-publish-call");
        var serialization = await CaptureMassTransitSerialization();
        var massTransit = new MassTransitAdapter(db);
        await massTransit.Initialize();
        foreach (var payloadBytes in new[] { 512, 8192 })
        {
            var messages = Program.CreateMessages(BatchSize, payloadBytes);
            var bodies = messages.Select(m => JsonSerializer.SerializeToUtf8Bytes(m, Program.Json)).ToArray();
            await massTransit.Reset(); await massTransit.Write(messages, true);
            var replica = (MassTransitAdapter.ReplicaRead)await massTransit.ReadBatch(BatchSize, CancellationToken.None);
            await massTransit.CompleteBatch(replica, CancellationToken.None);
            (string Library, Func<Task> Process)[] cases =
            [
                ("Princz", Princz(bodies)),
                ("EricksonLopez-manual-dispatcher", Erickson(bodies)),
                ("SlimMessageBus-replica", Slim(bodies)),
                ("Wolverine-envelope", Wolverine(bodies)),
                ("MassTransit-send-pipe", MassTransitPipe(replica.Messages, serialization)),
            ];
            foreach (var (library, process) in cases)
            {
                for (var warm = 0; warm < 2000; warm++) await process();
                for (var sample = 0; sample < samples; sample++)
                {
                    // Tens of microseconds per batch, so more repetitions than the lanes with I/O.
                    var times = new double[iterations * 25];
                    var before = GC.GetTotalAllocatedBytes(true);
                    for (var i = 0; i < times.Length; i++) { var start = Stopwatch.GetTimestamp(); await process(); times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds; }
                    recorder.Add(library, payloadBytes, BatchSize, sample, times, GC.GetTotalAllocatedBytes(true) - before);
                }
            }
        }
        await massTransit.DisposeAsync();
        await recorder.Finish(new
        {
            completedAtUtc = DateTimeOffset.UtcNow, samples, iterations,
            limitations = "The work differs by design. Princz: the real OutboxDispatcher at its default parallelism with a memory store and a no-op publisher, which includes batch copying, its in-flight publish window and outcome bookkeeping; a direct publish does not deserialize. Erickson: the public ManualOutboxDispatcher with a memory repository and a no-op publisher, not its internal hosted dispatcher. Slim: a replica of its internal send loop through public types (type resolve, payload deserialize, envelope), without grouping or batching. Wolverine: EnvelopeSerializer.Deserialize and IsExpired, which its LoadOutgoingAsync also pays in the read lane, and no payload deserialize. MassTransit: header and body deserialize plus OutboxMessageSendPipe, without the endpoint send pipeline."
        });
    }

    private static Func<Task> Princz(byte[][] bodies)
    {
        var stored = bodies.Select(b => new OutboxStoredMessage(Guid.NewGuid(), 1, b, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)).ToArray();
        var dispatcher = new OutboxDispatcher(new MemoryStore(stored), new NoopPublisher(), Options.Create(new Princz.Outbox.OutboxOptions { BatchSize = BatchSize }), NullLogger<OutboxDispatcher>.Instance);
        return async () => Program.Assert((await dispatcher.DispatchAsync()).Acknowledged == BatchSize, "Princz: published count");
    }

    private static Func<Task> Erickson(byte[][] bodies)
    {
        var rows = bodies.Select(b => new EricksonMessage(Guid.NewGuid(), "comparison.message", b, null, null, "{}"u8.ToArray(), DateTimeOffset.UtcNow, null, null, OutboxMessageStatus.Pending, 0, null)).ToArray();
        var repository = new MemoryOutboxRepository(rows);
        var dispatcher = new ManualOutboxDispatcher(new EmptyServiceProvider(), new NoopBrokerPublisher(), new InMemoryMessageTypeResolver([("comparison.message", typeof(ComparisonMessage))]));
        return async () => Program.Assert(await dispatcher.DispatchPendingAsync(repository, BatchSize) == BatchSize, "Erickson: dispatched count");
    }

    private static Func<Task> Slim(byte[][] bodies)
    {
        var resolver = new AssemblyQualifiedNameMessageTypeResolver();
        var typeName = typeof(ComparisonMessage).AssemblyQualifiedName!;
        return () =>
        {
            foreach (var body in bodies)
            {
                var type = resolver.ToType(typeName)!;
                var headers = new Dictionary<string, object>();
                GC.KeepAlive(new BulkMessageEnvelope(JsonSerializer.Deserialize(body, type, Program.Json)!, type, headers));
            }
            return Task.CompletedTask;
        };
    }

    private static Func<Task> Wolverine(byte[][] bodies)
    {
        var stored = bodies.Select(b => EnvelopeSerializer.Serialize(new Envelope { Id = Guid.NewGuid(), Data = b, MessageType = "comparison.message", ContentType = "application/json", Destination = new Uri("rabbitmq://localhost/comparison"), SentAt = DateTimeOffset.UtcNow })).ToArray();
        return () =>
        {
            foreach (var bytes in stored) Program.Assert(!EnvelopeSerializer.Deserialize(bytes).IsExpired(), "Wolverine: expired");
            return Task.CompletedTask;
        };
    }

    private static Func<Task> MassTransitPipe(List<MassTransitOutboxMessage> rows, ISerialization serialization) => async () =>
    {
        foreach (var row in rows)
        {
            row.Deserialize(SystemTextJsonMessageSerializer.Instance);
            var context = new MessageSendContext<SerializedMessageBody>(new SerializedMessageBody(), CancellationToken.None) { Serialization = serialization };
            await new OutboxMessageSendPipe(row, row.DestinationAddress).Send(context);
            GC.KeepAlive(context.Body.GetBytes());
        }
    };

    private static async Task<ISerialization> CaptureMassTransitSerialization()
    {
        var bus = Bus.Factory.CreateUsingInMemory(_ => { });
        await bus.StartAsync();
        try
        {
            ISerialization? serialization = null;
            var endpoint = await bus.GetSendEndpoint(new Uri("queue:capture"));
            await endpoint.Send(new ComparisonMessage(Guid.NewGuid(), ""), Pipe.Execute<MassTransit.SendContext>(c => serialization = c.Serialization));
            return serialization!;
        }
        finally { await bus.StopAsync(); }
    }

    private sealed class NoopPublisher : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);
    }

    /// <summary>Copies the messages into a pooled batch per read, as the real store does, and saves without I/O.</summary>
    internal sealed class MemoryStore(OutboxStoredMessage[] messages) : IOutboxStore
    {
        /// <summary>What every read returns; the publishers lane sets each operation's messages before its clock starts.</summary>
        internal OutboxStoredMessage[] Messages { get; set; } = messages;
        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) => ValueTask.FromResult<IOutboxReadBatch>(new Batch(OutboxMessageBatch.CopyFrom(Messages)));
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => ValueTask.FromResult<IReadOnlyList<OutboxDeadLetter>>([]);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => ValueTask.FromResult(0);
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => default;

        private sealed class Batch(OutboxMessageBatch messages) : IOutboxReadBatch
        {
            public IReadOnlyList<OutboxStoredMessage> Messages => messages;
            public ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures, CancellationToken ct = default) =>
                ValueTask.FromResult(new OutboxSavedOutcomes(confirmed.Length, failures.Length, messages.Count - confirmed.Length - failures.Length));
            public ValueTask DisposeAsync() { messages.Dispose(); return default; }
        }
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class NoopBrokerPublisher : IBrokerPublisher
    {
        public string BrokerSystemName => "noop";
        public ValueTask<DispatchResult> PublishRawAsync(EricksonMessage message, OutboxMessageMetadata metadata, DispatchContext context) => new(DispatchResult.Ok());
    }

    private sealed class MemoryOutboxRepository(EricksonMessage[] rows) : IOutboxRepository
    {
        public ValueTask<IReadOnlyList<EricksonMessage>> FetchPendingAsync(int batchSize, CancellationToken ct = default) => new(rows);
        public ValueTask MarkAsDispatchedAsync(IReadOnlyList<EricksonMessage> messages, CancellationToken ct = default) => default;
        public ValueTask InsertAsync(EricksonMessage message, IOutboxTransactionContext transaction, CancellationToken ct = default) => ThrowHelper.ThrowNotSupportedException<ValueTask>();
        public ValueTask InsertBatchAsync(ReadOnlyMemory<EricksonMessage> messages, IOutboxTransactionContext transaction, CancellationToken ct = default) => ThrowHelper.ThrowNotSupportedException<ValueTask>();
        public ValueTask MarkAsFailedAsync(IReadOnlyList<EricksonMessage> messages, string error, bool retryable, CancellationToken ct = default) => ThrowHelper.ThrowNotSupportedException<ValueTask>();
        public ValueTask<int> ReclaimStaleMessagesAsync(TimeSpan olderThan, CancellationToken ct = default) => ThrowHelper.ThrowNotSupportedException<ValueTask<int>>();
        public ValueTask<long> GetPendingCountAsync(CancellationToken ct = default) => ThrowHelper.ThrowNotSupportedException<ValueTask<long>>();
        public ValueTask<EricksonMessage?> GetMessageAsync(Guid id, CancellationToken ct = default) => ThrowHelper.ThrowNotSupportedException<ValueTask<EricksonMessage?>>();
        public ValueTask<EricksonMessage?> GetMessageAsync(Guid id, DateTimeOffset? createdAt, CancellationToken ct = default) => ThrowHelper.ThrowNotSupportedException<ValueTask<EricksonMessage?>>();
        public ValueTask<int> PurgeDispatchedMessagesAsync(DateTimeOffset olderThan, int batchSize, CancellationToken ct = default) => ThrowHelper.ThrowNotSupportedException<ValueTask<int>>();
    }
}

/// <summary>A first delivery and a duplicate, each timed on its own. SlimMessageBus has no inbox, so it has no row here.</summary>
internal static class InboxComparison
{
    private const string Consumer = "comparison-consumer";
    private const int PrinczConsumerId = 1;

    internal static async Task Run(int samples, int iterations, string root)
    {
        var payloadBytes = Program.ReadSizes("OUTBOX_COMPARISON_INBOX_PAYLOAD_BYTES", [], 512, 16 * 1024).SingleOrDefault();
        var text = payloadBytes == 0 ? new string('a', 400) : Program.CreateMessages(1, payloadBytes)[0].Data;
        var body = JsonSerializer.SerializeToUtf8Bytes(new ComparisonMessage(Guid.Empty, text), Program.Json);
        await using var db = NpgsqlDataSource.Create(Program.ConnectionString);
        LaneRecorder first = new(Path.Combine(root, "inbox-first"), "first-delivery-marker-committed"), duplicate = new(Path.Combine(root, "inbox-duplicate"), "duplicate-rejected");
        var princz = new PrinczAdapter(db); var erickson = new EricksonAdapter(db); var wolverine = new WolverineAdapter(db, true); var massTransit = new MassTransitAdapter(db);
        foreach (var adapter in new Adapter[] { princz, erickson, wolverine, massTransit }) await adapter.Initialize();
        // The shipped DDL creates a table the repository does not use, with an id type it does not bind. This is the shape upstream tests create.
        await Execute(db, "create table if not exists erickson.messages_idempotency (message_id varchar(255) not null, consumer_id varchar(255) not null, processed_at timestamptz not null, primary key (message_id, consumer_id))");

        var observer = new ReceiveSignal();
        var services = new ServiceCollection(); services.AddLogging(); services.AddDbContext<MassTransitContext>(o => o.UseNpgsql(db));
        services.AddNpgsqlInboxServices(db);
        services.AddMassTransit(x =>
        {
            x.AddEntityFrameworkOutbox<MassTransitContext>(o => { o.UsePostgres(); o.DisableInboxCleanupService(); });
            x.AddConsumer<PrinczInboxConsumer>(); x.AddConsumer<MassTransitInboxConsumer>();
            x.UsingInMemory((context, cfg) =>
            {
                cfg.ReceiveEndpoint("inbox-princz", e => e.ConfigureConsumer<PrinczInboxConsumer>(context));
                cfg.ReceiveEndpoint("inbox-masstransit", e => { e.UseEntityFrameworkOutbox<MassTransitContext>(context); e.ConfigureConsumer<MassTransitInboxConsumer>(context); });
            });
        });
        await using var provider = services.BuildServiceProvider();
        var bus = provider.GetRequiredService<IBus>(); bus.ConnectReceiveObserver(observer);
        var hosted = provider.GetServices<IHostedService>().ToArray();
        foreach (var service in hosted) await service.StartAsync(CancellationToken.None);
        await using var scope = provider.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IInboxRepository>();
        // The EF Core integration's inbox (AddInboxServices<TDbContext>: a factory-made context per repository) on the same
        // table, in a provider of its own, because AddNpgsqlInboxServices above has already registered IInboxRepository.
        var efServices = new ServiceCollection();
        efServices.AddDbContextFactory<Princz.Outbox.Persistence.EFCore.OutboxDbContext>(o => o.UseNpgsql(db));
        Princz.Outbox.Persistence.EFCore.EFCoreInboxServiceCollectionExtensions.AddInboxServices<Princz.Outbox.Persistence.EFCore.OutboxDbContext>(efServices);
        await using var efProvider = efServices.BuildServiceProvider();
        await using var efScope = efProvider.CreateAsyncScope();
        var efRepository = efScope.ServiceProvider.GetRequiredService<IInboxRepository>();
        var idempotency = new InboxIdempotencyChecker(new PostgreSqlIdempotencyRepository(db, new StaticOptionsMonitor<OutboxRuntimeOptions>(new OutboxRuntimeOptions { SchemaName = "erickson", TableName = "messages" })));
        var princzEndpoint = await bus.GetSendEndpoint(new Uri("queue:inbox-princz")); var massTransitEndpoint = await bus.GetSendEndpoint(new Uri("queue:inbox-masstransit"));

        (string Library, string Table, Func<Guid, Task> First, Func<Guid, Task> Duplicate)[] cases =
        [
            ("Princz-repository", "outbox.inbox_messages", async id =>
            {
                await using var session = await repository.BeginProcessingAsync(id, PrinczConsumerId);
                Program.Assert(session is not null, "Princz: first delivery rejected"); await session!.CommitAsync();
            }, async id =>
            {
                await using var session = await repository.BeginProcessingAsync(id, PrinczConsumerId);
                Program.Assert(session is null, "Princz: duplicate accepted");
            }),
            ("Princz-ef-repository", "outbox.inbox_messages", async id =>
            {
                await using var session = await efRepository.BeginProcessingAsync(id, PrinczConsumerId);
                Program.Assert(session is not null, "Princz EF: first delivery rejected"); await session!.CommitAsync();
            }, async id =>
            {
                await using var session = await efRepository.BeginProcessingAsync(id, PrinczConsumerId);
                Program.Assert(session is null, "Princz EF: duplicate accepted");
            }),
            ("EricksonLopez-checker", "erickson.messages_idempotency", id => Check(db, idempotency, id, expected: true), id => Check(db, idempotency, id, expected: false)),
            ("Wolverine-store", "wolverine.wolverine_incoming_envelopes", async id =>
            {
                var envelope = Incoming(id, body); await wolverine.Store.Inbox.StoreIncomingAsync(envelope); await wolverine.Store.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);
            }, async id =>
            {
                try { await wolverine.Store.Inbox.StoreIncomingAsync(Incoming(id, body)); }
                catch (DuplicateIncomingEnvelopeException) { return; }
                ThrowHelper.ThrowInvalidOperationException("Wolverine: duplicate accepted");
            }),
            ("Princz-consumer-inmemory", "outbox.inbox_messages", id => Deliver(princzEndpoint, observer, id, text, PrinczInboxConsumer.Calls, 1), id => Deliver(princzEndpoint, observer, id, text, PrinczInboxConsumer.Calls, 0)),
            ("MassTransit-consumer-inmemory", "masstransit.\"InboxState\"", id => Deliver(massTransitEndpoint, observer, id, text, MassTransitInboxConsumer.Calls, 1), id => Deliver(massTransitEndpoint, observer, id, text, MassTransitInboxConsumer.Calls, 0)),
        ];
        // OUTBOX_COMPARISON_LIBRARIES selects rows here too, so Outbox.Gates can run one row per process.
        var filter = Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_LIBRARIES")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (filter is { Length: > 0 })
        {
            cases = [.. cases.Where(c => filter.Contains(c.Library, StringComparer.OrdinalIgnoreCase))];
            Program.Assert(cases.Length == filter.Length, "Unknown or duplicated library filter");
        }
        // Each sample runs the rows in a new order, shuffled with a fixed seed, so no row always runs first.
        var order = new Random(20261114);
        try
        {
            foreach (var (_, table, deliverFirst, deliverDuplicate) in cases)
            {
                await Execute(db, $"truncate table {table} cascade");
                for (var warm = 0; warm < 30; warm++) { var id = Guid.NewGuid(); await deliverFirst(id); await deliverDuplicate(id); }
            }
            for (var sample = 0; sample < samples; sample++)
            {
                var shuffled = cases.ToArray(); order.Shuffle(shuffled);
                foreach (var (library, table, deliverFirst, deliverDuplicate) in shuffled)
                {
                    await Execute(db, $"truncate table {table} cascade");
                    var firstTimes = new double[iterations]; var duplicateTimes = new double[iterations]; long firstAllocated = 0, duplicateAllocated = 0;
                    for (var i = 0; i < iterations; i++)
                    {
                        var id = Guid.NewGuid();
                        var before = GC.GetTotalAllocatedBytes(true); var start = Stopwatch.GetTimestamp();
                        await deliverFirst(id);
                        firstTimes[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds; firstAllocated += GC.GetTotalAllocatedBytes(true) - before;
                        before = GC.GetTotalAllocatedBytes(true); start = Stopwatch.GetTimestamp();
                        await deliverDuplicate(id);
                        duplicateTimes[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds; duplicateAllocated += GC.GetTotalAllocatedBytes(true) - before;
                    }
                    first.Add(library, body.Length, 1, sample, firstTimes, firstAllocated);
                    duplicate.Add(library, body.Length, 1, sample, duplicateTimes, duplicateAllocated);
                }
            }
        }
        finally
        {
            foreach (var service in hosted.Reverse()) await service.StopAsync(CancellationToken.None);
            foreach (var adapter in new Adapter[] { massTransit, wolverine, erickson, princz }) await adapter.DisposeAsync();
        }
        const string Limitations = "Each sample runs the rows in an order shuffled with a fixed seed, after 30 warm-up deliveries each. Compare like with like. *-consumer-inmemory run a real consumer through MassTransit's consume pipeline on the InMemory transport. Princz-repository, Princz-ef-repository, EricksonLopez-checker and Wolverine-store call the storage directly: no transport, handler or ack. Princz-ef-repository is the EF Core integration's inbox (AddInboxServices<OutboxDbContext>): the same insert as Princz-repository inside an EF Core transaction, plus a SaveChangesAsync with nothing tracked before the commit. Like Princz-repository it keeps one scope, so one context, for the whole run, where an application makes a scope and a context per delivery. Wolverine stores the whole body and flips it to Handled, and a duplicate costs a server error and an exception. The EricksonLopez table follows its repository and upstream tests, not its shipped DDL, which does not match. SlimMessageBus 3.5.0 has no inbox.";
        await first.Finish(new { completedAtUtc = DateTimeOffset.UtcNow, samples, iterations, payloadBytes = body.Length, limitations = Limitations });
        await duplicate.Finish(new { completedAtUtc = DateTimeOffset.UtcNow, samples, iterations, payloadBytes = body.Length, limitations = Limitations });
    }

    private static Envelope Incoming(Guid id, byte[] body) => new() { Id = id, Data = body, MessageType = "comparison.message", ContentType = "application/json", Destination = WolverineAdapter.Destination, Status = EnvelopeStatus.Incoming, OwnerId = 1 };

    private static async Task Check(NpgsqlDataSource db, InboxIdempotencyChecker checker, Guid id, bool expected)
    {
        await using var connection = await db.OpenConnectionAsync(); await using var transaction = await connection.BeginTransactionAsync();
        Program.Assert(await checker.ShouldProcessAsync(id.ToString(), Consumer, new EricksonLopez.Outbox.Persistence.DbTransactionContext(transaction), CancellationToken.None) == expected, "Erickson: wrong inbox answer");
        await transaction.CommitAsync();
    }

    private static async Task Deliver(ISendEndpoint endpoint, ReceiveSignal observer, Guid id, string text, StrongBox calls, int expectedCalls)
    {
        var before = Volatile.Read(ref calls.Value);
        await endpoint.Send(new ComparisonMessage(id, text), c => c.MessageId = id);
        await observer.Wait();
        if (Volatile.Read(ref calls.Value) - before != expectedCalls) Program.Fail($"Consumer called {calls.Value - before} times, expected {expectedCalls}");
    }

    private static async Task Execute(NpgsqlDataSource db, string sql) { await using var command = db.CreateCommand(sql); await command.ExecuteNonQueryAsync(); }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    internal sealed class StrongBox { public int Value; }

    private sealed class ReceiveSignal : IReceiveObserver
    {
        private readonly SemaphoreSlim _received = new(0);
        private Exception? _fault;
        internal async Task Wait()
        {
            if (!await _received.WaitAsync(TimeSpan.FromSeconds(30))) ThrowHelper.ThrowTimeoutException("Delivery did not finish");
            if (Interlocked.Exchange(ref _fault, null) is { } fault) ThrowHelper.ThrowInvalidOperationException("Delivery failed", fault);
        }
        public Task PreReceive(ReceiveContext context) => Task.CompletedTask;
        public Task PostReceive(ReceiveContext context) { _received.Release(); return Task.CompletedTask; }
        public Task PostConsume<T>(ConsumeContext<T> context, TimeSpan duration, string consumerType) where T : class => Task.CompletedTask;
        public Task ConsumeFault<T>(ConsumeContext<T> context, TimeSpan duration, string consumerType, Exception exception) where T : class { _fault = exception; return Task.CompletedTask; }
        public Task ReceiveFault(ReceiveContext context, Exception exception) { _fault = exception; _received.Release(); return Task.CompletedTask; }
    }

    private sealed class PrinczInboxConsumer(IInboxRepository repository, ILogger<InboxConsumer<ComparisonMessage>> logger) : InboxConsumer<ComparisonMessage>(repository, logger)
    {
        internal static readonly StrongBox Calls = new();
        protected override Task ConsumeMessage(ComparisonMessage message, IInboxProcessingSession session, CancellationToken ct) { Interlocked.Increment(ref Calls.Value); return Task.CompletedTask; }
    }

    private sealed class MassTransitInboxConsumer : IConsumer<ComparisonMessage>
    {
        internal static readonly StrongBox Calls = new();
        public Task Consume(ConsumeContext<ComparisonMessage> context) { Interlocked.Increment(ref Calls.Value); return Task.CompletedTask; }
    }
}
