# Remaining performance ideas

Updated 2026-11-04 after implementation `85915fd` and the [subsequent PR-branch simplification and row-lock pilot](simplification-results-2026-11-04.md). This is a backlog of experiments and validation work; gains are hypotheses unless the reports measure them. Production defaults remain unchanged; the new row-lock design is benchmark-only.

Corrected 2026-11-13: this file was written before the row-lock dispatcher became the only one (`b1c94aa`, 2026-11-05). That commit removed persisted leases and, with them, the committed-memory handoff. The handoff parts below are marked; the rest of the file was not re-checked against the current code, so check an item against [the release notes](release-notes.md) before you start on it.

## What already exists

The [2026-11-05 codec and incremental-reader evaluation](rabbitmq-codecs-streaming-2026-11-05.md) adds a new RabbitMQ default using pooled MessagePack/LZ4, with explicit JSON/MemoryPack choices and per-row content types for legacy JSON. A built-in scratch-pool configuration removes 393,248 B per warmed 128 KiB encode. The benchmark-only iterator reduced owned payload capacity 100× and improved first-publish time, but held readers across broker waits and did not consistently improve throughput or allocation. Keep the production reader until renewal/backpressure/connection-capacity work is justified.

Selectable compatibility/prepared/array/COPY writers, versioned optional MessagePack/LZ4, lazy failure buffers, stage metrics, the synchronous-read experiment, and bounded overlapping dispatch cycles are implemented. The newer optional CommandPool pin is `56d4cfd`. The committed-memory prototype was implemented in `85915fd` and removed in `b1c94aa`. While it existed it had count/byte limits, token fencing, lease-expiry recovery, saturation fallback and a database poll every sixteenth local acquisition.

The remaining work is to validate and refine these options before expanding the design. See [configuration and ownership details](options.md) and [the article review](article-review-2026-11-04.md).

The PR working tree now also removes routine renewal-cancellation exceptions, directly awaits single-message/sequential publishing, defers unused tokens, consolidates the hosted processor flow, and fixes pending-index eligibility for renewal. The compiled no-I/O dispatcher allocates about 91% less at batch one; this is not an end-to-end allocation claim. The transaction-held row-lock pilot passed eight SQL ownership/failure checks but produced mixed live throughput results, so it remains experimental.

The [next-ideas exploration](next-ideas-2026-11-04.md) adds isolated evidence for native array-pool capacity, JSON writer reuse, one-trip producer commit, and completion/next-claim batching. It also checks native buffer ownership transfer, RabbitMQ property reuse and pipeline builder/worker changes. These are ranked experiments, not additional production changes or validated application speedups.

The [stack/native allocator/library evaluation](stack-native-codec-evaluation-2026-11-04.md) now includes actual mimalloc/snmalloc/TerraFX/XenoAtom builds and buffer trials, a native-memory SQL/RabbitMQ bridge, stackalloc/InlineArray checks, Nino codec measurements, and FastEnum/TurboMqtt review. Reusing an owner reached zero steady-state buffer allocation with ArrayPool too; native allocation did not establish a consistent advantage. Keep existing pooled async storage and prioritize real pool-churn attribution before adding dependencies. The subsequent [JSON writer reuse implementation](json-writer-reuse-2026-11-04.md) uses the existing object pool: actual-assembly median warm allocation fell from 136 to 0 B/message, and the clean regression rerun passed 232/232. The report preserves the initial stalled test attempt and scopes the allocation saving to the JSON buffer-writing overload.

The [COPY/CommandPool comparison](copy-commandpool-comparison-2026-11-04.md) adds 258 verified fresh-process samples, including actual migrated producer saves, isolated stores, confirmed delivery, payload/batch controls and interleaved runtime pool retention. COPY remains workload dependent; CommandPool reduces some isolated allocation without a consistent end-to-end speed win. Runtime retention at 256 arrays per partition cut the measured four-batch core-store allocation about 98.4% and complete confirmed-delivery allocation about 38.7%, while increasing retained memory and leaving latency inconclusive. The next pool work is stable-runner tails and mixed-payload memory budgets; producer megabyte bursts still need an allocation trace.

## Priority order

| Priority | Next work | Evidence needed before adoption |
|---|---|---|
| 1 | Establish production-shaped, repeatable measurements | Per-message latency, sustained backlog, server CPU/I/O, real payloads and replicated broker results |
| 2 | Finish the joint configuration sweep | Compare batch size, concurrency, channels, overlap and writer together under the same latency and memory limits |
| 3 | Validate and harden the two dispatch prototypes | Actual process/network failures, mixed cached/polled traffic, bounded memory and recovery time |
| 4 | Tune serialization and compression policy | Generated resolver measurements and plain/compressed comparisons on representative message types |
| 5 | Attribute and reduce remaining allocations | Allocation stacks and retained-memory measurements that separate library, driver, broker and receiver costs |
| 6 | Refine CommandPool retention only where profiles justify it | Current default/native-auto/CommandPool comparison is available; test retention/concurrency tradeoffs and stable-runner tails before changing defaults |
| 7 | Tune PostgreSQL maintenance and retention | Sustained churn, query plans, dead tuples, WAL/checkpoints, cleanup latency and table/index growth |
| 8 | Explore distributed wakeups and larger architectural changes | Evidence that polling or the existing storage layout is the limiting stage |

## 1. Improve the measurement baseline

The current harness waits for each transaction group to be dispatched and received before starting the next. Keep that useful configuration comparison, and add a separate producer with a controlled arrival rate. Measure below capacity, near saturation, overload, and backlog drain after load stops. Include sparse traffic as well as continuously full batches.

Run long enough to observe multiple checkpoints, cleanup passes and autovacuum cycles; start with at least an hour and extend until the database reaches a repeatable steady state. Exercise a large processed history, expired leases, retries and dead letters. Do not extrapolate a short peak rate to messages per day.

Record distinct producer commit latency, commit-to-receipt latency, broker-confirm latency and consumer processing latency. Current group P50/P95/P99 values are not individual-message queue residence. Use correlated message identities and a common timing reference, or quantify clock error across hosts. Collect enough observations for credible tail estimates.

Control client, database and broker resources separately. The previous client had a two-core quota while service containers had no explicit CPU quotas. Record each server's CPU, memory, storage and network configuration; collect PostgreSQL/broker CPU and waits rather than relying only on client CPU and managed waiting stacks. Test realistic network RTT and a replicated quorum queue; a one-node quorum is only a sensitivity check.

Use sanitized representative payloads and mixed message types/sizes, including occasional large and poorly compressible rows. Include inbox/business work and consumer backpressure in a separate end-to-end workload. The current live consumer already decodes payloads and manually acknowledges them, but performs no business transaction or inbox processing.

For regression tracking, keep correctness CI and store repeatable performance artifacts with exact source/dependency/image hashes. The tuning harness now applies production migrations, verifies `fsync=on` and `synchronous_commit=on`, and records the deployed schema/index definitions. Use those results rather than assuming the older reduced-schema runs measured the same database work. Establish thresholds from variation on a stable runner before making performance a blocking PR check. Builds and tests must remain outside measured runs.

## 2. Finish configuration selection

The existing sweep found concurrency 64 had the highest medians in its single-batch cases, while combined prototypes were evaluated mainly at 32. This does not establish a global optimum. Sweep promising combinations of batches 16/64/100/256, concurrency 4/16/32/64, channels 1/4/8 and overlapping cycles 1/2/4, pruning combinations that violate the latency or memory budget.

Repeat compatibility/prepared/array/COPY comparisons for both single-message business transactions and real batch distributions. Measure business statements in the same transaction, not only outbox inserts. Array helped small-message batch saves; COPY had a small save-time advantage at 8 KB; prepared reduced allocation without consistently improving speed. Keep those as candidates rather than choosing a universal writer from small differences.

Measure dispatch-only asynchronous commits and single-dispatcher mode on the same setup as the ordinary claiming store. Initial business/outbox commits must remain durable. Single-dispatcher mode needs deployment-wide coordination and connection headroom, and cannot combine with the current overlapping-cycle mode.

Scale the number of application instances too: a limit of 32 per pipeline call is not a fleet-wide limit. Observe broker pending confirms, channel churn, connection pressure and database pool waits. Consider adaptive concurrency only if a well-chosen static limit performs poorly across demonstrated load changes; any adaptation needs hard bounds, stable behavior during outages and unchanged retry accounting.

## 3. Validate the dispatch prototypes under failures and pressure

### Committed-memory handoff (removed in `b1c94aa`)

Nothing in this section can be run: the mode and the leases it relied on are gone. It stays as the list of what a new handoff would have to pass. The 2026-11-13 verdict is not to rebuild it, because under row-lock dispatch it could only save the read (0.55 ms of about 9 ms per event in the sample apps, a lead from one run on a 2-vCPU VM); the rejected designs and the probe that would have to pass first are in [sample-apps-2026-11-13.md](sample-apps-2026-11-13.md), under "Sharing one batch object".

Run actual process termination at these boundaries: before commit, after commit before enqueue, during publication, after broker confirmation before completion, and while recording completion. Verify eventual delivery and token fencing after restart; duplicate delivery is expected in ambiguous cases and must be handled by consumer idempotency. Existing queue-loss and lease-expiry tests do not replace process-kill, database restart or power-loss testing.

Measure recovery delay against the application's delivery objective: a lost cache can wait for the persisted lease to expire. Evaluate lease duration, renewal behavior and restart storms together; reducing the lease alone can increase competing claims and duplicates.

Tune `CommittedBatchCapacity` and `MaxCommittedBatchBytes` with mixed producers, oversized transactions and sustained saturation. Observe reserved/waiting/in-flight batches, fallback rate, queue age, retained memory and time spent waiting for old database rows. The current fixed fairness cadence already prevents indefinite preference for cached work; consider an age/byte-based policy only if mixed-traffic tails justify it.

Investigate the single-message tail regression before recommending this mode for latency-sensitive workloads. In the accepted local run, memory handoff improved median latency but worsened P95 to 4.75/4.85 ms versus 3.89/3.80 ms for the compatibility baseline at 512 B/8 KB. Profile admission/copying, preparation, fairness polls and scheduling rather than assuming that skipping the read improves every percentile.

Shutdown currently leaves cached leases for recovery. Evaluate a bounded graceful drain or fenced release of unpublished work only if shutdown latency/recovery objectives require it. Any policy must keep payload memory alive until active publishers finish and handle interrupted shutdown without claiming an unconfirmed send succeeded.

### Overlapping cycles

Exercise slow reads, blocked confirms, database outages, channel closure, cancellation and lease-renewal delays with multiple instances. Confirm that scopes, database pools, poison-message isolation and retry budgets remain bounded when one cycle stalls.

The current bound limits descriptors to `ConcurrentBatches * OutboxProcessorBatchSize`; variable payload sizes can still retain substantial memory. Investigate an optional total in-flight byte budget and an explicit oversized-row policy if measurements show pressure. Admission must not deadlock renewal or leave oversized rows permanently undispatchable.

Keep full-cycle overlap as the baseline. Consider chunked reading/prefetch only if traces show that whole-batch materialization is the bottleneck and the extra complexity pays for itself. Broker waits must not retain an open reader or business transaction, and payload ownership must remain explicit across awaits.

## 4. Refine codecs and compression

Compare the existing JSON serializer with application-supplied generated type metadata, MessagePack generated/custom resolvers, and MemoryPack on real contracts. Include decoding CPU, wire size and allocations. Exercise existing serializer configuration before adding another format.

Test a minimum size/savings policy for LZ4: plain binary for small or poorly compressible messages, compression for messages where the saved transfer/storage work exceeds its CPU and buffer costs. The versioned envelope already distinguishes plain and compressed rows. A policy still needs measurements of detection/double-serialization overhead and mixed-format decoding.

Keep plain MessagePack in the comparison: in the high-entropy codec-only sweep it reached 3,207 msg/s versus 2,438 for LZ4. The much larger compression win on repetitive 8 KB text does not predict every payload distribution. General Brotli/zlib compression has weak support from the existing reports; revisit it only for a workload that supplies new evidence.

Validate mixed legacy/new rows, consumer rollout, content types, larger/deeper contracts and decoding limits before enabling a new stored/wire representation. Direct RabbitMQ consumers need the matching decoder; MassTransit still sends its normal transport envelope. A storage codec change is not automatically a transport interoperability improvement.

## 5. Reduce allocations and investigate larger payloads

Capture allocation stacks separately for producer serialization, database reading, dispatch scheduling, broker publishing and consumer decoding. Current all-thread allocation includes the harness and receiver. Also measure retained bytes/RSS, pooled-buffer high-water marks, GC pauses and thread-pool delay; fewer allocated bytes do not necessarily mean lower retained memory.

Investigate string/byte-array creation first, then cancellation promises, parameter collections, boxed `CommandBehavior`, and broker event/confirmation state where stacks attribute a material cost. Prefer removing an unnecessary copy or cache miss over adding another pool. Driver/client allocations may require upstream changes and must be attributed before modifying library code around them.

Compare the experimental synchronous `GetBytes` path with asynchronous streaming under real network RTT and concurrent load. A local average-rate gain cannot justify thread blocking or worse P99 latency. Test large incompressible rows and cancellation, not just TOAST-compressible text.

Profile cold and warm database reads separately: TOAST access/decompression, bytes sent, payload copying, JSON transcoding and broker transfer. Current small-table EXPLAIN runs hit shared buffers and do not demonstrate a disk-read bottleneck. Consider payload layout/storage changes only after isolating an expensive stage.

Done on 2026-11-12 at the owner's request, not measured in the lanes (release notes; probe numbers in [decision-gates-2026-11-12.md](decision-gates-2026-11-12.md), "Other measurements"):

- A batch's three time-limit `CancellationTokenSource`s are one reused `OutboxPhaseDeadline`. Reuse is safe because `TryReset` succeeds only when the timer has not fired and can no longer fire, and a source that fired is replaced. What it costs: a token kept past its call sees a later limit, so the publisher and store contracts now forbid keeping one.
- The AMQP type string is made once per type id in `RabbitMqOutboxPublisher`. It only ever cost an allocation for type ids outside 0 to 299, because the runtime keeps those strings.

The old `PooledOutboxMessageStructDto` is used by benchmark experiments, not the asynchronous production dispatcher. Its span/ref-struct lifetime cannot simply replace the current owned memory descriptors across awaits. Further pooling or unmanaged storage needs a measured gain and explicit ownership/cleanup rules.

## 6. Re-evaluate CommandPool fairly

The new comparison interleaves current core, paired explicit/native-auto controls and the pinned CommandPool adapter, including confirmed delivery. It found isolated allocation savings but no consistent full-operation speed win. Further comparison of the older and newer pins remains separate: hold Npgsql version, SQL, workload, warmup, pool capacity and retained connection budget constant. Report preparation cost, active/idle connections, server resource use, retained memory and tail latency alongside throughput. The earlier sequential-version runs had overlapping ranges and do not establish a clear winner.

Evaluate retained prepared slots under contention, cold startup, connection churn and failures. Keep automatic replay of uncertain writes disabled; replaying an ambiguous claim can lease a different batch. Broker waits must stay outside pool callbacks/readers.

Revisit producer/inbox integration only if upstream offers a supported caller-owned connection/transaction boundary. The current API cannot attach the application's existing business transaction. A faster independent connection would break the required atomic save. Experimental BorrowedWire, coalescing and bulk APIs remain separate research until their transaction, cancellation and buffer-lifetime contracts are demonstrated.

## 7. Tune PostgreSQL maintenance before changing the schema

Use sustained load to evaluate per-table autovacuum/analyze thresholds, fillfactor, cleanup batch size/frequency and their effects on WAL, HOT updates, visibility, index reuse and foreground latency. Correlate settings with plans, dead tuples, checkpoint pressure and pool waits; do not copy an article's fixed row thresholds into production.

Compare plans with large processed histories, retries, dead letters and expired leases. The pending index is already partial and excludes permanent failures; batched outcomes and retention indexes already exist. Add or change an index only for a measured query problem, keeping payloads out of B-tree covering indexes.

Measure cleanup competing with active dispatch and retention inspection. Consider paced cleanup or workload-specific archival only if it reduces tail latency without weakening the configured processed/failed/inbox retention periods. Schedule concurrent reindexing based on observed impact; reusable free space alone does not demand rebuilding an index.

Partitioning is a later schema experiment if maintenance remains the limiting stage. Design primary-key/uniqueness and foreign-key behavior, dead-letter placement, row-movement costs, replay, retention, rolling writer migration and DDL lock budgets first. Emptying the old table is insufficient while old writers remain active. Concurrent index/reindex commands must run outside transaction-wrapped migrations.

## 8. Distributed wakeups and architectural alternatives

The current notifier is local to the process. Measure sparse-traffic latency when producers and dispatchers run in different processes. Evaluate PostgreSQL LISTEN/NOTIFY as a coalesced post-commit wakeup hint, retaining periodic polling as the durable recovery mechanism. Account for notification overhead, dedicated listener connections, reconnects, missed/coalesced hints and contention before adopting it.

If measured database polling/claiming remains the bottleneck after the above work, compare a CDC/WAL-based publisher as a separate architecture. It introduces logical replication slots, lag/storage management, ordering and recovery concerns, broker delivery integration and additional operations. It is not a small switch in the current dispatcher.

Do not chase throughput by disabling durable producer commits or publisher confirms, using UNLOGGED outbox tables, marking failed sends processed, or treating synchronous confirms as a SQL/broker atomic transaction. Those change the guarantees rather than improving the same workload. Global/per-aggregate ordering, if required, also needs an explicit design rather than an identity-column substitution.

## Acceptance rule

Before each experiment, choose a representative workload, the latency/recovery objective, and a memory/connection budget. Adopt a change only when repeated comparisons show a useful improvement outside normal variation and it meets those constraints with the delivery contract intact. Include failure/recovery evidence where the design changes ownership or coordination. Keep the smallest successful change and retain raw measurements outside source control.
