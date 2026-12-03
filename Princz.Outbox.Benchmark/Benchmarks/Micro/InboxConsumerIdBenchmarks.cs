using System.Collections.Concurrent;
using BenchmarkDotNet.Attributes;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// New idea 28: the per-delivery lookup of an inbox consumer's id. MassTransit builds an <c>InboxConsumer&lt;T&gt;</c> per
/// message, so every delivery reads the virtual <c>ConsumerId</c> once on a new instance. <c>Control</c> is the lookup before
/// N28: <c>InboxConsumerId.Of(GetType())</c> over a <see cref="ConcurrentDictionary{TKey,TValue}"/> keyed by the type.
/// <c>Snapshot</c> scans an immutable array of the types seen so far by reference instead. <c>GenericStatic</c> first reads a
/// static field of the generic consumer base class (shared generic code, as <c>InboxConsumer&lt;T&gt;</c> with a class
/// message is) that holds the first consumer type of that message type and its id; another consumer type of the same message
/// falls through to the snapshot. <see cref="Types"/> is how many consumer types the process has looked up; the measured one
/// was added last, the worst case of the scan.
/// </summary>
/// <remarks>
/// Cloud VM lead, 2026-12-03 (Xeon 2.3 GHz, 4 vCPU, 15 iterations, one run; time decides nothing there): Control 3.9 to
/// 4.3 ns at every size; Snapshot 1.5 ns at 1 type, 3.1 at 4, 4.1 at 8 and 8.4 at 16; GenericStatic 1.4 ns at every size;
/// none allocates. <c>InboxConsumer&lt;T&gt;</c> took GenericStatic in front of the dictionary; the snapshot was rejected,
/// since it loses past about 8 types.
/// </remarks>
public class N28_InboxConsumerIdLookup : MicroBenchmark
{
    private static readonly Type[] Pool =
    [
        typeof(C0), typeof(C1), typeof(C2), typeof(C3), typeof(C4), typeof(C5), typeof(C6), typeof(C7),
        typeof(C8), typeof(C9), typeof(C10), typeof(C11), typeof(C12), typeof(C13), typeof(C14), typeof(C15),
        typeof(C16), typeof(C17), typeof(C18), typeof(C19), typeof(C20), typeof(C21), typeof(C22), typeof(C23),
        typeof(C24), typeof(C25), typeof(C26), typeof(C27), typeof(C28), typeof(C29), typeof(C30), typeof(C31),
    ];

    internal static readonly ConcurrentDictionary<Type, int> Dictionary = new();
    internal static (Type Type, int Id)[] Snapshot_ = [];
    private ConsumerBase<Message>[] _consumers = [];

    [Params(1, 4, 8, 16)]
    public int Types { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var types = Pool[..Types];
        Dictionary.Clear();
        foreach (var type in types) Dictionary[type] = type.FullName!.Length;
        Snapshot_ = [.. types.Select(t => (t, t.FullName!.Length))];
        // A new consumer per delivery, as MassTransit builds them.
        _consumers = [.. Enumerable.Range(0, Repeats).Select(_ => (ConsumerBase<Message>)Activator.CreateInstance(types[^1])!)];
        ConsumerBase<Message>.First = new ConsumerBase<Message>.Entry(types[^1], types[^1].FullName!.Length);
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = Repeats)]
    public int Control()
    {
        var sum = 0;
        foreach (var consumer in _consumers) sum += consumer.DictionaryId;
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public int ControlAgain()
    {
        var sum = 0;
        foreach (var consumer in _consumers) sum += consumer.DictionaryId;
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public int Snapshot()
    {
        var sum = 0;
        foreach (var consumer in _consumers) sum += consumer.SnapshotId;
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public int GenericStatic()
    {
        var sum = 0;
        foreach (var consumer in _consumers) sum += consumer.StaticId;
        return sum;
    }

    internal static int Scan(Type type)
    {
        foreach (var entry in Volatile.Read(ref Snapshot_))
            if (ReferenceEquals(entry.Type, type)) return entry.Id;
        return -1;
    }

    public sealed class Message;

    public abstract class ConsumerBase<T> where T : class
    {
        internal static Entry? First;

        public virtual int DictionaryId => Dictionary.GetOrAdd(GetType(), static t => t.FullName!.Length);

        public virtual int SnapshotId => Scan(GetType());

        public virtual int StaticId
        {
            get
            {
                var type = GetType();
                var first = First;
                return first is not null && ReferenceEquals(first.Type, type) ? first.Id : Scan(type);
            }
        }

        internal sealed record Entry(Type Type, int Id);
    }

    public sealed class C0 : ConsumerBase<Message>; public sealed class C1 : ConsumerBase<Message>;
    public sealed class C2 : ConsumerBase<Message>; public sealed class C3 : ConsumerBase<Message>;
    public sealed class C4 : ConsumerBase<Message>; public sealed class C5 : ConsumerBase<Message>;
    public sealed class C6 : ConsumerBase<Message>; public sealed class C7 : ConsumerBase<Message>;
    public sealed class C8 : ConsumerBase<Message>; public sealed class C9 : ConsumerBase<Message>;
    public sealed class C10 : ConsumerBase<Message>; public sealed class C11 : ConsumerBase<Message>;
    public sealed class C12 : ConsumerBase<Message>; public sealed class C13 : ConsumerBase<Message>;
    public sealed class C14 : ConsumerBase<Message>; public sealed class C15 : ConsumerBase<Message>;
    public sealed class C16 : ConsumerBase<Message>; public sealed class C17 : ConsumerBase<Message>;
    public sealed class C18 : ConsumerBase<Message>; public sealed class C19 : ConsumerBase<Message>;
    public sealed class C20 : ConsumerBase<Message>; public sealed class C21 : ConsumerBase<Message>;
    public sealed class C22 : ConsumerBase<Message>; public sealed class C23 : ConsumerBase<Message>;
    public sealed class C24 : ConsumerBase<Message>; public sealed class C25 : ConsumerBase<Message>;
    public sealed class C26 : ConsumerBase<Message>; public sealed class C27 : ConsumerBase<Message>;
    public sealed class C28 : ConsumerBase<Message>; public sealed class C29 : ConsumerBase<Message>;
    public sealed class C30 : ConsumerBase<Message>; public sealed class C31 : ConsumerBase<Message>;
}

/// <summary>
/// New idea 28, the first lookup of a consumer type: its id from its stable name. <c>Control</c> builds the name with
/// <see cref="string.Join(char, IEnumerable{string})"/> and interpolation and hashes it, as before N28; <c>Direct</c>
/// feeds the same characters into the hash without building a string, as <c>InboxConsumerId</c> does since N28.
/// </summary>
/// <remarks>
/// Cloud VM lead, 2026-12-03: <c>string</c> 14 ns both; <c>List&lt;int&gt;</c> 214 ns and 200 B against 148 ns and 32 B;
/// the nested generic 917 ns and 1,336 B against 495 ns and 112 B (what is left is <see cref="Type.GenericTypeArguments"/>'
/// arrays). It runs once per consumer type per process.
/// </remarks>
public class N28_InboxConsumerIdFirstLookup : MicroBenchmark
{
    private static readonly Type[] Cases =
    [
        typeof(string),
        typeof(List<int>),
        typeof(Dictionary<string, List<KeyValuePair<Guid, int[]>>>),
    ];

    [Params(0, 1, 2)]
    public int Case { get; set; }

    private Type _type = typeof(string);

    [GlobalSetup]
    public void Setup()
    {
        _type = Cases[Case];
        if (InboxConsumerId.Hash(_type) != InboxConsumerId.Of(InboxConsumerId.StableName(_type)))
            throw new InvalidOperationException($"{_type}: the direct hash differs from the hash of the stable name.");
    }

    [Benchmark(Baseline = true)]
    public int Control() => InboxConsumerId.Of(InboxConsumerId.StableName(_type));

    [Benchmark]
    public int ControlAgain() => InboxConsumerId.Of(InboxConsumerId.StableName(_type));

    [Benchmark]
    public int Direct() => InboxConsumerId.Hash(_type);
}
