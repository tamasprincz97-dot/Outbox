using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Test.TestCases;

// Allocation probe: bytes per operation of warm, tier-1 code. Each item repeats rounds (200 ms apart, so tiered compilation
// promotes the path) for at least MinWarm, then reports the last five rounds. Allocation is counted on the calling thread;
// every dispatcher item checks that each dispatch completed synchronously, so no other thread did part of the work.
var minWarm = TimeSpan.FromSeconds(double.Parse(Environment.GetEnvironmentVariable("PROBE_WARM_SECONDS") ?? "30", CultureInfo.InvariantCulture));
var only = args.Length > 0 ? args[0] : null;
Console.WriteLine($"runtime {Environment.Version}, server GC {System.Runtime.GCSettings.IsServerGC}, warm >= {minWarm.TotalSeconds} s");
Console.WriteLine("item|ops per round|bytes per op (last round)|min of last 5|max of last 5|rounds|note");

void Measure(string name, int ops, Func<long> op, string note = "")
{
    if (only != null && !name.Contains(only, StringComparison.OrdinalIgnoreCase)) return;
    var started = Stopwatch.GetTimestamp();
    var rounds = new List<double>();
    long sink = 0;
    while (true)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < ops; i++) sink += op();
        rounds.Add((GC.GetAllocatedBytesForCurrentThread() - before) / (double)ops);
        if (Stopwatch.GetElapsedTime(started) >= minWarm && rounds.Count >= 5) break;
        Thread.Sleep(200);
    }
    var last = rounds.TakeLast(5).ToArray();
    Console.WriteLine($"{name}|{ops}|{rounds[^1]:F1}|{last.Min():F1}|{last.Max():F1}|{rounds.Count}|{note} (sink {sink})");
}

OutboxDispatcher Dispatcher(IOutboxStore store, int parallelism) =>
    new(store, new CompletedPublisher(), Options.Create(new OutboxOptions { PublishParallelism = parallelism }), NullLogger<OutboxDispatcher>.Instance);

long Sync(ValueTask<OutboxDispatchResult> pending) =>
    pending.IsCompletedSuccessfully ? pending.Result.Acknowledged : throw new InvalidOperationException("dispatch suspended");

// 1. Dispatcher: one batch of 100 messages from a store that reuses its batch, publisher completes at once.
{
    var d = Dispatcher(new ReusableStore(100), 1);
    Measure("dispatcher batch of 100, PublishParallelism 1", 200, () => Sync(d.DispatchAsync()), "per batch");
    var w = Dispatcher(new ReusableStore(100), 16);
    Measure("dispatcher batch of 100, PublishParallelism 16 (window)", 200, () => Sync(w.DispatchAsync()), "per batch");
    using var host = new CancellationTokenSource();
    var h = Dispatcher(new ReusableStore(100), 16);
    Measure("dispatcher batch of 100, PublishParallelism 16, host token", 200, () => Sync(h.DispatchAsync(host.Token)), "per batch");
    var e = Dispatcher(new ReusableStore(0), 1);
    Measure("dispatcher empty batch", 200, () => Sync(e.DispatchAsync()), "per batch");
}

// 2. Traced dispatch: 100 rows with a traceparent each and a listener that records the batch span.
{
    using var listener = new ActivityListener
    {
        ShouldListenTo = source => source.Name == OutboxInstrumentation.ActivitySourceName,
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    };
    ActivitySource.AddActivityListener(listener);
    var t = Dispatcher(new ReusableStore(100, traced: true), 1);
    Measure("dispatcher traced batch of 100 (listener on)", 200, () => Sync(t.DispatchAsync()), "per batch");
    var u = Dispatcher(new ReusableStore(100), 1);
    Measure("dispatcher untraced batch of 100 (listener on)", 200, () => Sync(u.DispatchAsync()), "per batch");
}

// 3. OutboxMessageBatch.CopyFrom (the read side's copy into a pooled slab) and Dispose.
foreach (var count in new[] { 10, 100 })
{
    var rows = Enumerable.Range(0, count).Select(i => new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[512], 0,
        OutboxContentFormat.Raw, OutboxContentEncoding.None)).ToArray();
    Measure($"OutboxMessageBatch.CopyFrom {count} rows of 512 B + Dispose", 200, () =>
    {
        var batch = OutboxMessageBatch.CopyFrom(rows);
        long seen = 0;
        foreach (var message in batch) seen += message.Content.Length;
        batch.Dispose();
        return seen;
    }, "per copy");
}

// 4. Serializers: Serialize<T>(T) (returns the row) and Serialize<T>(T, IBufferWriter) into a reused writer.
{
    var order = PayloadFormats.Order(7);
    var flat = new SerializerAllocationTests.FlatEvent(OutboxMessageIds.New(), new string('x', 300), 7, 12.34m, DateTimeOffset.UnixEpoch);
    var json = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
    var writer = new ArrayBufferWriter<byte>(64 * 1024);
    void Codec(string name, IOutboxSerializer serializer, object message)
    {
        switch (message)
        {
            case FormatOrderPlaced o: Pair(name, serializer, o); break;
            case SerializerAllocationTests.FlatEvent f: Pair(name, serializer, f); break;
        }
    }
    void Pair<T>(string name, IOutboxSerializer serializer, T message) where T : class
    {
        var length = serializer.Serialize(message).Content.Length;
        Measure($"serializer {name} Serialize<T> (array)", 1000, () => serializer.Serialize(message).Content.Length, $"row {length} B");
        Measure($"serializer {name} Serialize(object, Type) (array)", 1000, () => serializer.Serialize(message, typeof(T)).Content.Length, $"row {length} B");
        Measure($"serializer {name} Serialize<T> (IBufferWriter, reused)", 1000, () =>
        {
            writer.ResetWrittenCount();
            serializer.Serialize(message, writer);
            return writer.WrittenCount;
        }, $"row {length} B");
    }
    Codec("Json FlatEvent", json, flat);
    Codec("Json FormatOrderPlaced", json, order);
    foreach (var name in new[] { "MemoryPack", "MessagePack", "MessagePackNative", "MemoryPack+Zstd", "MessagePack+Zstd", "MessagePackNative+Zstd" })
        Codec(name, PayloadFormats.Create(name), order);
    Codec("MessagePack+Lz4 (threshold 0)", new MessagePackOutboxSerializer(useLz4: true, lz4MinBytes: 0), order);
}

internal sealed class CompletedPublisher : IOutboxPublisher
{
    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);
}

/// <summary>As in OutboxDispatcherAllocationTests: hands out the same batch on every read, so the store allocates nothing.</summary>
internal sealed class ReusableStore(int count, bool traced = false) : IOutboxStore, IOutboxReadBatch
{
    private readonly OutboxStoredMessage[] _messages = Enumerable.Range(0, count)
        .Select(i => new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { (byte)i }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None,
            traced ? System.Text.Encoding.UTF8.GetBytes($"00-{ActivityTraceId.CreateRandom()}-{ActivitySpanId.CreateRandom()}-01") : default)).ToArray();
    public IReadOnlyList<OutboxStoredMessage> Messages => _messages;
    public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) => new(this);
    public ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
        CancellationToken ct = default) =>
        new(new OutboxSavedOutcomes(confirmed.Length, failures.Length, _messages.Length - confirmed.Length - failures.Length));
    public ValueTask DisposeAsync() => default;
    public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
    public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
}
