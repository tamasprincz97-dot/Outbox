# Overtaking the remaining comparison lanes (2026-11-11)

Input: the PR #6 session log (`11-11-2026-09_58-outbox-pr6-ci-benchmarks`), a fresh local run of every comparison lane at
`07a1aab`, a WAL probe of the completion statement, the BareWire source, and four outbox repositories
(outboxkit, denis-tsv/Outbox, PandaTech masstransit-outbox, LiteBus).

Status words: **do** (evidence is enough), **experiment** (a measurement decides), **optional**, **not planned**.

## 1. Where the library stands

Local run: Windows 11, Docker Desktop, PostgreSQL 17.11, RabbitMQ 3.13 (CI pins 4.4), 3 samples per cell, storage lanes
repeated warm with 5. This host is too noisy to rank close rows: identical configurations differ 2x at batch 1
(`PrinczDispatcher-p4` 12.4 ms against `-p64` 26.9 ms at 512 B, batch 1) and a database round trip costs 1 to 4 ms.
Only gaps with non-overlapping ranges are called below, and no gate in this plan may be decided on this host.

| Lane | Standing | Numbers (median) |
|---|---|---|
| producer | Leads every cell | 512 B x 100: `PrinczOneTrip` 23.4k msg/s, Erickson 15.4k, Wolverine batch 10.3k. 512 B x 1: 227 against 192 |
| publishers | Leads every cell | 512 B x 100: 4.7k (p64) against MassTransit 305 |
| endtoend, batch 100 | Leads every cell | 512 B: `PrinczDispatcher-p64` 1,214, best other 267 (`Wolverine-native-pass`). 8 KB: 939 against 448 |
| endtoend, batch 1 | Within noise, except against rows that skip work | `Wolverine-native-asynccommit` 4.1 ms (no read, no confirm, no fsync) against `PrinczDispatcher-p64-asynccommit` 10.5 ms |
| read, batch 100 | Within noise; allocates 17 to 55x less | 512 B: 5.0 KB/op against 89 to 284 KB/op |
| read, batch 1 | **Behind Wolverine** | 2.7 ms against 1.2 ms. Wolverine's read takes no claim |
| complete, 512 B, durable | **Behind the deleting libraries** | x100: Princz 9.6 ms, Erickson 4.1, Wolverine 2.7. x1: 4.8 against 2.4 and 1.8 |
| complete, 8 KB | Level or ahead | x100: Princz 4.5 ms, Erickson 4.4, Wolverine 5.2 |
| process, 512 B | **Fourth of five** | Princz 757k msg/s, Wolverine 1.04M, Slim 1.06M, Erickson 4.9M |
| process, 8 KB | Second | Princz 316k, Wolverine 226k, Erickson 6.2M |
| inbox-first | Leads | 96 msg/s against 64 and 59 |
| inbox-duplicate | **Behind Wolverine** | 7.1 ms against 4.0 ms |

Four categories remain: completion of small payloads, per-message dispatch work, the inbox duplicate, and single-message
latency.

## 2. Findings that shape the plan

### 2.1 Completion loses on WAL bytes, not on the statement

With the WAL flush removed (`*-asynccommit`), the Princz save is as fast as Wolverine's delete or faster (512 B x 100:
1.95 ms against 2.50 ms). With it, the save is 3.5x slower. `pg_walinspect` on one 100-row batch of 512 B payloads
(`wal_level=replica`, no full-page images):

| Step | Records | Bytes per row |
|---|---|---:|
| Claim (`FOR NO KEY UPDATE`), every mode | Heap LOCK | 54 |
| MarkProcessed | Heap LOCK again 54 + Heap UPDATE 634 + Btree INSERT_LEAF 72 | 764 |
| DeleteMessage | Heap DELETE | 54 |

The UPDATE rewrites the whole row, payload included, because the new version does not fit on the old page. PostgreSQL
logs a second lock record whenever an update leaves its page, and the primary key gets a second entry. A TOASTed payload
(8 KB) is not rewritten, which is why that cell is level.

### 2.2 A same-page update cuts completion WAL by two thirds, and E12 said otherwise

Same probe with `ALTER TABLE ... SET (fillfactor = 50)`:

| Payload | fillfactor 100 | fillfactor 50 |
|---|---:|---:|
| 512 B | 764 B/row | 240 B/row |
| 256 B | 508 B/row | 162 B/row |

On the old page the UPDATE record keeps only the bytes that changed (142 B on average at 512 B) and most of the second
lock records disappear. E12's `L1-UF` arm measured 2 to 5% less WAL in total and a heap 1.8x larger, and closed the
question. Both cannot describe the same thing: 346 B saved per row at 256 B would be about 30% of E12's 1,157 B per
message. E12 had no record breakdown (`pg_walinspect` was missing in its cell databases), and its doubled heap suggests
the new versions did not land on their old pages under live load. The probe is one batch on a quiet table, so it shows
what is possible, not what a drain gets.

### 2.3 Throughput follows the number of confirms in flight

End to end at 512 B x 100, parallelism 4 gives 339 msg/s and 64 gives 1,214; the publisher lane shows the same shape
(2.7k and 4.7k). `Parallel.ForAsync` supplies that window with one worker per in-flight message, and each message has
its own waiter, lock acquisition and continuation. The process lane (no I/O) spends 1.3 microseconds per message there.

### 2.4 BareWire

Its published figures are in-process: 1.52M msg/s typed publish and 9.6M consume go into a fake transport that returns
"confirmed", with no broker, network or database. Its one real-broker figure is 1,800 to 1,950 msg/s on non-durable
queues with 43-byte payloads. Its outbox polls every second, claims with an UPDATE and then reads again (3 to 4 round
trips per batch), completes with an UPDATE and deletes hourly. Its RabbitMQ adapter opens a channel per batch and awaits
each confirm in turn. Nothing there is faster than what this library does; the comparable number is our process lane.

### 2.5 The four repositories

| Idea | Source | Verdict |
|---|---|---|
| Watermark completion: append-only table, one offset row updated per batch | denis-tsv 4 to 6 | Not planned, see section 5 |
| `xid8` order with an xmin-horizon filter | denis-tsv 4.1 | Not planned: any long transaction in the cluster stalls dispatch |
| Hold `FOR UPDATE SKIP LOCKED` across the publish, one write per row | PandaTech, denis-tsv 2 | Already the design |
| Array-parameter completion, one prepared statement for any batch size | LiteBus | Already the design |
| Signal after commit, LISTEN/NOTIFY, drain while batches are full | outboxkit, LiteBus | Already the design (E7, E13) |
| Delete on complete as the default | outboxkit, Erickson, Wolverine | Have it as `DeleteMessage`; the comparison never measures it (item A1) |
| Keep the completing UPDATE cheap | inference from PandaTech | Item A2 |
| Chunked retention deletes | LiteBus | Have it, plus partition drops |

None of the four publishes a benchmark.

## 3. Work items

Gates run on the CI runner or a quiet Linux host, A and B interleaved, at least 5 samples, ranges not overlapping (the
repository's acceptance rule). Each gate names what must be observed, not what was hoped for.

### F. Measurement first

**F1 (do, small).** Make the local run usable.
- `run-ci.sh` stops at `lscpu` under Git Bash; let the environment block fail without ending the script.
- On this machine Windows reserves ports 55625 to 55724, so `-p 127.0.0.1:55672:5672` starts a container with no
  binding and three lanes fail with "broker unreachable". Say so in the comparison README and name
  `OUTBOX_COMPARISON_RABBITMQ` and `OUTBOX_COMPARISON_AMQP` there.
- Gate: `bash benchmarks/Outbox.Comparisons/run-ci.sh <dir>` finishes all eight lanes on Windows; every lane directory
  has `environment.json`.

### A. Completion of small payloads

**A1 (do, small). Measure the modes the library already has.** The `complete` and `endtoend` lanes run only
MarkProcessed on SingleTable, the most expensive combination, against libraries whose default is delete.
- Add `Princz-delete` (`OutboxCompletion.DeleteMessage`) and `Princz-split` (`OutboxStorageLayout.Split`) to `--storage`,
  and `PrinczDispatcher-p64-delete` to `--broker`. The old `Princz-delete` row was dropped with the lease contract; the
  store now takes `Completion` directly, so the delete rows only need a `customStore`; the split row also needs the
  split schema in the adapter's `Initialize` and `Reset`.
- Files: `benchmarks/Outbox.Comparisons/ComparisonHarness.cs`, `OperationComparisons.cs`, `BrokerComparison.cs`, README
  row lists, `compare_results.py` retired-row list.
- Gate: at 512 B x 100, `Princz-delete` complete time is at or below Wolverine's and Erickson's.
- This is the like-for-like row. It needs no library change.

**A2 (experiment, small to medium). Reopen the same-page update.** Finding 2.2 against E12.
- Step 1: rerun E12 cells `L1-U` and `L1-UF` at 256 B, 1 KiB and profile M with `pg_walinspect` present, so
  `wal_records.csv` is filled. Read the mean Heap UPDATE record size and the Heap LOCK count per completed row.
- Step 2, only if the updates stay on their pages: sweep fillfactor 50, 60, 70 (one extra version of each row has to
  fit, so the useful value depends on how long dead versions stay).
- Gate to ship: WAL per message at least 25% below `L1-U` at 256 B and 1 KiB, claim p99 at most 1.1x, heap at the end at
  most 1.25x. Then add the storage parameter to `OutboxSchema.PostCreateSql` for the churn table and reverse the
  "fillfactor is closed" sentences in `docs/storage-layouts.md`.
- Gate to close: the record breakdown shows why the versions leave their page under load. Write that reason down.
- Why it matters: it would bring MarkProcessed near DeleteMessage's WAL while keeping the processed history.

### B. Per-message dispatch work

**B1 (experiment, then do; medium). Replace `Parallel.ForAsync` with an in-flight window run by the caller.**
- Step 0, before any edit: `dotnet-trace` of the process lane at 512 B. Expected owners of the 132 microseconds per
  batch: the `Parallel.ForAsync` fan-out, three `CancellationTokenSource` with timers, the slab copy. If the fan-out is
  not the largest, stop and re-plan.
- Change: `OutboxDispatcher.PublishInParallelAsync` starts publishes from the dispatching thread, classifies a publish
  that completed synchronously on the spot, keeps at most `PublishParallelism` unfinished, and waits on one completion
  per batch. `PublishParallelism` keeps its meaning (messages in flight, and so duplicates after a stall).
- Files: `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs`. Tests that pin the behaviour:
  `OutboxDispatcherContractTests`, `OutboxDispatcherAllocationTests`, `OutboxWorkerRegressionTests`,
  `OutboxPublishResultTests`.
- Gate: process lane at 512 B at or above 1.1M msg/s (past the Slim and Wolverine rows), allocation per batch not above
  today's 1,168 B, endtoend 512 B x 100 at parallelism 16 not below today's.
- Erickson's 4.9M row is a loop over a no-op with no copy and no time limits. Matching it means removing the batch copy
  and the deadlines, which the real path needs. Not a target.

### C. End-to-end throughput (keeps the lead, lifts the default)

**C1 (experiment; medium to large). Batch path in the RabbitMQ publisher.** Depends on B1.
- `RabbitMqConfirmedChannel.SendAsync` takes the channel's async lock, asks for the next sequence number and arms a
  waiter for every message. A slice of a batch can take the lock once, number its messages itself, write the frames back
  to back and wait once.
- Shape: an optional `PublishBatchAsync` on `IOutboxPublisher` whose default loops over `PublishAsync`, so custom
  publishers and the MassTransit publisher are untouched.
- What must survive: the per-message result (nack, mandatory return matched by message id), the rule that one confirmed
  message proves the broker reachable, and `PublishAloneAsync` isolation after a channel close.
- Gate: publishers lane 512 B x 100 at parallelism 16 reaches today's parallelism-64 rate with no more allocation; the
  E3 stall test shows duplicates no higher than the window; `RabbitMqOutboxPublisherTests` pass unchanged.

**C2 (experiment; medium). Save and next claim in one round trip while a lane drains.** Idea 4 of
`next-ideas-2026-11-04.md`, proven in SQL on the lease contract and never benchmarked on row locks.
- `...outcomes; COMMIT; BEGIN; SELECT ... FOR NO KEY UPDATE SKIP LOCKED` turns two round trips per batch into one after
  the first batch. An empty claim still commits.
- Risk to design out first: if the claim fails after the COMMIT succeeded, the caller must still learn the save
  committed, or it republishes a whole batch. Read each statement's result separately.
- Gate: drain rate at 512 B x 100 up at least 10% with a database round trip of 0.5 ms or more; a fault-injection test
  for "claim failed after commit" reports the save as committed.

### D. Single-message latency

**D1 (experiment, small). Attribute the batch-1 read before changing anything.** Princz 2.7 ms against Wolverine 1.2 ms
is one round trip on both sides. Princz's includes BEGIN, the row lock and a pooled connection; Wolverine's
`LoadOutgoingAsync` claims nothing, and its durability agent sent duplicates when polled fast (comparison README).
- Trace one read (`dotnet-trace` plus `pg_stat_statements`) on a quiet host.
- Gate: a written split of the 2.7 ms into client, network and server time. Only then decide whether anything is ours
  to remove. The claim itself stays.

### E. Inbox duplicate

**E1 (optional, small).** A duplicate costs two round trips (`BEGIN` + insert, then `ROLLBACK`); Wolverine pays one, plus
a server error, an exception and 22 KB. The transaction wrote nothing, so `NpgsqlInboxRepository.BeginProcessingAsync`
can return null when the insert reports the conflict and end the transaction afterwards.
- This moves a round trip out of the caller's wait; the server does the same work and the connection is busy as long.
- Gate: inbox-duplicate time at or below Wolverine-store on the same run; `InboxIdempotencyTests` pass; 1,000
  concurrent duplicates on a pool of 4 finish without a timeout; a failed background rollback closes its connection.
- Duplicates are the rare path in production. Do it only if this lane is published.

## 4. Order

1. F1, A1 (a day together): the comparison becomes runnable here and shows the delete and split rows.
2. A2 step 1 (hours of machine time): decides whether completion has a cheap fix.
3. B1 (trace, then change), then C1.
4. C2, D1.
5. E1 if wanted.

Expected result if every gate passes: completion leads in every mode, the process lane leads the libraries that do
comparable work, end-to-end keeps its lead at the default parallelism, and the inbox duplicate is level. Single-message
latency against rows that skip the claim or the confirm stays behind by design.

## 5. Not planned

- **Watermark or offset-row completion** (denis-tsv 4 to 6). Ids are made by the client and commit out of order, so a
  watermark over ids loses late commits. The fix is ordering by `xid8` below the snapshot's xmin, which stalls dispatch
  behind any long transaction in the cluster, or serialising writers, which gives up the insert lead. It also ends
  per-row retries and `SKIP LOCKED` lanes. DeleteMessage already costs 54 B per row. Revisit only if A1 and A2 leave
  completion behind.
- **HOT completion.** `processed_on_utc` is in every partial index predicate, so the update can never be HOT. Removing
  it from the predicates makes the fresh index hold all history.
- **Committed-memory handoff** (skip the read after a commit in the same process). Retired on 2026-11-08; it is what
  makes `Wolverine-native` fast at batch 1.
- **Unconfirmed publishing, UNLOGGED tables, async commit for producer saves.** They change the guarantee.
- **Async commit for dispatch saves as the default.** Already available through `dispatchDataSource`; a crash then
  republishes recent completions. It stays a choice.
- **BareWire's techniques.** Pooled buffer writers, a reused `Utf8JsonWriter` and a bounded channel are in place or
  not needed; its broker and outbox paths are slower than ours.

## 6. Open questions for the owner

- Is DeleteMessage acceptable as the headline row in published comparisons, or must MarkProcessed win on its own (which
  makes A2 the item that matters)?
- Should the README gain an in-process figure beside BareWire's? After B1 the process lane is the honest equivalent.
