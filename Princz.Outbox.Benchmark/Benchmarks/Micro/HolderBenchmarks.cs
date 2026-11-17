using System.Buffers;
using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// Audit item 3: the waiter references of one batch. Control rents a slot per row, as the RabbitMQ and both Kafka
/// publishers do; the arm rents a slot per in-flight send and reuses it, as the NATS publisher does. Only the array work
/// is here: the ring's bookkeeping for late callbacks and cancellation is not, so this is the gain's upper bound.
/// </summary>
public class M03_WaiterArrayWindow : MicroBenchmark
{
    private const int Window = 16;
    private readonly object _waiter = new();

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var waiters = ArrayPool<object?>.Shared.Rent(Rows);
        var live = 0;
        for (var i = 0; i < Rows; i++)
        {
            waiters[i] = _waiter;
            if (waiters[i] is not null) live++;
        }
        waiters.AsSpan(0, Rows).Clear();
        ArrayPool<object?>.Shared.Return(waiters);
        return live;
    }

    [Benchmark]
    public int WindowSized()
    {
        var waiters = ArrayPool<object?>.Shared.Rent(Window);
        var live = 0;
        for (var i = 0; i < Rows; i++)
        {
            var slot = i % Window;
            waiters[slot] = _waiter;
            if (waiters[slot] is not null) live++;
        }
        waiters.AsSpan(0, Window).Clear();
        ArrayPool<object?>.Shared.Return(waiters);
        return live;
    }

    /// <summary>The same ring with a power-of-two size and a mask, which takes the division out of the loop.</summary>
    [Benchmark]
    public int WindowMasked()
    {
        var waiters = ArrayPool<object?>.Shared.Rent(Window);
        const int mask = Window - 1;
        var live = 0;
        for (var i = 0; i < Rows; i++)
        {
            waiters[i & mask] = _waiter;
            if (waiters[i & mask] is not null) live++;
        }
        waiters.AsSpan(0, Window).Clear();
        ArrayPool<object?>.Shared.Return(waiters);
        return live;
    }

    /// <summary>
    /// The half-measure for the two Kafka publishers, which null a slot when they read it: the row-sized array stays, and
    /// the final clear covers only the sends still in flight, none on a normal exit.
    /// </summary>
    [Benchmark]
    public int ClearLiveOnly()
    {
        var waiters = ArrayPool<object?>.Shared.Rent(Rows);
        var live = 0;
        for (var i = 0; i < Rows; i++)
        {
            waiters[i] = _waiter;
            if (waiters[i] is not null) live++;
            waiters[i] = null;
        }
        ArrayPool<object?>.Shared.Return(waiters);
        return live;
    }
}

/// <summary>
/// Audit item 5: binding one producer batch to its cached insert commands. Control keeps a holder object per command, the
/// arm keeps the holder's references inline in the list. Real Npgsql parameters, no connection. Both arms keep the
/// buffer's growth check, which the cached batch never takes.
/// </summary>
public class M05_InsertHolders : MicroBenchmark
{
    private const int BatchRows = 128;

    private sealed class InsertObject
    {
        internal readonly NpgsqlParameter<Guid> Id = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
        internal readonly NpgsqlParameter<int> Type = new() { NpgsqlDbType = NpgsqlDbType.Integer };
        internal readonly NpgsqlParameter<short> Format = new() { NpgsqlDbType = NpgsqlDbType.Smallint };
        internal readonly NpgsqlParameter<short> Encoding = new() { NpgsqlDbType = NpgsqlDbType.Smallint };
        internal readonly NpgsqlParameter<Guid?> Correlation = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
        internal readonly NpgsqlParameter<string?> TraceParent = new() { NpgsqlDbType = NpgsqlDbType.Text };
        internal readonly NpgsqlParameter<ReadOnlyMemory<byte>> Content = new() { NpgsqlDbType = NpgsqlDbType.Bytea };
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly struct InsertValue
    {
        internal readonly NpgsqlParameter<Guid> Id = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
        internal readonly NpgsqlParameter<int> Type = new() { NpgsqlDbType = NpgsqlDbType.Integer };
        internal readonly NpgsqlParameter<short> Format = new() { NpgsqlDbType = NpgsqlDbType.Smallint };
        internal readonly NpgsqlParameter<short> Encoding = new() { NpgsqlDbType = NpgsqlDbType.Smallint };
        internal readonly NpgsqlParameter<Guid?> Correlation = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
        internal readonly NpgsqlParameter<string?> TraceParent = new() { NpgsqlDbType = NpgsqlDbType.Text };
        internal readonly NpgsqlParameter<ReadOnlyMemory<byte>> Content = new() { NpgsqlDbType = NpgsqlDbType.Bytea };

        public InsertValue() { }
    }

    private readonly record struct Row(Guid MessageId, int TypeId, short Encoding, int Offset, int Size);

    private readonly List<InsertObject> _objects = [];
    private readonly List<InsertValue> _values = [];
    private Row[] _rows = null!;
    private ReadOnlyMemory<byte> _content;

    [GlobalSetup]
    public void Setup()
    {
        var ids = Ids(BatchRows);
        _rows = [.. ids.Select((id, i) => new Row(id, 1 + i % 8, 0, i * 64, 64))];
        _content = new byte[BatchRows * 64];
        for (var i = 0; i < BatchRows; i++)
        {
            _objects.Add(new InsertObject());
            _values.Add(new InsertValue());
        }
    }

    [Benchmark(Baseline = true)]
    public int Control()
    {
        ReadOnlySpan<Row> rows = _rows;
        while (_objects.Count < rows.Length) _objects.Add(new InsertObject());
        for (var i = 0; i < rows.Length; i++)
        {
            var insert = _objects[i];
            var row = rows[i];
            insert.Id.TypedValue = row.MessageId;
            insert.Type.TypedValue = row.TypeId;
            insert.Format.TypedValue = 1;
            insert.Encoding.TypedValue = row.Encoding;
            insert.Correlation.TypedValue = null;
            insert.TraceParent.TypedValue = null;
            insert.Content.TypedValue = _content.Slice(row.Offset, row.Size);
        }
        return rows.Length;
    }

    [Benchmark]
    public int InlineHolders()
    {
        ReadOnlySpan<Row> rows = _rows;
        while (_values.Count < rows.Length) _values.Add(new InsertValue());
        var inserts = CollectionsMarshal.AsSpan(_values)[..rows.Length];
        for (var i = 0; i < inserts.Length; i++)
        {
            ref readonly var insert = ref inserts[i];
            ref readonly var row = ref rows[i];
            insert.Id.TypedValue = row.MessageId;
            insert.Type.TypedValue = row.TypeId;
            insert.Format.TypedValue = 1;
            insert.Encoding.TypedValue = row.Encoding;
            insert.Correlation.TypedValue = null;
            insert.TraceParent.TypedValue = null;
            insert.Content.TypedValue = _content.Slice(row.Offset, row.Size);
        }
        return rows.Length;
    }
}

/// <summary>
/// Audit item 11: a Dekaf delivery waiter and its header state, as two objects or as one. The saving is one allocation
/// each time the pool grows or a failed receive renews a waiter, so read the allocated bytes.
/// </summary>
public class M11_HeaderStateEmbedding : MicroBenchmark
{
    private sealed class HeaderObject
    {
        internal byte[]? TraceBuffer;
        internal int Count;
    }

    private struct HeaderValue
    {
        internal byte[]? TraceBuffer;
        internal int Count;
    }

    private sealed class WaiterWithObject
    {
        internal readonly HeaderObject Headers = new();
        internal int Index;
    }

    private sealed class WaiterWithValue
    {
        internal HeaderValue Headers;
        internal int Index;
    }

    private readonly object?[] _created = new object?[64];

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var count = 0;
        for (var i = 0; i < _created.Length; i++)
        {
            var waiter = new WaiterWithObject { Index = i };
            waiter.Headers.Count = i;
            _created[i] = waiter;
            count += waiter.Headers.Count;
        }
        return count;
    }

    [Benchmark]
    public int Embedded()
    {
        var count = 0;
        for (var i = 0; i < _created.Length; i++)
        {
            var waiter = new WaiterWithValue { Index = i };
            waiter.Headers.Count = i;
            _created[i] = waiter;
            count += waiter.Headers.Count;
        }
        return count;
    }
}

/// <summary>
/// Audit item 12: what a capped free list with live tracking costs per rent and recycle. The arm is expected to be
/// slower; its gain is bounded retention after a burst, which no timing shows. This case prices the policy.
/// </summary>
public class M12_IdleCapBookkeeping : MicroBenchmark
{
    private const int InFlight = 16, RetainedLimit = 64;
    private readonly Lock _gate = new();
    private readonly Stack<object> _free = new();
    private readonly HashSet<object> _active = [];
    private readonly object[] _rented = new object[InFlight];

    [GlobalSetup]
    public void Setup()
    {
        for (var i = 0; i < InFlight; i++) _free.Push(new object());
    }

    [Benchmark(Baseline = true)]
    public int Control()
    {
        for (var i = 0; i < Rows; i++)
        {
            var slot = i % InFlight;
            lock (_gate) _rented[slot] = _free.Pop();
            lock (_gate) _free.Push(_rented[slot]);
        }
        return _free.Count;
    }

    [Benchmark]
    public int CappedAndTracked()
    {
        for (var i = 0; i < Rows; i++)
        {
            var slot = i % InFlight;
            lock (_gate)
            {
                _rented[slot] = _free.Pop();
                _active.Add(_rented[slot]);
            }
            lock (_gate)
            {
                _active.Remove(_rented[slot]);
                if (_free.Count < RetainedLimit) _free.Push(_rented[slot]);
            }
        }
        return _free.Count;
    }
}

/// <summary>Audit item 13: reading a RabbitMQ channel slot through an object per slot or from the array cell itself.</summary>
public class M13_ChannelSlots : MicroBenchmark
{
    private const int Channels = 16;

    private sealed class SlotObject
    {
        internal object? Current = new();
        internal readonly SemaphoreSlim Replacing = new(1, 1);
    }

    private struct SlotValue
    {
        internal object? Current;
        internal SemaphoreSlim Replacing;
    }

    private readonly SlotObject[] _objects = [.. Enumerable.Range(0, Channels).Select(_ => new SlotObject())];
    private readonly SlotValue[] _values = [.. Enumerable.Range(0, Channels).Select(_ => new SlotValue { Current = new object(), Replacing = new SemaphoreSlim(1, 1) })];

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var open = 0;
        for (var i = 0; i < Rows; i++)
        {
            var slot = _objects[i % Channels];
            if (Volatile.Read(ref slot.Current) is not null && slot.Replacing.CurrentCount == 1) open++;
        }
        return open;
    }

    [Benchmark]
    public int ValueSlots()
    {
        var open = 0;
        for (var i = 0; i < Rows; i++)
        {
            ref var slot = ref _values[i % Channels];
            if (Volatile.Read(ref slot.Current) is not null && slot.Replacing.CurrentCount == 1) open++;
        }
        return open;
    }
}

/// <summary>Audit item 14: the events one SaveChanges queues on a bound context, as a node object each or as list entries.</summary>
public class M14_PendingEventEntries : MicroBenchmark
{
    private const int Events = 16;

    private sealed class PendingObject(Type type, object @event, Guid id, string? traceParent)
    {
        internal Type Type => type;
        internal object Event => @event;
        internal Guid Id => id;
        internal string? TraceParent => traceParent;
    }

    private readonly record struct PendingValue(Type Type, object Event, Guid Id, string? TraceParent);

    private readonly List<PendingObject> _objects = new(Events);
    private readonly List<PendingValue> _values = new(Events);
    private readonly object _event = new();
    private Guid[] _ids = null!;

    [GlobalSetup]
    public void Setup() => _ids = Ids(Events);

    [Benchmark(Baseline = true, OperationsPerInvoke = Repeats)]
    public int Control()
    {
        var claimed = 0;
        for (var repeat = 0; repeat < Repeats; repeat++)
        {
            for (var i = 0; i < Events; i++) _objects.Add(new PendingObject(typeof(object), _event, _ids[i], null));
            foreach (var pending in _objects) claimed += pending.Id == _ids[0] ? 1 : 0;
            _objects.Clear();
        }
        return claimed;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public int ValueEntries()
    {
        var claimed = 0;
        for (var repeat = 0; repeat < Repeats; repeat++)
        {
            for (var i = 0; i < Events; i++) _values.Add(new PendingValue(typeof(object), _event, _ids[i], null));
            foreach (ref readonly var pending in CollectionsMarshal.AsSpan(_values)) claimed += pending.Id == _ids[0] ? 1 : 0;
            _values.Clear();
        }
        return claimed;
    }
}

/// <summary>
/// Audit item 15: one page of dead-letter rows for an administrator, as record objects or as record values. The store reads
/// a new error string for every row, so every arm allocates one. Control and <c>ValueRows</c> grow the list by doubling,
/// as GetDeadLettersAsync did before M15; <c>Presized</c> reserves <c>Math.Min(limit, 256)</c> rows first, as it does now.
/// </summary>
public class M15_DeadLetterRows : MicroBenchmark
{
    // The library type before M15, kept so Control still measures the old record class.
    private sealed record DeadLetterObject(Guid Id, int TypeId, int RetryCount, string? Error, DateTime FailedOnUtc);

    private readonly record struct DeadLetterValue(Guid Id, int TypeId, int RetryCount, string? Error, DateTime FailedOnUtc);

    private static readonly DateTime FailedOn = new(2026, 11, 16, 0, 0, 0, DateTimeKind.Utc);
    private static readonly char[] Error = "broker said no".ToCharArray();
    private Guid[] _ids = null!;

    [GlobalSetup]
    public void Setup() => _ids = Ids(Rows);

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var rows = new List<DeadLetterObject>();
        for (var i = 0; i < Rows; i++) rows.Add(new DeadLetterObject(_ids[i], i & 7, 5, new string(Error), FailedOn));
        return rows.Count;
    }

    [Benchmark]
    public int ValueRows()
    {
        var rows = new List<DeadLetterValue>();
        for (var i = 0; i < Rows; i++) rows.Add(new DeadLetterValue(_ids[i], i & 7, 5, new string(Error), FailedOn));
        return rows.Count;
    }

    [Benchmark]
    public int Presized()
    {
        var rows = new List<DeadLetterValue>(Math.Min(Rows, 256));
        for (var i = 0; i < Rows; i++) rows.Add(new DeadLetterValue(_ids[i], i & 7, 5, new string(Error), FailedOn));
        return rows.Count;
    }
}

/// <summary>
/// Audit item 16: one maintenance pass over the partition catalog without its SQL. Control changes each pair's object in
/// place; the arm stores values, walks a snapshot of the keys and writes each pair back.
/// </summary>
public class M16_PartitionPairs : MicroBenchmark
{
    private sealed class PairObject
    {
        internal bool Attached, Indexed;
    }

    private record struct PairValue(bool Attached, bool Indexed);

    private static readonly string[] Suffixes = [.. Enumerable.Range(1, 8).Select(day => $"2026_11_{day:00}")];

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var pairs = new SortedDictionary<string, PairObject>(StringComparer.Ordinal);
        foreach (var suffix in Suffixes) pairs[suffix] = new PairObject();
        var changed = 0;
        foreach (var (_, pair) in pairs)
        {
            pair.Attached = true;
            pair.Indexed = true;
            changed++;
        }
        return changed;
    }

    [Benchmark]
    public int ValuesWithWriteBack()
    {
        var pairs = new SortedDictionary<string, PairValue>(StringComparer.Ordinal);
        foreach (var suffix in Suffixes) pairs[suffix] = default;
        var changed = 0;
        foreach (var suffix in pairs.Keys.ToArray())
        {
            var pair = pairs[suffix];
            pair.Attached = true;
            pair.Indexed = true;
            pairs[suffix] = pair;
            changed++;
        }
        return changed;
    }
}
