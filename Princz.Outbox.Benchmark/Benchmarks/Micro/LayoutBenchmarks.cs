using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>The dispatcher's private outcome slot before and after audit item 4. Copies: the originals are private.</summary>
internal readonly record struct WideOutcome(byte State, string? Error, TimeSpan? RetryAfter = null);

[StructLayout(LayoutKind.Auto)]
internal readonly struct PackedOutcome(byte state, string? error, TimeSpan? retryAfter = null)
{
    private readonly long _retryTicks = retryAfter.GetValueOrDefault().Ticks;
    private readonly bool _hasRetryAfter = retryAfter.HasValue;

    internal byte State { get; } = state;
    internal string? Error { get; } = error;
    internal TimeSpan? RetryAfter => _hasRetryAfter ? TimeSpan.FromTicks(_retryTicks) : null;
}

/// <summary>The batch's private descriptor before and after audit item 7. Copies: the original is private.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct AutoDescriptor(Guid Id, int TypeId, int Offset, int Length, int TraceParentLength,
    int RetryCount, OutboxContentFormat Format, OutboxContentEncoding Encoding, Guid? CorrelationId);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct SequentialDescriptor(Guid Id, int TypeId, int Offset, int Length, int TraceParentLength,
    int RetryCount, OutboxContentFormat Format, OutboxContentEncoding Encoding, Guid? CorrelationId);

internal static class Layout
{
    /// <summary>A layout benchmark measures nothing if the runtime lays the copies out differently, so it fails instead.</summary>
    internal static void Require<T>(int bytes)
    {
        if (Unsafe.SizeOf<T>() != bytes) throw new InvalidOperationException($"{typeof(T).Name} is {Unsafe.SizeOf<T>()} bytes here, not {bytes}.");
    }
}

/// <summary>
/// Audit item 4: one batch through the outcome array. Every slot is written by a publish, read by the classification, and
/// cleared when the array goes back to the pool. One slot in sixteen failed with a retry hint.
/// </summary>
public class M04_PackedPublishResult : MicroBenchmark
{
    private const byte Published = 1, Failed = 2;
    private static readonly TimeSpan Hint = TimeSpan.FromSeconds(5);
    private readonly WideOutcome[] _wide = new WideOutcome[Rows];
    private readonly PackedOutcome[] _packed = new PackedOutcome[Rows];

    [GlobalSetup]
    public void Setup()
    {
        Layout.Require<WideOutcome>(32);
        Layout.Require<PackedOutcome>(24);
    }

    [Benchmark(Baseline = true)]
    public long Control()
    {
        var outcomes = _wide;
        for (var i = 0; i < outcomes.Length; i++)
            outcomes[i] = i % 16 == 15 ? new WideOutcome(Failed, "broker said no", Hint) : new WideOutcome(Published, null);
        long sum = 0;
        for (var i = 0; i < outcomes.Length; i++)
        {
            ref readonly var outcome = ref outcomes[i];
            if (outcome.State == Published) sum++;
            else sum += outcome.Error!.Length + (outcome.RetryAfter is { } hint ? hint.Ticks : 0);
        }
        Array.Clear(outcomes);
        return sum;
    }

    [Benchmark]
    public long Packed()
    {
        var outcomes = _packed;
        for (var i = 0; i < outcomes.Length; i++)
            outcomes[i] = i % 16 == 15 ? new PackedOutcome(Failed, "broker said no", Hint) : new PackedOutcome(Published, null);
        long sum = 0;
        for (var i = 0; i < outcomes.Length; i++)
        {
            ref readonly var outcome = ref outcomes[i];
            if (outcome.State == Published) sum++;
            else sum += outcome.Error!.Length + (outcome.RetryAfter is { } hint ? hint.Ticks : 0);
        }
        Array.Clear(outcomes);
        return sum;
    }
}

/// <summary>Audit item 6: enumerating 96-byte messages by value and by readonly reference.</summary>
public class M06_RefReadonlyEnumeration : MicroBenchmark
{
    private OutboxStoredMessage[] _messages = null!;

    [GlobalSetup]
    public void Setup()
    {
        Layout.Require<OutboxStoredMessage>(96);
        _messages = Messages(Rows);
    }

    [Benchmark(Baseline = true)]
    public long Control()
    {
        long sum = 0;
        foreach (var message in _messages.AsSpan())
            sum += message.Content.Length + message.TraceParent.Length + message.RetryCount + message.TypeId;
        return sum;
    }

    /// <summary>A second copy of Control: the A/A arm that calibrates what the host can show.</summary>
    [Benchmark]
    public long ControlAgain()
    {
        long sum = 0;
        foreach (var message in _messages.AsSpan())
            sum += message.Content.Length + message.TraceParent.Length + message.RetryCount + message.TypeId;
        return sum;
    }

    [Benchmark]
    public long RefReadonly()
    {
        long sum = 0;
        foreach (ref readonly var message in _messages.AsSpan())
            sum += message.Content.Length + message.TraceParent.Length + message.RetryCount + message.TypeId;
        return sum;
    }
}

/// <summary>Audit item 7: a batch's descriptors written once and read once, 64 bytes each against 60.</summary>
public class M07_DescriptorLayout : MicroBenchmark
{
    private Guid[] _ids = null!;
    private readonly AutoDescriptor[] _auto = new AutoDescriptor[Rows];
    private readonly SequentialDescriptor[] _sequential = new SequentialDescriptor[Rows];

    [GlobalSetup]
    public void Setup()
    {
        Layout.Require<AutoDescriptor>(64);
        Layout.Require<SequentialDescriptor>(60);
        _ids = Ids(Rows);
    }

    [Benchmark(Baseline = true)]
    public long Control()
    {
        var descriptors = _auto;
        var written = 0;
        for (var i = 0; i < descriptors.Length; i++)
        {
            descriptors[i] = new AutoDescriptor(_ids[i], i & 7, written, 64, 0, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None, null);
            written += 64;
        }
        long sum = 0;
        for (var i = 0; i < descriptors.Length; i++)
        {
            ref readonly var descriptor = ref descriptors[i];
            sum += descriptor.Offset + descriptor.Length + descriptor.TraceParentLength + descriptor.TypeId;
        }
        return sum;
    }

    [Benchmark]
    public long Sequential()
    {
        var descriptors = _sequential;
        var written = 0;
        for (var i = 0; i < descriptors.Length; i++)
        {
            descriptors[i] = new SequentialDescriptor(_ids[i], i & 7, written, 64, 0, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None, null);
            written += 64;
        }
        long sum = 0;
        for (var i = 0; i < descriptors.Length; i++)
        {
            ref readonly var descriptor = ref descriptors[i];
            sum += descriptor.Offset + descriptor.Length + descriptor.TraceParentLength + descriptor.TypeId;
        }
        return sum;
    }
}

/// <summary>Audit item 10: a failed row's retry entry, built from three indexer reads or from one.</summary>
public class M10_FailedRowFetch : MicroBenchmark
{
    private static readonly TimeSpan[] Intervals = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)];
    private OutboxMessageBatch _owner = null!;
    private IReadOnlyList<OutboxStoredMessage> _batch = null!;
    private readonly OutboxRetry[] _failures = new OutboxRetry[Rows];

    [GlobalSetup]
    public void Setup() => _batch = _owner = OutboxMessageBatch.CopyFrom(Messages(Rows));

    [GlobalCleanup]
    public void Cleanup() => _owner.Dispose();

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var batch = _batch;
        var failed = 0;
        for (var i = 0; i < batch.Count; i++)
        {
            TimeSpan? retryAfter = OutboxDispatcher.RetryAfter(batch[i].RetryCount, Intervals);
            _failures[failed++] = new OutboxRetry(batch[i].Id, batch[i].RetryCount, "broker said no", retryAfter);
        }
        return failed;
    }

    [Benchmark]
    public int FetchOnce()
    {
        var batch = _batch;
        var failed = 0;
        for (var i = 0; i < batch.Count; i++)
        {
            var message = batch[i];
            TimeSpan? retryAfter = OutboxDispatcher.RetryAfter(message.RetryCount, Intervals);
            _failures[failed++] = new OutboxRetry(message.Id, message.RetryCount, "broker said no", retryAfter);
        }
        return failed;
    }
}

/// <summary>
/// Audit item 20: the public retry row with its nullable delay (48 bytes) against ticks and a flag (40 bytes), written,
/// read and cleared as the dispatcher's failure array is.
/// </summary>
public class M20_NullableDurationRetry : MicroBenchmark
{
    [StructLayout(LayoutKind.Auto)]
    private readonly struct PackedRetry(Guid id, int retryCount, string error, TimeSpan? retryAfter)
    {
        private readonly long _retryTicks = retryAfter.GetValueOrDefault().Ticks;
        private readonly bool _hasRetryAfter = retryAfter.HasValue;

        internal Guid Id { get; } = id;
        internal int RetryCount { get; } = retryCount;
        internal string Error { get; } = error;
        internal TimeSpan? RetryAfter => _hasRetryAfter ? TimeSpan.FromTicks(_retryTicks) : null;
    }

    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(5);
    private Guid[] _ids = null!;
    private readonly OutboxRetry[] _wide = new OutboxRetry[Rows];
    private readonly PackedRetry[] _packed = new PackedRetry[Rows];

    [GlobalSetup]
    public void Setup()
    {
        Layout.Require<OutboxRetry>(48);
        Layout.Require<PackedRetry>(40);
        _ids = Ids(Rows);
    }

    [Benchmark(Baseline = true)]
    public long Control()
    {
        var failures = _wide;
        for (var i = 0; i < failures.Length; i++)
            failures[i] = new OutboxRetry(_ids[i], i & 3, "broker said no", i % 4 == 3 ? null : Delay);
        long sum = 0;
        foreach (ref readonly var failure in failures.AsSpan())
            sum += failure.RetryCount + failure.Error.Length + (failure.RetryAfter is { } delay ? delay.Ticks : 0);
        failures.AsSpan().Clear();
        return sum;
    }

    /// <summary>A second copy of Control: the A/A arm that calibrates what the host can show.</summary>
    [Benchmark]
    public long ControlAgain()
    {
        var failures = _wide;
        for (var i = 0; i < failures.Length; i++)
            failures[i] = new OutboxRetry(_ids[i], i & 3, "broker said no", i % 4 == 3 ? null : Delay);
        long sum = 0;
        foreach (ref readonly var failure in failures.AsSpan())
            sum += failure.RetryCount + failure.Error.Length + (failure.RetryAfter is { } delay ? delay.Ticks : 0);
        failures.AsSpan().Clear();
        return sum;
    }

    [Benchmark]
    public long Packed()
    {
        var failures = _packed;
        for (var i = 0; i < failures.Length; i++)
            failures[i] = new PackedRetry(_ids[i], i & 3, "broker said no", i % 4 == 3 ? null : Delay);
        long sum = 0;
        foreach (ref readonly var failure in failures.AsSpan())
            sum += failure.RetryCount + failure.Error.Length + (failure.RetryAfter is { } delay ? delay.Ticks : 0);
        failures.AsSpan().Clear();
        return sum;
    }
}

/// <summary>
/// Audit item 24: the Dekaf publisher's hand-over result (a ValueTask and a publish result, 48 bytes) returned as one
/// value against two out values. Neither callee is inlined, as the real one is too large to be.
/// </summary>
public class M24_SplitAppendResult : MicroBenchmark
{
    private readonly struct Appended(ValueTask pending, OutboxPublishResult result)
    {
        internal ValueTask Pending => pending;
        internal OutboxPublishResult Result => result;
    }

    private readonly object _waiter = new();

    [GlobalSetup]
    public void Setup() => Layout.Require<Appended>(48);

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var refused = 0;
        for (var i = 0; i < Rows; i++)
        {
            var appended = Fire(i);
            if (!appended.Pending.IsCompletedSuccessfully || appended.Result.Status != OutboxPublishStatus.Published) refused++;
        }
        return refused;
    }

    [Benchmark]
    public int OutValues()
    {
        var refused = 0;
        for (var i = 0; i < Rows; i++)
        {
            var waiter = TryFire(i, out var append, out var refusal);
            if (waiter is null || !append.IsCompletedSuccessfully) refused += refusal.Status != OutboxPublishStatus.Published ? 1 : 0;
        }
        return refused;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Appended Fire(int index) =>
        index % 16 == 15 ? new Appended(default, OutboxPublishResult.Failed("refused")) : new Appended(default, OutboxPublishResult.Published);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object? TryFire(int index, out ValueTask append, out OutboxPublishResult refusal)
    {
        append = default;
        if (index % 16 == 15)
        {
            refusal = OutboxPublishResult.Failed("refused");
            return null;
        }
        refusal = default;
        return _waiter;
    }
}

/// <summary>
/// New idea 2: the save copies every id of its batch, and each <c>GetId</c> call checks that the batch is live and the
/// index in range. The arm checks once and copies the ids in one loop.
/// </summary>
public class N02_BulkIdCopy : MicroBenchmark
{
    private sealed class Batch(SequentialDescriptor[] descriptors)
    {
        private int _released;

        internal int Count => descriptors.Length;

        internal Guid GetId(int index)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _released) != 0, this);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
            return descriptors[index].Id;
        }

        internal void CopyIdsTo(Span<Guid> destination)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _released) != 0, this);
            var source = descriptors.AsSpan(0, Count);
            destination = destination[..source.Length];
            for (var i = 0; i < source.Length; i++) destination[i] = source[i].Id;
        }
    }

    private const int BatchSize = 100;
    private Batch _batch = null!;
    private readonly Guid[] _owned = new Guid[BatchSize];

    [GlobalSetup]
    public void Setup() => _batch = new Batch([.. Ids(BatchSize).Select(id =>
        new SequentialDescriptor(id, 1, 0, 64, 0, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None, null))]);

    [Benchmark(Baseline = true, OperationsPerInvoke = Repeats)]
    public Guid Control()
    {
        var owned = _owned.AsSpan();
        for (var repeat = 0; repeat < Repeats; repeat++)
            for (var i = 0; i < owned.Length; i++) owned[i] = _batch.GetId(i);
        return owned[^1];
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public Guid BulkCopy()
    {
        var owned = _owned.AsSpan();
        for (var repeat = 0; repeat < Repeats; repeat++) _batch.CopyIdsTo(owned);
        return owned[^1];
    }
}

/// <summary>
/// New idea 3: the dispatcher returns its outcome array with <c>clearArray: true</c>, which clears the whole rented array.
/// The pool hands out at least 16 slots, so a batch of one clears sixteen. The arm clears the slots the batch used.
/// </summary>
public class N03_ClearUsedOutcomes : MicroBenchmark
{
    [Params(1, 100)]
    public int Count { get; set; }

    [Benchmark(Baseline = true, OperationsPerInvoke = Repeats)]
    public int Control()
    {
        var length = 0;
        for (var repeat = 0; repeat < Repeats; repeat++)
        {
            var outcomes = ArrayPool<PackedOutcome>.Shared.Rent(Count);
            for (var i = 0; i < Count; i++) outcomes[i] = new PackedOutcome(2, "broker said no");
            length += outcomes.Length;
            ArrayPool<PackedOutcome>.Shared.Return(outcomes, clearArray: true);
        }
        return length;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public int ClearUsed()
    {
        var length = 0;
        for (var repeat = 0; repeat < Repeats; repeat++)
        {
            var outcomes = ArrayPool<PackedOutcome>.Shared.Rent(Count);
            for (var i = 0; i < Count; i++) outcomes[i] = new PackedOutcome(2, "broker said no");
            length += outcomes.Length;
            outcomes.AsSpan(0, Count).Clear();
            ArrayPool<PackedOutcome>.Shared.Return(outcomes);
        }
        return length;
    }
}
