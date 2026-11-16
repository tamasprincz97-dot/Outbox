# .NET 10 micro-optimization audit

The audit uses baseline `74d5d20`. Production scope is the 13 library packages and 113 non-migration C# files. Tests, examples, migrations, and benchmarks were scanned as applicable to the [class inventory](micro-optimization-class-inventory.md). The implementation changes affect production only.

The patch is based on the branch after pulling `6c89de5`. That upstream commit fixes Dekaf's selector failure and exceptional batch cleanup, matches Confluent keyed partition placement, and extends the Kafka comparison harness. The audit's window-size, idle-retention, and producer-wide flush observations still apply. The measurements and declaration inventory retain their original baseline.

The rank combines expected impact and strength of evidence. Timing figures are local microbenchmarks unless marked as estimates. Array sizes refer to rented capacity on x64. Pool capacity can exceed the number of rows. The gains overlap, so they should not be added to estimate application performance.

## Ranked changes

| Rank | Change | Decision | Estimated speed gain | Estimated memory gain |
|---:|---|---|---|---|
| 1 | Read IDs from descriptors in Npgsql | Applied | Avoid a full row and two memory slices per inspection. Potentially several to tens of ns per inspection where the JIT did not remove the old work. | 0 B heap. Less temporary struct traffic. |
| 2 | Decode UUID timestamp through an inline buffer | Applied | **6.50 → 2.26 ns/ID** median in seven alternating rounds. Baseline 6.34–7.36 ns, candidate 2.02–2.51 ns. | 0 B heap. Isolated stack frame 56 → 24 B, native code 125 → 50 B. |
| 3 | Size RabbitMQ and Kafka waiter arrays by the active window | Follow-up | Reduces reference traversal and clearing. Ring arithmetic and cancellation bookkeeping can offset gains. | At 1,024 rows and p16, 1,008 fewer reference slots, about **7.9 KiB** per batch before pool rounding. |
| 4 | Pack the private dispatcher result | Applied | Expected small gain from less cache and clearing traffic in large batches. Reading the retry hint gains a presence check. | **32 → 24 B per outcome slot**, or 8 KiB per 1,024 slots. |
| 5 | Embed Npgsql insert holders as readonly values | Applied | One less indirection in bind/reset and no wrapper allocation during pool growth. Steady-state timing unmeasured. | Estimated **24 B less per fully occupied slot**. Driver objects remain. Spare list capacity and resizing offset part of the gain. |
| 6 | Read large values by readonly reference | Applied | Avoids source copies. The effect ranges from neutral when the JIT already promoted the local to one fewer copy per inspection. | 0 B heap. Value widths include 96 B/message, 60 B/descriptor, and 48 B/retry on x64. |
| 7 | Use sequential descriptor layout | Applied | Higher density. The 60-byte stride can cross cache lines, so the net speed is workload-dependent. | **64 → 60 B per descriptor**, or 4 KiB per 1,024 slots. |
| 8 | Compare purge UUIDs with `Guid.CompareTo` | Applied | Removes serialization of two GUIDs on each comparison. Timing unmeasured. | 0 B heap. Eliminates two 16-byte scratch buffers in the old helper. |
| 9 | Skip zeroing Npgsql validation scratch | Applied | Removes a redundant stack initialization pass. The local fill-and-sort timing ranges overlapped. | Up to **4 KiB less written per stack-backed batch**. The stack reservation is unchanged. |
| 10 | Fetch a failed dispatcher row once | Applied | Up to two full indexer reads avoided per failed row. | 0 B heap. Fewer transient copies. |
| 11 | Embed Dekaf header state in each waiter | Follow-up | Small allocator and indirection gain while the pool grows or renews failed receives. | One wrapper allocation removed per creation or renewal. Arrays and client header storage remain. |
| 12 | Cap Dekaf free storage and track live waiters | Follow-up | Potentially less GC scanning after bursts. Synchronization and pool misses can offset it. | Idle retention becomes bounded by policy. Size depends on observed peak and cap. |
| 13 | Use value slots in RabbitMQ's channel array | Follow-up | Negligible steady-state gain expected. Keep replacement synchronization. | About 24 B per initialized slot on x64. Channels and semaphores remain. |
| 14 | Use value entries for bound-context EF pending events | Follow-up | Can remove one allocation during enqueue. Copying, list growth, and attempt bookkeeping need measurement. | One wrapper allocation per bound event is the target. The ambient path retains reference nodes. |
| 15 | Return dead-letter rows as values | Follow-up | Potentially helps unusually large admin scans. Source/binary consumers need review. | Approximately 24 B per dense row on x64, excluding error strings and spare capacity. |
| 16 | Store partition catalog pairs as values | Follow-up | DDL and queries dominate. Explicit write-back can absorb any CPU gain. | Removes a wrapper per pair. A traversal snapshot adds references. |
| 17 | Format numeric type IDs directly as UTF-8 | Follow-up | Small cache-miss gain. Repeated sends use the existing cache. | Removes one short UTF-16 string per initial byte-cache entry. |
| 18 | Add `Unsafe.SkipInit` to the inline GUID buffer | Left out | The combined variant removes two zero stores, but timings overlap and the result is sensitive to codegen and noise. | No heap or stack reservation gain. Native method body can shrink 50 → 38 B in the probe. |
| 19 | Force inlining broadly | Left out | The hint inlined the old UUID reader and expanded a caller frame. Measure the new shape at its real call sites. | 0 B heap. Code duplication and stack effects vary by caller. |
| 20 | Repack public row/result structs or use byref-like rows | Left out | Potential copy/stride wins require compatibility or lifetime changes. | `Auto` still gave 96 B for the stored message. A custom nullable-duration representation could save 8 B/result or retry slot on x64. |
| 21 | Hand-vectorize span operations and loops | Left out | No demonstrated gap for the existing copy and search routines. | No known memory gain. More generated code and ISA coverage. |
| 22 | Switch ULIDs to monotonic generation | Left out | Prior eight-thread probe measured 10.2 ns/ID current versus 145.1/155.9 ns for the increment and random-increment variants, using aggregate throughput. A fixed-timestamp serial case favored monotonicity. | 0 B allocated per ID. PostgreSQL index/WAL effects remain unmeasured. |
| 23 | Extend ID-only reads to the dispatcher wrapper | Follow-up | Saves construction of one message per successful row and on exceptional logging paths. An interface check can offset the gain unless done once per batch. | 0 B heap on the existing path. Removes transient slice and struct construction. |
| 24 | Split Dekaf's private append result | Left out | May avoid a spill in the admission loop. Evidence depends on the actual Tier 1 caller and async hoisting. | No proven heap or state-machine size gain. The source aggregate currently measures 48 B. |

## Applied changes and exact call sites

### UUID timestamp and purge comparison

`OutboxMessageIds.GetUnixMilliseconds` implements the timestamp reader. Its callers are `GetTimestamp`, `EnsureTimeOrdered`, `OutboxDispatcher.RecordAgeAtPublish`, `RabbitMqConfirmedChannel.ConfirmWaiter.Arm`, and `Amqp10Messages.Create`. No caller needs its own implementation. The explicit little-endian reads describe the public default GUID byte format and work independently of the host byte order.

```csharp
[InlineArray(16)]
private struct GuidBytes
{
    private byte _first;
}

GuidBytes buffer = default;
Span<byte> bytes = buffer;
id.TryWriteBytes(bytes);
return ((long)BinaryPrimitives.ReadUInt32LittleEndian(bytes) << 16)
    | BinaryPrimitives.ReadUInt16LittleEndian(bytes[sizeof(uint)..]);
```

`NpgsqlOutboxStore.PurgeAsync` now compares the UUID at its reader loop directly. The original helper had one caller. The .NET unsigned GUID field comparisons have the same sign as PostgreSQL's byte comparison. The probe agreed on 116,384 equal, random, and sign-bit-boundary cases.

```csharp
var id = reader.GetGuid(0);
if (id.CompareTo(last) > 0)
    last = id;
```

[Timestamp helper](../../Princz.Outbox.Abstractions/Utils/OutboxMessageIds.cs) · [Purge loop](../../Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs) · [.NET GUID source](https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Guid.cs#L1010) · [PostgreSQL UUID source](https://github.com/postgres/postgres/blob/REL_18_STABLE/src/backend/utils/adt/uuid.c)

### Descriptor layout, byrefs and ID-only paths

In `OutboxMessageBatch`, change the private readonly `Descriptor` to sequential layout. Enumerate the input span in `CopyFrom` with `ref readonly`. Within the indexer, borrow the descriptor through a private checked ref return. Expose only the ID value through `GetId`. Use `GetId` in `NpgsqlOutboxReadBatch.RequireOwned` and both search loops in `NpgsqlOutboxSaveCommand.IndexOf`. Existing batch disposal and index checks apply to every path.

```csharp
foreach (ref readonly var message in messages)
{
    // Copy the payload and trace into the owned slab.
}

internal Guid GetId(int index) => GetDescriptor(index).Id;

private ref readonly Descriptor GetDescriptor(int index)
{
    ObjectDisposedException.ThrowIf(Volatile.Read(ref _released) != Live, this);
    ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
    return ref _messages[index];
}
```

The same pattern applies to `OutboxDispatcher.DispatchAsync` for the populated outcome, `PublishBatchAsync` for the transport result, `RequireOwned` for each sorted outcome, `NpgsqlOutboxSaveCommand.Bind` for each retry value, and `NpgsqlBatchWriteBuffer.Bind/TryReset` for metadata and holder slots. The dispatcher failure case reads the row once and reuses its fields. Byrefs remain in synchronous scopes.

```csharp
ref readonly var outcome = ref reported[i];
if (abandoned && outcome.Status == OutboxPublishStatus.Unavailable)
    continue;

results[i] = Classify(outcome, batch[i], alone: false, abandonToken);

foreach (ref readonly var failure in failures)
{
    // Bind existing retry parameters from failure.
}
```

Potential further sites are `OutboxDispatcher.DispatchAsync` on the success path and `PublishWindow.Observe` and `PublishAtAsync` on the exception paths. An optional internal ID accessor on Npgsql's batch wrapper could bypass full row construction at those sites. The dispatcher currently gets a by-value interface indexer, so a ref local there would bind a temporary. Preserve a fallback for custom stores before adding any accessor.

```csharp
internal interface IOutboxBatchIds
{
    Guid GetId(int index);
}

var ids = batch as IOutboxBatchIds;
var id = ids is null ? batch[index].Id : ids.GetId(index);
```

[Message batch](../../Princz.Outbox/Outbox/Storage/OutboxMessageBatch.cs) · [Dispatcher](../../Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs) · [Npgsql validation](../../Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxReadBatch.cs) · [Npgsql commands](../../Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxCommands.cs)

### Private results and insert holders

`OutboxDispatcher.PublishResult` holds ticks and a presence flag instead of embedding `Nullable<TimeSpan>`. Presence preserves zero, negative ticks, null, and the zero-initialized unfinished state. The only internal consumers are the dispatcher outcome array and its classification helpers.

```csharp
[StructLayout(LayoutKind.Auto)]
private readonly struct PublishResult(PublishState state, string? error, TimeSpan? retryAfter = null)
{
    private readonly long _retryTicks = retryAfter.GetValueOrDefault().Ticks;
    private readonly bool _hasRetryAfter = retryAfter.HasValue;

    internal PublishState State { get; } = state;
    internal string? Error { get; } = error;
    internal TimeSpan? RetryAfter => _hasRetryAfter ? TimeSpan.FromTicks(_retryTicks) : null;
}
```

`NpgsqlBatchWriteBuffer.Insert` embeds eight existing object references in a readonly struct. Grow the list before borrowing the span in `Bind`. Borrow the span in `TryReset` too. Neither loop changes the list while its span is live. This keeps the individual driver commands and parameters shared with their existing consumers.

```csharp
while (_inserts.Count < rows.Length)
    _inserts.Add(new Insert(sql.Insert));

var inserts = CollectionsMarshal.AsSpan(_inserts)[..rows.Length];
for (var i = 0; i < inserts.Length; i++)
{
    ref readonly var insert = ref inserts[i];
    ref readonly var row = ref rows[i];
    insert.Id.TypedValue = row.MessageId;
    // Bind the remaining fields to the same command holder.
}
```

[Dispatcher result](../../Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs) · [Batch write buffer](../../Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlBatchWriteBuffer.cs)

### Method-scoped stack initialization

Apply `[SkipLocalsInit]` only to `NpgsqlOutboxReadBatch.RequireOwned`. The Npgsql project enables the compiler option for the attribute. The confirmed copy and failed-ID loop fill the first slice, and the owned-ID loop fills the second slice. A slice is fully written before it is sorted or compared. The pooled fallback already works with unspecified contents.

```csharp
[SkipLocalsInit]
private void RequireOwned(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures)
{
    // Keep the existing early return, size check, scratch rental and full writes.
}
```

Exercise both sides of the 256-GUID scratch threshold, duplicated outcomes, and outcomes outside the claimed batch. The first write pass is redundant by construction. The isolated fill-and-sort probe provides timing context and does not establish an end-to-end speedup. [Npgsql validation](../../Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxReadBatch.cs) · [Microsoft guidance](https://learn.microsoft.com/en-us/dotnet/standard/unsafe-code/best-practices#19-uninitialized-locals-skiplocalsinit-and-unsafeskipinit)

## Left out and why

### Unsafe initialization and inlining

Use the following only as a measurement candidate for the UUID reader. Pair a method-scoped attribute with `Unsafe.SkipInit`. Preserve a full-write check before any read.

```csharp
[SkipLocalsInit]
private static long ReadUninitialized(Guid id)
{
    Unsafe.SkipInit(out GuidBytes buffer);
    Span<byte> bytes = buffer;
    if (!id.TryWriteBytes(bytes))
        throw new InvalidOperationException();

    return ((long)BinaryPrimitives.ReadUInt32LittleEndian(bytes) << 16)
        | BinaryPrimitives.ReadUInt16LittleEndian(bytes[sizeof(uint)..]);
}
```

With ordinary locals initialization, the intrinsic emitted identical native code to `default` in the original inline-buffer probe. The paired variant removes zeroing, so small timing gains remain plausible. I reran the comparison in separate processes with the same write guard in both arms. Timer measurements and disassembly are evidence at different levels. On a quiet host, repeat with normal tiered PGO and a caller-shaped benchmark before changing the initialized production helper. `TraceParentUtf8.TryParse` assigns a defined default on failure, and the dispatcher initializes unwritten array slots for cancellation and partial outcomes. Skipping those writes would change behavior.

| Guard-equivalent run | Initialized median and range | Paired skip median and range |
|---|---:|---:|
| 1 | 8.75 ns, 5.53–14.68 | 11.61 ns, 6.13–17.74 |
| 2 | 4.78 ns, 3.71–6.61 | 5.78 ns, 2.75–7.46 |

These are separate processes with seven alternating rounds per process. The first repeat overlapped a build and shows particular variance. The data leave room for a small gain or a regression on a different host. The generated-code reduction remains reproducible.

Additional inlining candidates are `GetUnixMilliseconds`, `OutboxMessageBatch.GetDescriptor/GetId`, the small `OutboxWireText` helpers, the `TraceParentUtf8` predicates, and `OutboxDispatcher.StartPublish`. Inspect each real Tier 1 caller and its code growth before adding an attribute. Tiny properties and span primitives can inline on their own. Existing `MessageTypeHelper.GetIdFromType` hints stay as they were.

### Transport windows and idle retention

Three locations rent waiter references for the entire batch: `KafkaOutboxPublisher.PublishBatchAsync`, `KafkaDekafOutboxPublisher.PublishBatchAsync`, and `RabbitMqOutboxPublisher.PublishBatchAsync`. NATS already rents by window. A bounded ring must preserve append order, late callbacks, outages, and cancellation. Validate error ownership before changing Dekaf's window.

```csharp
var window = Math.Min(count, maxInFlight);
var waiters = ArrayPool<DeliveryWaiter?>.Shared.Rent(window);
var slot = messageIndex % window;
// Reuse only after the previous row's waiter share has been released.
```

Dekaf's `Rent`, `Recycle`, `RentHeaders`, `ReturnHeaders`, and `DisposeCoreAsync` also need a shared idle-cap design. Track live waiters independently of the free list, remove a waiter after both owners release it, then return it to an idle cache only below the cap. Use live waiters for the disposal snapshot. Benchmark steady load, repeated bursts, and after-drain retention before choosing a cap.

```csharp
lock (_poolGate)
{
    _activeWaiters.Remove(waiter);
    if (_free.Count < retainedLimit)
        _free.Push(waiter);
}
```

### Other class-to-struct candidates

The [full inventory](micro-optimization-class-inventory.md) includes per-declaration decisions. These are the production changes with plausible value semantics beyond the applied Npgsql insert holders.

| Class and every affected path | Exact conversion and reason left out |
|---|---|
| `KafkaDekafRecordHeaders` in `KafkaDekafDeliveryWaiter._headers`, publisher `_freeHeaders`, `FillHeaders`, `TryFire`, and the single-send path | Store the holder as a mutable value. Return the waiter field by ref and pass it by ref to the fill helper. Pop and push the single-send value once per operation. Keep its arrays client-owned for the same duration. Changing the readonly field in the existing benchmark and testing trace buffer renewal, cancellation, and late client access are follow-up work. |
| `RabbitMqOutboxPublisher.ChannelSlot` in constructor, single send, batch, isolated send, `SendAsync`, `ReplaceClosedChannelAsync`, recovery and disposal | Store in the fixed array. Pass its integer slot index, reacquire the cell after each suspension and retain the semaphore object. Avoid copying slot state out before changing it. The gain is startup/retained storage and needs concurrency coverage. |
| `OutboxSaveChangesInterceptor.PendingMessage` in bound `AddPendingMessage`, `ContextPendingMessages.Pending`, `SaveAttempt.Claim`, save loops and commit/rollback cleanup | Split ambient linked nodes and context-bound value entries. Track claims with stable indices or another durable handle; never hold a list element ref across `SaveChangesAsync`. The ambient node stays a class. This is a transaction-lifecycle redesign. |
| `OutboxPartitioning.Pair` in `ListAsync` and `MaintainAsync` | Store a value per suffix and explicitly write back state transitions, including paths that stop early after one DDL operation. Iterate a stable snapshot of the keys if replacing dictionary entries. Database calls dominate and the algorithm needs reconciliation tests. |
| `OutboxDeadLetter` in `IOutboxStore.GetDeadLettersAsync`, `NpgsqlOutboxStore.GetDeadLettersAsync`, and callers | A readonly record struct removes the administrative result wrapper on dense lists. Changing the public type affects nullability, binary compatibility, and consumer serializers. Leave it for a public API decision. |

```csharp
private KafkaDekafHeaderState _headers = new();
internal ref KafkaDekafHeaderState HeaderState => ref _headers;
var populated = FillHeaders(ref waiter.HeaderState, message, out var key);

await _slots[slotIndex].Replacing.WaitAsync(ct);
// Resolve the array cell again to read or write Current.

private readonly record struct ContextQueueEntry(Type Type, object Event, Guid Id, string? TraceParent);
public readonly record struct OutboxDeadLetter(Guid Id, int TypeId, int RetryCount, string? Error, DateTime FailedOnUtc);
```

For the partition pair, stage changes in a local and write back transitions through an async-safe owner. The ordered keys must remain stable during the traversal.

```csharp
foreach (var suffix in pairs.Keys.ToArray())
{
    var pair = pairs[suffix];
    try
    {
        // Existing DDL steps update this local after each successful transition.
    }
    finally
    {
        pairs[suffix] = pair;
    }
}
```

A value-type `KafkaMessageScratch.ValueHeader` still boxes at `IHeader`. A value-type `MassTransitOutboxPublisher.MessageIdPipe` still boxes at `IPipe<PublishContext>`. Interface formatter singletons, options registration markers and `EmptyOutboxReadBatch` have similar limits. Shared waiters, transactions, notifiers, and leases need stable object identity. `Unreachable` and `FailedOpen` are atomically published reference snapshots. Copying a multi-field struct there would change the concurrency guarantees.

The batch enumerator must advance a mutable cursor and already marks its read-only members. A `ref struct` would disallow its existing interface boxing path, while concrete enumeration is already allocation-free. `OutboxStoredMessage`, `OutboxContentMetadata`, and Dekaf `Appended` need ordinary value lifetimes in arrays or async methods. A smaller synchronous shape for `Appended` could split its 48-byte result into separate out values, but requires evidence that the JIT actually spills that value. The Npgsql `CopyAsync` row has fields used across multiple awaits. Keep its copied snapshot until an alternative is demonstrably faster.

```csharp
KafkaDekafDeliveryWaiter? TryFire(in OutboxStoredMessage message,
    out ValueTask append, out OutboxPublishResult refusal);

var waiter = TryFire(message, out var append, out var refusal);
if (waiter is null)
    return refusal;
if (!append.IsCompletedSuccessfully)
    await AppendedAsync(append, waiter);
```

Apply that shape consistently to `TryFire`, `PublishOneAtATimeAsync` and `PublishBatchAsync`. Keep the async handover and refused-message meanings unchanged. Leave public `OutboxPublishResult` and `OutboxRetry` as positional records in this patch. A future compact version can use the private dispatcher's ticks-and-presence representation, with explicit init/deconstruction and compatibility tests if its public surface must stay usable.

For out-of-scope benchmark/test DTOs, the inventory marks potential conversions separately. A typical conversion is `internal readonly record struct Sample(int Count, double ElapsedMs);`. Review null sentinels and JSON/collection use, and leave payload-shaped benchmark types in their original form when changing the type would change the comparison.

### Cache misses, SIMD and ULIDs

`OutboxWireText.TypeNameUtf8` could encode its Int32 into a bounded scratch span and retain only the UTF-8 array. Both Kafka transports use that cache. RabbitMQ and NATS still require the string representation. This is first-use work, so keep the current straightforward cache factory until a workload makes the extra string allocation material.

```csharp
Span<byte> buffer = stackalloc byte[11];
if (!Utf8Formatter.TryFormat(typeId, buffer, out var written))
    throw new InvalidOperationException();

return buffer[..written].ToArray();
```

`OutboxMessageBatch.CopyFrom/GrowSlab` and `KafkaDekafRecordHeaders.Fill` already use span copy operations. `TraceParentUtf8` uses `SearchValues<byte>`, `ContainsAnyExcept`, and `SequenceEqual`; a fused implementation would need to preserve malformed-input, zero-ID, and delimiter behavior. `InboxConsumerId.Of` uses dependent FNV-1a steps and caches by type. SQL binding and send loops are dominated by state and external calls. No new hand-vectorized loop earned a place in this patch. [SIMD guidance](https://learn.microsoft.com/en-us/dotnet/standard/simd)

For monotonic ULIDs, the one change would be the `OutboxMessageIds` options used by both `New()` overloads. Keep explicit timestamp semantics and check multi-process behavior if that ever becomes an ordering requirement. The prior concurrent benchmark favors the current configuration.

## Reproduction and next validation

The timestamp probe used seeded 16-byte IDs, verified all 8,192 results against the original method, warmed both arms and alternated seven rounds of roughly 1.05 million results. It ran on .NET 10.0.15, Windows x64, with tiered compilation disabled for stable disassembly. The initialization follow-up used guard-equivalent variants and repeated runs in separate processes. Timing spreads are meaningful at this scale. An overlapping range leaves a small gain inconclusive, particularly on a shared machine.

Probe sources, samples, and native disassembly are in `artifacts/performance/74d5d20-micro-audit` and `artifacts/performance/micro-optimizations`. For an integrated run, compare baseline and patch with normal tiered PGO, identical GC, affinity and input on a quiet host. Include 100/1,000 rows, success and recovery paths, both PostgreSQL layouts, and pool growth and drain. Track p95/p99, CPU, managed B/op, and post-burst retained bytes. Run timing separately from traces.

The final Release solution build completed with zero warnings and errors. The 85 focused tests cover the dispatcher allocation and window contracts, worker allocations, batches, trace parsing, AMQP message construction, deadlines and package boundaries. A standalone probe checked the actual production assemblies. It verified 100,000 timestamp decodes, the 60/24/64-byte descriptor/outcome/insert layouts, validation on both sides of the scratch threshold, duplicate and foreign ID rejection, the packed retry-hint values, and command/payload reuse for both storage layouts. It passed again with hardware intrinsics disabled. These were broker-free checks. Docker's Linux daemon was unavailable, so PostgreSQL and broker integration tests and end-to-end performance remain open.

Install the trace tool with `dotnet tool install -g dotnet-trace` if needed. Check profiles with `dotnet-trace list-profiles`, and use `dotnet-trace ps` before selecting an existing target PID. For a launched harness:

```powershell
dotnet-trace collect --profile dotnet-common,dotnet-sampled-thread-time --show-child-io --output dispatch.nettrace -- dotnet path/to/Release/harness.dll
```

Use `gc-verbose` in a separate run for managed allocation samples and GC events. PerfView can inspect the resulting trace. Record the target revision, runtime, OS, process, UTC interval, command, and artifact location. [dotnet-trace documentation](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-trace)

The short verification capture is `artifacts/performance/micro-optimizations/verify-production/verify-smoke.nettrace`. It used dotnet-trace 9.0.661903 against the Release .NET 10.0.15 probe process on Windows x64 on 2026-11-16, from 09:23:10.520 to 09:23:10.982 UTC. It verifies the collection route. The short execution provides no representative dispatch profile.
