# Allocation inventory reconciled with the 2026-12-18 measurements

This document joins the static allocation inventory of Princz.Outbox (worktree at ba84dd2, source as of 22891ae, net10.0) with the measurements taken on 2026-12-18. The end-to-end measurements are AllocationTick stacks from ten harness arms. The micro measurements are the GC.GetAllocatedBytesForCurrentThread probe and the BenchmarkDotNet reports. The machine-readable result is `inventory.json` in this folder. The scripts that built it are described at the end.

## What the inventory contains

`inventory.json` is one array of 474 entries.

- 471 entries are static findings. They come from 478 findings in 16 areas; seven findings that two areas reported at the same file, line and allocation type were merged, and each merged entry keeps both area tags and both ids.
- 3 entries are new, found only in the measurements (source `measured`, ids M-01 to M-03).
- No reviewer refuted any finding, so the refuted list is empty. The array would carry such entries with `verdict: "refuted"` and `inInventory: false`.

By verdict, the entries are:

| Verdict | Entries |
|---|---|
| confirmed | 361 |
| corrected (the corrected values are applied) | 36 |
| uncertain | 25 |
| added-by-reviewer | 49 |
| measured | 3 |

None is unverified, because every area had a review.

Each entry has `verdict`, `areas`, `ids`, `bytesEstimate` (the midpoint of the first byte figure in `bytesEach`; null for 24 entries whose size is given only in words), `payloadSized`, and `measured`.

- `measured` is null when no measurement covers the entry; 405 entries are null.
- Otherwise it is a list of matches. An e2e match is `{report, arm, path, caller, bytesPerMessage}`; a micro match is `{report, benchmark, bytes}`.
- 69 entries have a measurement: 55 from the e2e stacks and the rest from the micro probe and BenchmarkDotNet.
- 9 entries also carry a `contradiction` object with `claim`, `measured`, `rightSide` and `why`.

## How the measurements were matched

Every sampled stack of every arm was classified with the e2e analysis script's own owner and path rules (`e2e/scripts/analyze.py`). It was scaled to bytes per message with the window's exact allocation counter and divided by the message count of its path. The divisor is produced messages for write, dispatched for dispatch, and consumed for inbox.

Stacks owned by the library, or by a third-party package called from the library, were then mapped to inventory ids. Each of about 90 rules names a path, the nearest Princz frame, the allocated type and the first non-runtime frame. Stacks with no managed caller (transport and Npgsql I/O loops) were matched too, but they are kept apart in the tables as "no managed caller".

After matching, less than 1% of the library-attributable bytes in any arm is left without an inventory id; the largest remainder is 6 B per message. One exception concerns the rabbit-ef arm. There, 7.2 KB per message that the e2e report put on the write path belongs to the EF inbox commit. The stacks run through `EFCoreInboxRepository<T>.ProcessingSession.CommitAsync`, and the path classifier read `SaveChanges` as a write. The matcher moves those bytes to the inbox path (finding IN-33).

The "inventory predicts" column below is the sum of the inventory's own estimates for the items that each arm exercises at the default options:

- BatchSize 100, PublishParallelism 16, pooled Npgsql store, Npgsql array writer with 100 messages per producer transaction, Npgsql inbox with batch 1, and no tracing listener.
- Per-batch, per-save and per-poll items are divided by 100.
- The payload is 8 KB JSON, or 4 KB MessagePack on the Kafka, Dekaf and rabbit-msgpack arms, and 512 B on rabbit-b512.
- The ids in each path model are listed in `reconcile.py` (MODEL). The write model leaves out the conditional WN-16 (payload buffer growth), which is why MessagePack arms measure more than it predicts.


## Accounted against measured, per arm and path

| Arm | Path | Inventory predicts (B/msg) | Measured, library-attributable (B/msg) | Measured and matched to ids | Measured, not matched |
|---|---|---|---|---|---|
| rabbit | write | 7 | 18 | 18 | 0 |
| rabbit | dispatch | 334 | 220 | 218 | 1 |
| rabbit | inbox | 1,278 | 956 | 956 | 0 |
| rabbit-copy | write | 7 | 19 | 19 | 0 |
| rabbit-copy | dispatch | 334 | 176 | 174 | 2 |
| rabbit-copy | inbox | 1,278 | 808 | 804 | 5 |
| rabbit-msgpack | write | 7 | 73 | 74 | 0 |
| rabbit-msgpack | dispatch | 334 | 188 | 186 | 2 |
| rabbit-msgpack | inbox | 1,278 | 806 | 806 | 0 |
| rabbit-b512 | write | 7 | 8 | 10 | 0 |
| rabbit-b512 | dispatch | 243 | 183 | 182 | 1 |
| rabbit-b512 | inbox | 1,278 | 1,292 | 1,292 | 0 |
| rabbit-ef | write | 7 | 7,248 | 24 | 0 |
| rabbit-ef | dispatch | 334 | 204 | 203 | 1 |
| rabbit-ef | inbox | 1,278 | 41,968 | 49,188 | 6 |
| amqp10 | write | 7 | 0 | 17 | 0 |
| amqp10 | dispatch | 10,470 | 9,953 | 9,954 | 0 |
| amqp10 | inbox | 1,278 | 974 | 974 | 0 |
| amqp10-rerun | write | 7 | 0 | 15 | 0 |
| amqp10-rerun | dispatch | 10,470 | 9,943 | 9,942 | 0 |
| amqp10-rerun | inbox | 1,278 | 1,032 | 1,032 | 0 |
| kafka | write | 7 | 42 | 46 | 0 |
| kafka | dispatch | 406 | 342 | 341 | 1 |
| kafka | inbox | 1,278 | 1,732 | 1,732 | 0 |
| dekaf | write | 7 | 22 | 23 | 0 |
| dekaf | dispatch | 270 | 144 | 152 | 2 |
| dekaf | inbox | 1,278 | 1,757 | 1,756 | 0 |
| jetstream | write | 7 | 0 | 7 | 0 |
| jetstream | dispatch | 2,098 | 1,452 | 1,449 | 3 |
| jetstream | inbox | 1,278 | 1,165 | 1,163 | 2 |


### Reading the comparison

**Write path.** The inventory predicts about 7 B per message, from per-save costs divided over 100 messages. JSON arms measure 8-19 B. The extra bytes are the same per-save Npgsql boxes (WN-01, WN-07, WN-04), which are sampled more often than the 100-message amortisation implies, because a producer save often needs two round trips.

MessagePack arms measure 22-73 B. The difference is WN-16: the array writer's payload buffer (a DotNext PoolingArrayBufferWriter) outgrows the shared pool's buckets for a 100-message group, so each growth allocates a new array. The e2e report shows 0 B on the write path for amqp10 and jetstream, but the stacks attribute 7-17 B there, the same WN-01 boxes; the zero comes from rounding in the report's path split.

**Dispatch path.** At 8 KB payloads the inventory accounts for the store (about 92 B of Npgsql read-buffer boxes, ST-01, plus about 15 B of per-batch Npgsql work) and the transport's per-message items:

| Arm | Predicted (B/msg) | Measured (B/msg) | Main differences |
|---|---|---|---|
| RabbitMQ | 334 | 176-220 | Message id string RQ-01 (96 B predicted, 54-98 measured). RQ-03 (32 B predicted, 17-37 measured). |
| Confluent Kafka | 406 | 342 | Header key arrays KF-03: 130 B measured. |
| Dekaf | 270 | 144 | |
| AMQP 1.0 | 10,470 | 9,943-9,953 | The payload-sized encode copy AM-18 (about 8.5 KB predicted, 7.96-8.0 KB measured). WriteSymbol AM-22: about 7 times the prediction. |
| JetStream | 2,098 | 1,452 | RequestAsync TO-11: 900 B predicted, 546 B measured. |

The 512 B arm shows almost no ST-01, because 100 rows of 512 B fit in the read buffer.

**Inbox path.** The inventory predicts 1,278 B per consumed message for the Npgsql inbox at batch 1. Measured values are 806-1,292 B on the RabbitMQ, AMQP 1.0 and JetStream arms, and 1,732-1,757 B on Kafka and Dekaf.

The predicted per-message items all appear in every arm:
- the insert's Npgsql boxes, IN-20, 204-627 B;
- the commit boxes, IN-21, 164-271 B;
- the per-delivery NpgsqlConnection, IN-19, 75-178 B;
- the ProcessingSession, IN-15, 22-57 B.

The Kafka excess is IN-18, the pooled box misses of AttemptAsync, BeginProcessingAsync and TryInsertAsync: 737-752 B against 72-200 B elsewhere. The harness's Kafka consumer completes deliveries through Task.WhenAll, so the continuations hop threads and the one-slot caches miss.

The EF inbox arm (rabbit-ef) measures about 49 KB per consumed message. It is dominated by the non-pooled per-delivery DbContext (IN-R01, about 41 KB) and the SaveChanges pipeline of the commit (IN-33, about 7.5 KB). The inventory had both, but without a size.

**Not library-attributable and kept out of the ranking.**
- The broker clients' consumer side (RabbitMQ HandleBasicDeliver, AMQP receive, NATS consumer): 374-600 B per message, and 9.9 KB on JetStream.
- The harness's payload decode in Workload.Validate, its business writes, and its producer loop.
- The unattributed I/O-loop bytes of 84-657 B per message.

These are harness or consumer costs. The library only causes the consumer to run.

## Measurements per inventory id

| Id | Owner | Frequency | Inventory bytes | Measured B/msg per arm |
|---|---|---|---|---|
| IN-R01 | third-party | per-message | unknown (KBs without context pooling) | rabbit-ef 41,316 |
| AM-18 | third-party | per-message | 48 B + (body + 256) B; about 824 B at a 512 B body with Head | amqp10 7,995, amqp10-rerun 7,963 |
| IN-33 | third-party | per-save | unknown (small with nothing tracked; tens of KB with tracked | rabbit-ef 7,551 |
| AM-22 | third-party | per-message | 80 B default; +48 B per extra symbol | amqp10 1,143, amqp10-rerun 1,304 |
| IN-18 | runtime | per-message | ~130-240 B per miss (DisposeAsync ~130, TryInsertAsync ~210, | rabbit 113, rabbit-copy 72, rabbit-msgpack 119, rabbit-b512 139, rabbit-ef 32, amqp10 122, amqp10-rerun 131, kafka 737, dekaf 752, jetstream 200 |
| IN-20 | third-party | per-message | ~400-550 B | rabbit 446, rabbit-copy 382, rabbit-msgpack 368, rabbit-b512 627, rabbit-ef 204, amqp10 437, amqp10-rerun 466, kafka 559, dekaf 580, jetstream 561 |
| TO-11 | third-party | per-message | about 900 B per message, sampled (docs/performance/protoprom | jetstream 546 |
| TO-13 | third-party | per-message | about 300-400 B (estimate: ~100-150 ReplyTask, 24 TCS, 64 Ta | jetstream 319 |
| KF-02 | third-party | per-message | About 310-400 B per report, as six objects of 32-72 B each.  | kafka 271 |
| IN-21 | third-party | per-message | ~300-400 B | rabbit 210, rabbit-copy 202, rabbit-msgpack 164, rabbit-b512 251, rabbit-ef 30, amqp10 214, amqp10-rerun 227, kafka 262, dekaf 271, jetstream 212 |
| AM-19 | third-party | per-message | about 144 B (112 + 32) | amqp10 268, amqp10-rerun 215 |
| TO-14 | third-party | per-message | 104 B + about 96 B | jetstream 188, jetstream 76 |
| IN-19 | third-party | per-message | ~180 B | rabbit 127, rabbit-copy 85, rabbit-msgpack 96, rabbit-b512 178, rabbit-ef 40, amqp10 133, amqp10-rerun 129, kafka 85, dekaf 75, jetstream 129 |
| M-03 | third-party | per-message | measured about 130 B per produced message | jetstream 132 |
| KF-03 | third-party | per-message | 32-40 B per header. The three base headers (message-id, type | kafka 130 |
| TO-12 | third-party | per-message | about 310 B per message, sampled (protopromise-step0-results | jetstream 115, jetstream 73 |
| ST-01 | third-party | per-row | about 120-200 B per box, about 3 boxes per buffer refill; me | rabbit 110, rabbit-copy 73, rabbit-msgpack 90, rabbit-b512 1, rabbit-ef 74, amqp10 80, amqp10-rerun 97, kafka 89, dekaf 103, jetstream 87 |
| RQ-01 | library-code | per-message | 96 | rabbit 60, rabbit-copy 65, rabbit-msgpack 54, rabbit-b512 98, rabbit-ef 84 |
| TO-17 | third-party | per-message | about 300-600 B (estimate) | jetstream 90 |
| KF-05 | runtime | per-message | About 88 B (a 72 B struct plus the object header) | kafka 87 |
| AM-20 | third-party | per-message | about 328 B per frame (72 + 200 + 56) | amqp10 87, amqp10-rerun 58 |
| AM-23 | third-party | per-message | about 240 B per write burst | amqp10 86, amqp10-rerun 51 |
| TO-01 | library-code | per-message | 96 B | jetstream 84 |
| KF-04 | third-party | per-message | 48 B | kafka 62 |
| WN-16 | library-code | per-save | 128 KB to 16 MB per miss | rabbit-msgpack 57, kafka 22, dekaf 9 |
| IN-15 | library-code | per-message | 48 B (3 references + 2 bools) | rabbit 27, rabbit-copy 22, rabbit-msgpack 39, rabbit-b512 43, amqp10 32, amqp10-rerun 39, kafka 57, dekaf 54, jetstream 27 |
| M-01 | third-party | per-message | about 24-40 B; measured 13-55 B per consumed message | rabbit 33, rabbit-copy 40, rabbit-msgpack 20, rabbit-b512 55, rabbit-ef 13, amqp10 35, amqp10-rerun 41, kafka 32, dekaf 24, jetstream 34 |
| AM-03 | library-code | per-message | 136 B | amqp10 47, amqp10-rerun 55 |
| AM-15 | third-party | per-message | about 112 B (48 + 64) | amqp10 43, amqp10-rerun 36 |
| AM-01 | runtime | per-message | 104 B | amqp10 41, amqp10-rerun 24 |
| RQ-03 | third-party | per-message | 32 | rabbit 20, rabbit-copy 17, rabbit-msgpack 19, rabbit-b512 37, rabbit-ef 16 |
| AM-09 | library-code | per-message | 88 B (40 + 48) | amqp10 25, amqp10-rerun 33 |
| DL-18 | runtime | per-message | ~32 B or ~40 B | dekaf 33 |
| AM-07 | library-code | per-message | 88 B | amqp10 30, amqp10-rerun 22 |
| AM-16 | third-party | per-message | 96 B (24 + 72) | amqp10 30, amqp10-rerun 26 |
| RQ-04 | third-party | per-message | 40 | rabbit 24, rabbit-copy 23, rabbit-msgpack 30, rabbit-b512 25, rabbit-ef 30 |
| AM-04 | library-code | per-message | 96 B | amqp10 25, amqp10-rerun 16 |
| AM-21 | third-party | per-message | 48 B (2 x 24), more if a params array is used | amqp10 18, amqp10-rerun 12 |
| WN-01 | third-party | per-save | about 150-300 B per box; about 600-1,000 B per two-trip save | rabbit 11, rabbit-copy 18, rabbit-msgpack 6, rabbit-b512 4, rabbit-ef 12, amqp10 11, amqp10-rerun 11, kafka 15, dekaf 8, jetstream 3 |
| ST-05 | third-party | per-poll | about 150 B each | rabbit 5, rabbit-copy 3, rabbit-msgpack 5, rabbit-b512 6, rabbit-ef 11, amqp10 4, amqp10-rerun 6, kafka 12, dekaf 9, jetstream 7 |
| AM-14 | library-code | per-message | 24 B | amqp10 12, amqp10-rerun 5 |
| ST-10 | third-party | per-batch | about 150 + 250 + 150 B | rabbit 4, rabbit-copy 8, rabbit-msgpack 4, rabbit-b512 10, rabbit-ef 1, amqp10 1, amqp10-rerun 2, kafka 9, dekaf 10, jetstream 6 |
| WN-07 | third-party | per-save | about 56-100 B each; about 200-600 B per save | rabbit 6, rabbit-msgpack 6, rabbit-b512 2, rabbit-ef 8, amqp10 3, amqp10-rerun 3, kafka 5, dekaf 5 |
| ST-04 | third-party | per-poll | about 200-300 B (large state machine) | rabbit 3, rabbit-copy 2, rabbit-msgpack 2, rabbit-b512 8, rabbit-ef 5, amqp10 3, amqp10-rerun 1, kafka 4, dekaf 8, jetstream 1 |
| ST-13 | runtime | per-batch | about 150-300 B each, roughly 100-300 B per batch in total b | rabbit 4, rabbit-msgpack 6, rabbit-b512 4, amqp10 5, amqp10-rerun 4, kafka 7, dekaf 5 |
| ST-02 | third-party | per-poll | about 150-200 B (unknown exactly; DbConnection/Component bas | rabbit 3, rabbit-copy 2, rabbit-b512 7, rabbit-ef 6, amqp10 1, amqp10-rerun 2, kafka 6, dekaf 6, jetstream 2 |
| DL-01 | runtime | per-wake | ~96 B (P08 measured 97.7-101 B per warm wake; field layout n | rabbit 1, rabbit-b512 1, rabbit-ef 1, amqp10 2, kafka 6, dekaf 1 |
| ST-08 | third-party | per-poll | about 150 B per box, object[] about 32 B, boxed Int32 24 B;  | rabbit 3, rabbit-copy 2, rabbit-msgpack 1, rabbit-b512 4, rabbit-ef 4, amqp10 4, amqp10-rerun 6, kafka 5, dekaf 6, jetstream 2 |
| WN-04 | third-party | per-save | about 176 B | rabbit 1, rabbit-copy 2, rabbit-msgpack 5, rabbit-b512 4, rabbit-ef 4, amqp10 2, amqp10-rerun 1, kafka 3, dekaf 1, jetstream 4 |
| ST-07 | library-code | per-batch | 80 B (6 references, lane, state, 3 bools) | rabbit 3, rabbit-copy 3, rabbit-b512 2, amqp10 1, kafka 2, dekaf 1 |
| ST-09 | library-code | per-poll | about 140 B | rabbit 1, rabbit-msgpack 2, rabbit-b512 1, amqp10-rerun 2, kafka 2, dekaf 2, jetstream 2 |
| DB-01 | library-code | per-batch | about 400-500 B (estimated from the number of lifted locals  | rabbit-b512 1, amqp10-rerun 2, kafka 2 |
| ST-03 | third-party | per-poll | unknown, about 24-40 B | rabbit 2, rabbit-msgpack 1, rabbit-b512 1, kafka 1, dekaf 1 |
| ST-11 | third-party | per-batch | about 40-56 B (plus a pooled ArrayPool rent of per-element s | rabbit-b512 1, amqp10 1, amqp10-rerun 1, kafka 1 |
| ST-06 | third-party | per-row | about 48 B + about 100 B | kafka 1 |


Micro measurements that confirm or bound inventory entries:

| Id | Report | Benchmark | Measured |
|---|---|---|---|
| DB-01 | micro/probe.txt | dispatcher batch of 100, PublishParallelism 1 and 16, synchronous stub publisher | 0 B per batch |
| DB-02 | micro/probe.txt | dispatcher batch of 100, PublishParallelism 16 (window) | 0 B per batch |
| DB-08 | micro/probe.txt | dispatcher untraced batch of 100 (listener on) / traced batch of 100 | 856 B per batch untraced; 21,688 B per traced batch = about 888 B fixed + 208 B per row |
| DB-06 | micro/probe.txt | dispatcher traced batch of 100 (listener on) | about 208 B per traced row (144 B ids + 64 B link node) |
| DB-07 | micro/probe.txt | dispatcher traced batch of 100 (listener on) | included in the 208 B per traced row |
| DB-24 | micro/probe.txt | OutboxMessageBatch.CopyFrom 10 and 100 rows of 512 B + Dispose | 72 B per copy |
| SE-01 | micro/probe.txt | serializer Json FormatOrderPlaced Serialize<T> (IBufferWriter, reused) | 312 B per call |
| SE-02 | micro/probe.txt | serializer Json FlatEvent Serialize<T> (array) | 456 B = 24 + 425 B row; 0 B to a reused IBufferWriter |
| SE-03 | micro/probe.txt | serializer MemoryPack Serialize<T> (array) | 512 B = 24 + 488 B row; 0 B to a buffer writer |
| SE-04 | micro/probe.txt | serializer MessagePack / MessagePackNative / MessagePack+Lz4 Serialize<T> (array) | 424 / 400 / 400 B (24 + row); 0 B to a buffer writer |
| SE-05 | micro/probe2.txt | serializer MemoryPack/MessagePack/Native + Zstd Serialize<T> (array) | 160 / 168 / 152 B (24 + compressed row); 0 B to a buffer writer |
| AM-03 | micro/bdn/...Amqp10MessageBenchmark | Build, 512 B payload, IdFormat Text / Uuid | 920 / 792 B per message for the whole Amqp10Messages.Create set |
| AM-18 | micro/bdn/...Amqp10MessageBenchmark | BuildAndEncode minus Build, 512 B / 64 KB payload | 1,376 B at 512 B (Text), 1,456 B (Uuid); 66,400 B at 64 KB |
| KF-01 | micro/bdn/...N24_KafkaPayloadReuse | Jitter / Rotating / LargeBetween per 1,024 messages | 1,020 / 1,217 / 8,396 B per message; 0 B for identical lengths (KafkaClientMessageBenchmark) |
| TO-34 | micro/bdn/...N23_WolverineSendWait | Control (library wait) vs NoToken | 192 B vs 88 B floor = 104 B library |
| IW-R03 | micro/bdn/...N23_WolverineSendWait | Control vs NoToken | 104 B above the 88 B floor |
| DL-02 | micro/bdn/...N27_SignalDuringRelayedDrain | Relayed, 1 and 4 threads | 93-108 B per relayed wake; producer-side signal under 0.1 B |
| RQ-01 | micro (RabbitMQ publish setup) | message id string per message | under 96 B per message |


## Contradictions

The measurements contradict nine inventory claims. In eight of them the measurement is right; in one, the inventory is right.

1. **ST-01 (Npgsql read-buffer boxes on the claim).** The merged store totals say "about 55 B per KB of payload", which is 440 B per message at 8 KB. The stacks show 73-110 B at 8 KB, 89-103 B at 4 KB and about 1 B at 512 B. Only refills that have to wait for the socket allocate, and how often they wait does not scale with the payload between 4 and 8 KB. The measurement is right, and it agrees with the same area's corrected per-message figure of 85-100 B; only the per-KB rate in the totals text is wrong.
2. **IN-18 (inbox pooled box misses).** The inventory says 12.7 B per message on RabbitMQ and 19.2 B on JetStream. The stacks show 72-200 B on those arms and 737-752 B on Kafka and Dekaf. The measurement is right for the e2e concurrency (8 consumers, and Task.WhenAll on Kafka); the inventory figure came from a low-concurrency run. The cost is runtime-owned, but it lands on library methods. Whether the misses happen depends on how the host completes deliveries.
3. **IN-R01 and IN-38 (per-delivery EF DbContext).** The inventory says "KBs". The measurement is about 41 KB per consumed message, made up of ResolveService 24 KB, ShouldUseSameServiceProvider 2.9 KB, WithExplicit 2.4 KB and translator providers 1.3 KB. The cause is right; the size is an order of magnitude low. The measurement is right.
4. **IN-33 (EF SaveChanges in the inbox commit).** The size range holds, at 7.5 KB per consumed message. But the e2e report booked these bytes as write-path bytes (7,248 B per produced message), and that was wrong: the stacks run through the inbox ProcessingSession.CommitAsync. Both sides are partly right: the inventory had the right owner, and the measurement had the right size.
5. **SE-10 (serializer buffer growth "once per thread").** Recurring byte[] growth of 9-57 B per message was measured under MessagePackOutboxSerializer.Serialize(T, IBufferWriter). It belongs to WN-16, the unit of work's payload writer outgrowing the pool, not to SE-10's thread-static writer. The measurement is right about the bytes. SE-10 itself is not contradicted, because it was simply the wrong id for these bytes.
6. **AM-22 (AMQPNetLite WriteSymbol).** The inventory says about 80 B per symbol with two symbols at minimum. The measurement is 1,143-1,304 B per message. The measurement is right: the arrays are sampled directly under WriteSymbol. Which symbols are encoded per message has not been traced.
7. **TO-11 (NATS RequestAsync box).** The inventory says about 900 B per message, taken from an older sampled run. The measurement is 546 B. The measurement is right. The older figure probably included the reply-task objects that are now counted under TO-12 and TO-13.
8. **RQ-01 (RabbitMQ message id string, 96 B).** The measurement is 54-98 B per dispatched message, below 96 B in four of five arms. Here the inventory is right: ConfirmWaiter.Arm allocates the string for every message unconditionally. The gap is sampling and window-count error; there are about 60 samples per arm, and the dispatched counts come from database counters at the window edges.

## Allocations found only by measurement

These were traced to source and added to the inventory with source `measured`:

| Id | File:line | What | Measured | Owner |
|---|---|---|---|---|
| M-01 | Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxRepository.cs:25 (and :57) | Npgsql's BeginTransaction closure (`<>c__DisplayClass167_0`) on every delivery. It is the inbox twin of ST-03, which the inbox area missed. | 13-55 B per consumed message, all ten arms | third-party, from library code |
| M-02 | Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs:46 | RowDescription column-name strings on inbox inserts that run on a connector without the prepared statement (see IN-46) | 2-6 B per consumed message | third-party |
| M-03 | (NATS.Client.Core, no managed caller) | NatsException and NatsDeserializeException thrown and caught per reply in NatsMsg.BuildInternal through NatsRawSerializer and NatsUtf8PrimitivesSerializer | about 130 B per produced message on JetStream | third-party. Not the library publisher, which passes NatsPubAckReader.Default at NatsOutboxPublisher.cs:211. Most likely the harness consumer's ack replies. Left out of the library ranking until the request is identified. |

The pipeline's own pooled boxes (Drain, RunLaneAsync) appear at 1-2 B per message. They are covered by DL-03 and DL-04 (per wake) and are not separate items.

## Ranking at the default options (BatchSize 100, PublishParallelism 16)

Per-message and per-row items are counted directly, and per-batch and per-save items are divided by 100. Per-poll and per-wake items are listed separately as idle cost, and error paths separately too. Startup-only items are excluded. Where an e2e measurement exists, it replaces the estimate; the value used is the median over the arms that exercise the item.

### Headline: what a message costs, by owner

Measured items on the default path are listed first. A transport row applies only when that transport is used.

| # | Id | Owner | Applies to | B per message | Basis |
|---|---|---|---|---|---|
| 1 | IN-R01 | third-party (EF Core), caused by the library's per-delivery scope | EF inbox with AddDbContextFactory (non-pooled) | about 41,300 | measured |
| 2 | AM-18 | third-party (AMQPNetLite encode copy, payload-sized) | AMQP 1.0 | 7,960-8,000 at 8 KB | measured |
| 3 | IN-33 | third-party (EF SaveChanges) | EF inbox | about 7,550 | measured |
| 4 | AM-22 | third-party (AMQPNetLite WriteSymbol) | AMQP 1.0 | 1,140-1,300 | measured |
| 5 | IN-18 | runtime (pool misses in library async methods) | Npgsql inbox | 72-752 | measured |
| 6 | TO-11 | third-party (NATS RequestAsync) | JetStream | 546 | measured |
| 7 | IN-20 | third-party (Npgsql insert boxes) | Npgsql inbox | 204-627, median 456 | measured |
| 8 | TO-13 | third-party (NATS ReplyTask) | JetStream | 319 | measured |
| 9 | KF-02 | third-party (Confluent delivery report) | Confluent Kafka | 271 | measured |
| 10 | IN-21 | third-party (Npgsql commit boxes) | Npgsql inbox | 164-271 | measured |
| 11 | TO-14 | runtime and third-party (WaitAsync timer and promise) | JetStream | 264 | measured |
| 12 | AM-19 | third-party (Amqp.Delivery) | AMQP 1.0 | 215-268 | measured |
| 13 | TO-12 | third-party (NATS GetResultAsync) | JetStream | 188 | measured |
| 14 | IN-19 | third-party (NpgsqlConnection per delivery) | Npgsql inbox | 75-178 | measured |
| 15 | KF-03 | third-party (Confluent header key bytes) | Confluent Kafka | 130 | measured |
| 16 | ST-01 | third-party (Npgsql read-buffer refill boxes on the claim) | every transport | 73-110 at 4-8 KB rows | measured |
| 17 | RQ-01 | library (message id string) | RabbitMQ | 54-98 (96 by code) | measured |
| 18 | TO-01 | library (message id header string) | JetStream | 84 | measured |
| 19 | KF-05 | runtime (boxed rd_kafka_message) | Confluent Kafka | 87 | measured |
| 20 | IN-15 | library (ProcessingSession) | Npgsql inbox | 22-57 | measured |
| 21 | M-01 | third-party (BeginTransaction closure) | Npgsql inbox | 13-55 | measured |
| 22 | AM-03, AM-09, AM-07, AM-04, AM-14 | library (Amqp10Messages.Create objects) | AMQP 1.0 | 47-55, 25-33, 22-30, 16-25, 5-12 | measured |
| 23 | WN-16 | library (payload buffer growth past the pool) | Npgsql array writer with large groups | 9-57 | measured |

For the library-owned code on the core path, the largest per-message items are:
- the transport's per-message id strings: RQ-01 and TO-01 at 96 B by code, AM-04 for AMQP 1.0;
- the inbox ProcessingSession, IN-15, at 48 B;
- the AMQP 1.0 message objects, about 300 B together.

The store and dispatcher themselves cost under 5 B per message from library-owned objects (ST-07 80 B per batch, DB-01 and DB-02 box misses), as the micro probe confirms: 0 B per batch with synchronous publishers. Everything else on the core path is Npgsql or the broker client, called by the library.

Required allocations are kept out of the library-owned list:
- the payload byte[] for EF writers (SE-02 to SE-05, WE-08), which the probe measured as 24 B plus the row;
- the Wolverine payload copy (TO-30, IW-R01);
- the MassTransit deserialized message (SE-07, TO-21).

These cannot be removed without changing the third-party API in use.

### Full ranking: library-owned (top 45)

| # | Id | Applies to | Frequency | B/msg at batch 100 | Basis | Default options | Verdict | Member | Type |
|---|---|---|---|---|---|---|---|---|---|
| 1 | WN-12 | Npgsql writer | per-message | 1,638 | estimate | no: Batch writer (v1, v1-onetrip), units with more than 1024 messages | confirmed | NpgsqlBatchWriteBuffer.TryReset | Insert (NpgsqlBatchCommand + 7 NpgsqlParameter<T>) per messa |
| 2 | WN-R02 | Npgsql writer | per-message | 1,024 | estimate | no: Unit of work built with the public constructor instead of NpgsqlOutbox | added-by-reviewer | NpgsqlOutboxUnitOfWork.CommitAsync | NpgsqlBatchWriteBuffer, NpgsqlBatch, List<Insert>, NpgsqlBat |
| 3 | AM-08 | RabbitMQ AMQP 1.0 | per-message | 352 | estimate | no: Only for types with DeliveryDelayForType configured (DeliverAt non-nul | corrected | Amqp10Messages.Create | MessageAnnotations + Map internals + boxed long + KeyCollect |
| 4 | IN-26 | Npgsql inbox | per-message | 350 | estimate | no: Only when a lock-wait timeout is configured (AddNpgsqlInboxServices(da | confirmed | NpgsqlInboxInsert.WithLockWaitAsync | NpgsqlCommand (+ parameter collection, batch-command list) + |
| 5 | TO-29 | Wolverine | per-message | 300 | estimate | yes | confirmed | WolverineOutboxPublisher.PublishAsync | StateMachineBox<<PublishAsync>d__N> (PoolingAsyncValueTaskMe |
| 6 | TO-20 | MassTransit | per-message | 275 | estimate | yes | confirmed | MassTransitOutboxPublisher.PublishAsync | StateMachineBox<<PublishAsync>d__N> (PoolingAsyncValueTaskMe |
| 7 | WN-14 | Npgsql writer | per-message | 272 | estimate | yes | confirmed | SystemTextJsonOutboxSerializer.Rent | System.Text.Json.Utf8JsonWriter |
| 8 | IW-09 | RabbitMQ AMQP 1.0 | per-message | 260 | estimate | no: DeliveryDelayForType set for the type (deliverAt not null) | confirmed | Amqp10Messages.Create | MessageAnnotations + Map + arrays + boxed long |
| 9 | AM-12 | RabbitMQ AMQP 1.0 | per-message | 256 | estimate | no: Only with a traceparent. Wire formats with headers also create it (AM- | confirmed | Amqp10Messages.Create | ApplicationProperties + Dictionary internals + KeyCollection |
| 10 | AM-13 | RabbitMQ AMQP 1.0 | per-message | 256 | estimate | no: Only for types with a registered wire format (MassTransit/Wolverine in | confirmed | Amqp10Messages.Create | ApplicationProperties map growth |
| 11 | IW-03 | RabbitMQ AMQP 1.0 | per-message | 245 | estimate | no: Line 92: row has a traceparent, with or without a wire format. Line 10 | confirmed | Amqp10Messages.Create | AMQPNetLite ApplicationProperties + Map + int[3] + Entry[3] |
| 12 | IN-39 | EF Core | per-message | 210 | estimate | no: only for callers that use this caller-owned-transaction helper | confirmed | EFCoreInbox.ProcessInboxInTransactionAsync<TState> | AsyncStateMachineBox<<ProcessInboxInTransactionAsync>d__N<TS |
| 13 | IN-10 | MassTransit | per-message | 200 | estimate | yes | confirmed | InboxFilter<T>.Send | AsyncStateMachineBox<<Send>d__N> (Task<VoidTaskResult>) |
| 14 | TO-25 | MassTransit | per-message | 200 | estimate | no: only rows with a stored, valid traceparent; escapes into AsyncLocal, s | confirmed | MassTransitOutboxPublisher.PublishAsync | Activity + string (span id) |
| 15 | IW-07 | RabbitMQ AMQP 1.0 | per-message | 190 | estimate | yes | confirmed | Amqp10Messages.Create | Message + Data + ByteBuffer + AmqpMessage |
| 16 | IN-27 | Npgsql inbox | per-message | 176 | estimate | no: Lock-wait timeout configured and the server's lock_timeout is 0 (the d | confirmed | NpgsqlInboxInsert.SetLockWaitAsync | AsyncStateMachineBox<<SetLockWaitAsync>d__N> + NpgsqlCommand |
| 17 | DB-03 | dispatcher | per-message | 150 | estimate | no: Sequential path: one-message batches (every batch under light load), P | confirmed | OutboxDispatcher.PublishAtAsync | PoolingAsyncValueTaskMethodBuilder StateMachineBox<PublishAt |
| 18 | IN-17 | Npgsql inbox | per-message | 150 | estimate | no: only for duplicates on the Npgsql repository | confirmed | NpgsqlInboxRepository.BeginProcessingAsync / EndDu | AsyncStateMachineBox<<EndDuplicateAsync>d__N> (Task<VoidTask |
| 19 | DB-06 | dispatcher | per-message | 144 | estimate | no: Any ActivityListener on Princz.Outbox (an all-sources APM listener cou | confirmed | TraceParentUtf8.TryParse (from OutboxDispatcher.St | string (trace id hex, 32 chars) + string (span id hex, 16 ch |
| 20 | IN-09 | MassTransit | per-message | 136 | estimate | no: always (first delivery and duplicate) | confirmed | InboxConsumer<T>.Consume | AsyncStateMachineBox<<Consume>d__N> (Task<VoidTaskResult>) |
| 21 | IW-04/AM-11 | RabbitMQ AMQP 1.0 | per-message | 136 | estimate | no: Row has a traceparent. Reused by the wire headers, so a format adds no | confirmed | Amqp10Messages.Create | string (55 chars) |
| 22 | IW-13 | NATS | per-message | 136 | estimate | no: Row has a traceparent | confirmed | NatsOutboxPublisher.FillHeaders | string (55 chars) |
| 23 | IW-17 | MassTransit | per-message | 136 | estimate | no: Row has a valid traceparent, whether or not any listener exists | confirmed | MassTransitOutboxPublisher.PublishAsync | string (55 chars) |
| 24 | IW-20 | Wolverine | per-message | 136 | estimate | no: Line 71: row has a traceparent. Line 67: row has a correlation id. | confirmed | WolverineOutboxPublisher.SendRaw | string (55 chars) + string (36 chars) |
| 25 | SE-06 | serializer | per-message | 136 | estimate | yes | confirmed | SystemTextJsonOutboxSerializer.Rent | Utf8JsonWriter |
| 26 | TO-03 | NATS | per-message | 136 | estimate | no: only for rows enqueued under a recorded Activity (non-empty TraceParen | confirmed | NatsOutboxPublisher.FillHeaders | string |
| 27 | TO-23 | MassTransit | per-message | 136 | estimate | no: only rows with a stored, valid traceparent | confirmed | MassTransitOutboxPublisher.PublishAsync | string |
| 28 | TO-33 | Wolverine | per-message | 136 | estimate | no: only rows with a stored traceparent | confirmed | WolverineOutboxPublisher.SendRaw | string |
| 29 | WE-09 | EF Core | per-message | 136 | estimate | yes | confirmed | OutboxSaveChangesInterceptor.AddPendingMessages /  | OutboxMessageEntity |
| 30 | TO-10 | NATS | per-message | 125 | estimate | no: rare: only when the stream value has HasValueSequence or ValueIsEscape | confirmed | NatsPubAckReader.Deserialize | PubAckResponse + stream string (+ domain string) |
| 31 | IW-06 | RabbitMQ AMQP 1.0 | per-message | 120 | estimate | yes | confirmed | Amqp10Messages.Create | AMQPNetLite Properties (plus a boxed DateTime if the client  |
| 32 | IW-21 | Wolverine | per-message | 104 | estimate | yes | confirmed | WolverineOutboxPublisher.SendRaw | display class + delegate |
| 33 | IW-R03 | Wolverine | per-message | 104 | estimate | yes | added-by-reviewer | WolverineOutboxPublisher.PublishAsync | Task WaitAsync promise |
| 34 | TO-34 | Wolverine | per-message | 104 | estimate | yes | confirmed | WolverineOutboxPublisher.PublishAsync | Task.CancellationPromise<VoidTaskResult> |
| 35 | IW-05 | RabbitMQ AMQP 1.0 | per-message | 96 | estimate | no: Wire format set, or IdFormat Text (the default). With no wire format a | confirmed | Amqp10Messages.Create | string (36 chars) x 1-2 |
| 36 | IW-11 | NATS | per-message | 96 | estimate | no: Every message, with or without a wire format. Escapes into NatsHeaders | confirmed | NatsOutboxPublisher.FillHeaders | string (36 chars) |
| 37 | IW-12 | NATS | per-message | 96 | estimate | no: Row has a correlation id | confirmed | NatsOutboxPublisher.FillHeaders | string (36 chars) |
| 38 | IW-14 | RabbitMQ | per-message | 96 | estimate | yes | confirmed | ConfirmWaiter.Arm | string (36 chars) |
| 39 | IW-15 | RabbitMQ | per-message | 96 | estimate | no: Row has a correlation id | confirmed | ConfirmWaiter.Arm | string (36 chars) |
| 40 | AM-05 | RabbitMQ AMQP 1.0 | per-message | 96 | estimate | no: Row has a CorrelationId and (IdFormat = Text or the row has a wire for | corrected | Amqp10Messages.Create | string (36 chars) |
| 41 | TO-02 | NATS | per-message | 96 | estimate | no: only for rows that stored a CorrelationId | confirmed | NatsOutboxPublisher.FillHeaders | string |
| 42 | TO-32 | Wolverine | per-message | 96 | estimate | no: only rows with a CorrelationId | confirmed | WolverineOutboxPublisher.SendRaw | string |
| 43 | RQ-02 | RabbitMQ | per-message | 96 | estimate | no: Only when OutboxStoredMessage.CorrelationId is set. The string escapes | confirmed | ConfirmWaiter.Arm | string |
| 44 | TO-01 | NATS | per-message | 84 | measured (median of arms) | yes | confirmed | NatsOutboxPublisher.FillHeaders | string |
| 45 | IN-30 | EF Core | per-message | 80 | estimate | no: Only with EnableRetryOnFailure (strategy.RetriesOnFailure); per attemp | confirmed | EFCoreInboxRepository<T>.ExecuteProcessingAsync (r | ValueTaskSourceAsTask |


### Full ranking: third-party and runtime, caused by library calls (top 45)

| # | Id | Applies to | Frequency | B/msg at batch 100 | Basis | Default options | Verdict | Member | Type |
|---|---|---|---|---|---|---|---|---|---|
| 1 | IN-R01 | EF Core | per-message | 41,316 | measured (median of arms) | no: AddInboxServices() with a DI scope per delivery (InboxConsumer<T> cons | added-by-reviewer | EFCoreInboxServiceCollectionExtensions.AddInboxSer | OutboxDbContext and its EF internals (DatabaseFacade, state  |
| 2 | AM-18 | RabbitMQ AMQP 1.0 | per-message | 7,979 | measured (median of arms) | yes | confirmed | Amqp.SenderLink.SendInternal -> Amqp.Message.Encod | Amqp.ByteBuffer + byte[] |
| 3 | IN-33 | EF Core | per-save | 7,551 | measured (median of arms) | no: EF repository, every committed delivery or group | confirmed | EFCoreInboxRepository<T>.ProcessingSession.CommitA | EF SaveChanges internals (entry lists, command batches, asyn |
| 4 | WE-01 | EF Core | per-row | 3,072 | estimate | no: always, on both the interceptor and the unit-of-work path (UoW: EFCore | confirmed | OutboxSaveChangesInterceptor.AddPendingMessages (E | ModificationCommand + List<ColumnModification> + 7 ColumnMod |
| 5 | TO-18 | NATS | per-message | 1,536 | estimate | no: only with tracing on for the NATS.Net source | confirmed | NATS.Client.Core Telemetry (request and send activ | Activity (x2-3), tag storage, strings |
| 6 | AM-22 | RabbitMQ AMQP 1.0 | per-message | 1,224 | measured (median of arms) | yes | confirmed | Amqp.Types.Encoder.WriteSymbol (AMQPNetLite 2.5.4) | byte[] per symbol encode |
| 7 | RQ-08 | RabbitMQ | per-message | 750 | estimate | no: Only while the 128-frame BoundedChannel<OutgoingFrame> is full or the  | confirmed | RabbitMQ.Client.Impl.Channel.BasicPublishCoreAsync | AsyncStateMachineBox (non-pooled, x2-3) + BoundedChannel Voi |
| 8 | WE-R01 | EF Core | per-row | 614 | estimate | no: only contexts using OutboxStorageLayout.Split (OutboxSplitDbContext or | added-by-reviewer | OutboxMessageConfiguration.Configure (Split layout | second ModificationCommand + ColumnModification (id) + boxed |
| 9 | IN-36 | EF Core | per-message | 550 | estimate | no: only for duplicates on the EF repository | confirmed | EFCoreInboxRepository<T>.BeginProcessingAsync | EF + Npgsql rollback boxes |
| 10 | TO-11 | NATS | per-message | 546 | measured (median of arms) | yes | confirmed | NatsConnection.RequestAsync<ReadOnlyMemory<byte>,  | AsyncStateMachineBox<<RequestAsync>d__146> (or a pooled Stat |
| 11 | RQ-16 | RabbitMQ | per-message | 512 | estimate | no: Only when the shared pool has no array of that bucket in the per-core  | confirmed | RabbitMQ.Client.Impl.Framing.SerializeToFrames | byte[] (pool miss only) |
| 12 | IN-34 | EF Core | per-message | 500 | estimate | no: EF repository, every committed delivery or group | confirmed | EFCoreInboxRepository<T>.ProcessingSession.CommitA | EF async boxes + Npgsql Commit boxes |
| 13 | IN-50 | Npgsql inbox | per-message | 500 | estimate | no: only with tracing on for Npgsql (for example OpenTelemetry AddNpgsql); | confirmed | NpgsqlInboxInsert.TryInsertAsync (Npgsql tracing) | Activity + tag nodes + 2 x (ExecutionContext + AsyncLocalVal |
| 14 | RQ-11 | RabbitMQ | per-message | 500 | estimate | no: Only when RabbitMQ.Client's ActivitySource has listeners. SetNetworkTa | uncertain | RabbitMQ.Client.RabbitMQActivitySource.BasicPublis | Activity + tag storage (+ header strings) |
| 15 | IN-20 | Npgsql inbox | per-message | 456 | measured (median of arms) | yes | confirmed | NpgsqlInboxInsert.TryInsertAsync | Npgsql async state-machine boxes (ExecuteReader Task<NpgsqlD |
| 16 | IN-45 | Npgsql inbox | per-message | 450 | estimate | no: More concurrent deliveries than Maximum Pool Size. Background duplicat | confirmed | NpgsqlInboxRepository.BeginProcessingAsync (pool w | Npgsql open boxes + channel AsyncOperation + CancellationTok |
| 17 | IW-18 | MassTransit | per-message | 450 | estimate | no: Row has a valid traceparent, unconditionally. The code comment says th | confirmed | MassTransitOutboxPublisher.PublishAsync | Activity + ActivitySpanId hex string + 2 ExecutionContext/As |
| 18 | IN-31 | EF Core | per-message | 400 | estimate | no: only with EnableRetryOnFailure | confirmed | EFCoreInboxRepository<T>.ExecuteProcessingAsync | EF closure + Func + async lambda box + ExecuteImplementation |
| 19 | RQ-06 | RabbitMQ | per-message | 376 | estimate | no: Window path: only when TrySend's Wait(0) fails because another thread  | confirmed | RabbitMqConfirmedChannel.SendAsync (also RabbitMqO | SemaphoreSlim.TaskNode + AsyncStateMachineBox + Cancellation |
| 20 | AM-24 | RabbitMQ AMQP 1.0 | per-message | 350 | estimate | yes | corrected | Amqp.AsyncPump / Amqp.Session.OnDispose / Amqp.Sen | ByteBuffer + byte[] + Dispose + Accepted + List + object[] + |
| 21 | IN-14 | Npgsql inbox | per-message | 330 | estimate | no: Per attempt (more than one with an EF retrying strategy), only when th | confirmed | InboxProcessor.AttemptAsync | boxed LogValues<Guid> + LoggerFactoryScopeProvider.Scope + L |
| 22 | TO-13 | NATS | per-message | 319 | measured (median of arms) | yes | uncertain | ReplyTaskFactory.CreateReplyTask (NATS.Client.Core | ReplyTask<PubAckResponse> + TaskCompletionSource + Task + st |
| 23 | SE-01 | serializer | per-message | 312 | estimate | no: JSON codec, a message type with any member that an object, collection  | confirmed | SystemTextJsonOutboxSerializer.Serialize<T>(T, IBu | WriteStackFrame[] (4 frames) |
| 24 | WN-15 | Npgsql writer | per-message | 312 | estimate | yes | confirmed | SystemTextJsonOutboxSerializer.Serialize<T> | WriteStackFrame[] |
| 25 | KF-02 | Kafka (Confluent) | per-message | 271 | measured (median of arms) | yes | corrected | KafkaDeliveryWaiter.Report | DeliveryReport<Null,Null>, Error, Message<Null,Null> (Produc |
| 26 | RQ-07 | RabbitMQ | per-message | 250 | estimate | no: Window slow path: the channel SendAsync or FinishSendAsync box plus th | corrected | SendAsync / FinishSendAsync (:172) / RabbitMqOutbo | PoolingAsyncValueTaskMethodBuilder StateMachineBox |
| 27 | AM-19 | RabbitMQ AMQP 1.0 | per-message | 242 | measured (median of arms) | yes | confirmed | Amqp.SenderLink.SendInternal / Amqp.Delivery.GetDe | Amqp.Delivery + byte[4] |
| 28 | IW-08 | RabbitMQ AMQP 1.0 | per-message | 240 | estimate | no: Only a merged format (for example MassTransit RawJson plus Wolverine n | uncertain | Amqp10Messages.Create | int[7] + Entry[7] (resize) |
| 29 | IN-21 | Npgsql inbox | per-message | 213 | measured (median of arms) | yes | confirmed | NpgsqlInboxRepository.ProcessingSession.CommitAsyn | Npgsql Commit and ExecuteInternalCommand state-machine boxes |
| 30 | IN-24 | Npgsql inbox | per-row | 200 | estimate | no: only when a row is not yet in the read buffer (rare: 16-byte rows of a | confirmed | NpgsqlInboxInsertMany.InsertAsync | Npgsql Read state-machine box (Task<bool>) |
| 31 | WN-09 | Npgsql writer | per-row | 200 | estimate | no: Copy mode; roughly once per 8 KB of row data that does not flush synch | confirmed | NpgsqlOutboxUnitOfWork.WriteCopyAsync | AsyncStateMachineBox (Task) per suspended StartRow/Write cal |
| 32 | SE-08 | serializer | per-message | 150 | estimate | no: JSON rows on the MassTransit publisher, the only Deserialize caller in | uncertain | SystemTextJsonOutboxSerializer.Deserialize | ReadStackFrame[]; ArgumentState and Arguments<...> or boxed  |
| 33 | IW-01 | dispatcher | per-message | 144 | estimate | no: Row carries a valid version-00 traceparent. Call site 1: OutboxDispatc | confirmed | TraceParentUtf8.TryParse | 2 x string (32-char trace id, 16-char span id) |
| 34 | M-03 | NATS | per-message | 132 | measured (median of arms) | yes | measured | NATS reply deserialization (no Princz or harness f | NATS.Client.Core.NatsDeserializeException + NatsException +  |
| 35 | TO-14 | NATS | per-message | 132 | measured (median of arms) | yes | confirmed | Task.WaitAsync(TimeSpan, CancellationToken) inside | Task.CancellationPromise<VoidTaskResult> + TimerQueueTimer ( |
| 36 | KF-03 | Kafka (Confluent) | per-message | 130 | measured (median of arms) | no: Every Produce call, including each retry after queue-full. Our ValueHe | confirmed | KafkaOutboxPublisher.TryProduce | byte[] per header (Encoding.UTF8.GetBytes(header.Key)) |
| 37 | IN-18 | Npgsql inbox | per-message | 126 | measured (median of arms) | no: Probabilistic: only on a cache miss, that is when more deliveries are  | confirmed | InboxProcessor.AttemptAsync (and every PoolingAsyn | PoolingAsyncValueTaskMethodBuilder(<T>).StateMachineBox<TSta |
| 38 | KF-R02 | Kafka (Dekaf) | per-message | 125 | estimate | no: BatchPublish on or isolated retry, and the client's hand-over is pendi | added-by-reviewer | KafkaDekafOutboxPublisher.PublishBatchAsync / Appe | PoolingAsyncValueTaskMethodBuilder StateMachineBox<AppendedA |
| 39 | IN-19 | Npgsql inbox | per-message | 112 | measured (median of arms) | no: always (first delivery and duplicate) | confirmed | NpgsqlInboxRepository.BeginProcessingAsync | NpgsqlConnection |
| 40 | IN-35 | EF Core | per-message | 100 | estimate | no: EF repository, every session | confirmed | EFCoreInboxRepository<T>.ProcessingSession.Dispose | EF async boxes and diagnostics event data |
| 41 | TO-16 | NATS | per-message | 100 | estimate | yes | uncertain | NatsReadProtocolProcessor.ParseMessageHeader (NATS | string |
| 42 | TO-12 | NATS | per-message | 94 | measured (median of arms) | yes | confirmed | ReplyTask<PubAckResponse>.GetResultAsync (NATS.Cli | AsyncStateMachineBox<<GetResultAsync>d__18> |
| 43 | TO-17 | NATS | per-message | 90 | measured (median of arms) | no: only under write contention or back-pressure (other batches or threads | uncertain | CommandWriter.PublishAsync -> PublishStateMachineA | async box + SemaphoreSlim.TaskNode (+ CancellationPromise/ti |
| 44 | ST-01 | store | per-row | 88 | measured (median of arms) | no: only refills that suspend; scales with bytes read, read buffer size 8, | corrected | NpgsqlOutboxStore.ReadBatchAsync | AsyncStateMachineBox<int, NpgsqlReadBuffer.ColumnStream.<Rea |
| 45 | TO-24 | MassTransit | per-message | 88 | estimate | no: only rows with a stored, valid traceparent (the same helper is also re | confirmed | TraceParentUtf8.TryParse (called from MassTransitO | string (32 chars) + string (16 chars) |


### Required allocations

| # | Id | Applies to | Frequency | B/msg at batch 100 | Basis | Default options | Verdict | Member | Type |
|---|---|---|---|---|---|---|---|---|---|
| 1 | SE-07 | MassTransit | per-message | 16,448 | estimate + payload length | no: MassTransit publisher only, every format: JSON, MessagePack, MemoryPac | confirmed | MassTransitOutboxPublisher.PublishAsync | message object graph (plus a box when the message type is a  |
| 2 | TO-21 | MassTransit | per-message | 300 | estimate | yes | confirmed | MassTransitOutboxPublisher.PublishAsync | the message type's object graph (object + strings + collecti |
| 3 | AM-10 | RabbitMQ AMQP 1.0 | per-message | 40 | estimate + payload length | no: Only for content that is not array-backed, e.g. native or custom Memor | confirmed | Amqp10Messages.Body | Data + byte[payload] |
| 4 | IW-10 | RabbitMQ AMQP 1.0 | per-message | 24 | estimate + payload length | no: Only for a store returning native (non-array) memory. The shipped stor | confirmed | Amqp10Messages.Body | byte[] (payload) |
| 5 | IW-R01 | Wolverine | per-message | 24 | estimate + payload length | no: Every message sent through the Wolverine publisher. | added-by-reviewer | WolverineOutboxPublisher.SendRaw | byte[] (payload) |
| 6 | SE-02 | serializer | per-message | 24 | estimate | no: EF writers with the JSON codec (EFCoreOutboxUnitOfWork.cs:44, OutboxSa | confirmed | SystemTextJsonOutboxSerializer.Serialize<T>(T) and | byte[] |
| 7 | SE-03 | serializer | per-message | 24 | estimate | no: EF writers with the MemoryPack codec only. The Npgsql writers use the  | confirmed | MemoryPackOutboxSerializer.Serialize<T>(T) and Ser | byte[] |
| 8 | SE-04 | serializer | per-message | 24 | estimate | no: EF writers with the MessagePack codec, with LZ4 on or off. | confirmed | MessagePackOutboxSerializer.Serialize<T>(T) and Se | byte[] |
| 9 | SE-05 | serializer | per-message | 24 | estimate | no: EF writers with the zstd codec (called from :89 and :114). The rented  | confirmed | ZstdDictionaryOutboxSerializer.CompressToArray | byte[] |
| 10 | SE-12 | serializer | per-message | 24 | estimate + payload length | no: Only callers of the span overload reach this: OutboxSerializers.Deseri | confirmed | MessagePackOutboxSerializer.Deserialize(ReadOnlySp | byte[] |
| 11 | TO-30 | Wolverine | per-message | 24 | estimate + payload length | yes | confirmed | WolverineOutboxPublisher.SendRaw | byte[] |
| 12 | WE-08 | EF Core | per-message | 24 | estimate + payload length | no: always (interceptor uses Serialize(object, Type); unit of work uses Se | confirmed | OutboxSaveChangesInterceptor.AddPendingMessages /  | byte[] |
| 13 | IW-R02 | MassTransit | per-message | 0 | estimate + payload length | no: Every message sent through the MassTransit publisher. | added-by-reviewer | MassTransitOutboxPublisher.PublishAsync | deserialized message object graph |


### Idle cost: per poll and per wake (not per message)

An empty poll with the pooled store costs about 1.25 KB, almost all Npgsql:
- connection ST-02, 175 B;
- BeginTransaction closure ST-03, 32 B;
- claim ExecuteReader ST-04, 250 B;
- reader close ST-05, 150 B;
- rollback ST-08, about 525 B;
- EndInBackgroundAsync box ST-09, 140 B.

Each worker wait that finds no wake pending adds DL-01, about 96 B. Each LISTEN notification adds ST-18, about 580 B.

The GetBacklogAsync items (the G1-* entries) are per poll only every 5 s, so they cost about 1-2 KB per 5 s.

None of these was measurable in the e2e runs, which were never idle. The small per-message figures in the Measured column are the busy-time share.

| Id | Owner | Applies to | Frequency | Bytes each (estimate) | Measured B/msg | Member | Type |
|---|---|---|---|---|---|---|---|
| G1-R01 | third-party | store | per-poll | 1536 |  | NpgsqlOutboxStore.GetBacklogAsync | formatted log string (about 1.5 KB for 750 UTF-16 chars) + p |
| G1-12 | third-party | store | per-poll | 1126 |  | NpgsqlOutboxStore.GetBacklogAsync | Activity + tag nodes + boxed int tags + ExecutionContext/Asy |
| DB-R02 | third-party | dispatcher | per-poll | 717 |  | OutboxLogger.LogPublisherUnavailable (from OutboxB | formatted string and provider records (third-party) |
| G1-10 | third-party | store | per-poll | 717 |  | NpgsqlOutboxStore.GetBacklogAsync | AsyncStateMachineBox<...> for NpgsqlCommand.ExecuteReader, N |
| DL-06 | runtime | dispatcher | per-wake | 650 |  | OutboxDispatchTracing.RecordWorkerWake | Activity, ActivityTraceId/ActivitySpanId hex strings, DiagLi |
| WN-23 | third-party | Npgsql writer | per-wake | 550 |  | NpgsqlOutboxNotifier.SendAsync | AsyncStateMachineBox x2-3 |
| DB-10 | library | dispatcher | per-wake | 500 |  | OutboxDispatchTracing.RecordWorkerWake | Activity + trace id and span id strings + events list + Diag |
| G1-R02 | library | store | per-poll | 450 |  | NpgsqlOutboxStore.OpenAsync | PoolingAsyncValueTaskMethodBuilder<NpgsqlConnection>.StateMa |
| DL-04 | runtime | dispatcher | per-wake | 400 |  | OutboxPipeline.Drain.RunLaneAsync | PoolingAsyncValueTaskMethodBuilder<OutboxDispatchResult>.Sta |
| PE-28 | third-party | dispatcher | per-wake | 358 |  | NpgsqlOutboxNotifier.ListenAsync (steady loop) | Npgsql async boxes, NpgsqlNotificationEventArgs + strings |
| G1-07 | third-party | store | per-poll | 350 |  | NpgsqlOutboxStore.GetBacklogAsync | NpgsqlCommand + NpgsqlParameterCollection (+ List<NpgsqlPara |
| DL-07 | third-party | dispatcher | per-wake | 300 |  | OutboxBackgroundService.Record | string (formatted message) plus logging provider buffers |
| G1-04 | library | store | per-poll | 300 |  | NpgsqlOutboxStore.GetBacklogAsync | PoolingAsyncValueTaskMethodBuilder<OutboxBacklog>.StateMachi |
| PE-03 | runtime | store | per-poll | 275 |  | OutboxDispatcher.DispatchAsync (+ NpgsqlOutboxStor | PoolingAsyncValueTaskMethodBuilder StateMachineBox<TStateMac |
| DL-05 | runtime | dispatcher | per-wake | 264 |  | OutboxBackgroundService.ExecuteAsync | PoolingAsyncValueTaskMethodBuilder StateMachineBox<...> for  |
| ST-04 | third-party | store | per-poll | 250 | 2.85 | NpgsqlOutboxStore.ReadBatchAsync | AsyncStateMachineBox<NpgsqlDataReader, NpgsqlCommand.<Execut |
| RQ-05 | third-party | RabbitMQ | per-wake | 230 |  | RabbitMQ.Client.Impl.InboundFrame.ReadFromPipeAsyn | AsyncStateMachineBox<ReadFromPipeAsync> (non-pooled async Va |
| ST-21 | third-party | dispatcher | per-wake | 225 |  | NpgsqlWalOutboxNotifier.WatchAsync | Npgsql read boxes (ReadMessageLong, ReadAsyncLong); message  |
| PE-02 | third-party | store | per-poll | 200 |  | NpgsqlOutboxStore.OpenAsync / ReadBatchAsync | NpgsqlConnection + Npgsql internal async state-machine boxes |
| G1-06 | third-party | store | per-poll | 180 |  | NpgsqlOutboxStore.OpenAsync | NpgsqlConnection |
| DL-03 | runtime | dispatcher | per-wake | 176 |  | OutboxPipeline.Drain.StartLanes | PoolingAsyncValueTaskMethodBuilder.StateMachineBox<Drain.<Ru |
| ST-02 | third-party | store | per-poll | 175 | 3.4 | NpgsqlOutboxStore.OpenAsync | Npgsql.NpgsqlConnection |
| G1-03 | library | dispatcher | per-poll | 168 |  | OutboxBackgroundService.RefreshOldestPendingAgeAsy | PoolingAsyncValueTaskMethodBuilder.StateMachineBox<RefreshOl |
| ST-05 | third-party | store | per-poll | 150 | 5.9 | NpgsqlOutboxStore.ReadBatchAsync | AsyncStateMachineBox<bool, NpgsqlDataReader.<NextResult>d__5 |
| ST-08 | third-party | store | per-poll | 150 | 3.8 | NpgsqlOutboxReadBatch.EndAsync | AsyncStateMachineBox<VoidTaskResult, NpgsqlTransaction.<Disp |
| PE-01 | library | store | per-poll | 144 |  | NpgsqlOutboxReadBatch.EndInBackgroundAsync | AsyncStateMachineBox<EndInBackgroundAsync> (Task<VoidTaskRes |
| ST-09 | library | store | per-poll | 140 | 1.8 | NpgsqlOutboxReadBatch.EndInBackgroundAsync | AsyncStateMachineBox<VoidTaskResult, NpgsqlOutboxReadBatch.< |
| G1-08 | third-party | store | per-poll | 120 |  | NpgsqlOutboxStore.GetBacklogAsync | NpgsqlBatchCommand |
| AM-R01 | third-party | RabbitMQ AMQP 1.0 | per-wake | 110 |  | Amqp.AsyncPump.ReceiveBufferAsync / Amqp.TcpTransp | SocketTaskCompletionSource<int> + Task<int> + two AsyncState |
| DL-01 | runtime | dispatcher | per-wake | 96 | 1.15 | OutboxNotifier.WaitAsync | System.Threading.Channels AsyncOperation<byte> (blocked read |
| DL-02 | runtime | dispatcher | per-wake | 96 |  | OutboxWakeRelay.RunAsync | System.Threading.Channels AsyncOperation<byte> (via OutboxNo |
| WN-22 | runtime | Npgsql writer | per-wake | 96 |  | OutboxNotifier.WaitAsync | System.Threading.Channels AsyncOperation<int> + Cancellation |
| WN-R03 | third-party | Npgsql writer | per-wake | 90 |  | NpgsqlOutboxNotifier.SendAsync | string (2 column names per round) |
| G1-01 | library | dispatcher | per-poll | 64 |  | OutboxBackgroundService.RefreshOldestPendingAgeAsy | Linked1CancellationTokenSource (CancellationTokenSource subc |
| G1-09 | third-party | store | per-poll | 64 |  | NpgsqlOutboxStore.GetBacklogAsync | CancellationTokenSource.Registrations + CallbackNode (probab |
| ST-18 | third-party | dispatcher | per-wake | 40 |  | NpgsqlOutboxNotifier.ListenAsync | AsyncStateMachineBox<bool, NpgsqlConnector.Wait> + read boxe |
| ST-03 | third-party | store | per-poll | 32 | 0.9 | NpgsqlOutboxStore.ReadBatchAsync | Npgsql.NpgsqlConnection+<>c__DisplayClass167_0 |
| G1-11 | third-party | store | per-poll | 32 |  | NpgsqlOutboxStore.GetBacklogAsync | string x2 |


### Error paths (top 30)

| Id | Owner | Applies to | Frequency | Bytes each (estimate) | Measured B/msg | Member | Type |
|---|---|---|---|---|---|---|---|
| DB-17 | library | core | error-path | 4120 |  | OutboxErrorText.ForStorage | string |
| PE-27 | library | core | error-path (per failed message) | 4120 |  | OutboxErrorText.ForStorage / Describe (retry-lane  | string |
| PE-25 | runtime | dispatcher | error-path | 2304 |  | OutboxRetryService.ExecuteAsync (catch branch) | exception + strings, DelayPromiseWithCancellation + TimerQue |
| RQ-14 | library | RabbitMQ | error-path | 2304 |  | Finish / Arm (:205) / OnReturnAsync (:313) / OnShu | Exception (+ stack trace data when thrown at GetResult) |
| G2-28 | third-party | store | error-path | 2048 |  | OutboxPartitioning.InPrologueAsync / CatalogAsync  | PostgresException / NpgsqlException + TimeoutException + str |
| ST-22 | third-party | store | error-path | 2048 |  | NpgsqlOutboxStore.ReadBatchAsync | NpgsqlException / PostgresException / OperationCanceledExcep |
| DL-16 | library | dispatcher | error-path | 2048 |  | OutboxBackgroundService.Record | ExceptionDispatchInfo plus stack-trace arrays on rethrow; Er |
| IN-43 | third-party | Npgsql inbox | error-path | 2048 |  | NpgsqlInboxRepository.BeginProcessingAsync (catch) | Npgsql exception + ExceptionDispatchInfo + stack-trace strin |
| IN-28 | library | Npgsql inbox | error-path | 1536 |  | NpgsqlInboxInsert.WithLockWaitAsync | PostgresException + InboxClaimTimeoutException + stack trace |
| KF-13 | third-party | Kafka (Confluent) | error-path | 1536 |  | KafkaOutboxPublisher.TryProduce / WaitForRoomAsync | Per attempt: TypedDeliveryHandlerShim_Action, header key byt |
| WN-24 | library | Npgsql writer | error-path | 1536 |  | NpgsqlOutboxNotifier.SendAsync | Exception, log state, delay promise + timer, NpgsqlDataSourc |
| TO-R04 | library | NATS | error-path | 1024 |  | NatsPubAckReader.IsStored | JsonException (x2) with stack traces |
| TO-R01 | library | NATS | error-path | 819 |  | OutboxWireFormats.RejectReason (via OutboxWireCach | string |
| SE-14 | library | serializer | error-path | 768 |  | OutboxSerializers.DeserializeMemory (also Deserial | InvalidDataException + message string + stack trace |
| AM-26 | library | RabbitMQ AMQP 1.0 | error-path | 768 |  | Amqp10Outcomes.Classify | strings, Error, AmqpMessageRejectedException, Symbols, decod |
| AM-28 | library | RabbitMQ AMQP 1.0 | error-path | 768 |  | RabbitMqAmqp10OutboxPublisher.PublishCoreAsync | TaskCanceledException + List<object?> + continuation task +  |
| RQ-R04 | third-party | RabbitMQ | error-path | 768 |  | RabbitMQ.Client basic.return and basic.nack handli | event args, strings, Dictionary, body buffer |
| KF-10 | library | Kafka (Dekaf) | error-path | 696 |  | KafkaDekafDeliveryWaiter.Arm / KafkaDekafOutboxPub | Dekaf Headers (sealed class) + List<Header> + Header[6] + tw |
| DB-13 | third-party | dispatcher | error-path (per failed message) | 666 |  | OutboxDispatcher.Classify -> OutboxLogger.LogPubli | boxed Guid, boxed OutboxPublishStatus, formatted string, pro |
| WE-28 | library | EF Core | error-path | 666 |  | OutboxSaveChangesInterceptor.ValidateMessage and v | string + ArgumentException/InvalidOperationException + stack |
| IW-29 | library | core | error-path | 620 |  | OutboxWireFormats.RejectReason | string (interpolated) |
| IN-42 | library | Npgsql inbox | error-path | 500 |  | InboxProcessor.ProcessAsync | ArgumentException + stack trace (+ faulted Task in the wrapp |
| DL-15 | third-party | dispatcher | error-path | 450 |  | OutboxBackgroundService.TrackOutage | string (formatted log message) plus provider buffers |
| IW-28 | library | RabbitMQ | error-path | 450 |  | RabbitMqOutboxPublisher.TryClassify | strings + CD node |
| G2-14 | library | store | error-path | 400 |  | OutboxPartitioning.MaintainAsync | Func<KeyValuePair<string,Pair>,bool> + Func<KeyValuePair<str |
| G2-34 | third-party | store | error-path | 400 |  | OutboxPartitioning.ReportHeadroomAsync | string + boxed TimeSpan/DateTime (provider-dependent) |
| KF-18 | third-party | Kafka (Dekaf) | error-path | 400 |  | KafkaDekafOutboxPublisher.PublishOneAtATimeAsync | SemaphoreSlim TaskNode when contended + FlushAsync machinery |
| IW-30 | library | Kafka (Dekaf) | error-path | 380 |  | KafkaDekafDeliveryWaiter.Arm | Headers + Header[6] + 2 x byte[36] |
| IN-22 | third-party | Npgsql inbox | error-path (per failed message) | 350 |  | NpgsqlInboxRepository.EndDuplicateAsync | Npgsql Rollback and ExecuteInternalCommand state-machine box |
| IW-27 | library | RabbitMQ | error-path | 275 |  | RabbitMqOutboxPublisher.StillMissing | string (interpolated) |


### Periodic and per-connection items (top 30, not per message)

| Id | Owner | Applies to | Frequency | Bytes each (estimate) | Measured B/msg | Member | Type |
|---|---|---|---|---|---|---|---|
| G1-13 | third-party | store | per-connection | 30720 |  | NpgsqlOutboxStore.OpenAsync | NpgsqlConnector, 8 KB read and write buffers, Socket/Network |
| PE-30 | library | dispatcher | per-connection | 16384 |  | NpgsqlWalOutboxNotifier.WatchAsync (reconnect) | connections, commands, strings (slot name 112 B), CTS, Task  |
| ST-R04 | library | store | per-period | 4096 |  | NpgsqlOutboxStore.PurgeAsync | NpgsqlConnection + NpgsqlCommand x3 + NpgsqlParameterCollect |
| PE-17 | library | store | per-period | 3584 |  | OutboxPartitioning.MaintainAsync / CatalogAsync /  | closure + Func + async box, SortedDictionary + nodes, Pair,  |
| ST-R03 | library | store | per-connection | 3072 |  | NpgsqlLaneOutboxStore.AcquireAsync | NpgsqlLaneOutboxStore+Lane + NpgsqlOutboxReadCommand + Npgsq |
| PE-07 | third-party | core | per-period | 3072 |  | DefaultHealthCheckService.CheckHealthAsync / RunCh | framework objects (closures, Task, scope, context, Dictionar |
| G2-26 | library | store | per-period | 2560 |  | OutboxPartitioning.FinishAsync | AsyncStateMachineBox x2 + display class + Func<NpgsqlConnect |
| PE-22 | library | store | per-period | 2560 |  | OutboxPartitioning.DetachAsync / FinishAsync (and  | string (DDL, names), closure + Func + async box, NpgsqlComma |
| DL-10 | third-party | dispatcher | per-period | 2304 |  | OutboxBackgroundService.RefreshOldestPendingAgeAsy | NpgsqlConnection, NpgsqlCommand (with its parameter collecti |
| PE-19 | library | store | per-period | 2048 |  | OutboxPartitioning.EnsureAsync | closure + Func + async Task box, NpgsqlCommand + 4 NpgsqlPar |
| ST-16 | third-party | store | per-period | 1536 |  | NpgsqlOutboxStore.GetBacklogAsync | NpgsqlConnection + NpgsqlCommand + NpgsqlParameterCollection |
| PE-29 | library | dispatcher | per-connection | 1536 |  | NpgsqlOutboxNotifier.ListenAsync (reconnect) | NpgsqlConnection, string, NpgsqlCommand x2, DelayPromise + t |
| PE-20 | library | store | per-period | 1280 |  | OutboxPartitioning.MaintainAsync -> GuardAsync | string x2, NpgsqlCommand + 3 NpgsqlParameter, boxed Boolean |
| G2-16 | library | store | per-period | 1229 |  | OutboxPartitioning.EnsureAsync (async lambda) | NpgsqlCommand + 4 NpgsqlParameter<T> + string + boxed Int32  |
| G2-30 | library | store | per-period | 1178 |  | NpgsqlOutboxStore.PurgeAsync (private) | NpgsqlCommand + NpgsqlParameterCollection + NpgsqlParameter< |
| PE-13 | library | store | per-period | 1178 |  | NpgsqlOutboxStore.PurgeAsync (private) | NpgsqlCommand + NpgsqlParameterCollection + List/array + int |
| G2-09 | third-party | store | per-period | 819 |  | OutboxPartitioning.ListAsync | NpgsqlCommand + NpgsqlParameterCollection + NpgsqlParameter< |
| G2-22 | library | store | per-period | 819 |  | OutboxPartitioning.ReadNewestBoundAsync | NpgsqlCommand + NpgsqlParameter<string> + string + boxed Gui |
| PE-09 | third-party | store | per-period | 819 |  | NpgsqlOutboxStore.GetBacklogAsync | NpgsqlConnection, NpgsqlCommand (+ NpgsqlParameterCollection |
| PE-21 | library | store | per-period | 768 |  | OutboxPartitioning.ReportHeadroomAsync / NewestBou | closure + Func, NpgsqlCommand + NpgsqlParameter<string>, str |
| WN-17 | third-party | Npgsql writer | per-connection | 768 |  | NpgsqlPreparation.EnsurePreparedAsync | Npgsql PreparedStatement, name string, async boxes |
| G2-20 | third-party | store | per-period | 666 |  | OutboxPartitioning.InPrologueAsync | 3-4 NpgsqlCommand + NpgsqlParameterCollection + boxed Boolea |
| ST-19 | third-party | dispatcher | per-period | 500 |  | NpgsqlOutboxNotifier.ListenAsync | AsyncStateMachineBox<int, ExecuteNonQuery> + AsyncStateMachi |
| IW-R05 | library | NATS | per-connection | 450 |  | NatsOutboxPublisher.SendAsync | NatsHeaders + dictionary buckets and entries |
| G2-01 | library | store | per-period | 400 |  | OutboxPartitioning.MaintainAsync | AsyncStateMachineBox<Maintained, <MaintainAsync>d__N> |
| IW-23 | library | Kafka (Dekaf) | per-connection | 400 |  | KafkaDekafRecordHeaders..ctor | Header[] growth (struct Header) |
| G2-31 | third-party | store | per-period | 358 |  | NpgsqlOutboxStore.PurgeAsync (private) | Npgsql PreparedStatement + string name + async box |
| G2-33 | third-party | core | per-period | 325 |  | OutboxCleanupService.CleanupAsync | string + boxed Int32 x5 (provider-dependent) |
| RQ-13 | library | RabbitMQ | per-connection | 300 |  | RabbitMqConfirmedChannel..ctor / Options / RabbitM | objects, delegates |
| G2-19 | library | store | per-period | 280 |  | OutboxPartitioning.InPrologueAsync | ArraySelectIterator<string,string> + string per table + stri |


## Gaps the scope review named

fable-scope.json named three gaps, and all three are now in the inventory.

- **gap-1, backlog sampling on the poll timer.** 17 findings plus 2 added by the reviewer. Each 5 s refresh costs about 1-2 KB plus a linked CancellationTokenSource, and RecordOldestPending allocates a 32 B record.
- **gap-2, partition maintenance and the inbox purge in the cleanup run.** 34 findings plus 1 added. Each run costs about 18-22 KB on a partitioned table, and the purge costs under 1 B per purged row. At the 5 minute interval this is about 70 B/s.
- **gap-3, observable gauge callbacks.** 6 findings plus 1 added. They cost at most 216 B per metrics collection per listener.

None of these paths ran in a way the e2e traces could separate: the cleanup runs every 5 minutes and the traces lasted 60 s, and no metrics listener was attached. So they remain static estimates.

## What remains unmeasured

- **Every opt-in path.**
  - Tracing listeners on Princz.Outbox, Npgsql, RabbitMQ.Client and NATS (DB-06/07/08, IN-50, RQ-11, TO-18). Only the dispatcher's own batch span was measured, in the micro probe.
  - StrictContentLeases, ClaimWithSave, BatchPublish (KF-08, KF-R02, TO-06, DB-04), RabbitMQ zero copy, and the Split layout.
  - The lane store (ST-R03), the LISTEN/NOTIFY and WAL notifiers (ST-18 to ST-21, WN-22 to WN-24), and the Copy and Batch writers (WN-08, WN-09, WN-12).
- **The MassTransit and Wolverine publishers** (TO-20 to TO-38, IW-17 to IW-21). Only N23's wait (104 B) was measured.
- **The EF Core writer and interceptor path** (WE-*). No arm used the EF writer, and rabbit-ef used EF only for the inbox. The pooled-context EF inbox was not measured either, so the gap between IN-R01's 41 KB and a pooled factory is unknown.
- **Idle cost** (per poll and per wake), the periodic paths (cleanup, partition maintenance, backlog sampling, gauges), and all error paths.
- **Sampling limits.** AllocationTick takes one sample per about 100 KB, so items under about 5 B per message are noise. The write path has only 13-35 samples per arm, so its figures are lower bounds within about 30%. Box-miss items (IN-18, ST-13, DB-01/02) depend on timing and moved by 0.3-0.5 KB per message between runs of the same arm.
- **Uncertain verdicts.** The 25 uncertain entries stay uncertain; none of them was exercised by a measurement that could settle it. Examples are ST-17 (Npgsql Activity), G2-31 (PrepareAsync on a prepared connector) and G3-05/G3-06 (the runtime's Measurement<T>[1] wrapper).
- **Sources not yet identified.**
  - Which AMQP symbols make up AM-22's 1.1-1.3 KB.
  - The source request of M-03's NATS exceptions.
  - Why IN-18 misses at about 750 B per message under Kafka but at 72-200 B under the other consumers.

## Files and scripts

- `inventory.json`: the merged inventory (this reconciliation's step 1 to 3 output).
- `static/fable-verify_<area>.json` for write-efcore, write-npgsql, dispatch-loop, dispatch-batch, transport-amqp10, transport-kafka, inbox and gap-1: the review verdicts, saved as given.
- `static/merged_<area>.json` for store-npgsql, gap-2 and gap-3: the already merged areas, saved as given.
- `reconcile-scripts/`: `merge.py` (merge and dedupe; run from the folder, it writes `inventory_raw.json` beside itself), `sites.py` (per-arm stack aggregation with `e2e/scripts/analyze.py`'s rules), `match.py` (stack-to-id rules), `reconcile.py` (measurements, contradictions, ranking, tables, and `inventory.json`). Run them in that order with the data folder as the argument.
