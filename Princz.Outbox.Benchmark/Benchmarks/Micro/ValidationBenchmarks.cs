using CommunityToolkit.Diagnostics;
using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// The save's ownership check (NpgsqlOutboxReadBatch.RequireOwned), which is private: every outcome must belong to the
/// batch and no message may have two. Copies of its algorithm over a real batch, for audit item 9 and new idea 1, not of
/// its code: the library rents through SpanOwner, throws through ThrowHelper and copies the ids with CopyIdsTo, where
/// these rent by hand, throw inline and read the ids one by one. Every arm shares these sites, so no ratio moves.
/// </summary>
internal static class Ownership
{
    private const int StackScratchGuids = 256;

    /// <summary>The check before the audit: sorted comparison in zeroed scratch space.</summary>
    internal static void Sorted(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures, OutboxMessageBatch messages)
    {
        var total = confirmed.Length + failures.Length;
        if (total == 0) return;
        var size = total + messages.Count;
        Guid[]? rented = null;
        var scratch = size <= StackScratchGuids ? stackalloc Guid[size] : (rented = ArrayPool<Guid>.Shared.Rent(size)).AsSpan(0, size);
        var outcomes = scratch[..total];
        confirmed.CopyTo(outcomes);
        for (var i = 0; i < failures.Length; i++) outcomes[confirmed.Length + i] = failures[i].Id;
        outcomes.Sort();
        var owned = scratch.Slice(total, messages.Count);
        for (var i = 0; i < owned.Length; i++) owned[i] = messages.GetId(i);
        owned.Sort();
        var position = 0;
        for (var i = 0; i < outcomes.Length; i++)
        {
            ref readonly var outcome = ref outcomes[i];
            if (i > 0 && outcome == outcomes[i - 1]) ThrowHelper.ThrowInvalidOperationException("An outbox message has more than one outcome.");
            while (position < owned.Length && owned[position].CompareTo(outcome) < 0) position++;
            if (position == owned.Length || owned[position] != outcome) ThrowHelper.ThrowInvalidOperationException("An outbox outcome does not belong to this batch.");
        }
        if (rented is not null) ArrayPool<Guid>.Shared.Return(rented);
    }

    /// <summary>The check after audit item 9: the same, without zeroing the scratch space first.</summary>
    [SkipLocalsInit]
    internal static void SortedSkipInit(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures, OutboxMessageBatch messages)
    {
        var total = confirmed.Length + failures.Length;
        if (total == 0) return;
        var size = total + messages.Count;
        Guid[]? rented = null;
        var scratch = size <= StackScratchGuids ? stackalloc Guid[size] : (rented = ArrayPool<Guid>.Shared.Rent(size)).AsSpan(0, size);
        var outcomes = scratch[..total];
        confirmed.CopyTo(outcomes);
        for (var i = 0; i < failures.Length; i++) outcomes[confirmed.Length + i] = failures[i].Id;
        outcomes.Sort();
        var owned = scratch.Slice(total, messages.Count);
        for (var i = 0; i < owned.Length; i++) owned[i] = messages.GetId(i);
        owned.Sort();
        var position = 0;
        for (var i = 0; i < outcomes.Length; i++)
        {
            ref readonly var outcome = ref outcomes[i];
            if (i > 0 && outcome == outcomes[i - 1]) ThrowHelper.ThrowInvalidOperationException("An outbox message has more than one outcome.");
            while (position < owned.Length && owned[position].CompareTo(outcome) < 0) position++;
            if (position == owned.Length || owned[position] != outcome) ThrowHelper.ThrowInvalidOperationException("An outbox outcome does not belong to this batch.");
        }
        if (rented is not null) ArrayPool<Guid>.Shared.Return(rented);
    }

    /// <summary>
    /// The dispatcher reports successes and failures each in batch order, so one walk over the batch matches them all:
    /// every row takes at most one outcome, so a walk that consumes both lists has proved each outcome owned and single.
    /// Anything else (another order, a foreign id, a duplicate) leaves an outcome unmatched and goes to the sorted check,
    /// which also words the error.
    /// </summary>
    internal static void MergeWalk(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures, OutboxMessageBatch messages)
    {
        int c = 0, f = 0;
        for (var i = 0; i < messages.Count && c + f < confirmed.Length + failures.Length; i++)
        {
            var id = messages.GetId(i);
            if (c < confirmed.Length && confirmed[c] == id) c++;
            else if (f < failures.Length && failures[f].Id == id) f++;
        }
        if (c != confirmed.Length || f != failures.Length) SortedSkipInit(confirmed, failures, messages);
    }

    /// <summary>A copy of the library's check (NpgsqlOutboxReadBatch.RequireOwned): the walk, stopped as soon as the rows left
    /// cannot match the outcomes left, then the sorted check.</summary>
    internal static void GuardedMergeWalk(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures, OutboxMessageBatch messages)
    {
        if (confirmed.Length + failures.Length == 0 || OwnedInBatchOrder(confirmed, failures, messages)) return;
        SortedSkipInit(confirmed, failures, messages);
    }

    private static bool OwnedInBatchOrder(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures, OutboxMessageBatch messages)
    {
        int c = 0, f = 0;
        var count = messages.Count;
        for (var i = 0; i < count; i++)
        {
            if (count - i < confirmed.Length - c + failures.Length - f) return false;
            var id = messages.GetId(i);
            if (c < confirmed.Length && confirmed[c] == id) c++;
            else if (f < failures.Length && failures[f].Id == id) f++;
            if (c == confirmed.Length && f == failures.Length) return true;
        }
        return false;
    }
}

/// <summary>Audit item 9: the ownership check of a 100-row batch, with its 3.2 KB of stack scratch zeroed or not.</summary>
public class M09_SkipLocalsInit : MicroBenchmark
{
    private const int BatchSize = 100;
    private OutboxMessageBatch _batch = null!;
    private Guid[] _confirmed = null!;

    [GlobalSetup]
    public void Setup()
    {
        var messages = Messages(BatchSize);
        _batch = OutboxMessageBatch.CopyFrom(messages);
        _confirmed = [.. messages.Select(m => m.Id)];
    }

    [GlobalCleanup]
    public void Cleanup() => _batch.Dispose();

    [Benchmark(Baseline = true)]
    public int Control()
    {
        Ownership.Sorted(_confirmed, default, _batch);
        return _confirmed.Length;
    }

    /// <summary>A second copy of Control: the A/A arm that calibrates what the host can show.</summary>
    [Benchmark]
    public int ControlAgain()
    {
        Ownership.Sorted(_confirmed, default, _batch);
        return _confirmed.Length;
    }

    [Benchmark]
    public int SkipInit()
    {
        Ownership.SortedSkipInit(_confirmed, default, _batch);
        return _confirmed.Length;
    }
}

/// <summary>
/// New idea 1: the ownership check without its two sorts. Five rows of the hundred failed. <c>InBatchOrder</c> is what the
/// dispatcher sends; <c>Shuffled</c> is a caller that keeps no order, where the walk fails and the sorted check runs after it.
/// </summary>
public class N01_OwnershipWithoutSort : MicroBenchmark
{
    private const int BatchSize = 100;
    private OutboxMessageBatch _batch = null!;
    private Guid[] _confirmed = null!;
    private OutboxRetry[] _failures = null!;

    [Params("InBatchOrder", "Shuffled")]
    public string Order { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        var messages = Messages(BatchSize);
        _batch = OutboxMessageBatch.CopyFrom(messages);
        _confirmed = [.. messages.Where((_, i) => i % 20 != 19).Select(m => m.Id)];
        _failures = [.. messages.Where((_, i) => i % 20 == 19).Select(m => new OutboxRetry(m.Id, m.RetryCount, "broker said no", TimeSpan.FromSeconds(5)))];
        if (Order == "Shuffled") new Random(5).Shuffle(_confirmed);
        Ownership.MergeWalk(_confirmed, _failures, _batch);
        Ownership.GuardedMergeWalk(_confirmed, _failures, _batch);
    }

    [GlobalCleanup]
    public void Cleanup() => _batch.Dispose();

    [Benchmark(Baseline = true)]
    public int Control()
    {
        Ownership.SortedSkipInit(_confirmed, _failures, _batch);
        return _confirmed.Length;
    }

    [Benchmark]
    public int MergeWalk()
    {
        Ownership.MergeWalk(_confirmed, _failures, _batch);
        return _confirmed.Length;
    }

    [Benchmark]
    public int GuardedMergeWalk()
    {
        Ownership.GuardedMergeWalk(_confirmed, _failures, _batch);
        return _confirmed.Length;
    }
}

/// <summary>
/// Audit item 17: a type id as UTF-8 for the Kafka headers, the first time a type id is seen. Control formats a string and
/// encodes it; the arm formats the digits straight into bytes.
/// </summary>
public class M17_TypeNameUtf8 : MicroBenchmark
{
    private readonly int[] _typeIds = [.. Enumerable.Range(0, 64).Select(i => 300 + i * 7919)];

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var bytes = 0;
        foreach (var typeId in _typeIds)
            bytes += System.Text.Encoding.UTF8.GetBytes(typeId.ToString(CultureInfo.InvariantCulture)).Length;
        return bytes;
    }

    [Benchmark]
    public int DirectUtf8()
    {
        var bytes = 0;
        foreach (var typeId in _typeIds) bytes += Format(typeId).Length;
        return bytes;
    }

    private static byte[] Format(int typeId)
    {
        Span<byte> buffer = stackalloc byte[11];
        if (!Utf8Formatter.TryFormat(typeId, buffer, out var written)) ThrowHelper.ThrowInvalidOperationException();
        return buffer[..written].ToArray();
    }
}
