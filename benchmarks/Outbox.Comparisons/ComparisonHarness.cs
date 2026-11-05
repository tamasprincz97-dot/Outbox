using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using MassTransit;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Buffers;
using DotNext.Buffers;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;
using SlimMessageBus.Host.Outbox.PostgreSql;
using SlimMessageBus.Host.Outbox.PostgreSql.Configuration;
using SlimMessageBus.Host.Outbox.PostgreSql.Repositories;
using SlimMessageBus.Host.Outbox.PostgreSql.Services;
using SlimMessageBus.Host.Outbox.PostgreSql.Transactions;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using EricksonMessage = EricksonLopez.Outbox.OutboxMessage;

namespace Outbox.Comparisons;

internal static class Program
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static string ConnectionString => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ?? "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";
    /// <summary>For dispatch writes only. Everything that saves a message stays on a durable source.</summary>
    internal static NpgsqlDataSource CreateAsyncCommitSource()
    {
        var builder = new NpgsqlDataSourceBuilder(ConnectionString); builder.ConnectionStringBuilder.Options = "-c synchronous_commit=off";
        return builder.Build();
    }
    /// <summary>A dropped option would make the async rows silently measure durable commits, and a tuned server would make every row meaningless.</summary>
    internal static async Task AssertCommitModes(NpgsqlDataSource durable, NpgsqlDataSource asynchronous)
    {
        Assert(await Scalar(durable, "show fsync") == "on", "fsync must be on");
        Assert(await Scalar(durable, "show synchronous_commit") == "on", "synchronous_commit must be on");
        Assert(await Scalar(asynchronous, "show synchronous_commit") == "off", "the async-commit source must have synchronous_commit=off");
    }
    public static async Task Main(string[] args)
    {
        string Arg(string key, string fallback) => Array.IndexOf(args, key) is var i && i >= 0 ? args[i + 1] : fallback;
        var samples = int.Parse(Arg("--samples", "5"));
        var iterations = int.Parse(Arg("--iterations", "40"));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samples); ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
        var output = Path.GetFullPath(Arg("--output", "benchmarks/Outbox.Comparisons/results"));
        if (args.Contains("--publishers", StringComparer.Ordinal)) { await PublisherComparison.Run(samples, iterations, output); return; }
        if (args.Contains("--broker", StringComparer.Ordinal)) { await BrokerComparison.Run(samples, iterations, output); return; }
        if (args.Contains("--storage", StringComparer.Ordinal)) { await StorageComparison.Run(samples, iterations, output); return; }
        if (args.Contains("--process", StringComparer.Ordinal)) { await ProcessComparison.Run(samples, iterations, output); return; }
        if (args.Contains("--inbox", StringComparer.Ordinal)) { await InboxComparison.Run(samples, iterations, output); return; }
        if (args.Contains("--serialization", StringComparer.Ordinal)) { await SerializationComparison.Run(samples, iterations, output); return; }
        if (args.Contains("--crash", StringComparer.Ordinal)) { await CrashComparison.Run(Arg("--postgres-container", "") is { Length: > 0 } container ? container : throw new ArgumentException("--crash requires --postgres-container"), int.Parse(Arg("--rounds", "5")), output); return; }
        Directory.CreateDirectory(output);
        await using var db = NpgsqlDataSource.Create(ConnectionString);
        Assert(await Scalar(db, "show synchronous_commit") == "on", "synchronous_commit must be on");
        Assert(await Scalar(db, "show fsync") == "on", "fsync must be on");
        Adapter[] adapters = [new PrinczAdapter(db), new PrinczAdapter(db, true), new PrinczAdapter(db, array: true), new PrinczAdapter(db, copy: true), new PrinczAdapter(db, commitWithInsert: true, name: "PrinczOneTrip"), new PrinczAdapter(db, array: true, commitWithInsert: true, name: "PrinczArrayOneTrip"), new PrinczAdapter(db, writer: OutboxWriterMode.PublishAfterCommit, drainAfterWrite: true, name: "PrinczAfterCommit"), new PrinczAdapter(db, writer: OutboxWriterMode.PublishAfterCommit, drainAfterWrite: true, commitWithInsert: true, name: "PrinczAfterCommitOneTrip"), new EricksonAdapter(db), new SlimAdapter(db), new WolverineAdapter(db), new MassTransitAdapter(db),
            new WolverineNativeAdapter(db, WolverineNativeMode.Publish, "Wolverine-native-publish"), new WolverineNativeAdapter(db, WolverineNativeMode.PublishThenEnlist, "Wolverine-native-publish-batched"), new WolverineNativeAdapter(db, WolverineNativeMode.StoreBatch, "Wolverine-native-store-batch")];
#if COMMAND_POOL_CANDIDATE
        adapters=[..adapters,new CommandPoolAdapter(db)];
#endif
        adapters = FilterAdapters(adapters);
        if (args.Contains("--retained", StringComparer.Ordinal)) { Assert(adapters.Length == 1, "Retained-memory runs require exactly one selected library per process"); await RetainedMemoryComparison.Run(adapters[0], iterations, output); return; }
        var raw = new List<Sample>();
        var checks = new List<object>();
        try
        {
            foreach (var a in adapters) { Console.WriteLine($"Initializing {a.Name}"); await a.Initialize(); }
            foreach (var payloadBytes in new[] { 512, 8192 })
                foreach (var batchSize in new[] { 1, 100 })
                {
                    var input = CreateMessages(batchSize, payloadBytes);
                    foreach (var a in adapters)
                    {
                        await a.Reset(); await a.Write(input, false); await a.Verify(input, 0);
                        await a.Write(input, true); await a.Verify(input, batchSize);
                        checks.Add(new { a.Name, payloadBytes, batchSize, rollback = a.HasCallerTransaction, rowCount = true, payload = true });
                        await a.Reset(); for (var i = 0; i < 15; i++) await a.Write(input, true); await a.Reset();
                    }
                    for (var sample = 0; sample < samples; sample++)
                        foreach (var a in adapters.Skip(sample % adapters.Length).Concat(adapters.Take(sample % adapters.Length)))
                        {
                            await a.Reset(); var times = new double[iterations];
                            var before = GC.GetTotalAllocatedBytes(true); var start = Stopwatch.GetTimestamp();
                            var drainTime = TimeSpan.Zero; long drainAllocated = 0;
                            for (var i = 0; i < iterations; i++)
                            {
                                var t = Stopwatch.GetTimestamp(); await a.Write(input, true); times[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                                if (!a.DrainsAfterWrite) continue;
                                var drainStart = Stopwatch.GetTimestamp(); var drainBefore = GC.GetTotalAllocatedBytes(true);
                                await a.AfterWrite();
                                drainAllocated += GC.GetTotalAllocatedBytes(true) - drainBefore; drainTime += Stopwatch.GetElapsedTime(drainStart);
                            }
                            var elapsed = (Stopwatch.GetElapsedTime(start) - drainTime).TotalSeconds;
                            var allocated = GC.GetTotalAllocatedBytes(true) - before - drainAllocated;
                            await a.Verify(input, iterations * batchSize); Array.Sort(times);
                            var row = new Sample(a.Name, "producer-transaction", payloadBytes, batchSize, sample, iterations, elapsed, iterations * batchSize / elapsed, elapsed * 1000 / iterations, times[(int)Math.Ceiling(iterations * .95) - 1], (double)allocated / iterations, times);
                            raw.Add(row); Console.WriteLine($"{a.Name,-16} payload={payloadBytes,4} batch={batchSize,3} sample={sample} {row.MessagesPerSecond,9:N0} msg/s {row.MeanMilliseconds,7:N3} ms/op {row.AllocatedBytesPerOperation,12:N0} B/op");
                            await Save(output, "samples.json", raw);
                        }
                }
            await Save(output, "environment.json", new { completedAtUtc = DateTimeOffset.UtcNow, runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription, processorCount = Environment.ProcessorCount, machine = Environment.MachineName, postgres = await Scalar(db, "select version()"), synchronousCommit = await Scalar(db, "show synchronous_commit"), fsync = await Scalar(db, "show fsync"), samples, iterations, allocationMethod = "GC.GetTotalAllocatedBytes(precise:true) around sequential async operation loops; includes runtime/driver allocations on all threads; no forced GC, no background dispatchers", correctness = checks, limitations = ProducerLimitations, packages = new { MassTransit = "8.5.7", WolverineFxPostgresql = "6.59.1", WolverineFxRabbitMQ = "6.59.1", SlimMessageBusHostOutboxPostgreSql = "3.5.0", EricksonLopezOutboxStoragePostgreSql = "3.0.0" } });
            await Save(output, "summary.json", raw.GroupBy(x => (x.Library, x.PayloadBytes, x.BatchSize)).Select(g => new { g.Key.Library, g.Key.PayloadBytes, g.Key.BatchSize, MedianMessagesPerSecond = Median(g.Select(x => x.MessagesPerSecond)), MedianMeanMilliseconds = Median(g.Select(x => x.MeanMilliseconds)), MedianP95Milliseconds = Median(g.Select(x => x.P95Milliseconds)), MedianAllocatedBytesPerOperation = Median(g.Select(x => x.AllocatedBytesPerOperation)), MinMessagesPerSecond = g.Min(x => x.MessagesPerSecond), MaxMessagesPerSecond = g.Max(x => x.MessagesPerSecond) }));
        }
        finally { foreach (var a in adapters.Reverse()) await a.DisposeAsync(); }
    }
    private const string ProducerLimitations = "Each sample rotates the order of the libraries. The rows differ in what they do for a batch. Wolverine: envelopes built by the harness, no routing, one command of one insert statement per row through StoreOutgoingAsync(tx, rows). Wolverine-native-publish: the real MessageContext enlisted in the caller's transaction first, so routing, System.Text.Json and one insert round trip per message, committed with no flush so nothing is sent. Wolverine-native-publish-batched: publishes buffer in the context and enlisting then writes them in that same StoreOutgoingAsync(tx, rows), which a handler gets when it publishes before enrolling its transaction. Wolverine-native-store-batch: IMessageOutbox.StoreOutgoingAsync(rows, owner), one UNNEST round trip on its own connection and implicit transaction. It cannot share a caller's transaction, so it is not an outbox save alongside business data and the rollback check does not apply to it. Wolverine-native-* hosts hold a RabbitMQ connection and send nothing. MassTransit additionally builds its transport envelope and outbox state. *OneTrip: the same writer with OutboxOptions.CommitWithInsert, so COMMIT goes in the insert's round trip. PrinczAfterCommit*: the publish-after-commit writer, which adds the lease and a copy of the payloads to the save. Each save hands its batch to the local queue, and the no-I/O drain that empties the queue between saves is outside the clock and the allocations.";
    private static Task Save(string directory, string name, object value) => File.WriteAllTextAsync(Path.Combine(directory, name), JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
    internal static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    internal static Adapter[] FilterAdapters(Adapter[] adapters)
    {
        var filter = Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_LIBRARIES"); if (string.IsNullOrWhiteSpace(filter)) return adapters;
        var names = filter.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries); var result = adapters.Where(x => names.Contains(x.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
        Assert(result.Length == names.Length, "Unknown or duplicated library filter"); return result;
    }
    private static async Task<string> Scalar(NpgsqlDataSource db, string sql) { await using var cmd = db.CreateCommand(sql); return (string)(await cmd.ExecuteScalarAsync())!; }
    internal static double Median(IEnumerable<double> values) { var a = values.Order().ToArray(); return a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2; }
    internal static ComparisonMessage[] CreateMessages(int count, int bytes)
    {
        var empty = JsonSerializer.SerializeToUtf8Bytes(new ComparisonMessage(Guid.Empty, ""), Json).Length; var random = new Random(17893 + bytes);
        var text = new string(Enumerable.Range(0, bytes - empty).Select(_ => "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"[random.Next(62)]).ToArray());
        var messages = Enumerable.Range(0, count).Select(_ => new ComparisonMessage(Guid.NewGuid(), text)).ToArray();
        Assert(JsonSerializer.SerializeToUtf8Bytes(messages[0], Json).Length == bytes, "Payload size mismatch"); return messages;
    }
    private sealed record Sample(string Library, string Boundary, int PayloadBytes, int BatchSize, int SampleNumber, int Iterations, double ElapsedSeconds, double MessagesPerSecond, double MeanMilliseconds, double P95Milliseconds, double AllocatedBytesPerOperation, double[] SortedLatencyMilliseconds);
}

public sealed record ComparisonMessage(Guid OutboxMessageId, string Data) : IOutboxEvent;

internal abstract class Adapter(NpgsqlDataSource db) : IAsyncDisposable
{
    protected NpgsqlDataSource Db { get; } = db;
    public abstract string Name { get; }
    /// <summary>False for a write that takes no caller transaction, so a write that must not commit is skipped rather than rolled back.</summary>
    public virtual bool HasCallerTransaction => true;
    public virtual string BrokerBoundary => "stored-rows-read-confirmed-rabbitmq-native-ack-and-consumer";
    protected abstract string Table { get; }
    protected abstract string PayloadSelect { get; }
    public abstract Task Initialize();
    public abstract Task Write(ComparisonMessage[] messages, bool commit);
    /// <summary>Set by a row whose save leaves work to clear before the next one. <see cref="AfterWrite"/> stays out of its clock.</summary>
    public virtual bool DrainsAfterWrite => false;
    public virtual Task AfterWrite() => Task.CompletedTask;
    public virtual Task Dispatch(IPublishEndpoint publisher, int batchSize, CancellationToken ct) => throw new NotSupportedException(Name);
    /// <summary>The library's own read of pending rows. The result is only for <see cref="CompleteBatch"/>.</summary>
    public virtual Task<object> ReadBatch(int batchSize, CancellationToken ct) => throw new NotSupportedException(Name);
    public virtual Task CompleteBatch(object batch, CancellationToken ct) => throw new NotSupportedException(Name);
    public virtual async Task VerifyDispatched(int expectedCount)
    {
        await using var cmd = Db.CreateCommand(PendingCountSql);
        Program.Assert((long)(await cmd.ExecuteScalarAsync())! == 0, $"{Name}: pending messages after broker dispatch");
    }
    protected virtual string PendingCountSql => $"select count(*) from {Table}";
    public virtual async Task Reset() { await using var cmd = Db.CreateCommand($"truncate table {Table} cascade"); await cmd.ExecuteNonQueryAsync(); }
    public virtual async Task Verify(ComparisonMessage[] messages, int expectedCount)
    {
        await using var cmd = Db.CreateCommand($"select count(*) from {Table}"); var count = (long)(await cmd.ExecuteScalarAsync())!;
        Program.Assert(count == expectedCount, $"{Name}: expected {expectedCount} rows, got {count}"); if (count == 0) return;
        await using var payloadCmd = Db.CreateCommand(PayloadSelect.Replace(" limit 1", "", StringComparison.Ordinal)); await using var reader = await payloadCmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var payload = reader.GetValue(0); var text = payload is byte[] bytes ? Encoding.UTF8.GetString(bytes) : payload as string;
            Program.Assert(text != null && text.Contains(messages[0].Data, StringComparison.Ordinal), $"{Name}: payload differs");
        }
    }
    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class PrinczAdapter(NpgsqlDataSource db, bool v2 = false, bool array = false, bool copy = false, IOutboxStore? customStore = null, string? name = null, Func<IOutboxStore, int, OutboxDispatcher>? dispatcher = null, OutboxWriterMode writer = OutboxWriterMode.Compatibility, OutboxCommittedBatchQueue? committed = null, bool drainAfterWrite = false, bool commitWithInsert = false) : Adapter(db)
{
    private readonly OutboxCommittedBatchQueue? _committed = committed ?? (writer == OutboxWriterMode.PublishAfterCommit ? new OutboxCommittedBatchQueue(Options.Create(new OutboxOptions())) : null);
    private OutboxDispatcher? _drain;
    private NpgsqlOutboxUnitOfWorkProvider _provider = null!;
    private IOutboxStore _store = null!;
    private readonly SystemTextJsonOutboxSerializer _serializer = new(Program.Json);
    private readonly ByteAetherUlidMessageIdGenerator _generator = new();
    public override string Name => name ?? (copy ? "PrinczCopy" : array ? "PrinczArray" : v2 ? "PrinczV2" : "Princz");
    protected override string Table => "outbox.outbox_messages";
    protected override string PayloadSelect => $"select content from {Table} limit 1";
    public override async Task Initialize()
    {
        await using var ctx = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(Db).Options); await ctx.Database.MigrateAsync();
        await using var cmd = Db.CreateCommand("insert into outbox.outbox_message_types(id,assembly_qualified_type_name) values(1,$1) on conflict do nothing"); cmd.Parameters.Add(new NpgsqlParameter<string> { TypedValue = typeof(ComparisonMessage).AssemblyQualifiedName! }); await cmd.ExecuteNonQueryAsync();
        MessageTypeHelper.Add(1, typeof(ComparisonMessage)); _provider = new(Db, _serializer, _generator, TimeProvider.System, null, useArrayInsert: array, useBinaryCopy: copy, writerMode: writer, committedBatches: _committed, leaseDuration: TimeSpan.FromMinutes(5), commitWithInsert: commitWithInsert);
        _store = customStore ?? new NpgsqlOutboxStore(Db);
        if (!drainAfterWrite) return;
        var noOp = new NoOpDispatch();
        _drain = new OutboxDispatcher(noOp, noOp, Options.Create(new OutboxOptions()), NullLogger<OutboxDispatcher>.Instance, _committed);
        await AfterWrite(); // The queue accepts batches once a local dispatcher has read it.
    }
    public override bool DrainsAfterWrite => drainAfterWrite;
    public override async Task AfterWrite() => await _drain!.DispatchAsync("drain");
    public override async Task Reset()
    {
        if (_drain is not null) while ((await _drain.DispatchAsync("drain")).Acquired > 0) { }
        await base.Reset();
    }
    public override async Task Write(ComparisonMessage[] messages, bool commit)
    {
        if (!v2) { await using var uow = await _provider.CreateUnitOfWork(); foreach (var m in messages) uow.AddOutboxMessage(m); if (commit) await uow.CommitAsync(); }
        else
        {
            var buffer = new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared); var conn = await Db.OpenConnectionAsync(); var tx = await conn.BeginTransactionAsync();
            await using var uow = new NpgsqlOutboxUnitOfWorkV2(conn, tx, _serializer, _generator, buffer, TimeProvider.System);
            foreach (var m in messages) uow.AddOutboxMessage(m); if (commit) await uow.CommitAsync();
        }
    }
    public override async Task<object> ReadBatch(int batchSize, CancellationToken ct)
    {
        var token = Guid.NewGuid().ToString("N"); using var messages = await _store.ClaimAsync(batchSize, token, TimeSpan.FromMinutes(5), ct);
        Program.Assert(messages.Count == batchSize, $"{Name}: acquired count"); var ids = new Guid[messages.Count];
        for (var i = 0; i < ids.Length; i++) ids[i] = messages[i].Id;
        return (token, ids);
    }
    public override async Task CompleteBatch(object batch, CancellationToken ct)
    {
        var (token, ids) = ((string, Guid[]))batch;
        Program.Assert(await _store.CompleteAsync(ids, token, ct) == ids.Length, $"{Name}: completed count");
    }
    public override async Task Dispatch(IPublishEndpoint publisher, int batchSize, CancellationToken ct)
    {
        if (dispatcher is not null)
        {
            var result = await dispatcher(_store, batchSize).DispatchAsync("comparison", ct);
            Program.Assert(result.Acquired == batchSize && result.Published == batchSize && result.Acknowledged == batchSize, $"{Name}: dispatched {result}");
            return;
        }
        var token = Guid.NewGuid().ToString("N"); using var messages = await _store.ClaimAsync(batchSize, token, TimeSpan.FromMinutes(5), ct);
        Program.Assert(messages.Count == batchSize, $"{Name}: acquired count"); var ids = new Guid[messages.Count];
        for (var i = 0; i < messages.Count; i++) { ids[i] = messages[i].Id; await publisher.Publish(JsonSerializer.Deserialize<ComparisonMessage>(messages[i].Content.Span, Program.Json)!, ct); }
        Program.Assert(await _store.CompleteAsync(ids, token, ct) == batchSize, $"{Name}: completed count");
    }
    public override ValueTask DisposeAsync() { (_store as IDisposable)?.Dispose(); _committed?.Dispose(); return ValueTask.CompletedTask; }
    protected override string PendingCountSql => $"select count(*) from {Table} where processed_on_utc is null";
}

internal sealed class EricksonAdapter(NpgsqlDataSource db) : Adapter(db)
{
    private EricksonLopez.Outbox.Storage.PostgreSql.PostgreSqlOutboxRepository _repository = null!;
    public override string Name => "EricksonLopez";
    protected override string Table => "erickson.messages";
    protected override string PayloadSelect => $"select payload::text from {Table} limit 1";
    public override async Task Initialize()
    {
        await using var cmd = Db.CreateCommand(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "erickson-schema.sql"))); await cmd.ExecuteNonQueryAsync();
        _repository = new(Db, Options.Create(new EricksonLopez.Outbox.OutboxRuntimeOptions { SchemaName = "erickson", TableName = "messages" }));
    }
    public override async Task Write(ComparisonMessage[] messages, bool commit)
    {
        await using var conn = await Db.OpenConnectionAsync(); await using var tx = await conn.BeginTransactionAsync(); var rows = new EricksonMessage[messages.Length];
        for (var i = 0; i < rows.Length; i++) rows[i] = new(Guid.NewGuid(), "comparison.message", JsonSerializer.SerializeToUtf8Bytes(messages[i], Program.Json), null, null, "{}"u8.ToArray(), DateTimeOffset.UtcNow, null, null, EricksonLopez.Outbox.OutboxMessageStatus.Pending, 0, null);
        var context = new EricksonLopez.Outbox.Persistence.DbTransactionContext(tx); if (rows.Length == 1) await _repository.InsertAsync(rows[0], context); else await _repository.InsertBatchAsync(rows, context); if (commit) await tx.CommitAsync();
    }
    public override async Task<object> ReadBatch(int batchSize, CancellationToken ct)
    {
        var messages = await _repository.FetchPendingAsync(batchSize, ct); Program.Assert(messages.Count == batchSize, $"{Name}: acquired count"); return messages;
    }
    public override async Task CompleteBatch(object batch, CancellationToken ct) => await _repository.MarkAsDispatchedAsync((IReadOnlyList<EricksonMessage>)batch, ct);
    public override async Task Dispatch(IPublishEndpoint publisher, int batchSize, CancellationToken ct)
    {
        var messages = await _repository.FetchPendingAsync(batchSize, ct); Program.Assert(messages.Count == batchSize, $"{Name}: acquired count");
        foreach (var m in messages) await publisher.Publish(JsonSerializer.Deserialize<ComparisonMessage>(m.Payload.Span, Program.Json)!, ct);
        await _repository.MarkAsDispatchedAsync(messages, ct);
    }
}

internal sealed class SlimAdapter(NpgsqlDataSource db) : Adapter(db)
{
    private readonly PostgreSqlSettings _settings = new() { DatabaseSchemaName = "slim" }; private PostgreSqlOutboxTemplate _template = null!;
    public override string Name => "SlimMessageBus";
    protected override string Table => "slim.smb_outbox";
    protected override string PayloadSelect => $"select message_payload from {Table} limit 1";
    public override async Task Initialize()
    {
        await using (var create = Db.CreateCommand("create schema if not exists slim")) await create.ExecuteNonQueryAsync();
        _template = new(_settings); await using var conn = await Db.OpenConnectionAsync(); var svc = new PostgreSqlTransactionService(conn, _settings);
        var repo = new PostgreSqlOutboxMessageRepository(NullLogger.Instance, _settings, TimeProvider.System, _template, conn, svc);
        await new PostgreSqlOutboxMigrationService(NullLogger<PostgreSqlOutboxMigrationService>.Instance, new PostgreSqlOutboxSettings { PostgreSqlSettings = _settings }, repo, _template).Migrate(CancellationToken.None);
    }
    public override async Task Write(ComparisonMessage[] messages, bool commit)
    {
        await using var conn = await Db.OpenConnectionAsync(); var svc = new PostgreSqlTransactionService(conn, _settings); await svc.BeginTransaction();
        var repo = new PostgreSqlOutboxMessageRepository(NullLogger.Instance, _settings, TimeProvider.System, _template, conn, svc);
        try { foreach (var m in messages) await repo.Create("comparison", new Dictionary<string, object>(), "comparison", "comparison.message", JsonSerializer.SerializeToUtf8Bytes(m, Program.Json), CancellationToken.None); if (commit) await svc.CommitTransaction(); else await svc.RollbackTransaction(); }
        catch { await svc.RollbackTransaction(); throw; }
    }
    public override async Task<object> ReadBatch(int batchSize, CancellationToken ct)
    {
        var conn = await Db.OpenConnectionAsync(ct); var svc = new PostgreSqlTransactionService(conn, _settings);
        var repo = new PostgreSqlOutboxMessageRepository(NullLogger.Instance, _settings, TimeProvider.System, _template, conn, svc);
        var messages = await repo.LockAndSelect("comparison", batchSize, false, TimeSpan.FromMinutes(5), ct); Program.Assert(messages.Count == batchSize, $"{Name}: acquired count");
        return (conn, repo, messages);
    }
    public override async Task CompleteBatch(object batch, CancellationToken ct)
    {
        var (conn, repo, messages) = ((NpgsqlConnection, PostgreSqlOutboxMessageRepository, IReadOnlyCollection<PostgreSqlOutboxMessage>))batch;
        await using (conn) await repo.UpdateToSent(messages, ct);
    }
    public override async Task Dispatch(IPublishEndpoint publisher, int batchSize, CancellationToken ct)
    {
        await using var conn = await Db.OpenConnectionAsync(ct); var svc = new PostgreSqlTransactionService(conn, _settings);
        var repo = new PostgreSqlOutboxMessageRepository(NullLogger.Instance, _settings, TimeProvider.System, _template, conn, svc);
        var messages = await repo.LockAndSelect("comparison", batchSize, false, TimeSpan.FromMinutes(5), ct); Program.Assert(messages.Count == batchSize, $"{Name}: acquired count");
        foreach (var m in messages) await publisher.Publish(JsonSerializer.Deserialize<ComparisonMessage>(m.MessagePayload, Program.Json)!, ct);
        await repo.UpdateToSent(messages, ct);
    }
    protected override string PendingCountSql => $"select count(*) from {Table} where delivery_complete=false";
}

/// <summary>Wolverine's storage calls driven by hand. Saves stay on <c>db</c>; <c>storeDb</c>, when given, carries what its store itself writes.</summary>
internal sealed class WolverineAdapter(NpgsqlDataSource db, bool broker = false, string name = "Wolverine", NpgsqlDataSource? storeDb = null) : Adapter(db)
{
    private IHost _host = null!; private IMessageDatabase _store = null!;
    public override string Name => name;
    internal IMessageDatabase Store => _store;
    protected override string Table => "wolverine.wolverine_outgoing_envelopes";
    protected override string PayloadSelect => $"select body from {Table} limit 1";
    public override async Task Initialize()
    {
        _host = Host.CreateDefaultBuilder().ConfigureLogging(l => l.ClearProviders()).UseWolverine(o => { o.PersistMessagesWithPostgresql(storeDb ?? Db, "wolverine"); o.Durability.DurabilityAgentEnabled = false; if (broker) o.Durability.Mode = DurabilityMode.ServerlessWithOutbox; o.Discovery.DisableConventionalDiscovery(); }).Build();
        var runtime = _host.Services.GetRequiredService<IWolverineRuntime>(); _store = (IMessageDatabase)runtime.Storage; await _store.Admin.MigrateAsync();
    }
    public override async Task Write(ComparisonMessage[] messages, bool commit)
    {
        await using var conn = await Db.OpenConnectionAsync(); await using var tx = await conn.BeginTransactionAsync(); var rows = new Envelope[messages.Length];
        for (var i = 0; i < rows.Length; i++) rows[i] = new Envelope { Id = Guid.NewGuid(), Data = JsonSerializer.SerializeToUtf8Bytes(messages[i], Program.Json), MessageType = "comparison.message", ContentType = "application/json", Destination = new Uri("rabbitmq://localhost/comparison"), SentAt = DateTimeOffset.UtcNow, OwnerId = 1 };
        await _store.StoreOutgoingAsync(tx, rows); if (commit) await tx.CommitAsync();
    }
    public override async Task<object> ReadBatch(int batchSize, CancellationToken ct)
    {
        var messages = await _store.Outbox.LoadOutgoingAsync(new Uri("rabbitmq://localhost/comparison")); Program.Assert(messages.Count == batchSize, $"{Name}: loaded count {messages.Count}"); return messages;
    }
    public override async Task CompleteBatch(object batch, CancellationToken ct) => await _store.Outbox.DeleteOutgoingAsync(((IReadOnlyList<Envelope>)batch).ToArray());
    public override async Task Dispatch(IPublishEndpoint publisher, int batchSize, CancellationToken ct)
    {
        var messages = await _store.Outbox.LoadOutgoingAsync(new Uri("rabbitmq://localhost/comparison")); Program.Assert(messages.Count == batchSize, $"{Name}: loaded count {messages.Count}, expected {batchSize}; store {_store.GetType().Name}");
        foreach (var m in messages) await publisher.Publish(JsonSerializer.Deserialize<ComparisonMessage>(m.Data, Program.Json)!, ct);
        await _store.Outbox.DeleteOutgoingAsync(messages.ToArray());
    }
    public override ValueTask DisposeAsync() { _host?.Dispose(); return ValueTask.CompletedTask; }
}

internal sealed class MassTransitAdapter(NpgsqlDataSource db, bool broker = false) : Adapter(db)
{
    private ServiceProvider _services = null!;
    public override string Name => "MassTransit";
    // Delivery finishes once the state row is gone. At its default limit of 100 that takes further transactions after the messages go.
    protected override string PendingCountSql => "select (select count(*) from masstransit.\"OutboxMessage\") + (select count(*) from masstransit.\"OutboxState\")";
    protected override string Table => "masstransit.\"OutboxMessage\"";
    protected override string PayloadSelect => $"select \"Body\" from {Table} limit 1";
    public override async Task Initialize()
    {
        var services = new ServiceCollection(); services.AddLogging(); services.AddDbContext<MassTransitContext>(o => o.UseNpgsql(Db));
        services.AddMassTransit(x =>
        {
            x.AddEntityFrameworkOutbox<MassTransitContext>(o => { o.UsePostgres(); o.QueryDelay = TimeSpan.FromMilliseconds(10); o.UseBusOutbox(b => { if (!broker) b.DisableDeliveryService(); }); });
            if (broker) x.UsingRabbitMq((context, cfg) => BrokerComparison.ConfigureHost(cfg)); else x.UsingInMemory((context, cfg) => { });
        });
        _services = services.BuildServiceProvider(); await using var scope = _services.CreateAsyncScope(); var ctx = scope.ServiceProvider.GetRequiredService<MassTransitContext>();
        await using var check = Db.CreateCommand("select to_regclass('masstransit.\"OutboxMessage\"') is not null");
        if (!(bool)(await check.ExecuteScalarAsync())!) { await using var cmd = Db.CreateCommand(ctx.Database.GenerateCreateScript()); await cmd.ExecuteNonQueryAsync(); }
        if (broker) { await Reset(); foreach (var hosted in _services.GetServices<IHostedService>()) await hosted.StartAsync(CancellationToken.None); }
    }
    public override async Task Write(ComparisonMessage[] messages, bool commit)
    {
        await using var scope = _services.CreateAsyncScope(); var ctx = scope.ServiceProvider.GetRequiredService<MassTransitContext>(); await using var tx = await ctx.Database.BeginTransactionAsync(); var endpoint = scope.ServiceProvider.GetRequiredService<IPublishEndpoint>();
        foreach (var m in messages) await endpoint.Publish(m); await ctx.SaveChangesAsync(); if (commit) await tx.CommitAsync();
    }
    // MassTransit has no public single poll, so this replays its delivery service's statements through its public entities.
    internal sealed record ReplicaRead(AsyncServiceScope Scope, MassTransitContext Context, IDbContextTransaction Transaction, OutboxState State, List<OutboxMessage> Messages);
    public override async Task<object> ReadBatch(int batchSize, CancellationToken ct)
    {
        var scope = _services.CreateAsyncScope(); var ctx = scope.ServiceProvider.GetRequiredService<MassTransitContext>();
        var tx = await ctx.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var state = (await ctx.Set<OutboxState>().FromSqlRaw(new PostgresLockStatementProvider().GetOutboxStatement(ctx)).AsTracking().ToListAsync(ct)).Single();
        state.LockId = Guid.NewGuid(); ctx.Update(state); await ctx.SaveChangesAsync(ct);
        var last = state.LastSequenceNumber ?? 0;
        var messages = await ctx.Set<OutboxMessage>().Where(x => x.OutboxId == state.OutboxId && x.SequenceNumber > last).OrderBy(x => x.SequenceNumber).Take(batchSize).AsNoTracking().ToListAsync(ct);
        Program.Assert(messages.Count == batchSize, $"{Name}: acquired count");
        return new ReplicaRead(scope, ctx, tx, state, messages);
    }
    public override async Task CompleteBatch(object batch, CancellationToken ct)
    {
        var read = (ReplicaRead)batch;
        await using (read.Scope)
        {
            foreach (var message in read.Messages) read.Context.Remove((object)message);
            read.Context.Remove(read.State); await read.Context.SaveChangesAsync(ct); await read.Transaction.CommitAsync(ct);
        }
    }
    public override async Task Reset() { await using var cmd = Db.CreateCommand("truncate table masstransit.\"OutboxState\",masstransit.\"OutboxMessage\" cascade"); await cmd.ExecuteNonQueryAsync(); }
    public override Task Dispatch(IPublishEndpoint publisher, int batchSize, CancellationToken ct) => Task.CompletedTask;
    public override async ValueTask DisposeAsync() { if (_services == null) return; if (broker) foreach (var hosted in _services.GetServices<IHostedService>().Reverse()) await hosted.StopAsync(CancellationToken.None); await _services.DisposeAsync(); }
}

internal sealed class MassTransitContext(DbContextOptions<MassTransitContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model) { model.HasDefaultSchema("masstransit"); model.AddInboxStateEntity(); model.AddOutboxMessageEntity(); model.AddOutboxStateEntity(); }
}
