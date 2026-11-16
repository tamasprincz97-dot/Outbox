using BenchmarkDotNet.Attributes;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// New idea 19: the Batch writer's pooled buffer clears every insert it has ever cached when it goes back to its pool, so
/// after one large unit of work every later commit walks up to 1024 of them. Both arms bind one row to the library's
/// buffer and reset it: control on a buffer that once served 1024 rows, the arm on one that only ever served one, which is
/// what clearing just the bound inserts would cost. No connection: the bind only stores the references it is given.
/// </summary>
public class N19_ResetBoundInserts : MicroBenchmark
{
    private readonly NpgsqlBatchWriteBuffer _afterLargeUnit = new(OutboxLayoutSql.Single);
    private readonly NpgsqlBatchWriteBuffer _smallUnitsOnly = new(OutboxLayoutSql.Single);
    private readonly ReadOnlyMemory<byte> _content = new byte[1024 * 16];
    private OutboxContentMetadata[] _oneRow = null!;

    [GlobalSetup]
    public void Setup()
    {
        var ids = Ids(1024);
        var rows = new OutboxContentMetadata[1024];
        for (var i = 0; i < rows.Length; i++) rows[i] = new OutboxContentMetadata(ids[i], 1, i * 16, 16, OutboxContentEncoding.None);
        _oneRow = [rows[0]];
        // ! Bind stores the connection and the transaction and never calls them; TryReset drops them again.
        _afterLargeUnit.Bind(null!, null!, rows, _content, OutboxContentFormat.Raw, end: true);
        _afterLargeUnit.TryReset();
        if (_afterLargeUnit.Cached != 1024) throw new InvalidOperationException("The large unit was not cached.");
    }

    [Benchmark(Baseline = true)]
    public bool Control()
    {
        _afterLargeUnit.Bind(null!, null!, _oneRow, _content, OutboxContentFormat.Raw, end: true);
        return _afterLargeUnit.TryReset();
    }

    [Benchmark]
    public bool BoundOnly()
    {
        _smallUnitsOnly.Bind(null!, null!, _oneRow, _content, OutboxContentFormat.Raw, end: true);
        return _smallUnitsOnly.TryReset();
    }
}

/// <summary>
/// New idea 20: the EF unit of work serialises its commit and its dispose with a semaphore; the Npgsql units claim the
/// same states with a compare-exchange. One unit's lifetime without its database work, on the library's lifetime object.
/// </summary>
public class N20_WriterLifetimeGate : MicroBenchmark
{
    [Benchmark(Baseline = true)]
    public async Task<bool> Control()
    {
        var lifetime = new OutboxWriterLifetime();
        await lifetime.Operation.WaitAsync();
        try
        {
            lifetime.BeginCommit();
            lifetime.CommitFailed();
        }
        finally { lifetime.Operation.Release(); }
        await lifetime.Operation.WaitAsync();
        try { return lifetime.BeginDispose(); }
        finally { lifetime.Operation.Release(); }
    }

    [Benchmark]
    public async Task<bool> CompareExchange()
    {
        var lifetime = new OutboxWriterLifetime();
        lifetime.BeginCommit();
        lifetime.CommitFailed();
        return await lifetime.BeginDisposeAsync();
    }
}

/// <summary>
/// New idea 21: every writer reads the clock for each message it adds, to check the id's time. The clock only moves
/// forward, so an id under an earlier reading's upper bound is under the current one; the arm reads the clock once and
/// again only for an id above the bound it kept. No maximum age, as by default.
/// </summary>
public class N21_ClockPerMessage : MicroBenchmark
{
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(1);
    private static readonly long FloorMs = OutboxMessageIds.MinTimestamp.ToUnixTimeMilliseconds();
    private readonly TimeProvider _time = TimeProvider.System;
    private Guid[] _ids = null!;

    [GlobalSetup]
    public void Setup() => _ids = [.. Enumerable.Range(0, 128).Select(_ => OutboxMessageIds.New())];

    [Benchmark(Baseline = true)]
    public int Control()
    {
        foreach (var id in _ids) OutboxMessageIds.EnsureTimeOrdered(id, _time.GetUtcNow(), Skew);
        return _ids.Length;
    }

    [Benchmark]
    public int KeptUpperBound()
    {
        var upperMs = long.MinValue;
        foreach (var id in _ids)
        {
            var ms = OutboxMessageIds.GetUnixMilliseconds(id);
            if (ms <= upperMs && ms >= FloorMs) continue;
            var now = _time.GetUtcNow();
            OutboxMessageIds.EnsureTimeOrdered(id, now, Skew);
            upperMs = (now + Skew).ToUnixTimeMilliseconds();
        }
        return _ids.Length;
    }
}
