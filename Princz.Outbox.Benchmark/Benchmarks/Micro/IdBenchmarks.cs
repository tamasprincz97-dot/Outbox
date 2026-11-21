using CommunityToolkit.Diagnostics;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using BenchmarkDotNet.Attributes;
using Princz.Outbox.Persistence.Npgsql;
using ByteAetherUlid = ByteAether.Ulid.Ulid;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>Audit item 1: an id read through the batch indexer builds a whole message; <c>GetId</c> reads the descriptor.</summary>
public class M01_BatchIdRead : MicroBenchmark
{
    private OutboxMessageBatch _batch = null!;
    private Guid _target;

    [GlobalSetup]
    public void Setup()
    {
        var messages = Messages(Rows);
        _batch = OutboxMessageBatch.CopyFrom(messages);
        _target = messages[^1].Id;
    }

    [GlobalCleanup]
    public void Cleanup() => _batch.Dispose();

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var hits = 0;
        for (var i = 0; i < _batch.Count; i++)
            if (_batch[i].Id == _target) hits++;
        return hits;
    }

    [Benchmark]
    public int GetId()
    {
        var hits = 0;
        for (var i = 0; i < _batch.Count; i++)
            if (_batch.GetId(i) == _target) hits++;
        return hits;
    }
}

/// <summary>
/// Audit item 2: the time in an id's first 48 bits. Control is the reader before the audit (stack buffer, big-endian
/// write, one 64-bit read); <c>InlineArray</c> is the library's reader; <c>DirectRead</c> reads the Guid's own first two
/// fields and needs no buffer at all.
/// </summary>
public class M02_UuidTimestamp : MicroBenchmark
{
    private Guid[] _ids = null!;

    [GlobalSetup]
    public void Setup()
    {
        _ids = Ids(Rows);
        foreach (var id in _ids)
            if (Old(id) != OutboxMessageIds.GetUnixMilliseconds(id) || Old(id) != Direct(id)) ThrowHelper.ThrowInvalidOperationException("The readers disagree.");
    }

    [Benchmark(Baseline = true)]
    public long Control()
    {
        long sum = 0;
        foreach (var id in _ids) sum += Old(id);
        return sum;
    }

    [Benchmark]
    public long InlineArray()
    {
        long sum = 0;
        foreach (var id in _ids) sum += OutboxMessageIds.GetUnixMilliseconds(id);
        return sum;
    }

    [Benchmark]
    public long DirectRead()
    {
        long sum = 0;
        foreach (var id in _ids) sum += Direct(id);
        return sum;
    }

    private static long Old(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        return (long)(BinaryPrimitives.ReadUInt64BigEndian(bytes) >> 16);
    }

    // The Guid's first field is a 32-bit integer and its second a 16-bit one, both in host order, so no byte order applies.
    internal static long Direct(Guid id)
    {
        var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<Guid>(in id));
        return ((long)MemoryMarshal.Read<uint>(bytes) << 16) | MemoryMarshal.Read<ushort>(bytes[sizeof(uint)..]);
    }
}

/// <summary>Audit item 8: the purge keeps the largest id of a page. Control serializes both ids for every comparison.</summary>
public class M08_PurgeUuidOrder : MicroBenchmark
{
    private Guid[] _ids = null!;

    [GlobalSetup]
    public void Setup()
    {
        _ids = Ids(Rows);
        new Random(5).Shuffle(_ids);
    }

    [Benchmark(Baseline = true)]
    public Guid Control()
    {
        var last = Guid.Empty;
        foreach (var id in _ids)
            if (UuidOrder(id, last) > 0) last = id;
        return last;
    }

    [Benchmark]
    public Guid CompareTo()
    {
        var last = Guid.Empty;
        foreach (var id in _ids)
            if (id.CompareTo(last) > 0) last = id;
        return last;
    }

    private static int UuidOrder(Guid a, Guid b)
    {
        Span<byte> x = stackalloc byte[16], y = stackalloc byte[16];
        a.TryWriteBytes(x, bigEndian: true, out _);
        b.TryWriteBytes(y, bigEndian: true, out _);
        return x.SequenceCompareTo(y);
    }
}

/// <summary>Audit item 18: the inline buffer of item 2 with and without zeroing. Control zeroes it, as the library did before
/// it took the SkipInit arm.</summary>
public class M18_SkipInit : MicroBenchmark
{
    [InlineArray(16)]
    private struct GuidBytes
    {
        private byte _first;
    }

    private Guid[] _ids = null!;

    [GlobalSetup]
    public void Setup() => _ids = Ids(Rows);

    [Benchmark(Baseline = true)]
    public long Control()
    {
        long sum = 0;
        foreach (var id in _ids) sum += Initialized(id);
        return sum;
    }

    [Benchmark]
    public long SkipInit()
    {
        long sum = 0;
        foreach (var id in _ids) sum += Uninitialized(id);
        return sum;
    }

    private static long Initialized(Guid id)
    {
        GuidBytes buffer = default;
        Span<byte> bytes = buffer;
        if (!id.TryWriteBytes(bytes)) ThrowHelper.ThrowInvalidOperationException();
        return ((long)BinaryPrimitives.ReadUInt32LittleEndian(bytes) << 16) | BinaryPrimitives.ReadUInt16LittleEndian(bytes[sizeof(uint)..]);
    }

    [SkipLocalsInit]
    private static long Uninitialized(Guid id)
    {
        Unsafe.SkipInit(out GuidBytes buffer);
        Span<byte> bytes = buffer;
        if (!id.TryWriteBytes(bytes)) ThrowHelper.ThrowInvalidOperationException();
        return ((long)BinaryPrimitives.ReadUInt32LittleEndian(bytes) << 16) | BinaryPrimitives.ReadUInt16LittleEndian(bytes[sizeof(uint)..]);
    }
}

/// <summary>
/// Audit item 19: an inlining hint on the reader of item 2. Control is the library's method, which the JIT inlines or not
/// as it sees fit; <c>Forced</c> carries the hint and <c>Blocked</c> forbids inlining, which shows what is at stake.
/// </summary>
public class M19_ForcedInlining : MicroBenchmark
{
    private Guid[] _ids = null!;

    [GlobalSetup]
    public void Setup() => _ids = Ids(Rows);

    [Benchmark(Baseline = true)]
    public long Control()
    {
        long sum = 0;
        foreach (var id in _ids) sum += OutboxMessageIds.GetUnixMilliseconds(id);
        return sum;
    }

    [Benchmark]
    public long Forced()
    {
        long sum = 0;
        foreach (var id in _ids) sum += ForcedReader(id);
        return sum;
    }

    [Benchmark]
    public long Blocked()
    {
        long sum = 0;
        foreach (var id in _ids) sum += BlockedReader(id);
        return sum;
    }

    [InlineArray(16)]
    private struct GuidBytes
    {
        private byte _first;
    }

    // The library's reader twice: the hint belongs to the method that holds the body.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ForcedReader(Guid id)
    {
        GuidBytes buffer = default;
        Span<byte> bytes = buffer;
        id.TryWriteBytes(bytes);
        return ((long)BinaryPrimitives.ReadUInt32LittleEndian(bytes) << 16) | BinaryPrimitives.ReadUInt16LittleEndian(bytes[sizeof(uint)..]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long BlockedReader(Guid id)
    {
        GuidBytes buffer = default;
        Span<byte> bytes = buffer;
        id.TryWriteBytes(bytes);
        return ((long)BinaryPrimitives.ReadUInt32LittleEndian(bytes) << 16) | BinaryPrimitives.ReadUInt16LittleEndian(bytes[sizeof(uint)..]);
    }
}

/// <summary>
/// Audit item 21: hand-vectorizing a search. The save looks an outcome's id up in its batch; control is the scalar loop,
/// the arms are the span search and an explicit 128-bit compare. <c>CopyThenIndexOf</c> is what the library does on a miss:
/// the batch keeps its ids in descriptors, so they are copied once into stack scratch space and searched there.
/// </summary>
public class M21_IdSearch : MicroBenchmark
{
    private const int Batch = 128;
    private Guid[] _ids = null!;
    private Guid[] _targets = null!;
    private OutboxMessageBatch _batch = null!;

    [GlobalSetup]
    public void Setup()
    {
        var messages = Messages(Batch);
        _ids = [.. messages.Select(m => m.Id)];
        _targets = [.. Enumerable.Range(0, 16).Select(i => _ids[Batch - 1 - i * 8])];
        _batch = OutboxMessageBatch.CopyFrom(messages);
    }

    [GlobalCleanup]
    public void Cleanup() => _batch.Dispose();

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var sum = 0;
        foreach (var target in _targets)
        {
            for (var i = 0; i < _ids.Length; i++)
            {
                if (_ids[i] != target) continue;
                sum += i;
                break;
            }
        }
        return sum;
    }

    [Benchmark]
    public int SpanIndexOf()
    {
        var sum = 0;
        foreach (var target in _targets) sum += _ids.AsSpan().IndexOf(target);
        return sum;
    }

    [Benchmark]
    [SkipLocalsInit]
    public int CopyThenIndexOf()
    {
        Span<Guid> ids = stackalloc Guid[Batch];
        _batch.CopyIdsTo(ids);
        var sum = 0;
        foreach (var target in _targets) sum += ids.IndexOf(target);
        return sum;
    }

    [Benchmark]
    public int Vector128Compare()
    {
        var sum = 0;
        ref var first = ref MemoryMarshal.GetArrayDataReference(_ids);
        foreach (var target in _targets)
        {
            var wanted = Vector128.LoadUnsafe(ref Unsafe.As<Guid, byte>(ref Unsafe.AsRef(in target)));
            for (var i = 0; i < _ids.Length; i++)
            {
                if (Vector128.LoadUnsafe(ref Unsafe.As<Guid, byte>(ref Unsafe.Add(ref first, i))) != wanted) continue;
                sum += i;
                break;
            }
        }
        return sum;
    }
}

/// <summary>
/// Audit item 22: ULID generation on one thread. Control is the shipped non-monotonic generator. The audit's eight-thread
/// probe favoured it by a factor of fourteen; this case shows only the uncontended cost.
/// </summary>
public class M22_UlidGeneration : MicroBenchmark
{
    private static readonly ByteAetherUlid.GenerationOptions Increment = new()
    {
        Monotonicity = ByteAetherUlid.GenerationOptions.MonotonicityOptions.MonotonicIncrement,
        InitialRandomSource = new ByteAether.Ulid.PseudoRandomProvider(),
    };

    private static readonly ByteAetherUlid.GenerationOptions RandomIncrement = new()
    {
        Monotonicity = ByteAetherUlid.GenerationOptions.MonotonicityOptions.MonotonicRandom2Byte,
        InitialRandomSource = new ByteAether.Ulid.PseudoRandomProvider(),
    };

    [Benchmark(Baseline = true)]
    public Guid Control()
    {
        var last = Guid.Empty;
        for (var i = 0; i < Rows; i++) last = OutboxMessageIds.New();
        return last;
    }

    [Benchmark]
    public Guid MonotonicIncrement()
    {
        var last = Guid.Empty;
        for (var i = 0; i < Rows; i++) last = ByteAetherUlid.New(Increment);
        return last;
    }

    [Benchmark]
    public Guid MonotonicRandom()
    {
        var last = Guid.Empty;
        for (var i = 0; i < Rows; i++) last = ByteAetherUlid.New(RandomIncrement);
        return last;
    }
}

/// <summary>
/// Audit item 23: the dispatcher holds its batch as <see cref="IReadOnlyList{T}"/> and the built-in store hands it a wrapper
/// around the pooled batch, so an id read is an interface call, the wrapper's check, and a whole message. Control is that
/// read through the real wrapper. <c>IdPerRow</c> reads descriptors through one interface call per row; <c>BulkIds</c> makes
/// one interface call per batch and compacts the successes in place.
/// </summary>
public class M23_DispatcherIdRead : MicroBenchmark
{
    private interface IBatchIds
    {
        Guid GetId(int index);
        void CopyIds(Span<Guid> destination);
    }

    // What the wrapper would look like with the proposed internal interface; its checks are the real wrapper's.
    private sealed class WithIds(OutboxMessageBatch messages) : IReadOnlyList<OutboxStoredMessage>, IBatchIds
    {
        private int _state;

        public int Count => Volatile.Read(ref _state) == 2 ? 0 : messages.Count;

        public OutboxStoredMessage this[int index]
        {
            get
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _state) == 2, this);
                return messages[index];
            }
        }

        public Guid GetId(int index)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _state) == 2, this);
            return messages.GetId(index);
        }

        public void CopyIds(Span<Guid> destination)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _state) == 2, this);
            for (var i = 0; i < messages.Count; i++) destination[i] = messages.GetId(i);
        }

        public IEnumerator<OutboxStoredMessage> GetEnumerator() => messages.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private OutboxMessageBatch _owner = null!;
    private IReadOnlyList<OutboxStoredMessage> _real = null!, _withIds = null!;
    private readonly Guid[] _successes = new Guid[Rows];

    [GlobalSetup]
    public void Setup()
    {
        _owner = OutboxMessageBatch.CopyFrom(Messages(Rows));
        // ! Only the indexer and Count run here, and they touch the batch alone. The wrapper is never saved or disposed.
        _real = new NpgsqlOutboxReadBatch(null!, null!, _owner, null, null!, null!, OutboxReadLane.Fresh);
        _withIds = new WithIds(_owner);
    }

    [GlobalCleanup]
    public void Cleanup() => _owner.Dispose();

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var batch = _real;
        var count = batch.Count;
        var successful = 0;
        for (var i = 0; i < count; i++) _successes[successful++] = batch[i].Id;
        return successful;
    }

    [Benchmark]
    public int IdPerRow()
    {
        var batch = _withIds;
        var count = batch.Count;
        var ids = batch as IBatchIds;
        var successful = 0;
        for (var i = 0; i < count; i++) _successes[successful++] = ids is null ? batch[i].Id : ids.GetId(i);
        return successful;
    }

    [Benchmark]
    public int BulkIds()
    {
        var batch = _withIds;
        var count = batch.Count;
        var successes = _successes.AsSpan(0, count);
        if (batch is IBatchIds ids) ids.CopyIds(successes);
        else for (var i = 0; i < count; i++) successes[i] = batch[i].Id;
        var successful = 0;
        // Every row published: the compaction the dispatcher would do, in place, since successful never passes i.
        for (var i = 0; i < count; i++) successes[successful++] = successes[i];
        return successful;
    }
}
