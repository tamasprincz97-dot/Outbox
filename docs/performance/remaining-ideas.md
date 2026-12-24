# Remaining performance ideas

First written 2026-11-04 after `85915fd`. Pruned on 2026-12-02 against the code at `1f58651`: the items that are done or
retired moved to "Done or retired" at the end, with the commit that settled each, and the open items of the 2026-11-22
to 2026-11-25 trackers (which exist only on unmerged branches) were carried over. A gain is a hypothesis unless a report
measures it. The measured items and their commands are in [measurement-plan-2026-12-02.md](measurement-plan-2026-12-02.md);
check an item against it and against [the release notes](release-notes.md) before you start on it. Configuration and
ownership details are in [options.md](options.md).

## Priority order

| Priority | Next work | Evidence needed before adoption |
|---|---|---|
| 1 | Establish production-shaped, repeatable measurements | Per-message latency, sustained backlog, server CPU/I/O, real payloads and replicated broker results, on a quiet Linux host ([benchmark-rules.md](benchmark-rules.md)) |
| 2 | Finish the joint configuration sweep | Compare batch size, concurrency, channels, overlap and writer together under the same latency and memory limits |
| 3 | Validate row-lock dispatch under failures and pressure | Measurement plan B9 (a broker stall longer than `PublishBatchTimeout` with `ConcurrentBatches` above 1) and B11 (autovacuum while a publish is stalled): rows delayed, retries spent, transactions held open, recovery time |
| 4 | Tune serialization and compression policy | Generated resolver measurements and plain/compressed comparisons on representative message types |
| 5 | Attribute and reduce remaining allocations | Allocation stacks and retained-memory measurements that separate library, driver, broker and receiver costs |
| 6 | Tune PostgreSQL maintenance and retention | Sustained churn, query plans, dead tuples, WAL/checkpoints, cleanup latency and table/index growth |
| 7 | Explore larger architectural changes | Evidence that polling or the existing storage layout is the limiting stage |

## 1. Improve the measurement baseline

Status 2026-12-24: production will be the owner's own Linux server; its disk is still to be measured with `pg_test_fsync`.

The current harness waits for each transaction group to be dispatched and received before starting the next. Keep that useful configuration comparison, and add a separate producer with a controlled arrival rate. Measure below capacity, near saturation, overload, and backlog drain after load stops. Include sparse traffic as well as continuously full batches.

Run long enough to observe multiple checkpoints, cleanup passes and autovacuum cycles; start with at least an hour and extend until the database reaches a repeatable steady state. Exercise a large processed history (with `MarkProcessed`), retries and dead letters. Do not extrapolate a short peak rate to messages per day.

Record distinct producer commit latency, commit-to-receipt latency, broker-confirm latency and consumer processing latency. Current group P50/P95/P99 values are not individual-message queue residence. Use correlated message identities and a common timing reference, or quantify clock error across hosts. Collect enough observations for credible tail estimates.

Control client, database and broker resources separately. Record each server's CPU, memory, storage and network configuration; collect PostgreSQL/broker CPU and waits rather than relying only on client CPU and managed waiting stacks. Test realistic network RTT and a replicated quorum queue; a one-node quorum is only a sensitivity check.

Use sanitized representative payloads and mixed message types/sizes, including occasional large and poorly compressible rows. Include inbox/business work and consumer backpressure in a separate end-to-end workload.

For regression tracking, keep correctness CI and store repeatable performance artifacts with exact source/dependency/image hashes. Establish thresholds from variation on a stable runner before making performance a blocking PR check. Builds and tests must remain outside measured runs.

## 2. Finish configuration selection

The existing sweep found concurrency 64 had the highest medians in its single-batch cases. This does not establish a global optimum. Sweep promising combinations of batches 16/64/100/256, `PublishParallelism` 4/16/32/64, channels 1/4/8 and `ConcurrentBatches` 1/2/4, pruning combinations that violate the latency or memory budget. Whether measurement plan A2 and A3 should decide the `PublishParallelism` default is owner decision O7 of [results-review-2026-12-02.md](results-review-2026-12-02.md); the `ConcurrentBatches` default waits on B9 and B11 (O8).

Repeat the `Array`/`Batch`/`Copy` writer comparisons for both single-message business transactions and real batch distributions, with business statements in the same transaction, not only outbox inserts. Keep the candidates rather than choosing a universal writer from small differences.

Scale the number of application instances too: `ConcurrentBatches × PublishParallelism` is a per-pipeline limit, not a fleet-wide one. Observe broker pending confirms, channel churn, connection pressure and database pool waits. Consider adaptive concurrency only if a well-chosen static limit performs poorly across demonstrated load changes; any adaptation needs hard bounds, stable behavior during outages and unchanged retry accounting.

## 3. Validate row-lock dispatch under failures and pressure

Exercise slow reads, blocked confirms, database outages, channel closure and cancellation with multiple instances and `ConcurrentBatches` above 1. Confirm that scopes, database pools, poison-message isolation and retry budgets remain bounded when one batch stalls. B9 is the harness for the shipped behaviour in which one lane's timeout backs off the whole worker (owner decision O2); its stall arm is not built yet.

The current bound limits rows to `ConcurrentBatches × BatchSize`; variable payload sizes can still retain substantial memory. Investigate an optional total in-flight byte budget and an explicit oversized-row policy if measurements show pressure. Admission must not deadlock or leave oversized rows permanently undispatchable.

Keep whole-batch reads as the baseline. Incremental payload reading on the row-lock path measured 414 against 247 msg/s at 128 KiB (Linux cloud, [rabbitmq-codecs-streaming-2026-11-05.md](rabbitmq-codecs-streaming-2026-11-05.md)); its harness was deleted in `03021df`, and whether the item is closed is owner decision O13.

## 4. Refine codecs and compression

Compare the existing JSON serializer with application-supplied generated type metadata, MessagePack generated/custom resolvers, and MemoryPack on real contracts. Include decoding CPU, wire size and allocations. Exercise existing serializer configuration before adding another format.

Test the LZ4 threshold (`lz4MinBytes`, default 1,024 B, not measured): plain MessagePack for small or poorly compressible messages, compression where the saved transfer/storage work exceeds its CPU and buffer costs. The row's `content_encoding` column already distinguishes plain and compressed rows. In the high-entropy codec-only sweep plain reached 3,207 msg/s against 2,438 for LZ4; the larger compression win on repetitive 8 KB text does not predict every payload distribution.

Validate consumer rollout, content types, larger/deeper contracts and decoding limits before enabling a new stored/wire representation. Direct RabbitMQ consumers need the matching decoder; MassTransit still sends its normal transport envelope.

## 5. Reduce allocations and investigate larger payloads

Capture allocation stacks separately for producer serialization, database reading, dispatch scheduling, broker publishing and consumer decoding. Current all-thread allocation includes the harness and receiver. Also measure retained bytes/RSS, pooled-buffer high-water marks, GC pauses and thread-pool delay; fewer allocated bytes do not necessarily mean lower retained memory. State the GC mode: every run so far used workstation concurrent GC (owner decision O6).

Investigate string/byte-array creation first, then cancellation promises, parameter collections and broker event/confirmation state where stacks attribute a material cost. Prefer removing an unnecessary copy or cache miss over adding another pool. Driver/client allocations may require upstream changes and must be attributed before modifying library code around them; the AMQP 1.0 publisher's encode buffer is one (measurement plan B12a).

Profile cold and warm database reads separately: TOAST access/decompression, bytes sent, payload copying and broker transfer. Small-table EXPLAIN runs hit shared buffers and do not demonstrate a disk-read bottleneck. Consider payload layout/storage changes only after isolating an expensive stage.

The `SharedArrayPool` retention finding of [copy-commandpool-comparison-2026-11-04.md](copy-commandpool-comparison-2026-11-04.md) came from the lease-era store; the store now keeps one slab per batch (`OutboxMessageBatch.cs`). Whether it is closed is owner decision O11.

## 6. Tune PostgreSQL maintenance before changing the schema

Status 2026-12-24: the retention that production needs is not decided yet.

Use sustained load to evaluate per-table autovacuum/analyze thresholds, fillfactor, cleanup batch size/frequency and their effects on WAL, HOT updates, visibility, index reuse and foreground latency. Correlate settings with plans, dead tuples, checkpoint pressure and pool waits; do not copy an article's fixed row thresholds into production. Fillfactor helps only rows the save updates ([storage-layouts.md](../storage-layouts.md); measurement plan A6).

Compare plans with large processed histories, retries and dead letters. The fresh, due and dead-letter indexes are partial; retention walks the primary key by id range. Add or change an index only for a measured query problem, keeping payloads out of B-tree covering indexes.

Measure cleanup competing with active dispatch. Consider paced cleanup or workload-specific archival only if it reduces tail latency without weakening the configured processed/failed/inbox retention periods.

Id-range partitioning exists as an experimental opt-in; its verdict waits on E12's `-P` arms ([storage-layouts.md](../storage-layouts.md#partitioning-by-id)).

## 7. Architectural alternatives

If measured database polling/claiming remains the bottleneck after the above work, compare a CDC/WAL-based publisher as a separate architecture. It introduces logical replication slots, lag/storage management, ordering and recovery concerns, broker delivery integration and additional operations. It is not a small switch in the current dispatcher.

Do not chase throughput by disabling durable producer commits or publisher confirms, using UNLOGGED outbox tables, marking failed sends processed, or treating synchronous confirms as a SQL/broker atomic transaction. Those change the guarantees rather than improving the same workload. Global/per-aggregate ordering, if required, also needs an explicit design.

## Carried over from the 2026-11-22..25 trackers

These trackers exist only on unmerged branches; copies are in [docs/archive](../archive/README.md). Each item below was checked against the code at `1f58651` on 2026-12-02 and is still open.

| Item | Source | State in the code | Needs |
|---|---|---|---|
| Confluent `linger.ms` default 0 when the caller sets no linger (workstream G) | [ideas-review-2026-11-22.md](../archive/ideas-review-2026-11-22.md) §1; [backlog plan](../archive/2026-11-22-review-fixes-and-perf-backlog.md) G, M6 | `KafkaOutboxPublisher` sets no `linger.ms` (librdkafka default 5 ms) | The `-linger0` rows, sparse and saturated, on a quiet host; owner decision |
| One end-to-end row pair under Server GC, DATAS on and off (M5) | [ideas-review second pass](../archive/ideas-review-2026-11-22-second-pass.md) §3; backlog plan M5 | No run under server GC on any host | Owner decision O6, then a plan entry |
| Bound the fresh claim by id (`AND id > $2`), with an unbounded pass as the fallback | ideas-review second pass §1; backlog plan F | The fresh claim is `ORDER BY id LIMIT $1` with no lower bound (`OutboxStorageLayout.cs`) | M3 (corrected E5) first |
| K6: delete `OutboxWriterLifetime.Operation` and `BeginDispose()` | backlog plan, workstream K | Both still present, used only by benchmarks | Owner: N20 is a measurement control |
| K7: `OutboxWireText.TypeNameUtf8` with `Encoding.UTF8.GetBytes` instead of `Utf8Formatter` and a stackalloc | backlog plan K | Still `Utf8Formatter` | Nothing (runs once per type id) |
| K8: inline `OutboxThrowHelper` | backlog plan K | `Princz.Outbox/Utils/OutboxThrowHelper.cs` still exists | Check first why `977238d` restored it |
| MassTransit raw-JSON interop (`UseRawJsonDeserializer`) documented as the plain-JSON receiver | [2026-11-23-dropped-items.md](../archive/2026-11-23-dropped-items.md) | `OutboxWireFormatBuilders.cs:33` and two tests cover it; no guide section | A guide line, if the owner wants one |
| Zstd dictionary: each pooled `Compressor` loads its own copy of the dictionary | open-changes item 15 | `ZstdDictionaryOutboxSerializer.cs:53` | An allocation and memory measurement with a large dictionary |
| A positional `NpgsqlBatch` for `CommitWithInsert` instead of one command with seven named parameters | [performance-ideas-2026-12-22.md](performance-ideas-2026-12-22.md#closed) | Npgsql parses the named parameters again whenever the command moves to another connection, about 770 B by an estimate. The option is off by default | `InsertOutboxMessagesInBusinessTransactionBenchmark` first; change the code only if it saves at least 500 B per operation |
| Lead 1: RabbitMQ batch path, settle parked waiters inline | `docs/handover-2026-11-22-review-round3.md:180` on `origin/feat/health-checks` | Not done | Re-evaluate after D1 (`2edf8ba`) lands on `main` |

Rulings still open from [2026-11-25-round3-open-items.md](../archive/2026-11-25-round3-open-items.md) (each has a recommendation; the owner decides):

- **R-2:** keep `EnclosingSaves`, formerly the flag `Enclosed` (a failed retry after an early throw keeps its ambient claims until the next save). Recommended: keep. The code keeps it (`OutboxSaveChangesInterceptor.cs`).
- **EF-2:** a `SavedChanges` handler that throws gives two terminal callbacks for one save. Recommended: accept, as the comment above `OnSavedChanges` says.
- **M-3:** `micro.py` reports N25 without a contended case as `oversubscribed: not judged` and exits 0. Recommended: keep, or exit 2 until a larger runner is used. Micro CI is dormant since `8c232e9`.

Decided and not carried over: K1 (owner decision O5), K2 (keep ULID, decided 2026-11-22), K3 (superseded by D1), `ChargeUnavailableAfter` (shipped as an opt-in).

## Done or retired

| Item | Outcome | Commit or source |
|---|---|---|
| Committed-memory handoff (publish from memory, persisted leases, token fencing, renewal) | Removed with the leases; not to be rebuilt | `b1c94aa`; [sample-apps-2026-11-13.md](sample-apps-2026-11-13.md) |
| Transaction-held row-lock pilot | Shipped as the only dispatcher | `b1c94aa` |
| Single-dispatcher mode and dispatch-only asynchronous commits | Retired with the lease and single-dispatcher stores | `b1c94aa`; release notes "Retired" |
| CommandPool adapter, its pins (`56d4cfd`, `9979822`) and the dispatch comparison harness | Deleted; priority row 6 of the 2026-11-04 list went with them | `03021df` |
| Incremental payload reader (`StreamingComparison`) | Deleted; the 128 KiB question is owner decision O13 | `03021df` |
| Synchronous `GetBytes` read path | Removed | [results-2026-11-04.md](results-2026-11-04.md) status note |
| Versioned MessagePack/LZ4 envelope (magic bytes, version byte) | Replaced by plain MessagePack (LZ4 opt-in) with the format and compression in `content_format` and `content_encoding` | REVISION 5 in the release notes |
| JSON writer reuse through an object pool | Replaced by one parked writer per thread (N09) | `SystemTextJsonOutboxSerializer.cs` |
| `Compatibility` writer | Renamed `Batch`; `Array` is the default; the `useArrayInsert`/`useBinaryCopy` flags are gone | [options.md](options.md#producer-selection) |
| One-trip producer commit | Shipped opt-in as `OutboxOptions.CommitWithInsert` | [options.md](options.md#committing-in-the-inserts-round-trip) |
| Completion and next-claim batching | Shipped opt-in as `OutboxOptions.ClaimWithSave` | [options.md](options.md#save-and-next-claim-in-one-round-trip) |
| Bounded overlapping dispatch cycles | Shipped as `ConcurrentBatches` (default 1) | [options.md](options.md#bounded-overlapping-dispatch-batches) |
| Distributed wakeups over LISTEN/NOTIFY | Shipped as `NpgsqlOutboxNotifier`, with reconnect and backoff | `NpgsqlOutboxNotifier.cs` |
| A batch's three time-limit token sources | One reused `OutboxPhaseDeadline` (2026-11-12, not measured in the lanes) | [decision-gates-2026-11-12.md](decision-gates-2026-11-12.md) |
| AMQP type string per publish | Made once per type id | 2026-11-12, same source |
| Delete on complete | The default completion mode | `8477393` |
| Fillfactor on the churn table | Opt-in helper only; scoped to rows the save updates | [experiments-2026-11-12-pr10.md](experiments-2026-11-12-pr10.md) |
| `lz4` column compression, `STORAGE EXTERNAL` | Sizes measured in E14. Insert and read time measured on 2026-12-22: `lz4` is faster for JSON above about 2 KB. Adopted on 2026-12-24 for the payload column of new and existing databases; `STORAGE EXTERNAL` not adopted | [experiments-2026-11-11-e14.md](experiments-2026-11-11-e14.md), [options.md](options.md#payload-column-compression) |

## Acceptance rule

Before each experiment, choose a representative workload, the latency/recovery objective, and a memory/connection budget. Adopt a change only when repeated comparisons show a useful improvement outside normal variation and it meets those constraints with the delivery contract intact. Include failure/recovery evidence where the design changes ownership or coordination. Keep the smallest successful change and retain raw measurements outside source control.

Status 2026-12-24: the latency objective is p99 under 100 ms from the producer's commit to the handler at 3,000 events/s. The wait before the commit gets a separate limit, which is not set yet.
