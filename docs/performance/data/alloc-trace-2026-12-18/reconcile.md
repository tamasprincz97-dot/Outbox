# Allocation inventory reconciled with the 2026-12-18 measurements

This document joins the static allocation inventory of Princz.Outbox (worktree at ba84dd2, source as of 22891ae, net10.0) with the measurements taken on 2026-12-18. The end-to-end measurements are AllocationTick stacks from ten harness arms. The micro measurements are the GC.GetAllocatedBytesForCurrentThread probes and the BenchmarkDotNet reports. It was regenerated after the [review](../../allocation-trace-2026-12-18-review.md) found errors in the attribution, in the normalization and in several entries. The machine-readable result is `inventory.json` in this folder. The scripts that built it are described at the end.

## What the inventory contains

`inventory.json` is one array of 474 entries.

- 471 entries are static findings. They come from 478 findings in 16 areas; seven findings that two areas reported at the same file, line and allocation type were merged, and each merged entry keeps both area tags and both ids.
- 3 entries are new, found only in the measurements (source `measured`, ids M-01 to M-03).
- No reviewer refuted any finding, so the refuted list is empty. The array would carry such entries with `verdict: "refuted"` and `inInventory: false`.

Two of the seven merged pairs disagree on the frequency. The entry that `merge.py` reads first is kept (merged areas, then traces, by file name), and the other one stays under `duplicates`:

<!-- table DUPLICATES -->
| Kept | Frequency | Merged into it | Its frequency |
|---|---|---|---|
| DL-09 | per-period | G1-02 | per-poll |
| DL-12 | per-period | G1-05 | per-poll |
<!-- end DUPLICATES -->

By verdict, the entries are:

| Verdict | Entries |
|---|---|
| confirmed | 348 |
| corrected (the corrected values are applied) | 45 |
| uncertain | 29 |
| added-by-reviewer | 49 |
| measured | 3 |

None is unverified, because every area had a review.

Each entry has `verdict`, `areas`, `ids`, `bytesEstimate` (the midpoint of the first byte figure in `bytesEach`; null for 28 entries whose size is given only in words), `payloadSized`, and `measured`.

- `measured` is null when no measurement covers the entry; 395 entries are null.
- Otherwise it is a list of matches. An e2e match is `{report, arm, windowStatus, path, caller, basis, ticks, weight, bytesPerMessage}`. Its `bytesPerMessage` is a sampled tick-weight estimate, and it is null when the window is invalid. A micro match is `{report, benchmark, bytes}`.
- 79 entries have a measurement: 62 from the e2e stacks and the rest from the probes and BenchmarkDotNet. A measurement link says that a stack or a probe covers the entry. It does not say how accurate the bytes are.
- 11 entries also carry a `contradiction` object with `claim`, `measured`, `rightSide` and `why`.
- 16 entries carry a `correction` object with the reason, the review as its source, and the previous values of the changed fields.

## How the measurements were matched

Every sampled stack of every arm was classified with the owner and path rules of the e2e analysis script (`e2e/scripts/analyze.py`), with two corrections that look at the full stack first:

- **The EF Core inbox.** If the nearest Princz frame belongs to the EF Core inbox, the stack is inbox work. The path rule reads `SaveChanges` first and called 5,373 of the 5,562 samples of the inbox commit write work.
- **Payload growth.** If the first non-runtime frame is DotNext's `PoolingArrayBufferWriter` and `AddOutboxMessage` is on the stack, the stack is write work caused by the library. With JSON the harness's generated `BenchmarkEventSerializeHandler` is the nearer caller, so the owner rule filed this growth under the harness. The ledger keeps both the allocating package and the caller.

The stacks keep their raw tick weight and tick count through the matching. Each of about 90 rules names a stage, the nearest Princz frame, the allocated type and the first non-runtime frame, and gives one inventory id. Stacks owned by the library, or by a third-party package called from the library, are "library-linked". Stacks with no managed caller (transport and Npgsql I/O loops) were matched too, but they are kept apart as "no managed caller".

Only then is the weight normalized, once per stage: the window's allocation counter times the weight, divided by the total weight and by the message count of the stage. The count is produced messages for write, dispatched for dispatch, and consumed for inbox, from `review/windows.csv`. Rounding happens only in the tables.

**These values are sampled tick-weight estimates, not measured costs.** A tick carries the bytes allocated since the previous tick, so its weight can belong to other allocations. The estimate can be too high or too low for one site: 80 B of AMQP symbols received more than 1,500 B, and an 8,456 B array received about 7,500 B. Use the estimates to find a stack, and a direct probe to size it.

Two arms, rabbit and amqp10, ended with exit 134 after the trace window, so their windows are "diagnostic". They are shown, but no range, median or rank below uses them. The jetstream window is "invalid": its counts span 69.8 seconds and its allocation counter covers 60. It gets ticks and weight but no value per message.

The weight of every arm is fully accounted for:

<!-- table WEIGHT -->
| Arm | Window | Total weight | Matched, library | Matched, no managed caller | Unmatched, library | Unmatched, no managed caller | Not library |
|---|---|---|---|---|---|---|---|
| rabbit | diagnostic | 2,136,232,400 | 130,095,168 (6.09%) | 2,967,392 (0.14%) | 106,096 (0.00%) | 48,580,576 (2.27%) | 1,954,483,168 (91.49%) |
| rabbit-copy | usable | 998,339,928 | 53,524,912 (5.36%) | 1,590,936 (0.16%) | 105,960 (0.01%) | 23,865,992 (2.39%) | 919,252,128 (92.08%) |
| rabbit-msgpack | usable | 1,440,686,536 | 78,349,496 (5.44%) | 2,650,368 (0.18%) | 212,120 (0.01%) | 38,000,232 (2.64%) | 1,321,474,320 (91.73%) |
| rabbit-b512 | usable | 661,264,464 | 181,899,552 (27.51%) | 3,091,400 (0.47%) | 106,600 (0.02%) | 89,435,448 (13.52%) | 386,731,464 (58.48%) |
| rabbit-ef | usable | 4,202,413,720 | 2,955,347,880 (70.33%) | 2,335,752 (0.06%) | 106,600 (0.00%) | 57,149,992 (1.36%) | 1,187,473,496 (28.26%) |
| amqp10 | diagnostic | 2,649,572,120 | 1,102,534,792 (41.61%) | 0 (0.00%) | 0 (0.00%) | 54,916,392 (2.07%) | 1,492,120,936 (56.32%) |
| amqp10-rerun | usable | 3,759,571,688 | 1,423,509,872 (37.86%) | 0 (0.00%) | 0 (0.00%) | 75,346,256 (2.00%) | 2,260,715,560 (60.13%) |
| kafka | usable | 1,705,400,152 | 204,527,800 (11.99%) | 42,638,872 (2.50%) | 106,600 (0.01%) | 10,546,152 (0.62%) | 1,447,580,728 (84.88%) |
| dekaf | usable | 1,964,069,480 | 213,261,456 (10.86%) | 3,942,120 (0.20%) | 213,200 (0.01%) | 14,283,048 (0.73%) | 1,732,369,656 (88.20%) |
| jetstream | invalid | 1,569,325,688 | 160,180,672 (10.21%) | 20,535,952 (1.31%) | 212,528 (0.01%) | 473,104,528 (30.15%) | 915,292,008 (58.32%) |
<!-- end WEIGHT -->

"Not library" is the harness, plus stacks with runtime frames only. Library-linked stacks without an inventory id are at most 0.02% of an arm's weight, or at most 2.4 B per message on one path. The stacks without a managed caller are a different matter. They leave 0.6-2.6% of the weight unresolved on most arms, 13.5% on rabbit-b512 and 30.1% on jetstream. The number of matched ids says nothing about the accuracy of the bytes.

The "inventory predicts" column below is the sum of the inventory's own estimates for the items that each arm exercises at the default options:

- BatchSize 100, PublishParallelism 16, pooled Npgsql store, Npgsql array writer with 100 messages per producer transaction, Npgsql inbox with batch 1, and no tracing listener.
- Per-batch, per-save and per-poll items are divided by 100.
- The payload is 4 KB MessagePack on the Kafka and Dekaf arms, 8 KB MessagePack on rabbit-msgpack, 512 B JSON on rabbit-b512, and 8 KB JSON on the others. The sizes come from `review/process.csv`.
- The ids in each path model are listed in `reconcile.py` (MODEL). The write model leaves out the conditional WN-16 (payload buffer growth), which is one reason why every arm's estimate is higher than the prediction.
- The inbox model describes the Npgsql inbox. It does not apply to rabbit-ef, where the table says "not modelled". The store model of the dispatch path applies to every arm.


## Accounted against measured, per arm and path

"Of it, library frame first" is the part whose first non-runtime frame is a Princz frame. The rest was allocated by a third-party package that the library called.

<!-- table RECON -->
| Arm | Window | Path | Inventory predicts (B/msg) | Library-linked, tick estimate (B/msg) | Of it, library frame first | Matched to ids | Not matched | Ticks |
|---|---|---|---|---|---|---|---|---|
| rabbit-copy | usable | write | 7 | 47.77 | 0.00 | 47.77 | 0.00 | 21 |
| rabbit-copy | usable | dispatch | 334 | 176.03 | 68.55 | 174.48 | 1.56 | 113 |
| rabbit-copy | usable | inbox | 1,278 | 808.26 | 94.30 | 808.26 | 0.00 | 360 |
| rabbit-msgpack | usable | write | 7 | 73.86 | 1.18 | 73.86 | 0.00 | 33 |
| rabbit-msgpack | usable | dispatch | 334 | 188.46 | 62.39 | 186.06 | 2.40 | 157 |
| rabbit-msgpack | usable | inbox | 1,278 | 805.96 | 157.93 | 805.96 | 0.00 | 521 |
| rabbit-b512 | usable | write | 7 | 11.60 | 1.74 | 11.60 | 0.00 | 13 |
| rabbit-b512 | usable | dispatch | 243 | 182.82 | 107.11 | 181.95 | 0.87 | 210 |
| rabbit-b512 | usable | inbox | 1,278 | 1,292.09 | 182.00 | 1,292.09 | 0.00 | 1484 |
| rabbit-ef | usable | write | 7 | 88.75 | 0.00 | 88.75 | 0.00 | 34 |
| rabbit-ef | usable | dispatch | 334 | 204.09 | 85.65 | 202.73 | 1.36 | 150 |
| rabbit-ef | usable | inbox | not modelled | 52,134.92 | 206.35 | 52,134.92 | 0.00 | 27540 |
| amqp10-rerun | usable | write | 7 | 53.68 | 0.82 | 53.68 | 0.00 | 31 |
| amqp10-rerun | usable | dispatch | 10,398 | 9,942.28 | 161.66 | 9,942.28 | 0.00 | 12013 |
| amqp10-rerun | usable | inbox | 1,278 | 1,032.45 | 169.42 | 1,032.45 | 0.00 | 1122 |
| kafka | usable | write | 7 | 45.31 | 3.58 | 45.31 | 0.00 | 35 |
| kafka | usable | dispatch | 406 | 341.71 | 17.87 | 340.82 | 0.89 | 382 |
| kafka | usable | inbox | 1,278 | 1,732.12 | 794.44 | 1,732.12 | 0.00 | 1487 |
| dekaf | usable | write | 7 | 22.77 | 0.88 | 22.77 | 0.00 | 20 |
| dekaf | usable | dispatch | 270 | 153.41 | 9.70 | 151.64 | 1.76 | 174 |
| dekaf | usable | inbox | 1,278 | 1,756.25 | 805.64 | 1,756.25 | 0.00 | 1803 |
| jetstream | invalid | write | 7 | - | - | - | - | 10 |
| jetstream | invalid | dispatch | 2,098 | - | - | - | - | 997 |
| jetstream | invalid | inbox | 1,278 | - | - | - | - | 478 |
<!-- end RECON -->

The two windows with exit 134, as diagnostics only:

<!-- table RECON-diagnostic -->
| Arm | Window | Path | Inventory predicts (B/msg) | Library-linked, tick estimate (B/msg) | Of it, library frame first | Matched to ids | Not matched | Ticks |
|---|---|---|---|---|---|---|---|---|
| rabbit | diagnostic | write | 7 | 43.91 | 0.00 | 43.91 | 0.00 | 27 |
| rabbit | diagnostic | dispatch | 334 | 219.46 | 69.68 | 218.61 | 0.85 | 258 |
| rabbit | diagnostic | inbox | 1,278 | 956.07 | 139.79 | 956.07 | 0.00 | 916 |
| amqp10 | diagnostic | write | 7 | 38.12 | 0.00 | 38.12 | 0.00 | 21 |
| amqp10 | diagnostic | dispatch | 10,398 | 9,953.40 | 189.39 | 9,953.40 | 0.00 | 9468 |
| amqp10 | diagnostic | inbox | 1,278 | 974.02 | 154.38 | 974.02 | 0.00 | 695 |
<!-- end RECON-diagnostic -->


### Reading the comparison

**Write path.** The inventory predicts about 7 B per message, from per-save costs divided over 100 messages. The estimates are 12-89 B. Two parts make up the difference:

- Payload writer growth (WN-16): 2-65 B with JSON and 9-57 B with MessagePack. The stacks show that the writer's resize got a new array, with sizes from 32,792 to 1,048,608 B. Why the shared pool had none is not established.
- The per-save Npgsql boxes (WN-01, WN-07, WN-04): most of the remaining 10-24 B. There are only 11-26 such samples per arm, so differences between arms are not meaningful.

**Dispatch path.** At 8 KB payloads the inventory accounts for the store (about 92 B of Npgsql read-buffer boxes, ST-01, plus about 15 B of per-batch Npgsql work) and the transport's per-message items:

| Arm | Predicted (B/msg) | Tick estimate (B/msg) | Main differences |
|---|---|---|---|
| RabbitMQ | 334 | 176-204 | Message id string RQ-01 (96 B by code, 54-98 estimated). RQ-03 (32 B predicted, 16-37 estimated). |
| Confluent Kafka | 406 | 342 | Header key arrays KF-03: 130 B estimated. |
| Dekaf | 270 | 153 | |
| AMQP 1.0 | 10,398 | 9,942 | The totals are close, but the split is not. The direct probe gives 8,584 B for the encode including 80 B of symbols. The tick weights give 7,511 B to the encode (AM-18) and 1,756 B to the symbols (AM-22). |
| JetStream | 2,098 | none | The window is invalid. |

The 512 B arm shows almost no ST-01, because 100 rows of 512 B need few refills that wait.

**Inbox path.** The inventory predicts 1,278 B per consumed message for the Npgsql inbox at batch 1. The estimates are 806-1,292 B on the RabbitMQ and AMQP 1.0 arms, and 1,732-1,756 B on Kafka and Dekaf.

The predicted per-message items appear in every arm with the Npgsql inbox:
- the insert's Npgsql boxes, IN-20, 368-627 B;
- the commit boxes, IN-21, 164-271 B;
- the per-delivery NpgsqlConnection, IN-19, 75-178 B;
- the ProcessingSession, IN-15, 22-57 B.

Most of the Kafka and Dekaf excess is weight on three pooled boxes, IN-18 (AttemptAsync, BeginProcessingAsync and TryInsertAsync): 737-752 B against 72-139 B on the other arms. One new box of each type costs 232 + 256 + 192 = 680 B for a single attempt. The estimate is above that, so it cannot be read as a miss rate. The harness's Kafka consumer starts the inbox chunks of a poll together through Task.WhenAll, and simultaneous suspensions can outpace the runtime's per-thread and per-core caches.

The EF inbox arm (rabbit-ef) has an estimate of 52,135 B per consumed message. Two groups dominate it:

- IN-38, 41,097 B: creating the non-pooled per-delivery context and its services. This is the generic registration at line 44. The shared registration at line 25 (IN-R01) ran in no arm.
- IN-33, 10,524 B: the whole commit group under ProcessingSession.CommitAsync, including the transaction commit and the harness's tracked business row.

The paired process totals are the better evidence for IN-38. The same workload allocated 74,907 B per admitted message with AddDbContextFactory and 31,146 B with AddPooledDbContextFactory, in one run per setting.

**Not library-linked and kept out of the ranking.**
- The broker clients' consumer side without a managed caller (RabbitMQ HandleBasicDeliver, AMQP receive): 382-585 B per consumed message on the RabbitMQ and AMQP 1.0 arms with the Npgsql inbox.
- The harness's payload decode in Workload.Validate, its business writes, and its producer loop.
- I/O-loop stacks that name no stage. They have no message count to divide by, so they appear only in the weight table.

These are harness or consumer costs. The library only causes the consumer to run.

## Measurements per inventory id

The values are sampled tick-weight estimates. The last column holds the two diagnostic windows. For jetstream the table gives the number of ticks. Where a direct probe exists, in the second table, it replaces the estimate in the ranking.

<!-- table PERID -->
| Id | Owner | Frequency | Inventory bytes | Tick-weight estimate, B/msg per arm | Diagnostic windows, not ranked |
|---|---|---|---|---|---|
| IN-38 | third-party | per-message | unknown (KBs without a pooled factory) | rabbit-ef 41,097 |  |
| IN-33 | third-party | per-save | unknown (small with nothing tracked; tens of KB with tracked | rabbit-ef 10,524 |  |
| AM-18 | third-party | per-message | 48 B + (body + 256) B; about 824 B at a 512 B body with Head | amqp10-rerun 7,511 | amqp10 7,600 |
| AM-22 | third-party | per-message | 80 B default; +48 B per extra symbol | amqp10-rerun 1,756 | amqp10 1,538 |
| IN-18 | runtime | per-message | ~130-240 B per miss (DisposeAsync ~130, TryInsertAsync ~210, | rabbit-copy 72, rabbit-msgpack 119, rabbit-b512 139, rabbit-ef 32, amqp10-rerun 131, kafka 737, dekaf 752, jetstream (82 ticks) | rabbit 113, amqp10 122 |
| IN-20 | third-party | per-message | ~400-550 B | rabbit-copy 381, rabbit-msgpack 368, rabbit-b512 627, rabbit-ef 205, amqp10-rerun 466, kafka 559, dekaf 580, jetstream (230 ticks) | rabbit 446, amqp10 438 |
| KF-02 | third-party | per-message | About 310-400 B per report, as six objects of 32-72 B each.  | kafka 271 |  |
| IN-21 | third-party | per-message | ~300-400 B | rabbit-copy 202, rabbit-msgpack 164, rabbit-b512 251, amqp10-rerun 227, kafka 262, dekaf 271, jetstream (87 ticks) | rabbit 210, amqp10 214 |
| AM-19 | third-party | per-message | about 144 B (112 + 32) | amqp10-rerun 215 | amqp10 268 |
| IN-19 | third-party | per-message | ~180 B | rabbit-copy 85, rabbit-msgpack 96, rabbit-b512 178, amqp10-rerun 129, kafka 85, dekaf 75, jetstream (53 ticks) | rabbit 127, amqp10 133 |
| KF-03 | third-party | per-message | 32-40 B per header. The three base headers (message-id, type | kafka 130 |  |
| IN-32 | third-party | per-message | unknown (several hundred B, more for a new context) | rabbit-ef 123 |  |
| ST-01 | third-party | per-row | about 120-200 B per box, about 3 boxes per buffer refill; me | rabbit-copy 73, rabbit-msgpack 90, rabbit-b512 1, rabbit-ef 73, amqp10-rerun 97, kafka 89, dekaf 103, jetstream (60 ticks) | rabbit 110, amqp10 80 |
| RQ-01 | library-code | per-message | 96 | rabbit-copy 65, rabbit-msgpack 54, rabbit-b512 98, rabbit-ef 84 | rabbit 59 |
| IN-16 | library-code | per-message | 48 B | rabbit-ef 89 |  |
| KF-05 | runtime | per-message | About 88 B (a 72 B struct plus the object header) | kafka 87 |  |
| WN-16 | library-code | per-save | 128 KB to 16 MB per miss | rabbit-copy 29, rabbit-msgpack 57, rabbit-b512 2, rabbit-ef 65, amqp10-rerun 39, kafka 22, dekaf 9, jetstream (5 ticks) | rabbit 26, amqp10 22 |
| KF-04 | third-party | per-message | 48 B | kafka 62 |  |
| AM-20 | third-party | per-message | about 328 B per frame (72 + 200 + 56) | amqp10-rerun 58 | amqp10 87 |
| IN-15 | library-code | per-message | 48 B (3 references + 2 bools) | rabbit-copy 22, rabbit-msgpack 39, rabbit-b512 43, amqp10-rerun 39, kafka 57, dekaf 54, jetstream (11 ticks) | rabbit 27, amqp10 32 |
| M-01 | third-party | per-message | about 24-40 B; tick-weight estimate 20-55 B per consumed mes | rabbit-copy 40, rabbit-msgpack 20, rabbit-b512 55, amqp10-rerun 41, kafka 31, dekaf 24, jetstream (14 ticks) | rabbit 33, amqp10 35 |
| AM-03 | library-code | per-message | 136 B | amqp10-rerun 55 | amqp10 47 |
| AM-23 | third-party | per-message | about 240 B per write burst | amqp10-rerun 51 | amqp10 86 |
| RQ-03 | third-party | per-message | 32 | rabbit-copy 17, rabbit-msgpack 19, rabbit-b512 37, rabbit-ef 16 | rabbit 20 |
| AM-15 | third-party | per-message | about 112 B (48 + 64) | amqp10-rerun 37 | amqp10 43 |
| AM-09 | library-code | per-message | 88 B (40 + 48) | amqp10-rerun 33 | amqp10 25 |
| DL-18 | runtime | per-message | ~32 B or ~40 B | dekaf 33 |  |
| IN-29 | third-party | per-message | ~24 B (non-retrying) to ~100-200 B (retrying) | rabbit-ef 30 |  |
| RQ-04 | third-party | per-message | 40 | rabbit-copy 23, rabbit-msgpack 30, rabbit-b512 25, rabbit-ef 30 | rabbit 24 |
| IN-37 | library-code | per-message | 40 B (+ DI bookkeeping) | rabbit-ef 28 |  |
| AM-16 | third-party | per-message | 96 B (24 + 72) | amqp10-rerun 26 | amqp10 30 |
| AM-01 | runtime | per-message | 104 B | amqp10-rerun 24 | amqp10 41 |
| AM-07 | library-code | per-message | 88 B | amqp10-rerun 22 | amqp10 30 |
| WN-01 | third-party | per-save | about 150-300 B per box; about 600-1,000 B per two-trip save | rabbit-copy 18, rabbit-msgpack 6, rabbit-b512 4, rabbit-ef 12, amqp10-rerun 11, kafka 15, dekaf 8, jetstream (2 ticks) | rabbit 11, amqp10 11 |
| AM-04 | library-code | per-message | 96 B | amqp10-rerun 16 | amqp10 25 |
| ST-05 | third-party | per-poll | about 150 B each | rabbit-copy 3, rabbit-msgpack 5, rabbit-b512 6, rabbit-ef 11, amqp10-rerun 6, kafka 13, dekaf 9, jetstream (5 ticks) | rabbit 5, amqp10 4 |
| AM-21 | third-party | per-message | 48 B (2 x 24), more if a params array is used | amqp10-rerun 12 | amqp10 18 |
| ST-10 | third-party | per-batch | about 150 + 250 + 150 B | rabbit-copy 8, rabbit-msgpack 4, rabbit-b512 10, rabbit-ef 1, amqp10-rerun 2, kafka 9, dekaf 10, jetstream (4 ticks) | rabbit 4, amqp10 1 |
| WN-07 | third-party | per-save | about 56-100 B each; about 200-600 B per save | rabbit-msgpack 6, rabbit-b512 2, rabbit-ef 8, amqp10-rerun 3, kafka 5, dekaf 5 | rabbit 6, amqp10 3 |
| ST-04 | third-party | per-poll | about 200-300 B (large state machine) | rabbit-copy 2, rabbit-msgpack 2, rabbit-b512 8, rabbit-ef 5, amqp10-rerun 1, kafka 4, dekaf 8, jetstream (1 ticks) | rabbit 3, amqp10 3 |
| ST-13 | runtime | per-batch | about 150-300 B per box; the number of misses per batch was  | rabbit-msgpack 6, rabbit-b512 4, amqp10-rerun 4, kafka 7, dekaf 5 | rabbit 4, amqp10 5 |
| ST-02 | third-party | per-poll | about 150-200 B (unknown exactly; DbConnection/Component bas | rabbit-copy 2, rabbit-b512 7, rabbit-ef 5, amqp10-rerun 2, kafka 6, dekaf 6, jetstream (1 ticks) | rabbit 3, amqp10 1 |
| DL-01 | runtime | per-wake | ~96 B (P08 measured 97.7-101 B per warm wake; field layout n | rabbit-b512 1, rabbit-ef 1, kafka 6, dekaf 1 | rabbit 1, amqp10 2 |
| ST-08 | third-party | per-poll | about 150 B per box, object[] about 32 B, boxed Int32 24 B;  | rabbit-copy 2, rabbit-msgpack 1, rabbit-b512 3, rabbit-ef 4, amqp10-rerun 6, kafka 5, dekaf 6, jetstream (1 ticks) | rabbit 3, amqp10 4 |
| M-02 | third-party | per-message | tick-weight estimate 5-6 B per consumed message | rabbit-copy 5, rabbit-ef 6, jetstream (1 ticks) |  |
| AM-14 | library-code | per-message | 24 B | amqp10-rerun 5 | amqp10 12 |
| WN-04 | third-party | per-save | about 176 B | rabbit-copy 1, rabbit-msgpack 5, rabbit-b512 3, rabbit-ef 4, amqp10-rerun 1, kafka 3, dekaf 1, jetstream (3 ticks) | rabbit 1, amqp10 2 |
| ST-07 | library-code | per-batch | 80 B (6 references, lane, state, 3 bools) | rabbit-copy 3, rabbit-b512 2, kafka 2, dekaf 1 | rabbit 3, amqp10 1 |
| ST-09 | library-code | per-poll | about 140 B | rabbit-msgpack 2, rabbit-b512 1, amqp10-rerun 2, kafka 2, dekaf 2, jetstream (1 ticks) | rabbit 1 |
| DB-01 | library-code | per-batch | about 400-500 B (estimated from the number of lifted locals  | rabbit-b512 1, amqp10-rerun 2, kafka 2 |  |
| DL-05 | runtime | per-wake | 128-400 B per miss (estimates: WaitAsync ~128, RunAsync ~216 | rabbit-msgpack 1, rabbit-b512 1, amqp10-rerun 1 | rabbit 1 |
| ST-03 | third-party | per-poll | unknown, about 24-40 B | rabbit-msgpack 1, rabbit-b512 1, kafka 1, dekaf 1 | rabbit 2 |
| DL-03 | runtime | per-wake | ~176 B per missed box (estimated from the state machine's fi | kafka 1 | rabbit 1 |
| ST-06 | third-party | per-row | about 48 B + about 100 B | kafka 1 |  |
| ST-11 | third-party | per-batch | about 40-56 B (plus a pooled ArrayPool rent of per-element s | rabbit-b512 1, amqp10-rerun 1, kafka 1 | amqp10 1 |
| M-03 | third-party | per-message | not measured per acknowledgement; the sampled exception obje | jetstream (91 ticks) |  |
| TO-01 | library-code | per-message | 96 B | jetstream (58 ticks) |  |
| TO-11 | third-party | per-message | about 900 B per message, sampled (docs/performance/protoprom | jetstream (375 ticks) |  |
| TO-12 | third-party | per-message | about 310 B per message, sampled (protopromise-step0-results | jetstream (79 ticks), jetstream (50 ticks) |  |
| TO-13 | third-party | per-message | about 300-400 B (estimate: ~100-150 ReplyTask, 24 TCS, 64 Ta | jetstream (219 ticks) |  |
| TO-14 | third-party | per-message | 104 B + about 96 B | jetstream (129 ticks), jetstream (52 ticks) |  |
| TO-17 | third-party | per-message | about 300-600 B (estimate) | jetstream (62 ticks) |  |
<!-- end PERID -->


Micro measurements that confirm or bound inventory entries:

<!-- table MICRO -->
| Id | Report | Benchmark | Measured |
|---|---|---|---|
| DB-01 | micro/probe.txt | dispatcher batch of 100, PublishParallelism 1 and 16, synchronous stub publisher | 0 B per batch |
| DB-02 | micro/probe.txt | dispatcher batch of 100, PublishParallelism 16 (window) | 0 B per batch |
| DB-08 | micro/probe.txt | dispatcher untraced batch of 100 (listener on) / traced batch of 100 | 856 B per batch without stored parents; 21,688 B for 100 linked rows, so 208.32 B more per linked row at that batch size |
| DB-06 | micro/probe.txt | dispatcher traced batch of 100 (listener on) | about 208 B per traced row (144 B ids + 64 B link node) |
| DB-07 | micro/probe.txt | dispatcher traced batch of 100 (listener on) | included in the 208 B per traced row |
| DB-24 | micro/probe.txt | OutboxMessageBatch.CopyFrom 10 and 100 rows of 512 B + Dispose | 72 B per copy |
| SE-01 | micro/probe.txt | serializer Json FormatOrderPlaced Serialize<T> (IBufferWriter, reused) | 312 B per call |
| SE-02 | micro/probe.txt | serializer Json FlatEvent Serialize<T> (array) | 456 B = 24 + 425 B row; 0 B to a reused IBufferWriter |
| SE-03 | micro/probe.txt | serializer MemoryPack Serialize<T> (array) | 512 B = 24 + 488 B row; 0 B to a buffer writer |
| SE-04 | micro/probe.txt | serializer MessagePack / MessagePackNative / MessagePack+Lz4 Serialize<T> (array) | 424 / 400 / 400 B (24 + row); 0 B to a buffer writer |
| SE-05 | micro/probe2.txt | serializer MemoryPack/MessagePack/Native + Zstd Serialize<T> (array) | 160 / 168 / 152 B (24 + compressed row); 0 B to a buffer writer |
| AM-03 | micro/bdn/...Amqp10MessageBenchmark | Build, 512 B payload, IdFormat Text / Uuid | 920 / 792 B per message for the whole Amqp10Messages.Create set, with a traceparent and a correlation id |
| AM-18 | micro/bdn/...Amqp10MessageBenchmark | BuildAndEncode minus Build, 512 B / 64 KB payload | 1,376 B at 512 B (Text), 1,456 B (Uuid); 66,400 B at 64 KB. The public Encode() starts with a growable buffer, so it overstates the send path |
| KF-01 | micro/bdn/...N24_KafkaPayloadReuse | Jitter / Rotating / LargeBetween per 1,024 messages | 1,020 / 1,217 / 8,396 B per message; 0 B for identical lengths (KafkaClientMessageBenchmark) |
| TO-34 | micro/bdn/...N23_WolverineSendWait | Control (library wait) vs NoToken | 192 B vs 88 B floor = 104 B library |
| IW-R03 | micro/bdn/...N23_WolverineSendWait | Control vs NoToken | 104 B above the 88 B floor |
| DL-02 | micro/bdn/...N27_SignalDuringRelayedDrain | Relayed, 1 and 4 threads | 93-108 B per relayed wake; producer-side signal under 0.1 B |
| RQ-01 | micro (RabbitMQ publish setup) | message id string per message | under 96 B per message |
| AM-03 | review/calibration.txt | Amqp10Messages.Create, text id, no correlation id, no traceparent | 432 B for the whole message = AM-03 136 + AM-04 96 + AM-07 88 + AM-09 88 + AM-14 24 |
| AM-18 | review/calibration.txt | Message.Encode(null, 40), the overload the sender uses, 8,192 B / 512 B body | 8,584 / 904 B including the two symbols of AM-22; array object 8,456 / 776 B |
| AM-22 | review/calibration.txt | encode x-basic-type and application/json into a preallocated buffer | 80 B for both symbols |
| G3-01 | review/calibration.txt | outbox.dead_letters pull, count known | 32 B per pull, together with G3-02 |
| G3-03 | review/calibration.txt | outbox.partition.headroom pull, headroom known | 72 B per pull, together with G3-04 |
| G3-05 | review/calibration.txt | outbox.oldest_pending_age pull | 72 B per pull, together with G3-06 |
<!-- end MICRO -->


## Contradictions

Eleven entries carry a `contradiction` object. The review withdrew several figures of the first version, so some of them now record that the inventory was right.

1. **ST-01 (Npgsql read-buffer boxes on the claim).** The merged store totals say "about 55 B per KB of payload", which is 440 B per message at 8 KB. The tick estimates are 73-97 B at 8 KB, 89-103 B at 4 KB and about 1 B at 512 B. Only refills that have to wait for the socket allocate, and the estimate does not grow with the payload between 4 and 8 KB. The measurement is right, and it agrees with the same area's corrected figure of 85-100 B per message. That figure holds for full batches of 100; empty polls, partial batches, retries and chained saves were not measured separately.
2. **IN-18 (inbox pooled box misses).** The inventory says 12.7 B per message on RabbitMQ and 19.2 B on JetStream. The tick estimates are 72-139 B on the RabbitMQ and AMQP 1.0 arms with the Npgsql inbox, and 737-752 B on Kafka and Dekaf. The sampled boxes are 232 B (AttemptAsync), 256 B (BeginProcessingAsync) and 192 B (TryInsertAsync). Neither side gives a miss rate: the weights exceed the 680 B that one attempt with three new boxes would cost. Count new boxes directly before changing the builder.
3. **IN-R01 (shared EF registration, line 25).** The first version attached about 41 KB per consumed message to this entry. No arm exercised it, so it has no measurement now.
4. **IN-38 (generic EF registration, line 44).** The inventory says "KBs without a pooled factory". The tick estimate is 41,097 B per consumed message, and the pooled factory saved 43,762 B per admitted message in the paired runs. The cause is right and the size was understated. The group is inclusive EF work, not one allocation.
5. **IN-33 (EF commit).** The inventory says "small with nothing tracked; tens of KB with tracked entities". The tick estimate is 10,524 B per consumed message for the whole commit group, including the harness's tracked business row. The earlier 7,551 B mixed two denominators: most of the samples were divided by produced messages and the rest by consumed messages. An empty handler was not measured.
6. **SE-10 (serializer buffer growth "once per thread").** No sample belongs to this entry. The sampled growth is in the unit of work's payload writer, WN-16. The inventory is right.
7. **WN-16 (payload writer growth).** The growth occurs with both codecs: 2-65 B per produced message with JSON and 9-57 B with MessagePack. The first version saw it only with MessagePack, because the generated JSON handler hid the library's frames from the owner rule. The stacks show the growth but not the cause of the pool misses. Record requested and returned capacities, concurrent leases and pool misses before choosing a change.
8. **AM-22 (AMQPNetLite WriteSymbol).** The inventory says 80 B for the two default symbols, and the direct probe gives exactly 80 B. The inventory is right. The earlier estimate of 1,143-1,304 B per message is withdrawn: every sampled object is a 40 B array, and the weight came from other allocations between ticks. The table above shows 1,756 B, because it also counts the content-type symbol that is sampled under `Properties.WriteField`. The first version filed that one under AM-18.
9. **TO-11 (NATS RequestAsync box).** The inventory says about 900 B per message, taken from an older sampled run. The sampled box is 576 B. The earlier 546 B per message is withdrawn, because the JetStream window is invalid. There is no figure per message.
10. **RQ-01 (RabbitMQ message id string, 96 B).** The tick estimates are 54-98 B per dispatched message. The inventory is right: ConfirmWaiter.Arm allocates one 96 B string for every message unconditionally, and every sampled string is 96 B. The spread shows how far a tick estimate can be from a known cost.
11. **M-03 (NATS reply exceptions).** The first version gave about 130 B per produced message and an unknown source. A broker probe reproduced the source: the consumer's double acknowledgement throws and catches one exception each. The per-produced figure is dropped, and no allocation per acknowledgement was measured.

## Corrections from the review

These entries had a wrong condition, cause or fix idea. Each change was checked against the source. The values in `inventory.json` are the corrected ones, and the previous values are kept under `correction`.

| Id | Correction |
|---|---|
| WE-03 | Only a warm pool hit avoids building the context. Cold leases, an exhausted pool and the reset of a used context are not measured. |
| ST-05 | The sampled boxes come from the initial ExecuteReader, not from disposing the reader. |
| ST-11 | One WriteState per nonempty array parameter. A save can bind a completion array, a mark array and four retry arrays. |
| ST-13, ST-01 | The figures hold for full batches of 100 only. A 64 KiB read buffer could hold 100 rows of 512 B but not 100 rows of 8,192 B, so the saving claimed for ST-01 is withdrawn. |
| G2-32 | The inbox purge always passes a null bound and walks all eligible rows, also on a partitioned outbox. Only the two outbox purges are limited to stragglers there. |
| G2-20 | The single batch of timeout, try-lock and LOCK TABLE is withdrawn. The result of the try-lock must gate LOCK TABLE. |
| G3-01 to G3-06 | Measured per pull: 32 B for dead letters, 72 B for partition headroom, 72 B for oldest pending age. Which enumerator escaped is unresolved, so G3-02, G3-04, G3-05 and G3-06 are uncertain. |
| DB-06, DB-07 | The links are supplied when the activity is created, so that samplers can see them. Adding them after sampling would change the sampling input, so that idea is withdrawn. |
| AM-33 | The pool keeps up to 256 idle boxes per type and misses whenever it is empty, including at a cold start. |

## Allocations found only by measurement

These were traced to source and added to the inventory with source `measured`:

| Id | File:line | What | Measured | Owner |
|---|---|---|---|---|
| M-01 | Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxRepository.cs:25 (and :57) | Npgsql's BeginTransaction closure (`<>c__DisplayClass167_0`) on every delivery. It is the inbox twin of ST-03, which the inbox area missed. | 20-55 B per consumed message (tick estimate), on the six usable arms with the Npgsql inbox; also sampled in the diagnostic windows and on jetstream | third-party, from library code |
| M-02 | Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs:46 | RowDescription column-name strings on inbox inserts that run on a connector without the prepared statement (see IN-46) | 5-6 B per consumed message (tick estimate) on rabbit-copy and rabbit-ef, from 2-3 samples each | third-party |
| M-03 | (NATS.Client.Core, no managed caller) | NatsException and NatsDeserializeException, thrown and caught when the consumer's double acknowledgement gets its empty reply. DoubleAck asks for it with NatsRawSerializer<object?>, which falls through to NatsUtf8PrimitivesSerializer. | One caught exception per double acknowledgement, reproduced by `review/nats`. 91 ticks in the trace; bytes not measured. | third-party, from the harness consumer (Broker.JetStream.cs:88). Not the library publisher, which passes NatsPubAckReader.Default at NatsOutboxPublisher.cs:211. Keep the confirmed settlement. |

The pipeline's own pooled boxes appear in 1-2 samples per arm, about 1-2 B per message. They now map to existing ids: the RunLaneAsync box to DL-03, and the RunAsync and RunWaveAsync boxes to DL-05.

## Ranking at the default options (BatchSize 100, PublishParallelism 16)

Per-message and per-row items are counted directly, and per-batch and per-save items are divided by 100. Per-poll and per-wake items are listed separately as idle cost, and error paths separately too. Startup-only items are excluded. A direct probe or BenchmarkDotNet value is used first. Without one, the tick-weight estimate replaces the static estimate, as the median over the arms with a usable window, so the two diagnostic windows do not count. JetStream items have only their static estimates. Do not add values with different bases or different message counts.

### Headline: what a message costs, by owner

Sized items on the default path are listed first. A transport row applies only when that transport is used. "Tick estimate" is a sampled tick-weight estimate: it ranks the stacks but does not give the bytes a change would save.

| # | Id | Owner | Applies to | B per message | Basis |
|---|---|---|---|---|---|
| 1 | IN-38 | third-party (EF Core), caused by the library's per-delivery scope | EF inbox with AddDbContextFactory (non-pooled) | about 41,100 | tick estimate; the pooled factory saved 43,762 B per admitted message in the paired runs |
| 2 | IN-33 | third-party (EF commit group, with the harness's business row) | EF inbox | 10,524 | tick estimate |
| 3 | AM-18 | third-party (AMQPNetLite encode copy, payload-sized) | AMQP 1.0 | 8,584 at 8 KB, 904 at 512 B | direct probe, includes AM-22 |
| 4 | IN-20 | third-party (Npgsql insert boxes) | Npgsql inbox | 368-627 | tick estimate |
| 5 | AM-03, AM-04, AM-07, AM-09, AM-14 | library (Amqp10Messages.Create objects) | AMQP 1.0 | 432 together (136, 96, 88, 88, 24) | direct probe, split by object layout |
| 6 | KF-02 | third-party (Confluent delivery report) | Confluent Kafka | 271 | tick estimate |
| 7 | IN-21 | third-party (Npgsql commit boxes) | Npgsql inbox | 164-271 | tick estimate |
| 8 | AM-19 | third-party (Amqp.Delivery) | AMQP 1.0 | 215 | tick estimate from one usable window; 144 by layout |
| 9 | IN-18 | runtime (pool misses in library async methods) | Npgsql inbox | 72-139; 737-752 on Kafka and Dekaf | tick estimate; not a miss rate |
| 10 | KF-03 | third-party (Confluent header key bytes) | Confluent Kafka | 130 | tick estimate |
| 11 | RQ-01 | library (message id string) | RabbitMQ | 96 | object size, one per message by code |
| 12 | IN-19 | third-party (NpgsqlConnection per delivery) | Npgsql inbox | 75-178 | tick estimate |
| 13 | ST-01 | third-party (Npgsql read-buffer refill boxes on the claim) | every transport, full batches | 73-103 at 4-8 KB rows | tick estimate |
| 14 | KF-05 | runtime (boxed rd_kafka_message) | Confluent Kafka | 87 | tick estimate |
| 15 | AM-22 | third-party (AMQPNetLite symbols) | AMQP 1.0 | 80, already in AM-18 | direct probe |
| 16 | IN-15 | library (ProcessingSession) | Npgsql inbox | 22-57 (48 by layout) | tick estimate |
| 17 | M-01 | third-party (BeginTransaction closure) | Npgsql inbox | 20-55 | tick estimate |
| 18 | WN-16 | library (payload writer growth) | Npgsql writers, both codecs | 2-65 | tick estimate |

JetStream has no measured value per message. Its static estimates are TO-11 900 B, TO-13 350 B, TO-12 310 B, TO-14 104 B and TO-01 96 B. The trace confirms these sites but not their cost.

For the library-owned code on the core path, the largest per-message items are:
- the transport's per-message id strings: RQ-01 and TO-01 at 96 B by code, AM-04 for AMQP 1.0;
- the inbox ProcessingSession, IN-15, at 48 B;
- the AMQP 1.0 message objects, 432 B together including the AM-04 id string.

The store and dispatcher themselves cost under 5 B per message from library-owned objects (ST-07 80 B per batch, DB-01 and DB-02 box misses), and the micro probe measured 0 B per batch. That probe covers only a synchronous stub publisher without a listener. Everything else on the core path is Npgsql or the broker client, called by the library.

Required allocations are kept out of the library-owned list:
- the payload byte[] for EF writers (SE-02 to SE-05, WE-08), which the probe measured as 24 B plus the row;
- the Wolverine payload copy (TO-30, IW-R01);
- the MassTransit deserialized message (SE-07, TO-21).

These cannot be removed without changing the third-party API in use.

### Full ranking: library-owned (top 45)

<!-- table RANK-library -->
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
| 19 | DB-06 | dispatcher | per-message | 144 | estimate | no: Any ActivityListener on Princz.Outbox (an all-sources APM listener cou | corrected | TraceParentUtf8.TryParse (from OutboxDispatcher.St | string (trace id hex, 32 chars) + string (span id hex, 16 ch |
| 20 | IN-09 | MassTransit | per-message | 136 | estimate | no: always (first delivery and duplicate) | confirmed | InboxConsumer<T>.Consume | AsyncStateMachineBox<<Consume>d__N> (Task<VoidTaskResult>) |
| 21 | IW-04/AM-11 | RabbitMQ AMQP 1.0 | per-message | 136 | estimate | no: Row has a traceparent. Reused by the wire headers, so a format adds no | confirmed | Amqp10Messages.Create | string (55 chars) |
| 22 | IW-13 | NATS | per-message | 136 | estimate | no: Row has a traceparent | confirmed | NatsOutboxPublisher.FillHeaders | string (55 chars) |
| 23 | IW-17 | MassTransit | per-message | 136 | estimate | no: Row has a valid traceparent, whether or not any listener exists | confirmed | MassTransitOutboxPublisher.PublishAsync | string (55 chars) |
| 24 | IW-20 | Wolverine | per-message | 136 | estimate | no: Line 71: row has a traceparent. Line 67: row has a correlation id. | confirmed | WolverineOutboxPublisher.SendRaw | string (55 chars) + string (36 chars) |
| 25 | SE-06 | serializer | per-message | 136 | estimate | yes | confirmed | SystemTextJsonOutboxSerializer.Rent | Utf8JsonWriter |
| 26 | AM-03 | RabbitMQ AMQP 1.0 | per-message | 136 | direct probe (the 432 B message, split by object layout) | yes | confirmed | Amqp10Messages.Create | Amqp.Framing.Properties |
| 27 | TO-03 | NATS | per-message | 136 | estimate | no: only for rows enqueued under a recorded Activity (non-empty TraceParen | confirmed | NatsOutboxPublisher.FillHeaders | string |
| 28 | TO-23 | MassTransit | per-message | 136 | estimate | no: only rows with a stored, valid traceparent | confirmed | MassTransitOutboxPublisher.PublishAsync | string |
| 29 | TO-33 | Wolverine | per-message | 136 | estimate | no: only rows with a stored traceparent | confirmed | WolverineOutboxPublisher.SendRaw | string |
| 30 | WE-09 | EF Core | per-message | 136 | estimate | yes | confirmed | OutboxSaveChangesInterceptor.AddPendingMessages /  | OutboxMessageEntity |
| 31 | TO-10 | NATS | per-message | 125 | estimate | no: rare: only when the stream value has HasValueSequence or ValueIsEscape | confirmed | NatsPubAckReader.Deserialize | PubAckResponse + stream string (+ domain string) |
| 32 | IW-06 | RabbitMQ AMQP 1.0 | per-message | 120 | estimate | yes | confirmed | Amqp10Messages.Create | AMQPNetLite Properties (plus a boxed DateTime if the client  |
| 33 | IW-21 | Wolverine | per-message | 104 | estimate | yes | confirmed | WolverineOutboxPublisher.SendRaw | display class + delegate |
| 34 | IW-R03 | Wolverine | per-message | 104 | BenchmarkDotNet N23 | yes | added-by-reviewer | WolverineOutboxPublisher.PublishAsync | Task WaitAsync promise |
| 35 | TO-34 | Wolverine | per-message | 104 | BenchmarkDotNet N23 | yes | confirmed | WolverineOutboxPublisher.PublishAsync | Task.CancellationPromise<VoidTaskResult> |
| 36 | IW-05 | RabbitMQ AMQP 1.0 | per-message | 96 | estimate | no: Wire format set, or IdFormat Text (the default). With no wire format a | confirmed | Amqp10Messages.Create | string (36 chars) x 1-2 |
| 37 | IW-11 | NATS | per-message | 96 | estimate | no: Every message, with or without a wire format. Escapes into NatsHeaders | confirmed | NatsOutboxPublisher.FillHeaders | string (36 chars) |
| 38 | IW-12 | NATS | per-message | 96 | estimate | no: Row has a correlation id | confirmed | NatsOutboxPublisher.FillHeaders | string (36 chars) |
| 39 | IW-14 | RabbitMQ | per-message | 96 | estimate | yes | confirmed | ConfirmWaiter.Arm | string (36 chars) |
| 40 | IW-15 | RabbitMQ | per-message | 96 | estimate | no: Row has a correlation id | confirmed | ConfirmWaiter.Arm | string (36 chars) |
| 41 | AM-04 | RabbitMQ AMQP 1.0 | per-message | 96 | direct probe (the 432 B message, split by object layout) | no: IdFormat = Text, or any row with a registered wire format (line 69 for | corrected | Amqp10Messages.Create | string (36 chars) |
| 42 | AM-05 | RabbitMQ AMQP 1.0 | per-message | 96 | estimate | no: Row has a CorrelationId and (IdFormat = Text or the row has a wire for | corrected | Amqp10Messages.Create | string (36 chars) |
| 43 | TO-01 | NATS | per-message | 96 | estimate | yes | confirmed | NatsOutboxPublisher.FillHeaders | string |
| 44 | TO-02 | NATS | per-message | 96 | estimate | no: only for rows that stored a CorrelationId | confirmed | NatsOutboxPublisher.FillHeaders | string |
| 45 | TO-32 | Wolverine | per-message | 96 | estimate | no: only rows with a CorrelationId | confirmed | WolverineOutboxPublisher.SendRaw | string |
<!-- end RANK-library -->

### Full ranking: third-party and runtime, caused by library calls (top 45)

IN-34 is part of the IN-33 estimate, and AM-22 is part of AM-18.

<!-- table RANK-thirdparty -->
| # | Id | Applies to | Frequency | B/msg at batch 100 | Basis | Default options | Verdict | Member | Type |
|---|---|---|---|---|---|---|---|---|---|
| 1 | IN-38 | EF Core | per-message | 41,097 | tick-weight estimate (median of usable arms) | yes | confirmed | EFCoreInboxServiceCollectionExtensions.AddInboxSer | TDbContext and its EF internals |
| 2 | IN-33 | EF Core | per-save | 10,524 | tick-weight estimate (median of usable arms) | no: EF repository, every committed delivery or group | confirmed | EFCoreInboxRepository<T>.ProcessingSession.CommitA | EF SaveChanges internals (entry lists, command batches, asyn |
| 3 | AM-18 | RabbitMQ AMQP 1.0 | per-message | 8,584 | direct probe at an 8,192 B body, includes AM-22 (904 B at 512 B) | yes | confirmed | Amqp.SenderLink.SendInternal -> Amqp.Message.Encod | Amqp.ByteBuffer + byte[] |
| 4 | WE-01 | EF Core | per-row | 3,072 | estimate | no: always, on both the interceptor and the unit-of-work path (UoW: EFCore | confirmed | OutboxSaveChangesInterceptor.AddPendingMessages (E | ModificationCommand + List<ColumnModification> + 7 ColumnMod |
| 5 | TO-18 | NATS | per-message | 1,536 | estimate | no: only with tracing on for the NATS.Net source | confirmed | NATS.Client.Core Telemetry (request and send activ | Activity (x2-3), tag storage, strings |
| 6 | TO-11 | NATS | per-message | 900 | estimate | yes | confirmed | NatsConnection.RequestAsync<ReadOnlyMemory<byte>,  | AsyncStateMachineBox<<RequestAsync>d__146> (or a pooled Stat |
| 7 | RQ-08 | RabbitMQ | per-message | 750 | estimate | no: Only while the 128-frame BoundedChannel<OutgoingFrame> is full or the  | confirmed | RabbitMQ.Client.Impl.Channel.BasicPublishCoreAsync | AsyncStateMachineBox (non-pooled, x2-3) + BoundedChannel Voi |
| 8 | WE-R01 | EF Core | per-row | 614 | estimate | no: only contexts using OutboxStorageLayout.Split (OutboxSplitDbContext or | added-by-reviewer | OutboxMessageConfiguration.Configure (Split layout | second ModificationCommand + ColumnModification (id) + boxed |
| 9 | IN-36 | EF Core | per-message | 550 | estimate | no: only for duplicates on the EF repository | confirmed | EFCoreInboxRepository<T>.BeginProcessingAsync | EF + Npgsql rollback boxes |
| 10 | RQ-16 | RabbitMQ | per-message | 512 | estimate | no: Only when the shared pool has no array of that bucket in the per-core  | confirmed | RabbitMQ.Client.Impl.Framing.SerializeToFrames | byte[] (pool miss only) |
| 11 | IN-34 | EF Core | per-message | 500 | estimate | no: EF repository, every committed delivery or group | confirmed | EFCoreInboxRepository<T>.ProcessingSession.CommitA | EF async boxes + Npgsql Commit boxes |
| 12 | IN-50 | Npgsql inbox | per-message | 500 | estimate | no: only with tracing on for Npgsql (for example OpenTelemetry AddNpgsql); | confirmed | NpgsqlInboxInsert.TryInsertAsync (Npgsql tracing) | Activity + tag nodes + 2 x (ExecutionContext + AsyncLocalVal |
| 13 | RQ-11 | RabbitMQ | per-message | 500 | estimate | no: Only when RabbitMQ.Client's ActivitySource has listeners. SetNetworkTa | uncertain | RabbitMQ.Client.RabbitMQActivitySource.BasicPublis | Activity + tag storage (+ header strings) |
| 14 | IN-20 | Npgsql inbox | per-message | 466 | tick-weight estimate (median of usable arms) | yes | confirmed | NpgsqlInboxInsert.TryInsertAsync | Npgsql async state-machine boxes (ExecuteReader Task<NpgsqlD |
| 15 | IN-45 | Npgsql inbox | per-message | 450 | estimate | no: More concurrent deliveries than Maximum Pool Size. Background duplicat | confirmed | NpgsqlInboxRepository.BeginProcessingAsync (pool w | Npgsql open boxes + channel AsyncOperation + CancellationTok |
| 16 | IW-18 | MassTransit | per-message | 450 | estimate | no: Row has a valid traceparent, unconditionally. The code comment says th | confirmed | MassTransitOutboxPublisher.PublishAsync | Activity + ActivitySpanId hex string + 2 ExecutionContext/As |
| 17 | TO-17 | NATS | per-message | 450 | estimate | no: only under write contention or back-pressure (other batches or threads | uncertain | CommandWriter.PublishAsync -> PublishStateMachineA | async box + SemaphoreSlim.TaskNode (+ CancellationPromise/ti |
| 18 | IN-31 | EF Core | per-message | 400 | estimate | no: only with EnableRetryOnFailure | confirmed | EFCoreInboxRepository<T>.ExecuteProcessingAsync | EF closure + Func + async lambda box + ExecuteImplementation |
| 19 | RQ-06 | RabbitMQ | per-message | 376 | estimate | no: Window path: only when TrySend's Wait(0) fails because another thread  | confirmed | RabbitMqConfirmedChannel.SendAsync (also RabbitMqO | SemaphoreSlim.TaskNode + AsyncStateMachineBox + Cancellation |
| 20 | AM-24 | RabbitMQ AMQP 1.0 | per-message | 350 | estimate | yes | corrected | Amqp.AsyncPump / Amqp.Session.OnDispose / Amqp.Sen | ByteBuffer + byte[] + Dispose + Accepted + List + object[] + |
| 21 | TO-13 | NATS | per-message | 350 | estimate | yes | uncertain | ReplyTaskFactory.CreateReplyTask (NATS.Client.Core | ReplyTask<PubAckResponse> + TaskCompletionSource + Task + st |
| 22 | IN-14 | Npgsql inbox | per-message | 330 | estimate | no: Per attempt (more than one with an EF retrying strategy), only when th | confirmed | InboxProcessor.AttemptAsync | boxed LogValues<Guid> + LoggerFactoryScopeProvider.Scope + L |
| 23 | SE-01 | serializer | per-message | 312 | estimate | no: JSON codec, a message type with any member that an object, collection  | confirmed | SystemTextJsonOutboxSerializer.Serialize<T>(T, IBu | WriteStackFrame[] (4 frames) |
| 24 | WN-15 | Npgsql writer | per-message | 312 | estimate | yes | confirmed | SystemTextJsonOutboxSerializer.Serialize<T> | WriteStackFrame[] |
| 25 | TO-12 | NATS | per-message | 310 | estimate | yes | confirmed | ReplyTask<PubAckResponse>.GetResultAsync (NATS.Cli | AsyncStateMachineBox<<GetResultAsync>d__18> |
| 26 | KF-02 | Kafka (Confluent) | per-message | 271 | tick-weight estimate (median of usable arms) | yes | corrected | KafkaDeliveryWaiter.Report | DeliveryReport<Null,Null>, Error, Message<Null,Null> (Produc |
| 27 | RQ-07 | RabbitMQ | per-message | 250 | estimate | no: Window slow path: the channel SendAsync or FinishSendAsync box plus th | corrected | SendAsync / FinishSendAsync (:172) / RabbitMqOutbo | PoolingAsyncValueTaskMethodBuilder StateMachineBox |
| 28 | IW-08 | RabbitMQ AMQP 1.0 | per-message | 240 | estimate | no: Only a merged format (for example MassTransit RawJson plus Wolverine n | uncertain | Amqp10Messages.Create | int[7] + Entry[7] (resize) |
| 29 | IN-21 | Npgsql inbox | per-message | 239 | tick-weight estimate (median of usable arms) | yes | confirmed | NpgsqlInboxRepository.ProcessingSession.CommitAsyn | Npgsql Commit and ExecuteInternalCommand state-machine boxes |
| 30 | AM-19 | RabbitMQ AMQP 1.0 | per-message | 215 | tick-weight estimate (median of usable arms) | yes | confirmed | Amqp.SenderLink.SendInternal / Amqp.Delivery.GetDe | Amqp.Delivery + byte[4] |
| 31 | IN-24 | Npgsql inbox | per-row | 200 | estimate | no: only when a row is not yet in the read buffer (rare: 16-byte rows of a | confirmed | NpgsqlInboxInsertMany.InsertAsync | Npgsql Read state-machine box (Task<bool>) |
| 32 | WN-09 | Npgsql writer | per-row | 200 | estimate | no: Copy mode; roughly once per 8 KB of row data that does not flush synch | confirmed | NpgsqlOutboxUnitOfWork.WriteCopyAsync | AsyncStateMachineBox (Task) per suspended StartRow/Write cal |
| 33 | SE-08 | serializer | per-message | 150 | estimate | no: JSON rows on the MassTransit publisher, the only Deserialize caller in | uncertain | SystemTextJsonOutboxSerializer.Deserialize | ReadStackFrame[]; ArgumentState and Arguments<...> or boxed  |
| 34 | IW-01 | dispatcher | per-message | 144 | estimate | no: Row carries a valid version-00 traceparent. Call site 1: OutboxDispatc | confirmed | TraceParentUtf8.TryParse | 2 x string (32-char trace id, 16-char span id) |
| 35 | IN-18 | Npgsql inbox | per-message | 131 | tick-weight estimate (median of usable arms) | no: Probabilistic: only on a cache miss, that is when more deliveries are  | confirmed | InboxProcessor.AttemptAsync (and every PoolingAsyn | PoolingAsyncValueTaskMethodBuilder(<T>).StateMachineBox<TSta |
| 36 | KF-03 | Kafka (Confluent) | per-message | 130 | tick-weight estimate (median of usable arms) | no: Every Produce call, including each retry after queue-full. Our ValueHe | confirmed | KafkaOutboxPublisher.TryProduce | byte[] per header (Encoding.UTF8.GetBytes(header.Key)) |
| 37 | KF-R02 | Kafka (Dekaf) | per-message | 125 | estimate | no: BatchPublish on or isolated retry, and the client's hand-over is pendi | added-by-reviewer | KafkaDekafOutboxPublisher.PublishBatchAsync / Appe | PoolingAsyncValueTaskMethodBuilder StateMachineBox<AppendedA |
| 38 | IN-32 | EF Core | per-message | 123 | tick-weight estimate (median of usable arms) | no: EF repository, every delivery or group | confirmed | EFCoreInboxRepository<T>.BeginProcessingAsync | EF RelationalTransaction + EF async boxes + diagnostics even |
| 39 | TO-14 | NATS | per-message | 104 | estimate | yes | confirmed | Task.WaitAsync(TimeSpan, CancellationToken) inside | Task.CancellationPromise<VoidTaskResult> + TimerQueueTimer ( |
| 40 | IN-35 | EF Core | per-message | 100 | estimate | no: EF repository, every session | confirmed | EFCoreInboxRepository<T>.ProcessingSession.Dispose | EF async boxes and diagnostics event data |
| 41 | TO-16 | NATS | per-message | 100 | estimate | yes | uncertain | NatsReadProtocolProcessor.ParseMessageHeader (NATS | string |
| 42 | IN-19 | Npgsql inbox | per-message | 91 | tick-weight estimate (median of usable arms) | no: always (first delivery and duplicate) | confirmed | NpgsqlInboxRepository.BeginProcessingAsync | NpgsqlConnection |
| 43 | ST-01 | store | per-row | 90 | tick-weight estimate (median of usable arms) | no: only refills that suspend. The estimate of 85-100 B per message holds  | corrected | NpgsqlOutboxStore.ReadBatchAsync | AsyncStateMachineBox<int, NpgsqlReadBuffer.ColumnStream.<Rea |
| 44 | TO-24 | MassTransit | per-message | 88 | estimate | no: only rows with a stored, valid traceparent (the same helper is also re | confirmed | TraceParentUtf8.TryParse (called from MassTransitO | string (32 chars) + string (16 chars) |
| 45 | KF-05 | Kafka (Confluent) | per-message | 87 | tick-weight estimate (median of usable arms) | yes | confirmed | KafkaDeliveryWaiter.Report | boxed Confluent.Kafka.Impl.rd_kafka_message |
<!-- end RANK-thirdparty -->

### Required allocations

<!-- table RANK-required -->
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
<!-- end RANK-required -->

### Idle cost: per poll and per wake (not per message)

An empty poll with the pooled store costs about 1.25 KB, almost all Npgsql:
- connection ST-02, 175 B;
- BeginTransaction closure ST-03, 32 B;
- claim ExecuteReader ST-04, 250 B;
- boxes while ExecuteReader waits for the first result ST-05, 150 B;
- rollback ST-08, about 525 B;
- EndInBackgroundAsync box ST-09, 140 B.

Each worker wait that finds no wake pending adds DL-01, about 96 B. Each LISTEN notification adds ST-18, about 580 B.

The GetBacklogAsync items (the G1-* entries) are per poll only every 5 s, so they cost about 1-2 KB per 5 s.

None of these was measurable in the e2e runs, which were never idle. The small per-message figures in the tick estimate column are the busy-time share.

<!-- table IDLE -->
| Id | Owner | Applies to | Frequency | Bytes each (estimate) | Tick estimate B/msg | Member | Type |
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
| DL-05 | runtime | dispatcher | per-wake | 264 | 0.9 | OutboxBackgroundService.ExecuteAsync | PoolingAsyncValueTaskMethodBuilder StateMachineBox<...> for  |
| ST-04 | third-party | store | per-poll | 250 | 4.5 | NpgsqlOutboxStore.ReadBatchAsync | AsyncStateMachineBox<NpgsqlDataReader, NpgsqlCommand.<Execut |
| RQ-05 | third-party | RabbitMQ | per-wake | 230 |  | RabbitMQ.Client.Impl.InboundFrame.ReadFromPipeAsyn | AsyncStateMachineBox<ReadFromPipeAsync> (non-pooled async Va |
| ST-21 | third-party | dispatcher | per-wake | 225 |  | NpgsqlWalOutboxNotifier.WatchAsync | Npgsql read boxes (ReadMessageLong, ReadAsyncLong); message  |
| PE-02 | third-party | store | per-poll | 200 |  | NpgsqlOutboxStore.OpenAsync / ReadBatchAsync | NpgsqlConnection + Npgsql internal async state-machine boxes |
| G1-06 | third-party | store | per-poll | 180 |  | NpgsqlOutboxStore.OpenAsync | NpgsqlConnection |
| DL-03 | runtime | dispatcher | per-wake | 176 | 0.9 | OutboxPipeline.Drain.StartLanes | PoolingAsyncValueTaskMethodBuilder.StateMachineBox<Drain.<Ru |
| ST-02 | third-party | store | per-poll | 175 | 5.8 | NpgsqlOutboxStore.OpenAsync | Npgsql.NpgsqlConnection |
| G1-03 | library | dispatcher | per-poll | 168 |  | OutboxBackgroundService.RefreshOldestPendingAgeAsy | PoolingAsyncValueTaskMethodBuilder.StateMachineBox<RefreshOl |
| ST-05 | third-party | store | per-poll | 150 | 6.1 | NpgsqlOutboxStore.ReadBatchAsync | AsyncStateMachineBox<bool, NpgsqlDataReader.<NextResult>d__5 |
| ST-08 | third-party | store | per-poll | 150 | 4.1 | NpgsqlOutboxReadBatch.EndAsync | AsyncStateMachineBox<VoidTaskResult, NpgsqlTransaction.<Disp |
| PE-01 | library | store | per-poll | 144 |  | NpgsqlOutboxReadBatch.EndInBackgroundAsync | AsyncStateMachineBox<EndInBackgroundAsync> (Task<VoidTaskRes |
| ST-09 | library | store | per-poll | 140 | 1.8 | NpgsqlOutboxReadBatch.EndInBackgroundAsync | AsyncStateMachineBox<VoidTaskResult, NpgsqlOutboxReadBatch.< |
| G1-08 | third-party | store | per-poll | 120 |  | NpgsqlOutboxStore.GetBacklogAsync | NpgsqlBatchCommand |
| AM-R01 | third-party | RabbitMQ AMQP 1.0 | per-wake | 110 |  | Amqp.AsyncPump.ReceiveBufferAsync / Amqp.TcpTransp | SocketTaskCompletionSource<int> + Task<int> + two AsyncState |
| DL-01 | runtime | dispatcher | per-wake | 96 | 1.1 | OutboxNotifier.WaitAsync | System.Threading.Channels AsyncOperation<byte> (blocked read |
| DL-02 | runtime | dispatcher | per-wake | 96 |  | OutboxWakeRelay.RunAsync | System.Threading.Channels AsyncOperation<byte> (via OutboxNo |
| WN-22 | runtime | Npgsql writer | per-wake | 96 |  | OutboxNotifier.WaitAsync | System.Threading.Channels AsyncOperation<int> + Cancellation |
| WN-R03 | third-party | Npgsql writer | per-wake | 90 |  | NpgsqlOutboxNotifier.SendAsync | string (2 column names per round) |
| G1-01 | library | dispatcher | per-poll | 64 |  | OutboxBackgroundService.RefreshOldestPendingAgeAsy | Linked1CancellationTokenSource (CancellationTokenSource subc |
| G1-09 | third-party | store | per-poll | 64 |  | NpgsqlOutboxStore.GetBacklogAsync | CancellationTokenSource.Registrations + CallbackNode (probab |
| ST-18 | third-party | dispatcher | per-wake | 40 |  | NpgsqlOutboxNotifier.ListenAsync | AsyncStateMachineBox<bool, NpgsqlConnector.Wait> + read boxe |
| ST-03 | third-party | store | per-poll | 32 | 0.9 | NpgsqlOutboxStore.ReadBatchAsync | Npgsql.NpgsqlConnection+<>c__DisplayClass167_0 |
| G1-11 | third-party | store | per-poll | 32 |  | NpgsqlOutboxStore.GetBacklogAsync | string x2 |
<!-- end IDLE -->


### Error paths (top 30)

<!-- table ERROR -->
| Id | Owner | Applies to | Frequency | Bytes each (estimate) | Tick estimate B/msg | Member | Type |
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
<!-- end ERROR -->

### Periodic and per-connection items (top 30, not per message)

<!-- table PERIODIC -->
| Id | Owner | Applies to | Frequency | Bytes each (estimate) | Tick estimate B/msg | Member | Type |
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
<!-- end PERIODIC -->

## Gaps the scope review named

fable-scope.json named three gaps, and all three are now in the inventory.

- **gap-1, backlog sampling on the poll timer.** 17 findings plus 2 added by the reviewer. Each 5 s refresh costs about 1-2 KB plus a linked CancellationTokenSource, and RecordOldestPending allocates a 32 B record.
- **gap-2, partition maintenance and the inbox purge in the cleanup run.** 34 findings plus 1 added. Each run costs about 18-22 KB on a partitioned table, and the purge costs under 1 B per purged row. At the 5 minute interval this is about 70 B/s.
- **gap-3, observable gauge callbacks.** 6 findings plus 1 added. The review measured the three callbacks: 32 B, 72 B and 72 B per pull for one listener, with every value known. That is 176 B per collection.

None of these paths ran in a way the e2e traces could separate: the cleanup runs every 5 minutes and the traces lasted 60 s, and no metrics listener was attached. So the first two remain static estimates.

## What remains unmeasured

- **Every opt-in path.**
  - Tracing listeners on Princz.Outbox, Npgsql, RabbitMQ.Client and NATS (DB-06/07/08, IN-50, RQ-11, TO-18). Only the dispatcher's own batch span was measured, in the micro probe.
  - StrictContentLeases, ClaimWithSave, BatchPublish (KF-08, KF-R02, TO-06, DB-04), RabbitMQ zero copy, and the Split layout.
  - The lane store (ST-R03), the LISTEN/NOTIFY and WAL notifiers (ST-18 to ST-21, WN-22 to WN-24), and the Copy and Batch writers (WN-08, WN-09, WN-12).
- **The MassTransit and Wolverine publishers** (TO-20 to TO-38, IW-17 to IW-21). Only N23's wait (104 B) was measured.
- **The EF Core writer and interceptor path** (WE-*). No arm used the EF writer, and rabbit-ef used EF only for the inbox. The review measured the pooled context factory for the tracked inbox path, at 43,762 B less per admitted message, with one run per setting. The empty handler, the raw business write and the shared registration (IN-R01) are unmeasured.
- **Idle cost** (per poll and per wake), the periodic paths (cleanup, partition maintenance, backlog sampling), and all error paths.
- **Sampling limits.** AllocationTick takes one sample per about 100 KB, so items under about 5 B per message are one or a few samples. The write path has only 13-35 samples per arm. More samples do not remove the bias described above, so no error bound follows from the sample count, and the estimates are neither lower nor upper bounds. Box-miss items (IN-18, ST-13, DB-01/02) depend on timing, and their miss rates are unmeasured.
- **The JetStream arm per message.** The window must be repeated with counts and counter over the same interval.
- **Uncertain verdicts.** The 29 uncertain entries stay uncertain; no measurement could settle them. Examples are ST-17 (Npgsql Activity), G2-31 (PrepareAsync on a prepared connector), and G3-02 and G3-04 to G3-06 (the gauge enumerators and the runtime's Measurement<T>[1] wrapper), where only the total per callback is known.
- **Sources not yet identified.**
  - Why the shared pool has no array when the payload writer grows (WN-16).
  - Which fraction of the JetStream exception samples belongs to which acknowledgement (M-03); the stacks have no initiating caller.
  - The number of new inbox boxes per delivery (IN-18), on Kafka and on the other consumers.

## Files and scripts

- `inventory.json`: the merged inventory (this reconciliation's step 1 to 3 output).
- `static/fable-verify_<area>.json` for write-efcore, write-npgsql, dispatch-loop, dispatch-batch, transport-amqp10, transport-kafka, inbox and gap-1: the review verdicts, saved as given.
- `static/merged_<area>.json` for store-npgsql, gap-2 and gap-3: the already merged areas, saved as given.
- `reconcile-scripts/`: `merge.py` (merge and dedupe in a fixed file order), `sites.py` (owner, caller and stage per stack, with raw weights and the windows of `review/windows.csv`), `match.py` (stack-to-id rules, weight check, normalization), `reconcile.py` (measurements, corrections, contradictions, ranking, `inventory.json`, and the tables of this file). Run them in that order from any folder, with the data folder as the first argument. The intermediate files `inventory_raw.json`, `sites.json`, `match.json`, `tables.md` and `rank.json` land beside the scripts, or in the folder given as the second argument. They are not committed.
- **Tables of this file.** `reconcile.py` writes `tables.md` and then replaces the lines between each pair of `table` and `end` comments here. The text around them, including the headline table, is written by hand and does not change by itself.
- `reconcile-scripts/test_ledger.py`: checks of the stage, ownership, window and weight rules, of the file order, of the diagnostic windows, and that a rebuild gives the committed files. Run it with `python test_ledger.py`; it needs no scratch copy.
- `review/`: the audit of the original rules, the window table, the direct probes and their results.
