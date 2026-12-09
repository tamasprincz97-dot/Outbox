using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using System.Threading.Tasks.Sources;
using BenchmarkDotNet.Attributes;
using Princz.Outbox.Persistence.Npgsql;
using Microsoft.Extensions.ObjectPool;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// New idea 4: the dispatcher passes <c>batch[i]</c> to its private <c>Classify</c> for every outcome, and Classify reads
/// the row only for a failure or an unknown type. Control fetches the row for each published message through the real
/// read-batch wrapper; the arm passes the batch and the index, so a published message fetches nothing.
/// </summary>
public class N04_ClassifyRowFetch : MicroBenchmark
{
    private OutboxMessageBatch _owner = null!;
    private IReadOnlyList<OutboxStoredMessage> _batch = null!;
    private readonly OutboxPublishResult[] _reported = new OutboxPublishResult[Rows];
    private readonly byte[] _results = new byte[Rows];

    [GlobalSetup]
    public void Setup()
    {
        _owner = OutboxMessageBatch.CopyFrom(Messages(Rows));
        // ! Only the indexer and Count run here. The wrapper is never saved or disposed.
        _batch = new NpgsqlOutboxReadBatch(null!, null!, _owner, null, null!, null!, OutboxReadLane.Fresh);
        for (var i = 0; i < Rows; i++) _reported[i] = i % 64 == 63 ? OutboxPublishResult.Failed("broker said no") : OutboxPublishResult.Published;
    }

    [GlobalCleanup]
    public void Cleanup() => _owner.Dispose();

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var batch = _batch;
        for (var i = 0; i < Rows; i++) _results[i] = Classify(_reported[i], batch[i]);
        return _results[^1];
    }

    [Benchmark]
    public int FetchWhenRead()
    {
        var batch = _batch;
        for (var i = 0; i < Rows; i++) _results[i] = Classify(_reported[i], batch, i);
        return _results[^1];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte Classify(in OutboxPublishResult result, in OutboxStoredMessage message) =>
        result.Status == OutboxPublishStatus.Published ? (byte)1 : (byte)(2 + (message.RetryCount & 1));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte Classify(in OutboxPublishResult result, IReadOnlyList<OutboxStoredMessage> batch, int index) =>
        result.Status == OutboxPublishStatus.Published ? (byte)1 : (byte)(2 + (batch[index].RetryCount & 1));
}

/// <summary>
/// New idea 5: <c>OutboxMessageBatch.CopyFrom</c> grew its payload slab by doubling from 128 bytes. The arm adds the
/// lengths up first and reserves the slab once, which the library now does. Control is a copy of the old <c>CopyFrom</c>
/// over the library's batch members.
/// </summary>
public class N05_CopyFromPresize : MicroBenchmark
{
    private const int BatchSize = 100;
    private OutboxStoredMessage[] _messages = null!;

    [Params(512, 8192)]
    public int PayloadBytes { get; set; }

    [GlobalSetup]
    public void Setup() => _messages = Messages(BatchSize, PayloadBytes);

    [Benchmark(Baseline = true)]
    public int Control()
    {
        ReadOnlySpan<OutboxStoredMessage> messages = _messages;
        using var batch = new OutboxMessageBatch(messages.Length);
        foreach (ref readonly var message in messages)
        {
            var contentLength = message.Content.Length;
            var traceParentLength = message.TraceParent.Length;
            var data = batch.ReservePayload(checked(contentLength + traceParentLength)).Span;
            message.Content.Span.CopyTo(data);
            message.TraceParent.Span.CopyTo(data[contentLength..]);
            batch.Add(message.Id, message.TypeId, contentLength, message.RetryCount, message.Format, message.Encoding,
                traceParentLength, message.CorrelationId);
        }
        return batch.Count;
    }

    [Benchmark]
    public int ReserveOnce()
    {
        ReadOnlySpan<OutboxStoredMessage> messages = _messages;
        using var batch = new OutboxMessageBatch(messages.Length);
        long total = 0;
        foreach (ref readonly var message in messages) total += (long)message.Content.Length + message.TraceParent.Length;
        if (total > 0) batch.ReservePayload(checked((int)total));
        foreach (ref readonly var message in messages)
        {
            var contentLength = message.Content.Length;
            var traceParentLength = message.TraceParent.Length;
            var data = batch.ReservePayload(contentLength + traceParentLength).Span;
            message.Content.Span.CopyTo(data);
            message.TraceParent.Span.CopyTo(data[contentLength..]);
            batch.Add(message.Id, message.TypeId, contentLength, message.RetryCount, message.Format, message.Encoding, traceParentLength, message.CorrelationId);
        }
        return batch.Count;
    }
}

/// <summary>
/// New idea 6: both Kafka publishers and the AMQP 1.0 publisher look the content type's bytes up by its text for every
/// message. The arm switches on the stored format and returns a static array.
/// </summary>
public class N06_ContentTypeBytes : MicroBenchmark
{
    private static readonly byte[] Json = "application/json"u8.ToArray(), MessagePack = "application/x-msgpack"u8.ToArray(),
        MemoryPack = "application/x-memorypack"u8.ToArray(), Raw = "application/octet-stream"u8.ToArray(),
        MessagePackNative = "application/x-msgpack-native"u8.ToArray();
    private readonly OutboxContentFormat[] _formats = [.. Enumerable.Range(0, Rows).Select(i => (OutboxContentFormat)(1 + i % 5))];

    [GlobalSetup]
    public void Setup()
    {
        foreach (var format in _formats)
            if (!BySwitch(format).AsSpan().SequenceEqual(OutboxWireText.Utf8(OutboxWireText.ContentType(null, null, format)))) throw new InvalidOperationException("The arms disagree.");
    }

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var bytes = 0;
        foreach (var format in _formats) bytes += OutboxWireText.Utf8(OutboxWireText.ContentType(null, null, format)).Length;
        return bytes;
    }

    [Benchmark]
    public int SwitchOnFormat()
    {
        var bytes = 0;
        foreach (var format in _formats) bytes += BySwitch(format).Length;
        return bytes;
    }

    private static byte[] BySwitch(OutboxContentFormat format) => format switch
    {
        OutboxContentFormat.Json => Json,
        OutboxContentFormat.MessagePack => MessagePack,
        OutboxContentFormat.MemoryPack => MemoryPack,
        OutboxContentFormat.Raw => Raw,
        OutboxContentFormat.MessagePackNative => MessagePackNative,
        _ => OutboxWireText.Utf8(OutboxWireText.ContentType(null, null, format)),
    };
}

/// <summary>
/// New idea 7: every writer checks each id's time with <c>OutboxMessageIds.EnsureTimeOrdered</c>, which builds two
/// validated <see cref="DateTimeOffset"/> values per call. The arm does the same arithmetic on ticks. With one
/// <c>now</c> for the batch, as the EF interceptor's loop has it, the JIT can hoist the bounds out of the loop;
/// <see cref="NowPerId"/> gives every id its own <c>now</c>, as a unit of work's call per message has it.
/// </summary>
public class N07_TimeOrderedCheck : MicroBenchmark
{
    private const long MinUnixMs = 1_577_836_800_000, UnixEpochMs = 62_135_596_800_000;
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(1), MaxAge = TimeSpan.FromDays(7);
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 0, 0, 5, TimeSpan.Zero);
    private Guid[] _ids = null!;
    private DateTimeOffset[] _nows = null!;

    [Params(false, true)]
    public bool NowPerId { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _ids = Ids(Rows);
        _nows = [.. Enumerable.Range(0, Rows).Select(i => Now.AddMilliseconds(i))];
    }

    [Benchmark(Baseline = true)]
    public int Control()
    {
        if (NowPerId)
            for (var i = 0; i < _ids.Length; i++) EnsureOnDateTimeOffsets(_ids[i], _nows[i], Skew, MaxAge);
        else
            foreach (var id in _ids) EnsureOnDateTimeOffsets(id, Now, Skew, MaxAge);
        return _ids.Length;
    }

    [Benchmark]
    public int TickArithmetic()
    {
        if (NowPerId)
            for (var i = 0; i < _ids.Length; i++) EnsureOnTicks(_ids[i], _nows[i], Skew, MaxAge);
        else
            foreach (var id in _ids) EnsureOnTicks(id, Now, Skew, MaxAge);
        return _ids.Length;
    }

    // The library's check before it moved to ticks.
    private static void EnsureOnDateTimeOffsets(Guid id, DateTimeOffset now, TimeSpan maxClockSkew, TimeSpan? maxAge)
    {
        var ms = OutboxMessageIds.GetUnixMilliseconds(id);
        var floor = OutboxMessageIds.MinTimestamp.ToUnixTimeMilliseconds();
        if (maxAge is { } age) floor = Math.Max(floor, (now - age).ToUnixTimeMilliseconds());
        if (ms < floor || ms > (now + maxClockSkew).ToUnixTimeMilliseconds()) throw new ArgumentException("not time-ordered");
    }

    private static void EnsureOnTicks(Guid id, DateTimeOffset now, TimeSpan maxClockSkew, TimeSpan? maxAge)
    {
        var ms = OutboxMessageIds.GetUnixMilliseconds(id);
        var nowTicks = now.UtcTicks;
        var floor = maxAge is { } age ? Math.Max(MinUnixMs, (nowTicks - age.Ticks) / TimeSpan.TicksPerMillisecond - UnixEpochMs) : MinUnixMs;
        if (ms < floor || ms > (nowTicks + maxClockSkew.Ticks) / TimeSpan.TicksPerMillisecond - UnixEpochMs) throw new ArgumentException("not time-ordered");
    }
}

/// <summary>
/// New idea 8: <c>MessageTypeHelper.GetIdFromType&lt;T&gt;()</c> is a dictionary lookup by type for every enqueued
/// message. The arm keeps the id in a generic static field, with a generation so that clearing the registry still works.
/// </summary>
public class N08_TypeIdCache : MicroBenchmark
{
    private sealed record Sample(int Value);

    private static int s_generation = 1;

    private static class IdOf<T>
    {
        internal static long Packed;
    }

    [GlobalSetup]
    public void Setup() => MessageTypeHelper.Add(912_001, typeof(Sample));

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var sum = 0;
        for (var i = 0; i < Rows; i++) sum += Lookup<Sample>();
        return sum;
    }

    [Benchmark]
    public int GenericStatic()
    {
        var sum = 0;
        for (var i = 0; i < Rows; i++) sum += Cached<Sample>();
        return sum;
    }

    // A writer is generic over the event type and is not inlined into its caller.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Lookup<T>() => MessageTypeHelper.GetIdFromType(typeof(T)); // the library's GetIdFromType<T> before the field

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Cached<T>()
    {
        var packed = Volatile.Read(ref IdOf<T>.Packed);
        if ((int)(packed >> 32) == Volatile.Read(ref s_generation)) return (int)packed;
        var id = MessageTypeHelper.GetIdFromType(typeof(T));
        Volatile.Write(ref IdOf<T>.Packed, ((long)Volatile.Read(ref s_generation) << 32) | (uint)id);
        return id;
    }
}

/// <summary>
/// New idea 9: the JSON serializer took its writer from an object pool, which costs two compare-exchanges on a field
/// every producer thread shares. The arm keeps one parked writer per thread, keyed to the serializer instance whose options
/// it carries. Both are copies of SystemTextJsonOutboxSerializer's writer handling, before and after the change: the
/// library's writer options and the parking reset on return. One thread here, so the sharing itself is not shown.
/// </summary>
/// <remarks>
/// Measurement plan B14: with per-type serializers one thread can alternate between serializer instances, and the slot holds
/// one writer per thread, so the library creates a writer at each switch (the comment on its <c>t_writer</c> says so).
/// <c>ControlAlternating</c> and <c>ThreadSlotAlternating</c> serialize once with each of two instances (two slot keys, two
/// option sets: the defaults and <see cref="JsonSerializerDefaults.Web"/>) per operation, so every call switches instance;
/// the pool arm has one pool per instance, as the library had. micro.py judges <c>ThreadSlotAlternating</c> against
/// <c>ControlAlternating</c>, not against <c>Control</c>. A writer per switch shows as allocation in the alternating arm.
/// </remarks>
public class N09_JsonWriterSlot : MicroBenchmark
{
    private sealed record Order(Guid Id, string Customer, int Quantity, decimal Total);

    // The library's policy before N09: each serializer instance had a pool of writers with its options.
    private sealed class WriterPolicy(JsonWriterOptions options) : PooledObjectPolicy<Utf8JsonWriter>
    {
        public override Utf8JsonWriter Create() => new(ParkingBuffer.Instance, options);

        public override bool Return(Utf8JsonWriter writer)
        {
            try
            {
                writer.Reset(ParkingBuffer.Instance);
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    private sealed class ParkingBuffer : System.Buffers.IBufferWriter<byte>
    {
        public static readonly ParkingBuffer Instance = new();
        public void Advance(int count) => throw new InvalidOperationException("The parked JSON writer cannot be written to.");
        public Memory<byte> GetMemory(int sizeHint = 0) => throw new InvalidOperationException("The parked JSON writer cannot be written to.");
        public Span<byte> GetSpan(int sizeHint = 0) => throw new InvalidOperationException("The parked JSON writer cannot be written to.");
    }

    /// <summary>What one serializer instance holds for its writers: its options, its pool (before) and its slot key (after).</summary>
    private sealed class Instance
    {
        public Instance(JsonSerializerOptions options)
        {
            Options = options;
            WriterOptions = new JsonWriterOptions
            {
                Encoder = options.Encoder,
                Indented = options.WriteIndented,
                IndentCharacter = options.IndentCharacter,
                IndentSize = options.IndentSize,
                NewLine = options.NewLine,
                MaxDepth = options.MaxDepth,
                SkipValidation = true,
            };
            Pool = new DefaultObjectPool<Utf8JsonWriter>(new WriterPolicy(WriterOptions));
        }

        public JsonSerializerOptions Options { get; }
        public JsonWriterOptions WriterOptions { get; }
        public ObjectPool<Utf8JsonWriter> Pool { get; }
        public object SlotKey { get; } = new();
    }

    [ThreadStatic] private static Utf8JsonWriter? t_writer;
    [ThreadStatic] private static object? t_owner;
    private readonly Instance _first = new(JsonSerializerOptions.Default);
    private readonly Instance _second = new(new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private readonly System.Buffers.ArrayBufferWriter<byte> _buffer = new(1024);
    private readonly Order _order = new(Guid.CreateVersion7(), "Contoso", 3, 129.90m);

    [Benchmark(Baseline = true)]
    public int Control() => Pooled(_first);

    [Benchmark]
    public int ThreadSlot() => Slotted(_first);

    [Benchmark]
    public int ControlAlternating() => Pooled(_first) + Pooled(_second);

    [Benchmark]
    public int ThreadSlotAlternating() => Slotted(_first) + Slotted(_second);

    private int Pooled(Instance instance)
    {
        _buffer.ResetWrittenCount();
        var writer = instance.Pool.Get();
        try
        {
            writer.Reset(_buffer);
            JsonSerializer.Serialize(writer, _order, instance.Options);
        }
        finally { instance.Pool.Return(writer); }
        return _buffer.WrittenCount;
    }

    private int Slotted(Instance instance)
    {
        _buffer.ResetWrittenCount();
        var writer = Rent(instance, _buffer);
        try
        {
            JsonSerializer.Serialize(writer, _order, instance.Options);
        }
        finally { Return(instance, writer); }
        return _buffer.WrittenCount;
    }

    // The library's Rent and Return after N09.
    private static Utf8JsonWriter Rent(Instance instance, System.Buffers.IBufferWriter<byte> destination)
    {
        var writer = t_writer;
        if (writer is null || !ReferenceEquals(t_owner, instance.SlotKey)) return new Utf8JsonWriter(destination, instance.WriterOptions);
        t_writer = null;
        writer.Reset(destination);
        return writer;
    }

    private static void Return(Instance instance, Utf8JsonWriter writer)
    {
        try
        {
            writer.Reset(ParkingBuffer.Instance);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        t_owner = instance.SlotKey;
        t_writer = writer;
    }
}

/// <summary>New idea 11: the in-flight window reads <c>batch.Count</c> through the interface on every iteration.</summary>
public class N11_CountHoist : MicroBenchmark
{
    private OutboxMessageBatch _owner = null!;
    private IReadOnlyList<OutboxStoredMessage> _batch = null!;
    private readonly object? _error = null;

    [GlobalSetup]
    public void Setup()
    {
        _owner = OutboxMessageBatch.CopyFrom(Messages(Rows));
        // ! Only Count runs here. The wrapper is never saved or disposed.
        _batch = new NpgsqlOutboxReadBatch(null!, null!, _owner, null, null!, null!, OutboxReadLane.Fresh);
    }

    [GlobalCleanup]
    public void Cleanup() => _owner.Dispose();

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var batch = _batch;
        var started = 0;
        for (var index = 0; index < batch.Count && _error is null; index++) started += index & 1;
        return started;
    }

    [Benchmark]
    public int Hoisted()
    {
        var batch = _batch;
        var count = batch.Count;
        var started = 0;
        for (var index = 0; index < count && _error is null; index++) started += index & 1;
        return started;
    }
}

/// <summary>
/// New idea 12: a committed batch read the clock eight times for its phase durations, a rolled-back one nine; five instants
/// cover the same phases when a phase's end is the next one's start. One operation is 64 committed batches' worth of
/// readings: Control's rollback reading sits behind the saved flag, as in OutboxDispatcher before the change. The arm
/// keeps the same flag over its rollback duration, as the library now does.
/// </summary>
public class N12_PhaseTimestamps : MicroBenchmark
{
    private bool _saved = true;

    [Benchmark(Baseline = true)]
    public double Control()
    {
        double total = 0;
        for (var batch = 0; batch < 64; batch++)
        {
            var transaction = Stopwatch.GetTimestamp();
            total += Stopwatch.GetElapsedTime(transaction).TotalMilliseconds;
            var publish = Stopwatch.GetTimestamp();
            total += Stopwatch.GetElapsedTime(publish).TotalMilliseconds;
            var save = Stopwatch.GetTimestamp();
            total += Stopwatch.GetElapsedTime(save).TotalMilliseconds;
            var dispose = Stopwatch.GetTimestamp();
            if (!_saved) total += Stopwatch.GetElapsedTime(dispose).TotalMilliseconds;
            total += Stopwatch.GetElapsedTime(transaction).TotalMilliseconds;
        }
        return total;
    }

    [Benchmark]
    public double SharedInstants()
    {
        double total = 0;
        for (var batch = 0; batch < 64; batch++)
        {
            var transaction = Stopwatch.GetTimestamp();
            var readEnd = Stopwatch.GetTimestamp();
            total += Stopwatch.GetElapsedTime(transaction, readEnd).TotalMilliseconds;
            var publishEnd = Stopwatch.GetTimestamp();
            total += Stopwatch.GetElapsedTime(readEnd, publishEnd).TotalMilliseconds;
            var saveEnd = Stopwatch.GetTimestamp();
            total += Stopwatch.GetElapsedTime(publishEnd, saveEnd).TotalMilliseconds;
            var end = Stopwatch.GetTimestamp();
            if (!_saved) total += Stopwatch.GetElapsedTime(saveEnd, end).TotalMilliseconds;
            total += Stopwatch.GetElapsedTime(transaction, end).TotalMilliseconds;
        }
        return total;
    }
}

/// <summary>
/// New idea 13: every producer commit signals the in-process notifier, and a bounded channel takes its lock in
/// <c>TryWrite</c> even when it drops the write. The arm reads a pending flag first. One thread, a signal already pending.
/// </summary>
public class N13_NotifierPendingFlag : MicroBenchmark
{
    private sealed class Flagged
    {
        private readonly Channel<byte> _channel = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            AllowSynchronousContinuations = false,
        });
        private int _pending;

        internal void SignalNewMessages()
        {
            if (Volatile.Read(ref _pending) != 0 || Interlocked.Exchange(ref _pending, 1) != 0) return;
            _channel.Writer.TryWrite(0);
        }
    }

    // The library's notifier before the flag.
    private sealed class Unflagged
    {
        private readonly Channel<byte> _channel = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            AllowSynchronousContinuations = false,
        });

        internal void SignalNewMessages() => _channel.Writer.TryWrite(0);
    }

    private readonly Unflagged _notifier = new();
    private readonly Flagged _flagged = new();

    [Benchmark(Baseline = true)]
    public int Control()
    {
        for (var i = 0; i < Rows; i++) _notifier.SignalNewMessages();
        return Rows;
    }

    [Benchmark]
    public int PendingFlag()
    {
        for (var i = 0; i < Rows; i++) _flagged.SignalNewMessages();
        return Rows;
    }
}

/// <summary>A delivery waiter as the publishers have it: a reusable source that a later callback completes.</summary>
internal sealed class DeliverySource : IValueTaskSource<OutboxPublishResult>
{
    private ManualResetValueTaskSourceCore<OutboxPublishResult> _core;

    /// <param name="runContinuationsAsynchronously">
    /// True queues the waiting method's continuation to the thread pool on completion, as Dekaf's pooled produce result
    /// does, instead of running it inside <see cref="Complete"/>. <see cref="ManualResetValueTaskSourceCore{TResult}.Reset"/>
    /// keeps the setting.
    /// </param>
    internal DeliverySource(bool runContinuationsAsynchronously = false) =>
        _core.RunContinuationsAsynchronously = runContinuationsAsynchronously;

    internal ValueTask<OutboxPublishResult> WaitAsync() => new(this, _core.Version);
    internal void Complete() => _core.SetResult(OutboxPublishResult.Published);

    public OutboxPublishResult GetResult(short token)
    {
        try { return _core.GetResult(token); }
        finally { _core.Reset(); }
    }

    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}

/// <summary>
/// New idea 14: the Confluent Kafka publisher's <c>PublishAsync</c> is an async method that only awaits its waiter, which
/// already is the result. Sixteen sends start, suspend, are completed and are awaited, as the dispatcher's window does.
/// Control wraps the waiter in a pooled state machine; the arm returns the waiter's own task.
/// </summary>
public class N14_ForwardingStateMachine : MicroBenchmark
{
    internal const int InFlight = 16;
    private readonly DeliverySource[] _sources = [.. Enumerable.Range(0, InFlight).Select(_ => new DeliverySource())];
    private readonly ValueTask<OutboxPublishResult>[] _pending = new ValueTask<OutboxPublishResult>[InFlight];
    private readonly OutboxStoredMessage _message = Messages(1)[0];

    [Benchmark(Baseline = true)]
    public async Task<int> Control()
    {
        var published = 0;
        for (var batch = 0; batch < Rows / InFlight; batch++)
        {
            for (var i = 0; i < InFlight; i++) _pending[i] = Wrapped(_sources[i], _message);
            for (var i = 0; i < InFlight; i++) _sources[i].Complete();
            for (var i = 0; i < InFlight; i++) published += (await _pending[i]).Status == OutboxPublishStatus.Published ? 1 : 0;
        }
        return published;
    }

    [Benchmark]
    public async Task<int> WaiterIsThePublish()
    {
        var published = 0;
        for (var batch = 0; batch < Rows / InFlight; batch++)
        {
            for (var i = 0; i < InFlight; i++) _pending[i] = Direct(_sources[i], _message);
            for (var i = 0; i < InFlight; i++) _sources[i].Complete();
            for (var i = 0; i < InFlight; i++) published += (await _pending[i]).Status == OutboxPublishStatus.Published ? 1 : 0;
        }
        return published;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    internal static async ValueTask<OutboxPublishResult> Wrapped(DeliverySource source, OutboxStoredMessage message)
    {
        if (message.TypeId < 0) return OutboxPublishResult.Rejected("no type");
        return await source.WaitAsync();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ValueTask<OutboxPublishResult> Direct(DeliverySource source, OutboxStoredMessage message) =>
        message.TypeId < 0 ? new(OutboxPublishResult.Rejected("no type")) : source.WaitAsync();
}

/// <summary>
/// New idea 15: the NATS and AMQP 1.0 publishers run two pooled state machines per message, the outer one only to count
/// the send in and out around the inner one. Control nests them; the arm is one method with the count in its finally.
/// </summary>
public class N15_NestedStateMachines : MicroBenchmark
{
    private const int InFlight = N14_ForwardingStateMachine.InFlight;
    private readonly DeliverySource[] _sources = [.. Enumerable.Range(0, InFlight).Select(_ => new DeliverySource())];
    private readonly ValueTask<OutboxPublishResult>[] _pending = new ValueTask<OutboxPublishResult>[InFlight];
    private readonly OutboxStoredMessage _message = Messages(1)[0];
    private int _active;

    [Benchmark(Baseline = true)]
    public async Task<int> Control()
    {
        var published = 0;
        for (var batch = 0; batch < Rows / InFlight; batch++)
        {
            for (var i = 0; i < InFlight; i++) _pending[i] = Outer(_sources[i], _message);
            for (var i = 0; i < InFlight; i++) _sources[i].Complete();
            for (var i = 0; i < InFlight; i++) published += (await _pending[i]).Status == OutboxPublishStatus.Published ? 1 : 0;
        }
        return published + _active;
    }

    [Benchmark]
    public async Task<int> Merged()
    {
        var published = 0;
        for (var batch = 0; batch < Rows / InFlight; batch++)
        {
            for (var i = 0; i < InFlight; i++) _pending[i] = Counted(_sources[i], _message);
            for (var i = 0; i < InFlight; i++) _sources[i].Complete();
            for (var i = 0; i < InFlight; i++) published += (await _pending[i]).Status == OutboxPublishStatus.Published ? 1 : 0;
        }
        return published + _active;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    private async ValueTask<OutboxPublishResult> Outer(DeliverySource source, OutboxStoredMessage message)
    {
        Interlocked.Increment(ref _active);
        try { return await N14_ForwardingStateMachine.Wrapped(source, message); }
        finally { Interlocked.Decrement(ref _active); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    private async ValueTask<OutboxPublishResult> Counted(DeliverySource source, OutboxStoredMessage message)
    {
        Interlocked.Increment(ref _active);
        try
        {
            if (message.TypeId < 0) return OutboxPublishResult.Rejected("no type");
            return await source.WaitAsync();
        }
        finally { Interlocked.Decrement(ref _active); }
    }
}

/// <summary>
/// New idea 16: the Confluent Kafka publisher's in-flight bookkeeping per message: a hash set add and remove and three
/// lock round trips. The arm keeps the set as a list with each waiter's slot in the waiter, and counts outside the lock.
/// </summary>
public class N16_InFlightBookkeeping : MicroBenchmark
{
    private sealed class Waiter
    {
        internal int Slot = -1;
    }

    private readonly Lock _gate = new();
    private readonly HashSet<Waiter> _inFlight = [];
    private readonly List<Waiter> _inFlightList = [];
    private readonly Waiter[] _waiters = [.. Enumerable.Range(0, 16).Select(_ => new Waiter())];
    private int _producing;

    [Benchmark(Baseline = true)]
    public int Control()
    {
        for (var i = 0; i < Rows; i++)
        {
            var waiter = _waiters[i & 15];
            lock (_gate)
            {
                _inFlight.Add(waiter);
                _producing++;
            }
            lock (_gate) _producing--;
            lock (_gate) _inFlight.Remove(waiter);
        }
        return _inFlight.Count + _producing;
    }

    [Benchmark]
    public int SlotList()
    {
        for (var i = 0; i < Rows; i++)
        {
            var waiter = _waiters[i & 15];
            lock (_gate)
            {
                waiter.Slot = _inFlightList.Count;
                _inFlightList.Add(waiter);
                Interlocked.Increment(ref _producing);
            }
            Interlocked.Decrement(ref _producing);
            lock (_gate)
            {
                var last = _inFlightList[^1];
                _inFlightList[last.Slot = waiter.Slot] = last;
                _inFlightList.RemoveAt(_inFlightList.Count - 1);
                waiter.Slot = -1;
            }
        }
        return _inFlightList.Count + _producing;
    }
}

/// <summary>
/// New idea 17: the RabbitMQ publisher takes its publisher-wide lock to count each send in and out. The arm counts with
/// interlocked operations and reads a gate flag. One thread, so the lock's contention between lanes is not shown.
/// </summary>
public class N17_SendGate : MicroBenchmark
{
    private readonly Lock _gate = new();
    private int _active, _gated;
    private bool _disposed;

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var entered = 0;
        for (var i = 0; i < Rows; i++)
        {
            lock (_gate)
            {
                if (_disposed) continue;
                _active++;
            }
            entered++;
            lock (_gate) _active--;
        }
        return entered + _active;
    }

    [Benchmark]
    public int CountThenCheck()
    {
        var entered = 0;
        for (var i = 0; i < Rows; i++)
        {
            Interlocked.Increment(ref _active);
            if (Volatile.Read(ref _gated) == 0) entered++;
            Interlocked.Decrement(ref _active);
        }
        return entered + _active;
    }
}

/// <summary>
/// New idea 18: the RabbitMQ channel keeps its unconfirmed sends in a dictionary keyed by sequence number. The numbers are
/// consecutive, so the arm indexes a ring with the low bits and checks the waiter's own number.
/// </summary>
public class N18_PendingConfirms : MicroBenchmark
{
    private sealed class Waiter
    {
        internal ulong Sequence;
    }

    private const int InFlight = 16;
    private readonly Dictionary<ulong, Waiter> _pending = [];
    private readonly Waiter?[] _ring = new Waiter?[64];
    private readonly Waiter[] _waiters = [.. Enumerable.Range(0, InFlight).Select(_ => new Waiter())];
    private ulong _next = 1;

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var confirmed = 0;
        for (var batch = 0; batch < Rows / InFlight; batch++)
        {
            var first = _next;
            for (var i = 0; i < InFlight; i++)
            {
                var waiter = _waiters[i];
                waiter.Sequence = _next++;
                _pending.Add(waiter.Sequence, waiter);
            }
            for (var tag = first; tag < _next; tag++)
                if (_pending.Remove(tag, out _)) confirmed++;
        }
        return confirmed;
    }

    [Benchmark]
    public int SequenceRing()
    {
        var confirmed = 0;
        var mask = (ulong)(_ring.Length - 1);
        for (var batch = 0; batch < Rows / InFlight; batch++)
        {
            var first = _next;
            for (var i = 0; i < InFlight; i++)
            {
                var waiter = _waiters[i];
                waiter.Sequence = _next++;
                _ring[waiter.Sequence & mask] = waiter;
            }
            for (var tag = first; tag < _next; tag++)
            {
                ref var slot = ref _ring[tag & mask];
                if (slot is not { } waiter || waiter.Sequence != tag) continue;
                slot = null;
                confirmed++;
            }
        }
        return confirmed;
    }
}
