> **Archived 2026-12-02.** Copied from `docs/performance/ideas-review-2026-11-22.md` at commit `3ace9ba`, branch origin/feat/health-checks (head b78c7f6) and origin/bench/unmeasured-items-workstation-results (head b3797e5), identical on both, with `git show 3ace9ba:docs/performance/ideas-review-2026-11-22.md`. Until this copy it existed only on unmerged branches. The text below is unchanged: it is a historical record, not current guidance, and its relative links may not resolve here.

# Performance ideas that survived adversarial verification

A second pass on the same day added four ideas with probes: `ideas-review-2026-11-22-second-pass.md`.

None of these gains are measured. Every figure below is an estimate from reading the code or from older leads, and stays "not measured" until the owner runs the stated measurement. The ranking puts database round trips, lock-hold time and broker I/O on the dispatch and write paths first, and CPU or allocation per message after them.

## 1. Confluent publisher: default linger.ms to 0 when the caller sets no linger

- **Files:**
  - Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaOutboxPublisher.cs:177-191 (constructor defaults)
  - docs/performance/options.md:214 and :241
  - docs/reviews/2026-11-15-dekaf-evaluation.md:68-71
  - benchmarks/Outbox.Comparisons/README.md:64-65
- **Kind:** lock time and transaction time on the Kafka dispatch path (broker I/O latency).
- **What to change:** The constructor already fills in acks, idempotence and message.timeout.ms. Next to the message.timeout.ms default, set `linger.ms = "0"`, but only when the caller set neither `linger.ms` nor `queue.buffering.max.ms`. Both names must be checked, because `ProducerConfig.LingerMs` writes `linger.ms`. Record it as a behaviour change in release-notes.md and options.md.
- **Expected gain (verifier's corrected figure):**
  - **Lock and transaction time:** up to about 5 ms per window of maxInFlight records while the dispatcher holds the FOR NO KEY UPDATE locks. That is roughly 30 to 35 ms per batch at batch size 100 and p16 when the lane is latency-bound, and less when concurrent lanes keep requests in flight anyway.
  - **Throughput lead:** the Dekaf probe's "several times the msg/s" (2,493 msg/s at linger 5 ms against 12,837 to 15,843 at linger 0) comes from a shared VM and an older code state. It is a lead, not a decision.
- **Risk:**
  - Users see a different client default.
  - Record batches get smaller, so the broker gets more ProduceRequests and spends more request CPU at high rates.
  - A caller who set compression.type gets a lower compression ratio.
  - Idempotence (max.in.flight up to 5) should still coalesce records under load, but that is not measured.
  - Wire format, confirms (acks=all, one delivery report per record), cancellation and at-least-once delivery do not change.
- **Measurement:** the rows already exist.
  - Publishers lane: compare `Confluent.Kafka-confirmed-raw-p16` and `-batch-p16` against `-linger0-p16` and `-linger0-batch-p16`.
  - Broker lane: compare `PrinczDispatcher-kafka-p16(-batch)` against `PrinczDispatcher-kafka-linger0-p16(-batch)`. Read msg/s and `outbox.transaction_duration` p99; this lane includes the lock hold.
  - E17: run `--arm confluent --linger-ms 0` and `--linger-ms 5` for processor time per message.
  - **Decision rule:** flip the default when linger0 wins msg/s with ranges that do not overlap and broker CPU per message does not regress materially.

## 2. End-of-drain barrier: one hung publish stops new commits from being claimed

- **Files:**
  - Princz.Outbox/Outbox/BackgroundService/OutboxPipeline.cs:145-158 (Drain.RunAsync)
  - Princz.Outbox/Outbox/BackgroundService/OutboxBackgroundService.cs:37-45
  - docs/performance/options.md:41 (its wording overstates the current guarantee)
- **Kind:** latency of fresh messages, plus idle use of connections and locks. It saves no round trips and no CPU.
- **What is wrong today:**
  - Drain.RunAsync awaits every lane before it returns, and the worker waits on the notifier again only after the drain returns.
  - With ConcurrentBatches > 1, one batch stuck in publish until PublishBatchTimeout (30 s by default) holds the drain open.
  - The other lanes have already exited on partial batches. Rows committed in the meantime stay unclaimed: the level-triggered notifier keeps the signal, but nothing consumes it until the stuck lane finishes.
  - So the options.md:41 wording, "a slow message delays only its own lane", does not hold for commits that arrive after the other lanes went idle.
- **What to change (try the smaller design first):**
  - **In-drain parking (preferred):** inside the single drain, a lane that reads a partial batch waits on the notifier, or on a pipeline-level signal fed by it, and reads again while any sibling lane is still running. This keeps one Drain, one `_error`/PublisherUnavailable stop, a trivially bounded lane count and per-drain counting.
  - **Overlapping drains (only if parking falls short):** a pipeline-level active-lane count across drains, capped at ConcurrentBatches, and a pipeline-level stop flag checked by `MayRead`.
- **Expected gain (verifier's corrected figure):**
  - It applies only with ConcurrentBatches > 1 (opt-in; the default is 1), and only while one batch stalls in a way the other lanes do not feel.
  - The upper bound is the stall length, capped by PublishBatchTimeout or the phase deadline.
  - A broker-wide stall (a shared connection blocked, a memory alarm) slows every lane, and then nothing is gained.
  - The stuck batch's own rows stay delayed either way.
  - The link to E6's bimodal episodes is speculation and is left out of the gain.
- **Risk:**
  - **Bounds:** the ConcurrentBatches × BatchSize bound on locked rows and connections, and the Lanes store's ConcurrentBatches+1 idle lanes, must hold.
  - **Outage and error stops:** outage backoff and error delay must still stop every lane. Today they apply only after the whole drain returns.
  - **Shutdown:** it must await every lane still running, because batch payload ownership and disposal depend on it.
  - **Overlapping-drain variant only:** it allocates a new Drain and its arrays, which must stay inside the OutboxDispatcherAllocationTests bounds, and it changes what `_totalIterations` and the outage-recovery logging mean.
  - **Unchanged:** wire format, confirms and at-least-once delivery. Each batch keeps its own transaction and save.
- **Measurement:**
  - **Probe:** a Gates or Tuning arm with a stub publisher that delays 1 publish in 1,000 by 2 s. Use ConcurrentBatches 4 and open-loop arrivals at 50% of capacity. Compare `outbox.message_age_at_publish` p99 and p99.9 of the other messages, and idle-lane time, current design against the fix.
  - **Test:** in the OutboxDispatcherWindowTests style, assert that a row committed while one lane hangs is published before the hang ends.

## 3. Split COPY writer: write the state rows with one array INSERT in a batch instead of a second binary COPY

- **Files:**
  - Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs:316-323
  - Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/NpgsqlOutboxUnitOfWork.cs:117 and :132-155 (WriteCopyAsync)
  - Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/NpgsqlOutboxUnitOfWorkProvider.cs:42-45 (SelectMode)
- **Kind:** round trips on the producer path.
- **What is wrong today:** under Split, a Copy commit costs 5 round trips:
  - a COPY for the records (2 round trips: CopyInResponse, then CommandComplete);
  - a second COPY for `outbox_message_state (id)` (2 round trips);
  - a separate COMMIT (1 round trip), because SelectMode rejects CommitWithInsert for Copy.

  The same commit costs 3 round trips on SingleTable.
- **What to change:**
  - Keep the COPY for the records only.
  - Send the state rows as one positional NpgsqlBatch command, `INSERT INTO outbox.outbox_message_state (id) SELECT * FROM unnest($1::uuid[])`. That text is already the tail of Split InsertUnnestPositional; make it a new OutboxLayoutSql member.
  - Fill the uuid[] from a pooled buffer (for example the ids array of NpgsqlArrayWriteBuffer) so the warm write path stays allocation-free.
  - Delete the CopyTarget/CopyColumns.Id code that becomes dead for Split.
  - Optionally, allow CommitWithInsert for Split Copy so the COMMIT rides in the same batch. This is the owner's call:
    - it makes the option depend on the layout;
    - SelectMode, options.md:23 and OutboxWriterPerformanceContractTests.cs:833 (which expects the throw) would all change;
    - the ambiguity window documented for CommitWithInsert would then also cover the state rows.
- **Expected gain (verifier's corrected figure):**
  - One round trip fewer per Split Copy commit (5 to 4), or two fewer (5 to 3) if CommitWithInsert is also allowed.
  - Both Copy and Split are opt-in, and Copy is chosen for large units. In that region (for example 100 × 8 KB) one localhost round trip of about 0.1 ms is likely noise.
  - Expect a visible gain only with a remote database or with `--delay`.
- **Risk:** low for correctness. Records and state rows stay in the business transaction, in the same order. A failed state INSERT never runs a batched COMMIT, the same as the Array writer. The wire format and dispatch do not change.
- **Measurement:**
  - Add a producer-lane arm `PrinczCopy` on the Split schema, with a same-build control: a harness wrapper that keeps the two-COPY path.
  - Run 1, 10 and 100 messages per commit at 512 B and 8 KB.
  - Repeat in Outbox.Tuning or e12 with `--delay` 0.5 ms on PostgreSQL's replies.
  - Correctness is covered by `OUTBOX_TEST_LAYOUT=Split`.
  - Note: the existing E12 copy cells (benchmarks/Experiments/e12-split-layout/Arms.cs:137-140) have never been reported, so they price the current cost for free.

## 4. AMQP 1.0 publisher: count ordinary sends with interlocked operations instead of an AsyncReaderWriterLock read lock (port of N17)

- **Files:**
  - Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs:137 (`_isolation`), :234 (EnterReadLockAsync), :291 (Release), :481 (DisposeAsync)
  - Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs:96-106, :230-261 and :482-502 (the protocol to copy)
  - Princz.Outbox.Benchmark/Benchmarks/Micro/NewIdeaBenchmarks.cs:715 (N17_SendGate)
- **Kind:** CPU per message spent on a lock. It does not shorten lock hold time or broker I/O.
- **What is wrong today:** every publish takes and releases one publisher-wide DotNext 6.12.1 AsyncReaderWriterLock read lock. The lock exists only so that PublishAloneAsync and disposal can wait for sends in flight. N17 replaced the same shape in the 0.9.1 publisher (CountThenCheck, +69.9%, 5 of 5 rounds, verdict "apply") but was never applied to AMQP 1.0.
- **What to change:** copy the 0.9.1 protocol:
  - `_active` is counted with interlocked operations;
  - `_gated` is checked after counting in;
  - `_quiet` and the isolation TCS are set under `_gate`;
  - `_drained` is used for disposal;
  - the `while (!TryEnter(out isolation))` loop, and the `_disposed` recheck after entry, stay.

  Copy it rather than extracting a shared core helper. The helper would rewrite already-proven 0.9.1 code for no gain; extract later in a separate change if wanted.
- **Expected gain (verifier's corrected figure):**
  - One synchronizer acquire and one release per message become two interlocked operations, about tens of ns per message.
  - Contention is overstated: most in-flight publishes are parked waiting for the broker's outcome.
  - This path already allocates hundreds of bytes per message and waits one outcome round trip, so the end-to-end rows will likely show noise.
- **Risk:** medium, concentrated in the handshakes:
  - **Arrival order:** ordinary publishes that arrive while PublishAloneAsync waits must queue behind it, and several alone callers must still run one at a time.
  - **Outcomes:** a held-back publish must still return NotSent on cancellation, and Disposed when disposal refused it.
  - **Disposal:** it must still drain every send before it closes links.
  - **Unchanged:** wire format, confirms and at-least-once delivery. The existing AMQP 1.0 isolation, disposal and NotSent tests cover the behaviour.
- **Measurement:**
  - **Micro (decides it):** a new class `N25_Amqp10SendGate`, or a new arm in N17_SendGate.
    - Control: AsyncReaderWriterLock `EnterReadLockAsync` + `Release` (DotNext 6.12.1).
    - Arm: CountThenCheck.
    - Run single-threaded and with 4 to 8 contending threads (Parallel.For), and add the item to ITEMS in micro.py.
  - **End to end:** `RabbitMQ.AMQP.Client-confirmed-raw-p16` and `-p64` in the publishers lane, base against PR, reading processor time and msg/s.

## 5. NATS: parse the PubAck with a Utf8JsonReader struct deserializer instead of NatsJSJsonSerializer<PubAckResponse>

- **Files:**
  - Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsOutboxPublisher.cs:208-211 (SendAsync)
  - Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsOutboxPublisher.cs:259-283 (Classify)
  - Princz.Outbox.Test/TestCases/NatsOutboxPublisherTests.cs:494-498
- **Kind:** allocation and CPU per message.
- **What to change:**
  - Add an internal `readonly struct NatsPubAck` (has-value flag, HasStream, Seq, ErrCode, Code, Description) and an `INatsDeserialize<NatsPubAck>` singleton that reads the reply with Utf8JsonReader.
  - Classify then takes `NatsMsg<NatsPubAck>`.
  - The parser must match today's results exactly:
    - **stream blank check:** ValueSpan is the escaped form, so honour ValueIsEscaped (or use CopyString) to match `string.IsNullOrWhiteSpace`;
    - **empty payload:** stays NoAck;
    - **seq:** read with TryGetUInt64;
    - **unknown fields:** skip unknown and nested fields with TrySkip, because newer servers add fields;
    - **error description:** allocate the string only inside an `error` object.
  - A deserializer exception already surfaces as `reply.Error`, which Classify maps to Failed.
- **Expected gain (verifier's corrected figure):**
  - About 2 allocations fewer per successful PubAck (the PubAckResponse object and the stream-name string), roughly 80 to 90 B with a short stream name.
  - An estimated 100 to 300 ns less parse time.
  - An error reply also saves its ApiError object.
  - It lowers allocated bytes per operation in the NATS rows by a modest fraction. It should not move throughput or latency, being far below 1% of a PubAck round trip.
- **Risk:**
  - The risk is a different parse result, not a protocol change.
  - The library would own a small parser for a server protocol in place of the client's maintained model.
  - The existing Classify test builds `NatsMsg<PubAckResponse>` directly and must be rewritten to run old and new Classify over the same recorded JSON. Cover: success, duplicate, domain present, each mapped err_code (10054, 10158, 10077, 10047, 10028, 10023, 10008, 10076, 10039, a 503 code), missing stream, seq 0, escaped stream name, empty payload and malformed JSON.
- **Measurement:**
  - **Micro:** a new class `N26_NatsPubAckParse` with [MemoryDiagnoser].
    - Control: `NatsJSJsonSerializer<PubAckResponse>.Default.Deserialize` + Classify.
    - Arm: the struct deserializer + Classify.
    - Inputs: a single-segment ReadOnlySequence of `{"stream":"outbox","seq":123456}`, and an error sample.
  - **End to end:** allocated bytes per operation on `NATS.JetStream-confirmed-raw-p16` / `-batch-p16` and `PrinczDispatcher-nats-p16(-batch)`.

## 6. MassTransit publisher: start the stored-trace parent Activity only when MassTransit's ActivitySource has listeners

- **Files:**
  - Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxPublisher.cs:29-38
  - Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:115 (the existing HasListeners guard to mirror)
  - Princz.Outbox.Test/TestCases/MassTransitOutboxPublisherTests.cs
- **Kind:** allocation and CPU per traced message on the dispatch path.
- **What to change:**
  - Keep the MT-Activity-Id header on every traced row.
  - Create the sourceless parent Activity only when `probe.HasListeners()` is true, where the probe is a static `new ActivitySource("MassTransit")`. Verify the name against `DiagnosticHeaders.DefaultListenerName`.
  - **Possible refinement:** in upstream MassTransit, StartSendActivity reads the parent from the header when `Activity.Current` is null. If that holds, the activity is needed only when MassTransit has listeners and `Activity.Current` is not null. Verify this against MassTransit 8.5.12 before relying on it.
- **Expected gain (verifier's corrected figure):**
  - About 328 B less per traced row (the Activity plus its two `Activity.Current` AsyncLocal sets), and one Start/Stop fewer, roughly a few hundred ns.
  - It applies only on hosts with no listener on "MassTransit", or, with the refinement, also when `Activity.Current` is null.
  - It is small against MassTransit's own per-publish allocations and its ~3 ms publish.
  - Most traced hosts AddSource("MassTransit"), which removes the saving.
  - The claimed extra ExecutionContext cost on every await is not real beyond those two sets.
- **Risk:**
  - **Name probe:** it answers by source name. A listener whose ShouldListenTo matches on something other than the name could answer differently for the probe than for MassTransit's own source, and the send span would then parent on the batch trace instead of the stored one.
  - **Visible trace:** code and logs inside the MassTransit publish on a host with no listener would see the batch trace, or none, instead of the stored trace.
  - **Refinement:** it depends on a MassTransit internal that a later version could change.
  - **Unchanged:** wire format, confirms, cancellation and at-least-once delivery.
  - **Test gap:** the current tests always register a listener, so the no-listener branch needs its own test.
- **Measurement:**
  - **Micro:** a new class `N27_MassTransitTraceParent`. Call MassTransitOutboxPublisher.PublishAsync against a stub IPublishEndpoint that runs the pipe and completes synchronously, with traced rows.
    - Control: always creates the activity.
    - Arm: gates the activity on the probe.
    - Report allocated bytes and time per publish, with and without an ActivityListener on "MassTransit".
  - **Cross-check:** the GC.GetAllocatedBytesForCurrentThread probe the step-5 release note used.

## Refuted ideas (do not propose again)

- **Wake-coalescing delay before an idle drain's first read:** the notifier already folds commits that arrive during a transaction into the next claim, and a backlog fills batches by itself. A 1 to 5 ms delay adds Nagle-style latency for under 10 to 33% fewer round trips at low load, where CPU is cheap. The proposed guard is always true, and the Windows timer floor makes 1 to 5 ms behave like about 16 ms.
- **Stopping sibling lanes on a partial batch, or ramping lanes up:** it saves at most N-1 sub-millisecond empty claims per drain, since the fresh partial index already avoids retry-waiting rows. Under steady traffic it risks moving rows to the next drain or to PollInterval, and it changes the measured "lanes start after a full batch" rule.
- **Skipping the 5 s backlog query when nothing listens to its gauges:** idle housekeeping at 0.2 queries/s, read-only and without row locks. Hosts that scrape the meter gain nothing, and a late listener would briefly see a stale "stuck" gauge.
- **Inbox plain INSERT that catches 23505 instead of ON CONFLICT DO NOTHING:** this reverses the 2026-10-31 review decision M5. It saves microseconds, and on the kept E1 duplicate path it adds a server ERROR, a dead tuple and a thrown exception, during duplicate bursts.
- **Dropping IX_inbox_messages_processed for a primary-key keyset purge:** inbox ids are not guaranteed to be time-ordered (outside producers, the public BeginProcessingAsync, interop). Markers keyed above the cutoff would never be purged, and the inbox table would grow without bound.
- **Purging without the FOR UPDATE SKIP LOCKED pass:** it breaks the tested guarantee that the purge never waits on a locked row (OutboxLayoutTests). It saves about 2% of WAL in a background job.
- **EF provider unit of work without an eager transaction:** it is the CommitWithInsert ambiguity trade made mandatory, against the owner's opt-in decision. The provider is not the real EF producer path, and it would change the documented EnableRetryOnFailure behaviour.
- **Detaching outbox entities after a successful interceptor save:** it loses messages under EF's `SaveChanges(acceptAllChangesOnSuccess: false)` + retry pattern. The gain is small producer-side CPU.
- **Pooling AMQP 1.0 per-send message objects:** the owner already rejected a similar item (the pooled Task.WaitAsync waiter, about 3% of the lead). This path is bound by round trips, the pooling is as fragile as the reverted SaveAttempt pool, and the object could be reused while AMQPNetLite's outcome callback still holds it.
- **NATS JetStream atomic batch publish:** `PublishParallelism >= BatchSize` already gives about one round trip per batch. A duplicate id rejects the whole atomic batch (err 10201), which turns at-least-once resends into fallbacks that send one message at a time.
- **Saving by `ctid` instead of by id** (a Tid Scan in place of the primary key lookups): a probe showed at most about 0.03 ms per 100-row batch, below what a run can show, and a partitioned table would also need `tableoid`. See `ideas-review-2026-11-22-second-pass.md`.
- **Configurable zstd level (1 or negative levels):** it saves sub-microsecond CPU in an opt-in serializer by giving up the row and WAL size that are the reason to choose ZstdDictionary. A Zstd1-Dict sizes arm would at most support a documentation note.
