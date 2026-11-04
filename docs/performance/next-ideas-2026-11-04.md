# Next performance ideas — 2026-11-04

Exploration of the PR #4 working tree after the dispatcher simplification. Production and tuning source files remain unchanged during this exploration. The earlier 222-test result belongs to the preceding implementation; this round ran isolated probes and source checks.

The strongest new allocation lead is **shared-array-pool capacity under overlapping large-message work**. The smallest code candidate is **reusing JSON writers**. For database latency, prefer testing native batched operations before introducing another ownership model.

The later [JSON writer reuse implementation](json-writer-reuse-2026-11-04.md) acts on candidate 2 and records separate actual-assembly measurements and regression validation. The source-unchanged scope above describes this earlier exploration.

## Ranked candidates

| Priority | Idea | Evidence now | Next decision |
|---|---|---|---|
| 1 | Profile real ArrayPool churn; test its native retention setting if present | Synthetic 400-buffer bursts eliminated ~11 KB/rent with a native setting | Real pipeline event/allocation A/B with a retained-memory budget |
| 2 | Reuse an exclusively owned Utf8JsonWriter | Serializer-only allocation fell from 136 to 0 B/message after warmup | [Implemented; follow-up validation](json-writer-reuse-2026-11-04.md) |
| 3 | Insert and COMMIT in one NpgsqlBatch | 22 correctness checks passed on pinned Npgsql 10.0.3 | Real writer latency/allocation benchmark and in-flight cancellation/uncertain-commit tests |
| 4 | Complete batch N and acquire N+1 in one short batch | Three atomicity/result checks passed | Private all-success polling drain prototype under backlog |
| 5 | Transfer one committed producer-buffer owner instead of copying each message | Existing DotNext detach primitive passed an ownership check | Batch ownership/disposal redesign and pressure measurements |
| 6 | Reuse RabbitMQ BasicProperties and headers per in-flight send | Pinned client source supports the lifetime argument | Publisher-only A/B plus mandatory-return/shutdown/tracing checks |
| 7 | Replace pipeline waves with continuously refilling bounded workers | Current barrier and its idle-lane behavior are visible in code | Private drain comparison with shared fault/outage stop semantics |
| Lower | Pool the pipeline's async ValueTask state machines | Helps low concurrency; almost flat in the four-cycle-shaped burst | Profile the real workload before adding even a small patch |

These opportunities are not additive percentages. Pool sizing and single-owner payloads attack overlapping memory costs. No new competitor or end-to-end speed win is claimed.

## 1. Native ArrayPool capacity is a larger lead than another custom allocator

The normal pipeline can retain four batches of 100 payload arrays. A serialized 8 KB event can require a **16 KB pool bucket**. On this four-CPU runtime, the default partition retention can be smaller than that burst.

Same binary, separate fresh processes, .NET 10.0.14, ten warmup and twenty measured bursts:

| Simultaneously held arrays | Requested bytes | Default B/rent | Capacity 256 B/rent |
|---:|---:|---:|---:|
| 100 | 512 | 0 | 0 |
| 100 | 8,300 | 0 | 0 |
| 400 | 512 | 363 | 0 |
| 400 | 8,300 | 11,116 | 0 |

The separate event pass observed **271 allocations and 271 drops per 400-array burst** under defaults, versus zero after warmup with:

```text
DOTNET_SYSTEM_BUFFERS_SHAREDARRAYPOOL_MAXARRAYSPERPARTITION=256
```

Whole warm managed heap rose from 2,289,224 to 6,895,216 bytes, about **4.61 MB more retained memory**. This is not exact pool-only attribution.

This proves a capacity effect in the synthetic burst, **not that Outbox currently loses exactly these bytes**. Actual return threads, native frame buffers, sizes, timing and other pool users differ. The higher allocations already reported for large-message overlap are consistent with this mechanism but do not establish it.

Next experiment: count System.Buffers.ArrayPoolEventSource BufferAllocated/BufferDropped events during the real 8 KB/four-cycle workload. Then compare fresh processes with and without the setting. Measure allocations without the event listener, and record retained heap, GC and throughput separately. This setting affects the whole process and trades churn for memory; it should not become a blind default.

The runtime caps partition count at its reported processor count, so merely raising partition count does not bypass a small CPU quota. Raising per-partition retention is the relevant native experiment.

[Method, source and raw results](../../artifacts/next-ideas/array-pool-capacity/README.md).

## 2. JSON serialization can avoid its per-message writer allocation

[SystemTextJsonOutboxSerializer](../../Princz.Outbox/Serialization/SystemTextJsonOutboxSerializer.cs) currently creates a new Utf8JsonWriter for every message even when the destination is already pooled.

A synchronous serializer-only probe used a reused output buffer, flat event with Guid/text/integer fields, 512/8,192-character text, 1,000 warmups and three samples of 10,000 operations. Round trips were verified.

| Writer lifetime | Reflection metadata | Generated metadata |
|---|---:|---:|
| New writer per message | 136 B/message | 136 B/message |
| Reuse, park with Reset(Stream.Null) | 32 B/message | 32 B/message |
| Reuse, park with Reset(empty IBufferWriter) | **0 B/message** | **0 B/message** |

The parking buffer receives no writes; resetting to it releases the reference to the producer's destination. Switching through the stream overload incurred allocation in this runtime, so “pool it and reset to Stream.Null” is not the best zero-allocation path.

Use the existing object-pool dependency, with **exclusive rental per serialization call**. A singleton serializer must not share one mutable writer across producers. Reset it after success or converter failure, avoid retaining a disposed producer buffer, and handle nested/reentrant serialization by obtaining another rental.

The probe excludes output growth, a production pool implementation, business objects, database/broker work and decoding. It does not prove every converter is allocation-free. Generated metadata is already configurable through JsonSerializerOptions; it did not change these allocation counts. Fixed-order timing is not reliable evidence of a speed multiplier.

Sources/results: `artifacts/next-ideas/native-probes/json-writer/`.

## 3. One-trip producer commit now has runtime correctness evidence

Current writers await insertion and then transaction.CommitAsync separately. Explicit NpgsqlBatch commands containing INSERT(s) followed by COMMIT worked on **Npgsql 10.0.3**, prepared and unprepared, for per-row and UNNEST shapes.

**22 checks passed**, covering business-write atomicity, successful disposal after SQL COMMIT, insert failure, deferred constraint failure, already-aborted transactions, pre-cancellation, empty outbox/business commit, and repeated prepared use of one pooled physical connector.

Keep error barriers disabled, skip the redundant CommitAsync after successful SQL COMMIT, retain the existing empty and COPY paths, and use NpgsqlBatch rather than blindly appending semicolon SQL to positional commands.

This establishes supported behavior for these cases, not a measured speedup. The saving is one application/database round trip; local/network RTT determines its value. Sending COMMIT alongside INSERT widens the uncertain-outcome window when transport/cancellation fails. In-flight cancellation, lost replies and forbidden caller-committed transaction handling remain to investigate before changing the writers.

Sources/results: `artifacts/next-ideas/native-probes/one-trip/`.

## 4. Fuse completion and the next claim under sustained backlog

Use the existing CompleteSql and ClaimSql as **two statements in one NpgsqlBatch** with error barriers disabled. Its terminating Sync provides one implicit atomic transaction; an explicit transaction object/COMMIT is unnecessary for this shape.

The SQL-only probe passed:
- Correct attribution of previous affected-row count and next claimed row, with earlier writes visible to the next statement.
- A later error rolls back both completion and the next claim.
- An empty next claim still commits the previous completion.

For N healthy polled batches, application round trips/durability waits can change from **2N to N+1**. This does not imply halving physical fsync calls; PostgreSQL may group concurrent commits. At N=1 there is no saving and the empty final claim adds SQL work.

Start with a private explicit helper returning actual completion count, owned next batch, token and timestamp. Avoid a token-alias decorator just to squeeze this into the existing public interface. Fully drain/close the reader before acknowledging the old completion or publishing the next batch.

Scope costs matter: next-read failure now rolls back the previous completion too; payload transfer consumes next-lease lifetime; shutdown after commit can strand a prefetched lease. Preserve bounded release/expiry recovery, and start outside PAC, mixed retry/outage, custom-store and single-dispatcher paths.

Sources/results: `artifacts/next-ideas/native-probes/complete-claim/`. This is a tiny temporary-table proof, not a production-schema performance measurement.

## 5. Use the existing producer-buffer ownership transfer

DotNext's PoolingArrayBufferWriter.DetachBuffer already transfers written-memory ownership. The probe verified that:
- The writer resets.
- Disposing the producer writer does not return or invalidate the detached bytes.
- Disposing the detached owner returns the rented array exactly once.

The current [CopyBatch](../../Princz.Outbox/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlArrayWriteBuffer.cs) rents and copies every payload. A single transferred owner with descriptor slices could remove those copies/rents and reduce bucket-rounding overhead.

However, [OutboxMessageBatch.Dispose](../../Princz.Outbox/Outbox/Storage/OutboxMessageBatch.cs) currently returns each descriptor's backing array. Shared slices require **one explicit owner**, disposed once after every asynchronous publisher finishes. Simply pointing all descriptors at one array would double-return it.

Reserve queue capacity and establish ownership before insertion; preserve commit-only enqueue, failure cleanup and producer-disposal independence. Keep command parameter memory valid while insertion executes. The native primitive passed; full Outbox integration and performance are untested.

Sources/results: `artifacts/next-ideas/native-probes/buffer-owner/`.

## 6. Reuse native RabbitMQ properties before writing a confirm tracker

Pinned official RabbitMQ.Client 7.2.2 source shows it mutates an existing BasicProperties and uses its supplied headers. Properties/body are serialized into rented frames before socket submission; subsequent confirm tracking holds sequence/TCS state.

An exclusive per-in-flight properties rental could avoid the object, dictionary and dictionary-storage allocations after warmup. Return after awaited success, clear message IDs/type and confirmation/tracing headers, and conservatively discard on failure until reuse there is tested. Multiple sends share each channel, so one shared properties object per channel is unsafe.

No allocation saving is measured here. It still leaves ID strings, boxed sequence numbers and native confirm state.

Rejected shortcuts:
- A custom properties struct is copied into BasicProperties when tracked confirms are enabled.
- The optional native rate limiter is already disabled by this publisher's constructor call.
- There is no native batch-confirm API to switch on; concurrent sends already allow batched broker acknowledgements.
- Exchange/routing-key CachedString and avoiding unneeded ack-event subscriptions are already handled.
- .NET caches small integer strings 0–299. Current tuning TypeId **9102** is outside that cache, but adding another cache is only a small conditional saving.

[Exact pinned-source review](../../artifacts/allocation-simplification/rabbitmq-next-ideas.md).

## 7. Continuous workers are more promising than another layer of scheduling

The pipeline waits for a finite wave at Task.WhenAll. Faster lanes cannot refill while the slowest batch is still active. A bounded drain with one shared publish/isolation gate could reduce those gaps and amortize wave-level allocations.

Do not change public DispatchAsync to “drain forever”; existing callers/tests expect a finite wave. Compare a private helper first, with fresh scopes per batch and a shared outage/fault flag that stops new acquisitions while active work records outcomes. Otherwise healthy lanes can keep Task.WhenAll waiting indefinitely after another lane fails.

This changes neither database commit count nor guarantee by itself. It needs backlog evidence, cancellation/outage coordination and per-batch reporting before adoption.

## 8. Native pooled async builders are a small, conditional win

The private pipeline publisher wrapper uses default async ValueTask builders. Its returned values are awaited exactly once, so the native pooled builder fits its current lifetime.

Copied-wrapper/no-I/O results, including common TCS/burst harness overhead:

| Forced asynchronous shape | Default B/publication | Pooled B/publication |
|---|---:|---:|
| One pending | 376 | 200 |
| Four pending | 248 | 160 |
| 32 pending | 201 | 190 |
| 32 permits / 128 calls | 464 | 462 |
| Isolated retry | 384 | 200 |

The large low-concurrency saving largely disappears in the four-cycle-shaped burst; native caches have finite capacity. Also, the default single-batch worker bypasses this pipeline wrapper. This does not support presenting two builder attributes as a large p32/four-cycle optimization.

[Method and raw results](../../artifacts/next-ideas/pipeline-builder/README.md).

## Separate latency opportunity

For sparse traffic with producers and the active worker in different processes, the local notifier cannot wake that worker and the default five-second poll interval can dominate delivery latency. A coalesced PostgreSQL LISTEN/NOTIFY hint after commit, with polling retained for recovery, deserves measurement in that deployment. It improves sparse cross-process latency, not allocation; it needs a listener connection and reconnect/missed-hint handling.

## Recommended next work

Profile real large-message/four-cycle pool events first, while testing exclusive JSON writer reuse as the smallest code change. Then benchmark one-trip writer commit and a private completion/next-claim drain. Keep property reuse, ownership transfer and continuous workers behind their own small comparisons instead of stacking every idea into production.

No persistent pool setting or production change was made in this exploration, and no new competitor throughput result is claimed.
