# Benchmark results, 2026-11-07/08

> **Historical (2026-11-10 review).** Sections 1-3 are ShortRun or scratch benchmarks that are not in the repository, and sections 4, 4b and 7 time a ~1.2 ms read with one call per iteration; their conclusions are inconclusive. The benchmarks behind sections 4-6 were deleted in 1189479, so nothing can be rerun.

> **Status (2026-12-02).** The legacy read classes and the `NpgsqlBatchBuffers` slots described below are removed; the
> pooled store prepares its statements once per physical connection (`NpgsqlPooledOutboxStore.cs:7-10`).
> `[SkipLocalsInit]` is on three methods (`NpgsqlOutboxReadBatch.cs:197`, `NpgsqlOutboxCommands.cs:217`,
> `OutboxMessageIds.cs:53`), not on the module. Of the four open items at the end: the first was done (section 4b), the
> second is superseded by the read path that replaced the one measured, the third is moot because `BatchSize` is
> capped at 1,000 (`OutboxOptions.MaxBatchSize`), and the fourth was not done.

This document covers every benchmark run while simplifying the dispatch path on `perf/dispatch-allocations`. For each one it explains the question, shows the code that answers it, gives the full numbers, and says what was decided.

## Environment

| Item | Value |
|---|---|
| Runtime | .NET 10.0.10, x64 RyuJIT, AVX-512 |
| Harness | BenchmarkDotNet 0.15.8 |
| Database | PostgreSQL 17 (Docker, `localhost:5432`) |
| GC | Server GC for the database benchmarks, the default for the rest |
| Database runs | 3 warm-up and 15 measured iterations; one call per iteration (`IterationSetup` forces this) |

Column meanings:

- **Mean** is the average time of one call.
- **Error** is half of the 99.9% confidence interval.
- **StdDev** is the spread between iterations.
- **Ratio** is relative to the row marked baseline.
- **Allocated** is managed memory allocated per call; "–" means zero.

"ShortRun" means BenchmarkDotNet's 3-iteration job. Its error bars are wide, so differences under about 10% in those tables are not conclusive.

---

## 1. Scratch space for `RequireOwned`

*ShortRun, inconclusive: the code is not in the repository.*

**Question.** When a batch saves, `NpgsqlOutboxReadBatch.RequireOwned` checks that every outcome belongs to the batch and that no message has two outcomes. It sorts two Guid lists and merges them. Is renting that scratch space from `ArrayPool` slower than taking it from the stack, and does `[SkipLocalsInit]` (skipping the zeroing of the stack buffer) help?

**Code.** All three variants run the same `Check` method; only the source of the buffer differs.

```csharp
[Benchmark(Baseline = true)]
public void Pool()
{
    var total = _confirmed.Length + _failures.Length;
    var rented = ArrayPool<Guid>.Shared.Rent(total + _owned.Length);
    try { Check(rented.AsSpan(0, total + _owned.Length), total); }
    finally { ArrayPool<Guid>.Shared.Return(rented); }
}

[Benchmark, SkipLocalsInit] // the Stackalloc variant is identical without the attribute
public void StackallocSkipInit()
{
    var total = _confirmed.Length + _failures.Length;
    var size = total + _owned.Length;
    Guid[]? rented = null;
    Span<Guid> scratch = size <= 256 ? stackalloc Guid[256] : (rented = ArrayPool<Guid>.Shared.Rent(size));
    try { Check(scratch[..size], total); }
    finally { if (rented is not null) ArrayPool<Guid>.Shared.Return(rented); }
}

void Check(Span<Guid> scratch, int total)
{
    var outcomes = scratch[..total];
    _confirmed.CopyTo(outcomes);
    outcomes.Sort();
    var owned = scratch.Slice(total, _owned.Length);
    _owned.CopyTo(owned);
    owned.Sort();
    // merge: every outcome must appear once in owned
}
```

`N` is the number of messages in the batch. Every message has an outcome, so the scratch space holds `2 × N` Guids. At `N = 500` that is 1 000 Guids, above the 256-Guid (4 KB) stack limit, so both stackalloc variants fall back to the pool.

**Results (ShortRun).**

| Method | N | Mean | Error | StdDev | Ratio | Allocated |
|---|---:|---:|---:|---:|---:|---:|
| Pool (before) | 10 | 123.3 ns | 33.87 ns | 1.86 ns | 1.00 | – |
| Stackalloc | 10 | 125.5 ns | 40.63 ns | 2.23 ns | 1.02 | – |
| StackallocSkipInit | 10 | 116.0 ns | 56.57 ns | 3.10 ns | 0.94 | – |
| Pool (before) | 100 | 2,093.4 ns | 792.57 ns | 43.44 ns | 1.00 | – |
| Stackalloc | 100 | 1,939.6 ns | 68.70 ns | 3.77 ns | 0.93 | – |
| StackallocSkipInit | 100 | 1,927.1 ns | 103.37 ns | 5.67 ns | 0.92 | – |
| Pool (before) | 500 | 12,612.7 ns | 1,214.19 ns | 66.55 ns | 1.00 | – |
| Stackalloc (pool fallback) | 500 | 12,431.3 ns | 2,390.81 ns | 131.05 ns | 0.99 | – |
| StackallocSkipInit (pool fallback) | 500 | 12,480.4 ns | 5,100.37 ns | 279.57 ns | 0.99 | – |

**What it means.**

- Nothing allocates in any variant, because a warm `ArrayPool` rental is free.
- The time is almost all spent in the two sorts: about 20 ns per message. That is noise next to the database round trip that follows, which takes about a millisecond.
- No measurable difference between the stack and the pool: the pool baseline's error (±0.8 µs) is larger than the gap. The stackalloc is kept because it is free.
- `SkipLocalsInit` adds almost nothing on top.

**Decision.** `RequireOwned` uses up to 4 KB of stack, enough for a 100-message batch, and rents from the pool above that. `[module: SkipLocalsInit]` is on for the library (with `AllowUnsafeBlocks`), and the one `stackalloc` fully writes its buffer before reading it. Making the limit configurable was not worth it, because larger batches already fall back to the pool on their own.

---

## 2. Payload layout, span access only

*ShortRun, inconclusive: the code is not in the repository.*

**Question.** All payloads of a batch currently live in one pooled byte array (the "slab"), and each message records an offset and a length into it. Would a fixed-size buffer per message (`[InlineArray]`) be faster if the user promised that every message is smaller than X KB?

**Code.** The benchmark copies 100 payloads in (the read) and then reads each one out (the publish). All buffers are reused between iterations, as the store reuses them.

```csharp
[InlineArray(1024)] public struct Inline1K { private byte _e; }
public struct Inline1KMessage { public Guid Id; public int TypeId, Length, RetryCount; public Inline1K Payload; }

[Benchmark(Baseline = true)]
public int Slab()
{
    var used = 0;
    for (var i = 0; i < Messages; i++)
    {
        _source.CopyTo(_slab.AsSpan(used));
        _slabDescriptors[i] = new SlabDescriptor(default, 1, used, _source.Length, 0);
        used += _source.Length;
    }
    var sum = 0;
    for (var i = 0; i < Messages; i++)
    {
        var d = _slabDescriptors[i];
        ReadOnlyMemory<byte> payload = _slab.AsMemory(d.Offset, d.Length); // what the publisher receives
        payload.Span.CopyTo(_sink);
        sum += _sink[0];
    }
    return sum;
}

[Benchmark]
public int Inline1K()
{
    for (var i = 0; i < Messages; i++)
    {
        ref var m = ref _inline1K[i];
        _source.CopyTo((Span<byte>)m.Payload);
        m.Length = _source.Length;
    }
    var sum = 0;
    for (var i = 0; i < Messages; i++)
    {
        ref var m = ref _inline1K[i];
        ((ReadOnlySpan<byte>)m.Payload)[..m.Length].CopyTo(_sink); // only a span
        sum += _sink[0];
    }
    return sum;
}
```

**Results (ShortRun, 100 messages).**

| Method | Payload | Mean | Error | StdDev | Ratio | Allocated |
|---|---:|---:|---:|---:|---:|---:|
| Slab | 64 B | 437.8 ns | 89.42 ns | 4.90 ns | 1.00 | – |
| Inline1K | 64 B | 334.7 ns | 170.10 ns | 9.32 ns | 0.76 | – |
| Inline4K | 64 B | 342.3 ns | 284.30 ns | 15.58 ns | 0.78 | – |
| Slab | 256 B | 685.8 ns | 338.97 ns | 18.58 ns | 1.00 | – |
| Inline1K | 256 B | 606.0 ns | 499.40 ns | 27.37 ns | 0.88 | – |
| Inline4K | 256 B | 683.4 ns | 725.90 ns | 39.79 ns | 1.00 | – |
| Slab | 1000 B | 1,640.8 ns | 201.16 ns | 11.03 ns | 1.00 | – |
| Inline1K | 1000 B | 1,626.0 ns | 164.09 ns | 8.99 ns | 0.99 | – |
| Inline4K | 1000 B | 1,711.0 ns | 332.85 ns | 18.24 ns | 1.04 | – |

**What it means.**

- The inline version looks faster for small payloads, but the comparison is unfair. It reads payloads through a span, while the slab goes through `ReadOnlyMemory<byte>.Span`, which costs a few extra checks per message.
- The publisher needs a `ReadOnlyMemory<byte>`, because it publishes asynchronously, and a span cannot be held across an `await`. Table 3 measures the fair version.
- Every inline message also reserves the full X KB: a 4 KB mode needs 400 KB per 100-message batch, which lands on the large object heap.

---

## 3. InlineArray handed out as `ReadOnlyMemory`

*ShortRun, inconclusive: the code is not in the repository.*

**Question.** The two InlineArray restrictions can be worked around:

- **The size must be fixed at compile time.** Make the buffer a type parameter and view it as bytes, so one class serves 1 KB, 4 KB and any other size.
- **A `Memory` cannot point into a struct.** Put the buffer inside a pooled object that derives from `MemoryManager<byte>`.

With both done, is it faster than the slab when both hand the publisher a `ReadOnlyMemory`?

**Code.**

```csharp
public sealed class InlinePayloadSlot<TBuffer> : MemoryManager<byte> where TBuffer : struct
{
    private TBuffer _buffer;          // an [InlineArray(N)] struct; N is chosen by the type argument
    private GCHandle _pin;
    public int Length;

    public Span<byte> Buffer =>
        MemoryMarshal.CreateSpan(ref Unsafe.As<TBuffer, byte>(ref _buffer), Unsafe.SizeOf<TBuffer>());

    public ReadOnlyMemory<byte> Payload => CreateMemory(Length);   // no allocation: Memory over this manager
    public override Span<byte> GetSpan() => Buffer;

    // The object holds no references, so the GC can pin it.
    public override unsafe MemoryHandle Pin(int elementIndex = 0)
    {
        if (!_pin.IsAllocated) _pin = GCHandle.Alloc(this, GCHandleType.Pinned);
        return new MemoryHandle((byte*)Unsafe.AsPointer(ref Unsafe.As<TBuffer, byte>(ref _buffer)) + elementIndex, default, this);
    }

    public override void Unpin() { if (_pin.IsAllocated) _pin.Free(); }
    protected override void Dispose(bool disposing) => Unpin();
}

[Benchmark]
public int InlineSlotMemory1K()
{
    for (var i = 0; i < Messages; i++)
    {
        var slot = _slots1K[i];            // InlinePayloadSlot<Bytes1K>, allocated once, reused
        _source.CopyTo(slot.Buffer);
        slot.Length = _source.Length;
    }
    var sum = 0;
    for (var i = 0; i < Messages; i++) sum += Consume(_slots1K[i].Payload);
    return sum;
}

[MethodImpl(MethodImplOptions.NoInlining)]
int Consume(ReadOnlyMemory<byte> payload) { payload.Span.CopyTo(_sink); return _sink[0]; }
```

Setup also checks that the `Memory` returns the bytes written and that pinning works.

**Results (5 warm-up, 20 iterations, 2 launches, 100 messages).**

| Method | Payload | Mean | Error | StdDev | Ratio | Allocated |
|---|---:|---:|---:|---:|---:|---:|
| SlabMemory | 64 B | 571.5 ns | 10.90 ns | 18.80 ns | 1.00 | – |
| InlineSlotMemory1K | 64 B | 521.5 ns | 2.83 ns | 4.58 ns | 0.91 | – |
| InlineSlotMemory4K | 64 B | 517.0 ns | 1.16 ns | 1.98 ns | 0.91 | – |
| SlabMemory | 256 B | 787.5 ns | 10.37 ns | 17.61 ns | 1.00 | – |
| InlineSlotMemory1K | 256 B | 794.6 ns | 3.61 ns | 5.93 ns | 1.01 | – |
| InlineSlotMemory4K | 256 B | 797.9 ns | 3.39 ns | 5.95 ns | 1.01 | – |
| SlabMemory | 1000 B | 1,644.6 ns | 7.41 ns | 12.59 ns | 1.00 | – |
| InlineSlotMemory1K | 1000 B | 1,757.5 ns | 2.12 ns | 3.54 ns | 1.07 | – |
| InlineSlotMemory4K | 1000 B | 1,891.2 ns | 7.15 ns | 12.72 ns | 1.15 | – |

**What it means.**

- **64 B payloads:** inline looked about 9% faster (roughly 0.5 ns per message); not reproducible, since the benchmark is not in the repository.
- **256 B:** the same.
- **1 KB:** inline is 7–15% slower. Each message sits in its own object, so the copies stop being contiguous, and the wasted reserved space spoils cache use.
- Reading through a custom `MemoryManager` is also an interface call per message, while an array-backed `Memory` takes a fast path.

**Decision.** Not adopted. The slab already is the contiguous "inline" layout, with no fixed size limit.

---

## 4. DataAccessModesBenchmark (100 000 rows)

*Inconclusive (historical): one call per iteration; the same method measured 7.71, 6.53 and 7.23 KB across runs.*

**Question.** How does the production read compare with the older read implementations in the repository: EF raw SQL, EF LINQ, a plain Npgsql command, a prepared command, and the pooling variants built on `PooledArray` and `PooledOutboxMessageStructDto`?

**Code.** The production baseline and two of the variants:

```csharp
// Production read: FOR UPDATE SKIP LOCKED in a transaction, pooled prepared command, pooled descriptors and payload slab.
[Benchmark(Baseline = true)]
public async Task<Guid[]> CurrentStoreReadBatch()
{
    await using var batch = await _store.ReadBatchAsync(BatchSize);
    var messages = batch.Messages;
    for (var i = 0; i < messages.Count; i++) _benchmarkReturn[i] = messages[i].Id;
    return _benchmarkReturn;
}

// "Pooling": one rented array per row, wrapped in PooledOutboxMessageDto.
[Benchmark]
public async Task<Guid[]> NpgSqlCommandPreparePooling()
{
    await using var command = new NpgsqlCommand(SqlQueryPooling, _connection) { Parameters = { new() { Value = BatchSize } } };
    await command.PrepareAsync();
    await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
    var index = 0;
    while (await reader.ReadAsync())
    {
        var guid = reader.GetGuid(0);
        var typeId = reader.GetInt32(1);
        var contentLength = reader.GetInt32(2);
        using var contentBuffer = new PooledArray<byte>(contentLength);
        reader.GetBytes(3, 0, contentBuffer.Array, 0, contentLength);
        var message = new PooledOutboxMessageDto { Id = guid, TypeId = typeId, PooledArrayContent = contentBuffer };
        _benchmarkReturn[index++] = message.Id;
    }
    return _benchmarkReturn;
}

// V6: one shared rented buffer for every row, viewed through the PooledOutboxMessageStructDto ref struct.
private static void ProcessRow(NpgsqlDataReader reader, ref byte[] sharedBuffer, ref int index, Guid[] returnArray)
{
    var guid = reader.GetGuid(0);
    var typeId = reader.GetInt32(1);
    var contentLength = (int)reader.GetBytes(2, 0, buffer: null, 0, 0);
    if (contentLength > sharedBuffer.Length)
    {
        ArrayPool<byte>.Shared.Return(sharedBuffer);
        sharedBuffer = ArrayPool<byte>.Shared.Rent(contentLength);
    }
    reader.GetBytes(2, 0, sharedBuffer, 0, contentLength);
    using var message = new PooledOutboxMessageStructDto(guid, typeId, sharedBuffer.AsSpan(0, contentLength));
    returnArray[index++] = message.Id;
}
```

The variants differ only in how they materialize each row:

| Variant | How it reads each row |
|---|---|
| EfCoreRawSql / EfCoreLinq | EF materializes an `OutboxMessageDto` with a fresh `byte[]` |
| NpgSqlCommand / Prepare | a fresh `byte[]` per row from `GetFieldValue<byte[]>` |
| Pooling, V2, V3 | a rented `PooledArray` per row, wrapped in `PooledOutboxMessageDto` |
| V4 | a `PooledArray` per row, wrapped in `PooledOutboxMessageStructDto` |
| V5 | a `stackalloc` buffer per row, wrapped in the struct DTO |
| V6 | one shared rented buffer for all rows, wrapped in the struct DTO |

**Results.**

| Method | Batch | Mean | Error | StdDev | Ratio | Allocated | Alloc Ratio |
|---|---:|---:|---:|---:|---:|---:|---:|
| EfCoreRawSqlAsyncEnumerable | 100 | 12.320 ms | 0.9063 ms | 0.8478 ms | 8.99 | 55.88 KB | 7.25 |
| EfCoreLinqAsyncEnumerable | 100 | 10.980 ms | 0.2108 ms | 0.1869 ms | 8.01 | 55.64 KB | 7.22 |
| **CurrentStoreReadBatch** | 100 | **1.372 ms** | 0.0600 ms | 0.0532 ms | 1.00 | 7.71 KB | 1.00 |
| NpgSqlCommand | 100 | 10.441 ms | 0.1979 ms | 0.1652 ms | 7.62 | 27.82 KB | 3.61 |
| NpgSqlCommandPrepare | 100 | 10.260 ms | 0.2798 ms | 0.2617 ms | 7.49 | 22.84 KB | 2.96 |
| NpgSqlCommandPreparePooling | 100 | 10.672 ms | 0.1903 ms | 0.1780 ms | 7.79 | 7.6 KB | 0.99 |
| NpgSqlCommandPreparePoolingV2 | 100 | 10.831 ms | 0.3358 ms | 0.2976 ms | 7.90 | 7.91 KB | 1.03 |
| NpgSqlCommandPreparePoolingV3 | 100 | 12.035 ms | 0.6822 ms | 0.6382 ms | 8.78 | 7.73 KB | 1.00 |
| NpgSqlCommandPreparePoolingV4 | 100 | 10.254 ms | 0.1444 ms | 0.1351 ms | 7.48 | 2.45 KB | 0.32 |
| NpgSqlCommandPreparePoolingV5 | 100 | 10.259 ms | 0.5638 ms | 0.5274 ms | 7.49 | 2.42 KB | 0.31 |
| NpgSqlCommandPreparePoolingV6 | 100 | 10.077 ms | 0.2134 ms | 0.1782 ms | 7.35 | 2.12 KB | 0.27 |
| EfCoreRawSqlAsyncEnumerable | 50 000 | 53.701 ms | 0.8332 ms | 0.7794 ms | 1.09 | 19,595.21 KB | 114.47 |
| EfCoreLinqAsyncEnumerable | 50 000 | 52.723 ms | 0.6678 ms | 0.6247 ms | 1.07 | 19,603.17 KB | 114.51 |
| **CurrentStoreReadBatch** | 50 000 | **49.610 ms** | 3.5425 ms | 2.9582 ms | 1.00 | 171.19 KB | 1.00 |
| NpgSqlCommand | 50 000 | 52.816 ms | 1.9648 ms | 1.8379 ms | 1.07 | 10,206.04 KB | 59.62 |
| NpgSqlCommandPrepare | 50 000 | 51.642 ms | 0.6741 ms | 0.5976 ms | 1.04 | 10,213.82 KB | 59.66 |
| NpgSqlCommandPreparePooling | 50 000 | 56.468 ms | 3.4000 ms | 3.1803 ms | 1.14 | 2,743.07 KB | 16.02 |
| NpgSqlCommandPreparePoolingV2 | 50 000 | 54.050 ms | 1.0832 ms | 1.0132 ms | 1.09 | 2,741.88 KB | 16.02 |
| NpgSqlCommandPreparePoolingV3 | 50 000 | 57.437 ms | 3.6590 ms | 3.4227 ms | 1.16 | 2,743.05 KB | 16.02 |
| NpgSqlCommandPreparePoolingV4 | 50 000 | 57.686 ms | 3.2321 ms | 3.0233 ms | 1.17 | 4.81 KB | 0.03 |
| NpgSqlCommandPreparePoolingV5 | 50 000 | 56.018 ms | 4.3471 ms | 4.0663 ms | 1.13 | 1.91 KB | 0.01 |
| NpgSqlCommandPreparePoolingV6 | 50 000 | 52.241 ms | 0.8625 ms | 0.7646 ms | 1.06 | 1.79 KB | 0.01 |

**What it means.**

- **This run does not compare pooling with the slab.** The legacy variants used the old query, `WHERE processed_on_utc IS NULL ORDER BY occurred_on_utc`. That doesn't match the partial index `IX_outbox_messages_pending` (`processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL`, ordered by `occurred_on_utc, id`), so PostgreSQL scans and sorts all 100 000 rows. That scan is the ~10 ms at batch 100.
- **Comparing the legacy variants with each other is still valid.**
  - They take 10.1–12.0 ms whatever they do with the payload, because the query dominates.
  - What pooling changes is allocation. At 50 000 rows it goes from ~10 MB (a fresh array per row) to ~2.7 MB (a pooled array per row) to ~2 KB (one shared buffer).
- **The struct DTO (V4–V6) allocates the least but can't carry messages in production.** It is a `ref struct`, so it can't live across the asynchronous publish.
- **Since this run, the legacy classes use the production query.** `OutboxDbMethods` and `GetUnprocessedMessagesService` now have the same filters, `ORDER BY occurred_on_utc, id` and `FOR UPDATE SKIP LOCKED`, `OutboxMessageDto` has a `RetryCount`, and `OutboxDbMethods` can read on a caller's transaction.
- **Corrected-SQL run (2026-11-08): see 4b below.**

### 4b. Corrected SQL: same query, same transaction, batch 100

Every variant now runs the dispatch read's SQL (production `WHERE`, `ORDER BY occurred_on_utc, id`, `FOR UPDATE SKIP LOCKED`) inside a ReadCommitted transaction that it rolls back. Only the payload handling differs. 100 000 seeded rows, batch 100, 3 warm-ups, 15 iterations, one launch.

| Method                        | TotalItems | BatchSize | Mean     | Error     | StdDev    | Ratio | RatioSD | Allocated | Alloc Ratio |
|------------------------------ |----------- |---------- |---------:|----------:|----------:|------:|--------:|----------:|------------:|
| EfCoreRawSqlAsyncEnumerable   | 100000     | 100       | 1.282 ms | 0.1412 ms | 0.1179 ms |  1.05 |    0.13 |  59.09 KB |        9.05 |
| EfCoreLinqAsyncEnumerable     | 100000     | 100       | 1.701 ms | 0.4968 ms | 0.4404 ms |  1.39 |    0.37 |  70.59 KB |       10.81 |
| CurrentStoreReadBatch         | 100000     | 100       | 1.231 ms | 0.1188 ms | 0.1053 ms |  1.01 |    0.12 |   6.53 KB |        1.00 |
| NpgSqlCommand                 | 100000     | 100       | 1.145 ms | 0.1085 ms | 0.0906 ms |  0.94 |    0.11 |  27.83 KB |        4.26 |
| NpgSqlCommandPrepare          | 100000     | 100       | 1.177 ms | 0.1057 ms | 0.0937 ms |  0.96 |    0.11 |  27.88 KB |        4.27 |
| NpgSqlCommandPreparePooling   | 100000     | 100       | 1.191 ms | 0.1174 ms | 0.1098 ms |  0.97 |    0.12 |  12.83 KB |        1.96 |
| NpgSqlCommandPreparePoolingV2 | 100000     | 100       | 1.316 ms | 0.0994 ms | 0.0929 ms |  1.08 |    0.12 |  12.83 KB |        1.96 |
| NpgSqlCommandPreparePoolingV3 | 100000     | 100       | 1.309 ms | 0.1512 ms | 0.1340 ms |  1.07 |    0.14 |  13.13 KB |        2.01 |
| NpgSqlCommandPreparePoolingV4 | 100000     | 100       | 1.243 ms | 0.0865 ms | 0.0809 ms |  1.02 |    0.11 |   7.66 KB |        1.17 |
| NpgSqlCommandPreparePoolingV5 | 100000     | 100       | 1.189 ms | 0.0910 ms | 0.0851 ms |  0.97 |    0.11 |   7.64 KB |        1.17 |
| NpgSqlCommandPreparePoolingV6 | 100000     | 100       | 1.113 ms | 0.0989 ms | 0.0877 ms |  0.91 |    0.10 |   7.64 KB |        1.17 |

**What it shows.**

- **Time is a tie.** Every Npgsql variant falls between 1.11 and 1.32 ms. The error is about ±0.1 ms and RatioSD about 0.11, so no variant is faster than the production read beyond noise. The query and the round trip dominate, not the payload handling.
- **EF LINQ is the only slow one,** at 1.70 ms ±0.50 ms with high variance. EF raw SQL is close to the rest on time but allocates 9× more.
- **The slab allocates the least:** 6.53 KB per batch.
  - The shared-buffer struct DTO (V4–V6) comes next at 7.6 KB, and it can't carry messages across the publish `await`.
  - A `PooledArray` per row (V2–V3, `PooledOutboxMessageDto`) costs 12.8–13.1 KB.
  - Plain and prepared commands that allocate a `byte[]` per row cost 27.8 KB.
- **Verdict: no pooling technique was measurably better than the slab under identical SQL.** The allocation differences are inside the run-to-run spread of the same method (6.53 to 7.71 KB). The production read stays as it is.

---

## 5. Message ID generators

**Question.** `ByteAetherUlidMessageIdGenerator` exists in the library but was never registered; DI registers `CysharpUlidMessageIdGenerator`. Is ByteAether faster?

**Code.** Both are called through the interface the writers use. The writers always pass a timestamp, so that overload is the one that matters.

```csharp
private readonly IOutboxMessageIdGenerator _cysharp = new CysharpUlidMessageIdGenerator();
private readonly IOutboxMessageIdGenerator _byteAether = new ByteAetherUlidMessageIdGenerator();
private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

[Benchmark(Baseline = true)] public Guid CysharpWithTimestamp() => _cysharp.GenerateNewMessageId(_now);
[Benchmark] public Guid ByteAetherWithTimestamp() => _byteAether.GenerateNewMessageId(_now);
[Benchmark] public Guid CysharpNow() => _cysharp.GenerateNewMessageId();
[Benchmark] public Guid ByteAetherNow() => _byteAether.GenerateNewMessageId();
```

Source: `Princz.Outbox.Benchmark/Benchmarks/Utils/MessageIdGeneratorBenchmark.cs`.

**Results (default job).**

| Method | Mean | Error | StdDev | Ratio | Allocated |
|---|---:|---:|---:|---:|---:|
| **CysharpWithTimestamp** | 6.828 ns | 0.0154 ns | 0.0144 ns | 1.00 | – |
| ByteAetherWithTimestamp | 8.063 ns | 0.0211 ns | 0.0187 ns | 1.18 | – |
| CysharpNow | 28.947 ns | 0.0574 ns | 0.0509 ns | 4.24 | – |
| ByteAetherNow | 28.832 ns | 0.0488 ns | 0.0433 ns | 4.22 | – |

**What it means.** ByteAether is 18% slower on the path the writers use, and equal without a timestamp. Most of the cost of the no-timestamp overloads is reading the clock. ByteAether's configured non-cryptographic random source does not make it faster.

**Decision.** Cysharp stays registered.

**Superseded.** ByteAether was chosen in 1189479 (time-ordered ids via `OutboxMessageIds.New()`), and `MessageIdGeneratorBenchmark.cs` was deleted there. `GuidBenchmark.Shipped` now benchmarks the shipped generator.

---

## 6. QueryUnprocessedOutboxMessagesBenchmark (1 000 000 rows, batch 10 000)

**Question.** How do `OutboxDbMethods` and `GetUnprocessedMessagesService` compare with the production read on a large table?

**Code.**

```csharp
[Benchmark(Baseline = true)]
public async Task<Guid[]> CurrentStoreReadBatch()
{
    await using var batch = await _store.ReadBatchAsync(BatchSize);
    var messages = batch.Messages;
    for (var i = 0; i < messages.Count; i++) _benchmarkReturn[i] = messages[i].Id;
    return _benchmarkReturn;
}

[Benchmark]
public async Task<Guid[]> NpgSqlCommand()   // OutboxDbMethods, Npgsql overload: a PooledArray per row
{
    using var result = await OutboxDbMethods.QueryUnprocessedOutboxMessages(_dataSource, BatchSize, CancellationToken.None);
    for (var j = 0; j < result.ActualCount; j++) _benchmarkReturn[j] = result.MemoryOwner.Span[j].Id;
    return _benchmarkReturn;
}
```

The EF rows call `GetUnprocessedMessagesService.QueryAsAsyncEnumerable`, `OutboxDbMethods.QueryUnprocessedOutboxMessages(dbContext, …)` and `…Linq`.

**Results.** The baseline row was run separately with the same settings.

| Method | Mean | Error | StdDev | Completed work items | Allocated |
|---|---:|---:|---:|---:|---:|
| **CurrentStoreReadBatch** (baseline) | **12.14 ms** | 1.401 ms | 1.242 ms | 72 | 32.82 KB |
| EfCoreRawSqlAsyncEnumerable (`GetUnprocessedMessagesService`) | 163.0 ms | 1.05 ms | 0.87 ms | 48 | 3.84 MB |
| EfCoreRawSql (`OutboxDbMethods`, EF) | 389.8 ms | 3.30 ms | 2.75 ms | 77 | 3.85 MB |
| EfCoreLinq (`OutboxDbMethods`, LINQ) | 388.1 ms | 4.46 ms | 3.72 ms | 63 | 3.85 MB |
| NpgSqlCommand (`OutboxDbMethods`, Npgsql + `PooledArray`) | 410.9 ms | 4.42 ms | 4.14 ms | 6 | 3.2 MB |

**What it means.**

- **The legacy rows are 13–34× slower, but mostly because of their SQL**, the same index mismatch as table 4, now on a million rows. That is why this isn't a verdict on pooling either.
- **The legacy `FOR UPDATE SKIP LOCKED` reads ran without a transaction**, so their locks ended with the statement. They were not safe for dispatch as written. The `OutboxDbMethods` overload that takes a caller's connection and transaction fixes that.
- **Not rerun yet:** all of this was measured before the legacy classes switched to the production query.

---

## 7. Production read before and after dispatch slots

**Question.** CommandPool's pooling works because a prepared command never leaves its connection. The store used to take a pooled connection from the data source for every batch and rebind its pooled read command and save batch to it. Npgsql tracks prepared statements by name per physical connection and does not re-check a reused command against a new one. Moving prepared objects between connections can therefore run a statement that doesn't exist there, or that means something else. The V2 writer hit exactly that: `prepared statement "_p1" does not exist`, and `bind message supplies 4 parameters, but prepared statement "_p1" requires 0`.

Does giving every pooled dispatch slot its own connection for life cost or save anything?

**Code.** The slot (`NpgsqlBatchBuffers`) and how the store rents it:

```csharp
// The commands are bound to the slot's one connection for the slot's whole life; only the transaction changes per batch.
internal void Attach(NpgsqlOutboxStore.ConnectionLease lease)
{
    _lease = lease;
    Connection = lease.Connection;
    _read.Connection = Connection;
    _save.Connection = Connection;
}

internal bool IsUsable => Connection is { FullState: ConnectionState.Open };

// NpgsqlOutboxStore.ReadBatchAsync
slot = _buffers.Get();
while (slot.Connection is not null && !slot.IsUsable)   // broke while idle: drop it, take another
{
    slot.Dispose();
    slot = _buffers.Get();
}
if (slot.Connection is null) slot.Attach(await OpenAsync(ct));   // a new slot opens its own connection, once
transaction = await slot.Connection!.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
await slot.ReadAsync(transaction, batchSize, ct);
```

How slots are kept and dropped:

- A failed or canceled read, or a failed save, drops the slot and closes its connection.
- When a slot comes back, the pool policy keeps it only if its connection is still open.
- The pool is a `DisposableObjectPool`, so disposing the store closes the idle slots.

*Inconclusive: two separate single-launch runs with one call per iteration; the −6% and the +27 KB are inside the run-to-run spread.*

**Results.** Same `DataAccessModesBenchmark.CurrentStoreReadBatch`, 100 000 rows.

| Store | Batch | Mean | Error | StdDev | Allocated |
|---|---:|---:|---:|---:|---:|
| Before (connection from the data source per batch) | 100 | 1.372 ms | 0.0600 ms | 0.0532 ms | 7.71 KB |
| **After (dedicated slot)** | 100 | 1.426 ms | 0.1365 ms | 0.1140 ms | **7.23 KB** |
| Before | 50 000 | 49.610 ms | 3.5425 ms | 2.9582 ms | 171.19 KB |
| **After** | 50 000 | 49.873 ms | 1.2191 ms | 1.0807 ms | 197.94 KB |

**What it means.**

- **Time:** unchanged; both differences are inside the error bars. Taking a pooled connection was already cheap, and preparing on a warm connection was already only a lookup.
- **Allocation at batch 100:** down about 0.5 KB per batch (−6%), from no longer opening a connection per batch.
- **Allocation at 50 000:** up 27 KB. This is probably the payload slab growing, but it hasn't been checked.
- **The real gain is correctness.** The dispatch save batch and read command used to work only because statement names happened to line up on each connection. Now prepared objects never move.
- **The cost:** idle slots keep their connections open. That is at most as many as batches ran at once, so pool sizing must cover `ConcurrentBatches` plus administrative calls.

The writer that runs on a caller's business connection (`NpgsqlOutboxUnitOfWorkV2`) cannot own a connection. It keeps its original design: new batch commands per commit, with only the typed parameters pooled. That version passes `V2_SeparateDataSources_DoNotReuseAnotherConnectorsPreparedStatement`.

---

## Open items

- Run the comparison from table 4 with every variant on the production SQL inside a transaction, so that only the payload handling differs. The legacy classes have already been switched to that query.
- Find where the remaining 7.2 KB per 100-message read is allocated, using an allocation trace.
- Explain the extra 27 KB at batch 50 000 in table 7.
- Keep the scratch benchmarks behind tables 1–3 in the repository. They currently live only in a temporary folder; their code is reproduced above.
