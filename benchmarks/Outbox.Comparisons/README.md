# Actual-library PostgreSQL comparisons

This executable measures released implementations, rather than hand-written SQL versions of the competitors. It is deliberately isolated from the solution and central package management. The results are local observations and are not an across-machine or full-framework performance guarantee.

The producer lane executes serialization, a database transaction, each library's real storage operation, commit, and disposal. It uses batches of 1 and 100 messages with exactly 512 and 8192 bytes of compact application JSON. MassTransit additionally builds its real transport envelope, outbox state and scoped publishing pipeline. Wolverine uses its public caller-transaction storage API. These are useful producer boundaries with different native envelopes, not identical database schemas or identical functionality.

The broker lane, whose saved `results` directories predate this, now starts its clock after saving and adds actual PostgreSQL retrieval/claim, RabbitMQ publishing with publisher confirmations, native durable completion and delivery to a real consumer. MassTransit runs its native EF bus outbox delivery service. The other libraries use explicit single-dispatcher adapters around their real storage APIs and a shared MassTransit RabbitMQ publisher. This is a comparison of these particular adapters and durability boundaries; it does not rank the native SlimMessageBus, Wolverine or EricksonLopez background dispatchers. Wolverine uses its official `ServerlessWithOutbox` ownership mode for this lane, and `LoadOutgoingAsync` is not an atomic multiprocess claim.

## Run

Use a dedicated, disposable PostgreSQL database. The harness truncates its own outbox schemas (`outbox`, `erickson`, `slim`, `wolverine`, `masstransit`) between samples. Do not point it at an application database. SQL durability is enabled; the producer lane refuses `synchronous_commit=off` or `fsync=off`.

```powershell
docker run -d --name outbox-comparisons-20261031 -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare -p 127.0.0.1:55432:5432 postgres:17-alpine
docker run -d --name outbox-comparisons-rabbit-20261031 -e RABBITMQ_DEFAULT_USER=compare -e RABBITMQ_DEFAULT_PASS=compare -p 127.0.0.1:55672:5672 rabbitmq:4-alpine

dotnet run --project benchmarks/Outbox.Comparisons -c Release --artifacts-path "$env:TEMP/outbox-comparison-agent-artifacts" -p:RunAnalyzers=false -- --samples 5 --iterations 40 --output benchmarks/Outbox.Comparisons/results/producer

dotnet run --project benchmarks/Outbox.Comparisons -c Release --artifacts-path "$env:TEMP/outbox-comparison-agent-artifacts" -p:RunAnalyzers=false -- --broker --samples 5 --iterations 20 --output benchmarks/Outbox.Comparisons/results/broker
```

The default local connection is visible in the source. Override it with `OUTBOX_COMPARISON_CONNECTION`. `OUTBOX_COMPARISON_RABBITMQ` changes the broker address; the disposable broker uses the explicit benchmark-only `compare` user. `OUTBOX_COMPARISON_LIBRARIES` selects a comma-separated subset: `Princz`, `PrinczV2`, `PrinczArray`, `PrinczCopy`, `EricksonLopez`, `SlimMessageBus`, `Wolverine`, `MassTransit`. The broker lane selects the compatibility and COPY custom writers plus the four libraries; storage and dispatch implementations are real in both lanes. Each broker adapter is initialized, measured and disposed independently, so a different library's idle dispatcher does not poll during its measurements.

Every completed run writes raw per-operation latencies, sample throughput, p95 and process-wide managed allocated bytes per transaction. Producer runs also write a median summary and environment/correctness metadata. Row count, rollback/no-commit and all stored payload checks are outside timed producer samples. Broker delivery identity, duplicate and payload assertions are outside measured operation timing; receiving and waiting for durable completion are part of the measurement. No GC mode changes or forced collections are used in the measured loops.

## Optional user CommandPool candidate

The separate `CommandPool` producer adapter compiles only when `CommandPoolFeed` is explicitly supplied. It uses the actual user library from commit `9979822ccca00f96dbf79918b2f375252cea71d7`, packaged as `NpgsqlCommandPool.0.1.0-outbox.9979822` in an ephemeral local feed. This package is not published on NuGet.org. The normal project has no dependency on it.

```powershell
$env:OUTBOX_COMPARISON_LIBRARIES='Princz,PrinczArray,CommandPool'
dotnet run --project benchmarks/Outbox.Comparisons -c Release --artifacts-path "$env:TEMP/outbox-comparison-agent-artifacts" -p:RunAnalyzers=false -p:CommandPoolFeed=C:/path/to/pinned-main/packages -- --samples 5 --iterations 40 --output benchmarks/Outbox.Comparisons/results/commandpool
```

The slot contains one prepared UNNEST command, retained typed lists and one retained open connection, with a shared retention budget of one. The callback creates and commits or rolls back a real transaction. Broken-connection retries are disabled for writes. This retained connection and prepared statement are additional client/server resources and must be considered alongside allocation measurements. The comparison is an integration candidate using that actual pool, not a claim that the existing library automatically uses this outbox schema. The optional `PrinczCommandPool` broker adapter uses the actual separately packaged `CommandPoolOutboxStore` with the compatibility producer, allowing the dispatch-store choice to be isolated from producer serialization.

## Retained-memory diagnostic

Run exactly one selected producer per fresh process. Use a different output directory for each library and repetition:

```powershell
$env:OUTBOX_COMPARISON_LIBRARIES='Princz'
dotnet run --project benchmarks/Outbox.Comparisons -c Release --no-build --artifacts-path "$env:TEMP/outbox-comparison-agent-artifacts" -- --retained --iterations 40 --output benchmarks/Outbox.Comparisons/results/retained/Princz-1
```

This separate diagnostic takes full-collection managed-heap snapshots before initialization and after warming all four producer scenarios. Collections occur outside throughput/latency runs. The warm heap includes the live adapter and runtime, serializer, driver and global-pool caches. Process private memory and working set are recorded as host observations; they are not an exact attribution of native bytes to the library. Raw `retained-memory.json` files distinguish this diagnostic from allocated B/op.

## Important measurement limits

- Allocation uses `GC.GetTotalAllocatedBytes(true)` over sequential async operations, including runtime/driver allocations on all threads. It is not retained heap, native memory, process working set, or PostgreSQL/RabbitMQ memory.
- Medians are over independent samples; raw latency arrays and minimum/maximum sample throughput remain available. The host and Docker VM were shared and had measurable throughput variation.
- The schemas retain their native envelopes, indexes, state and PostgreSQL types. Erickson stores JSONB; the compact JSON byte length describes the application input, not identical persisted bytes. Its schema is the upstream 3.0.0 initial table/default partition, trigger and indexes, with an isolated schema name and non-concurrent initial index creation. Monthly partition management is outside this workload.
- `Princz` uses the compatibility writer, `PrinczV2` reuses typed parameter holders with connector-safe prepared execution commands, `PrinczArray` selects the provider's reusable typed UNNEST writer, and `PrinczCopy` writes through binary COPY inside the same explicit transaction. Optional optimizations remain distinguishable.
- Princz buffers inserts until commit, so disposing a non-committed unit verifies that pending work creates no rows. The other adapters execute an insert and dispose/roll back the transaction. Neither check is a crash-injection test.
- MassTransit 8.5.7 matches this repository. Wolverine 6.59.1 is pinned for repeatability. Newer stable versions observed on 2026-10-31 were MassTransit 9.2.5 and Wolverine 6.60.0; those versions are not measured here.

See [the comparison review](../../docs/reviews/2026-10-31-library-comparison.md) for source provenance, adopted contracts, results and the publication-readiness judgment.

## CI

`.github/workflows/benchmarks.yml` runs on pull requests that touch the library or this harness, on pushes to `main`, and weekly. `run-ci.sh` measures these lanes, each compared across libraries:

| Lane | Operation | Libraries |
| --- | --- | --- |
| `producer` | Saving messages in a transaction | Princz variants, Erickson, Slim, Wolverine, MassTransit |
| `read` | Reading pending rows from the database | Princz, Erickson, Slim, Wolverine, MassTransit replica |
| `complete` | Marking read rows done | Same as `read` |
| `process` | Per-message work between reading and publishing, no I/O | Princz, Erickson, Slim replica, Wolverine, MassTransit |
| `publishers` | Confirmed publishing of stored bytes | Princz's direct and MassTransit publishers |
| `endtoend` | Stored rows to read, publish, complete and consumer arrival | Princz's real dispatcher at parallelism 4 and 64, plus the adapters described above |
| `inbox-first`, `inbox-duplicate` | A first delivery and a rejected duplicate | Princz, Erickson, Wolverine, MassTransit; SlimMessageBus has no inbox |

These lanes do not measure identical work. Each lane's `environment.json` states its limits, such as claimed versus unclaimed reads, updates versus deletes, and which MassTransit and Slim rows replay internal steps through public types. Compare the two inbox consumer rows with each other, and the three direct storage rows with each other.

On a pull request the base commit is measured first on the same runner, and `compare_results.py` compares the two runs:

- **Invalid run:** a lane that did not finish fails the job.
- **Allocations:** a rise in this repository's allocations past the limits at the top of `compare_results.py` fails the job, if it reproduces when the commit is measured again. Each cell uses its lowest sample.
- **Throughput:** this is reported beside the base commit's value and never fails the job or warns. Four local runs of identical code moved it too far for any useful rule, so measure repeat runs on GitHub's runners before adding one.

Pushes to `main` and the weekly run report without comparing. The job summary and the `comparison-results-*` artifact hold the report and raw samples. The retained-memory and CommandPool lanes do not run in CI.

To run the same steps locally against the containers above:

```bash
bash benchmarks/Outbox.Comparisons/run-ci.sh artifacts/comparison-results
```

```bash
python3 benchmarks/Outbox.Comparisons/compare_results.py artifacts/comparison-results artifacts/comparison-results/report.md
```

## Frozen final run and publisher replacement

After production tests finish, run all lanes sequentially from one Release build:

```powershell
./scripts/Build-CommandPoolPackage.ps1
./benchmarks/Outbox.Comparisons/run-final-comparisons.ps1 -CommandPoolFeed "$PWD/artifacts/local-packages"
```

The runner saves source/assembly hashes, five producer samples of 40 operations,
three fresh-process retained-memory observations per producer, five broker samples
of 20 operations, and a separate publisher-only replacement comparison. The producer
and optional adapter dependencies resolve Npgsql 10.0.3 through their package graph;
the default library/test graph pins 10.0.0. No other tests or benchmarks should run
concurrently. It uses only the dedicated databases and broker above.

Run just the publisher comparison with `--publishers --samples 5 --iterations 20`.
It measures already stored compact JSON through confirmed publication and consumer
arrival, with concurrency four, 512/8192/51200-byte input and batches 1/100. The direct
RabbitMQ route uses a raw JSON receiver; the MassTransit route uses its normal
envelope and consumer pipeline. PostgreSQL and initial serialization are excluded.
Managed allocation includes producer and consumer. This is a transport-contract
replacement measurement, not an identical-wire benchmark. Override the direct URI
with `OUTBOX_COMPARISON_AMQP` (an `amqp://` URI); the MT route uses the RabbitMQ setting
above. The runner's `publishers-final` results retain all five samples and validation.

The saved publisher results were refreshed after the independent review's closed
channel recovery fix, without rerunning unchanged writer/store lanes:

```powershell
./benchmarks/Outbox.Comparisons/run-publisher-comparison.ps1 -CommandPoolFeed "$PWD/artifacts/local-packages"
```

That runner records its own source and assembly hashes under `publishers-final`.
Producer/broker manifests identify the earlier verified writer/storage build. The
later production change affects only direct publisher recovery; those two lanes use
the normal MassTransit publisher and unchanged writer/store source.
