# Outbox tuning harness

Requires .NET 10, PostgreSQL 17 and RabbitMQ 4. Use disposable services: this harness truncates `outbox.outbox_messages`.

```bash
docker run -d --name outbox-tuning-pg -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare -p 127.0.0.1:55432:5432 postgres:17-alpine
docker run -d --name outbox-tuning-rabbit -e RABBITMQ_DEFAULT_USER=compare -e RABBITMQ_DEFAULT_PASS=compare -p 127.0.0.1:55672:5672 rabbitmq:4-alpine
dotnet run --project benchmarks/Outbox.Tuning -c Release -- --samples 3 --iterations 20 --output artifacts/tuning
```

Override the disposable endpoints with `OUTBOX_COMPARISON_CONNECTION` and `OUTBOX_COMPARISON_AMQP`. The harness applies the actual library EF migrations in a fresh disposable database and records its columns, constraints, indexes and migration IDs. It rejects a legacy hand-created outbox table without migration history. Initial producer commits require both `synchronous_commit=on` and `fsync=on`.

Options:
- `--stage writers|dispatch|database-dispatch|row-lock|codecs|finalists|chain|all` (default all; `database-dispatch`, `finalists` and `chain` run only when named).
- `--filter substring`, or `--only exact-name,another-name`.
- `--payloads 512,8192`: text length, not exact serialized wire size.
- `--queue-type classic|quorum`: durable queues with persistent messages and confirms. Quorum runs on this one-node broker do not model replica-network costs.
- `--random`: seeded high-entropy base64 text instead of an extremely repetitive string.
- `--samples N --iterations N`: measured operations per configuration/sample; each configuration also has ten warmups.
- `--profile`: sample active PostgreSQL wait events every 15 ms, record stored/wire footprint, and run the actual claim SQL through EXPLAIN ANALYZE/BUFFERS/WAL inside a rolled-back transaction after the timed workload. This is an instrumented run; do not use its rates as performance evidence.

For CommandPool, build the pinned package first, then build/run with `-p:CommandPoolFeed=/absolute/path/to/artifacts/local-packages`. To compare versions, also pass `-p:CommandPoolVersion=0.1.0-outbox.9979822` or `0.1.0-outbox.56d4cfd`. Both versions use the same explicit Npgsql 10.0.3 runtime in this harness. Use separate `--artifacts-path` build directories to avoid overwriting the other binary.

Example finalist run:

```bash
dotnet run --project benchmarks/Outbox.Tuning -c Release -- --stage finalists --samples 5 --iterations 40 --output artifacts/finalists
dotnet run --project benchmarks/Outbox.Tuning -c Release -- --stage finalists --only group-p32,group-memory-overlap,group-lz4,group-memory-lz4 --random --samples 5 --iterations 40 --payloads 8192 --output artifacts/high-entropy
```

Raw `samples.json` includes operation latencies, p50/p95/p99, allocation on all managed threads, client process CPU, WAL bytes, and average claim/publish/complete stage durations. The live consumer decodes the selected format and validates payload length and identity; database completed-row counts are checked too. Producer save and dispatch times are separate. `environment.json` records configuration and methodological limits.

Compare latency only with matching Batch and WorkBatches. The grouped controls process four producer transactions, allowing a fair one-versus-four-overlapping-batch comparison. Per-message throughput can be compared across batch sizes, but transaction latency is not individual-message queue latency. GC/receiver/harness allocations are included consistently. Small sample p99 estimates are weak.

Run builds/tests before measurement, never alongside it. Pin server images/digests, save source/binary/dependency hashes with the results, and avoid claiming that one local machine predicts production or sustained-load performance. Publisher confirms remain enabled for every case. The extremely repetitive payload intentionally provides an upper bound for compression; always check high-entropy payloads before recommending a codec.

All generated output belongs in git-ignored `artifacts/`, not source control.

`--stage chain` prices the save that also claims the next batch (`IOutboxReadBatch.SaveAndReadNextAsync`). Each operation commits eight producer transactions of one batch each and drains them through `OutboxPipeline.DrainAsync`, with one lane (`-cb1`) and four (`-cb4`). `drain-chained-*` turns on `OutboxOptions.ClaimWithSave`; `drain-unchained-*` is the default, which reads before every batch and so pays the extra round trip. The saving is one database round trip per batch after a lane's first, so it only shows where a round trip costs something: run it against a database that is not on the same host, or note the round-trip time (`--read-split` reports it) beside the result.

`--read-split` is not a benchmark stage. It reads the waiting messages 2,000 times (`--iterations`) through the pooled store and writes `read-split.md` and `read-split.json`: the read's median next to an empty round trip, the claim as the server times it, a pool rent, the rollback of an unsaved batch, and a read that finds nothing (every row locked elsewhere; the pooled store returns before its rollback). It runs three data sources: a plain one, `UseOutboxDispatchSettings`, and `UseOutboxDispatchSettings` with a 64 KiB `Read Buffer Size` whose store reads with `CommandBehavior.Default` (the store's internal `ReadBehavior`) instead of streaming each payload. `--read-payload` (default 512) and `--read-batch` (default 1) set the waiting rows; the contents are random, so 8192 is stored out of line, and `--read-payload 8192 --read-batch 100` is the 8 KB read cell. It needs only PostgreSQL. Run it on a quiet host.

`--stage database-dispatch` compares the actual current store, paired benchmark explicit/native-auto preparation stores, and the optional actual CommandPool adapter. Build with `CommandPoolFeed` to include the fourth case. Every case uses the same actual array producer, JSON codec, confirmed RabbitMQ publisher, and either batch 1 or 100. Producer and dispatcher each have a maximum pool size of 16, plus a common one-connection observer (33 total configured connections); these limits do not imply equal actual session counts. Results include a point-in-time producer/dispatch server session count and CommandPool's retained prepared-connection count, not peak connections. The observer is excluded from that session count.

The current production store already calls `PrepareAsync`. The paired native-auto control therefore omits that call and uses Npgsql `MaxAutoPrepare=16; AutoPrepareMinUsages=1`, while its explicit control uses the same benchmark code with manual preparation. Both reuse actual core SQL, command caching, batch ownership and payload reading through the existing `Outbox.Tuning` friend assembly. Retry/renewal/administration delegate to the regular store. The helper source is shared with `Outbox.DispatchComparison`; it is benchmark-only. Compare the paired explicit control with the actual store before attributing a difference to preparation.

```bash
dotnet run --project benchmarks/Outbox.Tuning -c Release -p:CommandPoolFeed=/absolute/local/feed -- --stage database-dispatch --samples 3 --iterations 20 --output artifacts/database-dispatch
```

These complete-operation allocation and latency measurements include producer, driver, publisher, receiver and verification work. Use the separate producer/dispatch harnesses to attribute stage costs; short-run P99 is only an observed sample statistic.

The transaction-held row-lock experiment is benchmark-only. `--stage row-lock` pairs `claim-p4-b1`, `row-lock-p4-b1`, and corresponding p32/b100 cases, with matching `-group4` controls for four producer transactions. It retains the exact connection and `FOR UPDATE SKIP LOCKED` transaction during publication, buffers owned outcome copies, and sends all outcomes plus `COMMIT` in one batch after dispatch succeeds. Acknowledgements are provisional until that commit succeeds; disposal rolls back. Live leases, future retries and dead letters remain excluded. No production registration or public store API changes are involved.

```bash
dotnet run --project benchmarks/Outbox.Tuning -c Release -- --row-lock-check --output artifacts/row-lock-checks
dotnet run --project benchmarks/Outbox.Tuning -c Release -- --stage row-lock --only claim-p4-b1,row-lock-p4-b1,claim-p32-b100,row-lock-p32-b100 --samples 5 --iterations 40 --output artifacts/row-lock
```

`--row-lock-check` runs database-backed checks for competing workers and eligibility, rollback after confirmed publication, mixed success/dead-letter outcomes, deferred commit failure, an already-aborted transaction, blocked-query cancellation, forced owning-session termination with replacement recovery, and an empty batch. Its deterministic publisher tests SQL ownership; benchmark cases still use the real confirmed RabbitMQ publisher. These checks do not establish network-partition, uncertain-COMMIT, failover or power-loss behavior.

The prototype rejects publish-after-commit, single-dispatcher mode, asynchronous commit, custom stores and overlapping batches. Each store serves exactly one batch. It still uses the general dispatcher's token/renewal scaffolding and allocates unpooled commands and ownership sets, so its allocation numbers are a conservative prototype measurement. Row locks emit WAL, pin a connection/transaction during broker stalls, and can delay vacuum or hit idle-transaction timeouts. Recovery waits for PostgreSQL to release the session and for another poll; it is not guaranteed immediate. `outbox.complete_duration` measures outcome buffering for this case; `outbox.row_lock_finalize_duration` includes the actual outcome SQL and commit. Compare total dispatch time and WAL as well as stage times.

`bash benchmarks/Outbox.Tuning/run-validation.sh artifacts/validation` builds once and runs the finalists, settings sweep and high-entropy controls sequentially. Set `CommandPoolFeed` (and optionally `CommandPoolVersion`) to include a locally built pool. Run old/new pool comparisons with the same Npgsql driver and separate build directories. `python3 benchmarks/Outbox.Tuning/summarize.py artifacts/validation/finalists` generates a compact table from completed durable runs and rejects invalidated results. Table percentiles are medians of each sample's percentile, not pooled percentiles or confidence intervals.

## Fresh-process COPY and CommandPool comparison

The separate [producer](../Outbox.ProducerComparison/README.md) and [dispatch](../Outbox.DispatchComparison/README.md) harnesses isolate database work. Build them and this harness before measurement; the dispatch and confirmed-delivery four-way runs require the existing local `CommandPoolFeed`. Their executables share the name `Outbox.Tuning.dll` for existing friend access and must stay in separate project output directories.

```bash
python3 benchmarks/Outbox.Tuning/run-database-comparison.py \
  --lane producer --phase initial \
  --binary benchmarks/Outbox.ProducerComparison/bin/Release/net10.0/Outbox.Tuning.dll \
  --samples 3 --iterations 60 --warmups 10 --output artifacts/producer-initial

python3 benchmarks/Outbox.Tuning/run-database-comparison.py \
  --lane dispatch --phase initial --binary /absolute/dispatch/Outbox.Tuning.dll \
  --samples 3 --iterations 100 --warmups 20 --output artifacts/dispatch-initial

python3 benchmarks/Outbox.Tuning/run-confirmed-database-comparison.py \
  --binary /absolute/confirmed/Outbox.Tuning.dll --samples 3 --iterations 40 \
  --output artifacts/confirmed-initial
```

Set the disposable connection variables documented by each harness. The runner refuses to overwrite existing runs, shuffles cells within each repetition, starts each cell in a fresh process, captures executable/dependency hashes and saves raw samples plus process-median/range summaries.

Component phases are `initial`, dispatch-only `empty`/`concurrent`, producer-only `batch-extend`, and `large`. Use `--only-batches`, `--only-chars`, and `--only-variants` to select targeted cells; `--random` selects seeded base64 payloads. Every strategy within one matched cell must use identical warmup/iteration counts. `--pool-retention-control` interleaves unset/default and 256-per-partition child-process runtime settings; it does not persist an environment change. The confirmed runner's `--overlap-pool-control` similarly uses the existing `group-p32-overlap` case (400 messages/group, compatibility producer). Set `Maximum Pool Size=16` in `OUTBOX_COMPARISON_CONNECTION` for that control, giving 16 producer + 16 dispatch + 1 observer connections maximum. Its sample latency is a whole 400-message group, not an individual message.

The [dated report](../../docs/performance/copy-commandpool-comparison-2026-11-04.md) and its curated aggregate CSV are tracked for review. Raw operation records, logs, binaries and private packages remain in ignored artifacts. Shared-host variation and short quantile samples prevent a blanket throughput or production-tail claim.
