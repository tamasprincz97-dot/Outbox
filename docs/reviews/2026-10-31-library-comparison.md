# Outbox library comparison, 2026-10-31

## Decision

The executable comparison uses actual packages for all four requested libraries and a real PostgreSQL database. The compatibility writer and optional optimized profiles have different throughput/allocation tradeoffs. The optimization target therefore remains a target; a universal “faster and lower memory than all four” claim is not publication-ready. Final frozen-source runs are reported separately from the interim tuning results below.

The broker-inclusive workflow also uses real PostgreSQL operations and confirmed RabbitMQ delivery. The adapter boundary differs across frameworks, as described below, so it must not be presented as a native background-worker benchmark of all four frameworks.

## Packages and primary sources

| Implementation | Measured package | Upstream source provenance |
| --- | --- | --- |
| MassTransit | `MassTransit.EntityFrameworkCore` 8.5.7 | Package repository commit [`855cf1752c94ca9498e0c45ce8d09fdc9e957dd6`](https://github.com/MassTransit/MassTransit/tree/855cf1752c94ca9498e0c45ce8d09fdc9e957dd6); [bus outbox delivery implementation](https://github.com/MassTransit/MassTransit/blob/855cf1752c94ca9498e0c45ce8d09fdc9e957dd6/src/Persistence/MassTransit.EntityFrameworkCoreIntegration/EntityFrameworkCoreIntegration/BusOutboxDeliveryService.cs) |
| Wolverine | `WolverineFx.Postgresql` 6.59.1 | Package repository commit [`e9110b753f3383054442ab5e656e26395b80e667`](https://github.com/JasperFx/wolverine/tree/e9110b753f3383054442ab5e656e26395b80e667); [caller-transaction and standalone outgoing storage APIs](https://github.com/JasperFx/wolverine/blob/e9110b753f3383054442ab5e656e26395b80e667/src/Persistence/Wolverine.RDBMS/MessageDatabase.Outgoing.cs); [PostgreSQL batched UNNEST command implementation](https://github.com/JasperFx/wolverine/blob/e9110b753f3383054442ab5e656e26395b80e667/src/Persistence/Wolverine.Postgresql/PostgresqlMessageStore.BatchedInserts.cs) |
| SlimMessageBus | `SlimMessageBus.Host.Outbox.PostgreSql` 3.5.0 | Package repository commit [`f0f0ecfe4843ec981cb4fafd1f1a897e2fae290f`](https://github.com/zarusz/SlimMessageBus/tree/f0f0ecfe4843ec981cb4fafd1f1a897e2fae290f); [actual PostgreSQL repository](https://github.com/zarusz/SlimMessageBus/blob/f0f0ecfe4843ec981cb4fafd1f1a897e2fae290f/src/SlimMessageBus.Host.Outbox.PostgreSql/Repositories/PostgreSqlOutboxMessageRepository.cs); [claim/renew/outcome SQL](https://github.com/zarusz/SlimMessageBus/blob/f0f0ecfe4843ec981cb4fafd1f1a897e2fae290f/src/SlimMessageBus.Host.Outbox.PostgreSql/PostgreSqlOutboxTemplate.cs) |
| EricksonLopez.Outbox | `EricksonLopez.Outbox.Storage.PostgreSql` 3.0.0 | Package repository commit [`0eae461169987f69eb81dea4880641b63c73a1e3`](https://github.com/ericksonlopezf/dotnet-outbox/tree/0eae461169987f69eb81dea4880641b63c73a1e3); [repository insert/claim/outcome operations](https://github.com/ericksonlopezf/dotnet-outbox/blob/0eae461169987f69eb81dea4880641b63c73a1e3/src/EricksonLopez.Outbox.Storage.PostgreSql/PostgreSqlOutboxRepository.cs); [native DDL](https://github.com/ericksonlopezf/dotnet-outbox/blob/0eae461169987f69eb81dea4880641b63c73a1e3/src/EricksonLopez.Outbox.Storage.PostgreSql/Scripts/Outbox_DDL.sql) |

The package versions are pinned, not inferred from a current README. NuGet's live version index on 2026-10-31 also showed MassTransit 9.2.5 and Wolverine 6.60.0. MassTransit 8.5.7 matches this checkout's transport contract; Wolverine 6.59.1 was retained for repeatable comparisons. SlimMessageBus 3.5.0 and EricksonLopez.Outbox 3.0.0 were the latest stable versions observed. No measurements of the unselected versions are claimed.

## Measured work and correctness

`benchmarks/Outbox.Comparisons` is a separate .NET 10 executable with project-local package versions. No production solution or central package catalog was changed for these dependencies. PostgreSQL 17 runs in a dedicated Docker container with `fsync=on`, `synchronous_commit=on`, logged tables and one transaction per operation. Native schemas are isolated. The Princz schema is created by the real EF migration chain, including the pending-index fix.

The producer lane uses one or 100 input objects with exactly 512 or 8192 bytes of compact JSON. Input creation is outside timing; serialization, opening a pooled connection, beginning a transaction, native insert, commit and disposal are timed. Each sample runs 40 sequential transactions after 15 warmup transactions. Five samples rotate library order. Reports show median sample throughput and allocation rather than an unsupported confidence interval.

Princz uses its real unit of work. Erickson uses `InsertAsync` or `InsertBatchAsync` with `DbTransactionContext`. Slim uses its actual transaction service and repository `Create` per message. Wolverine uses `IMessageDatabase.StoreOutgoingAsync(DbTransaction, Envelope[])`; this caller-transaction API differs from its standalone `IMessageOutbox.StoreOutgoingAsync(IReadOnlyList<Envelope>, ownerId)` optimized batch API. We did not substitute the standalone API because it would change the caller-controlled transaction/rollback boundary. MassTransit uses scoped `IPublishEndpoint`, the actual EF bus outbox and `SaveChangesAsync`. Its serialized envelope and `OutboxState` are additional measured work.

Row count, no-commit/rollback and payload assertions run outside timed producer loops. The baseline checked a representative persisted payload; subsequent candidate runs inspect every stored payload. A Princz non-committed unit is still buffered and produces no inserted rows; competitor transaction rollback checks insert then roll back. These are different implementation paths to the same no-visible-outbox-row outcome and are not crash tests.

Allocation is the process-wide precise cumulative managed allocation difference divided by transactions. This handles async thread switches, but includes driver/runtime allocations and any process activity. It does not measure retained heap, native memory or database/broker memory. [Microsoft documents the process-wide scope and exclusion of native allocation](https://learn.microsoft.com/dotnet/api/system.gc.gettotalallocatedbytes?view=net-10.0).

## Useful contracts and what the sources establish

The narrow publisher/storage boundary, atomic claim-and-return, batched completion, lease renewal, dead-letter inspection/replay and operational metrics have concrete precedents in the inspected sources. Slim's repository exposes atomic lock/select, renewal, sent and failed batch updates. Erickson separates `IOutboxRepository`, broker publishing and dead-letter operations, with a PostgreSQL CTE claim and batched outcomes. Wolverine exposes persistence and transaction boundaries separately from transports. MassTransit coordinates durable bus-outbox state, ordered delivery and notification/polling. These are useful contracts to implement and test locally; their existence does not prove that copying a method name gives equivalent semantics.

Command pooling is not absent from the competition. In Npgsql 10.0.3, [`NpgsqlConnection.CreateCommand` and `CreateBatch` cache reusable objects returned on disposal](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlConnection.cs#L533). Slim's inspected repository uses `Connection.CreateCommand`, so it benefits from this driver behavior. The additional local pool aims to retain typed parameter objects and stable command shapes; it must be compared against existing driver reuse and must clear retained payload references. No blanket “competitors allocate every command” claim is supported.

## Initial V1 baseline

Raw evidence is in `benchmarks/Outbox.Comparisons/results/baseline-v1`: per-operation latencies, five samples for each cell, environment settings, correctness flags, source hashes and the executed assembly hash. The table below reports median sample observations. B/op is per transaction, not per message.

The [complete tables](2026-10-31-library-comparison-results.md#baseline-v1) include the single-message scenarios, p95 and sample ranges. For the two batch-100 cases:

| Library | 512 B input msg/s | 512 B allocated B/op | 8192 B input msg/s | 8192 B allocated B/op |
| --- | ---: | ---: | ---: | ---: |
| Princz V1 | 24,173 | 137,150 | 9,419 | 137,114 |
| MassTransit | 8,470 | 3,617,085 | 3,749 | 5,163,978 |
| Wolverine | 29,257 | 748,269 | 6,792 | 3,052,408 |
| SlimMessageBus | 2,280 | 578,975 | 1,609 | 1,346,994 |
| EricksonLopez | 21,897 | 93,516 | 5,578 | 861,642 |

Wolverine was faster in the 512 B batch-100 producer case, and Erickson allocated less than V1 there. The 8 KiB baseline had substantial shared-host variation: V1 sample throughput ranged from 5,164 to 10,230 msg/s. The medians are observations from these runs, not proof of an across-environment ranking.

## Producer optimization candidates

The interim `PrinczV2` candidate returned pooled typed batch commands and removed the explicit prepare call. Its paired five-sample run lowered allocation, but did not improve batch throughput. That implementation was superseded by the corrected prepared holder design described below. `PrinczArray` reuses typed parameter lists and a stable UNNEST command in the provider. It lowered batch allocation further, with an additional throughput cost on 8 KiB input. The compatibility writer remains the default.

The [paired V2](2026-10-31-library-comparison-results.md#pooled-v2), [UNNEST](2026-10-31-library-comparison-results.md#array-candidate) and [COPY](2026-10-31-library-comparison-results.md#copy-candidate) tables retain their V1 controls. In the COPY comparison's 8 KiB batch-100 case, V1 measured 10,397 msg/s and 137,314 B/op, UNNEST 7,471 msg/s and 15,974 B/op, and COPY 8,486 msg/s and 16,910 B/op. Reduced allocation did not imply increased throughput.

Those tuning runs predate the final prepared-V2 correction. The original pooled commands could retain driver-internal prepared-statement state across connectors; writer tests found the problem before that variant was accepted. The corrected V2 retains typed parameter holders, creates connector-owned execution commands, transfers the parameters for prepared execution, then returns cleared holders. The bounded retention cap is 256, which trades retained metadata for avoiding parameter churn in a 100-message batch. Final source-frozen measurements are distinguished from these earlier tuning inputs.

## Optional user CommandPool

The optional producer adapter uses the actual [`NpgsqlCommandPool` code from main commit `9979822ccca00f96dbf79918b2f375252cea71d7`](https://github.com/tamasprincz97-dot/CommandPool/tree/9979822ccca00f96dbf79918b2f375252cea71d7), built into local package `0.1.0-outbox.9979822`. The declared `0.1.0` version was not available from NuGet.org at inspection. The source-pinned ephemeral package is enabled by an explicit `CommandPoolFeed` build property, so ordinary consumers do not inherit it. Its [README describes the retained prepared connection per slot](https://github.com/tamasprincz97-dot/CommandPool/blob/9979822ccca00f96dbf79918b2f375252cea71d7/README.md).

The adapter uses one prepared command slot with retained typed lists and an explicit database transaction. It disables broken-connection retries for writes and clears reference values. It retains one open connection and prepared statement under a budget of one. Consequently allocation results must be considered together with the additional retained client and PostgreSQL resources; this is a selectable integration experiment, not evidence for a global open-connection pool.

The [paired producer results](2026-10-31-library-comparison-results.md#commandpool-candidate) measured 25,620 msg/s and 15,697 B/op for CommandPool on 512 B batches of 100, compared with V1 at 24,928/137,505 and UNNEST at 26,410/16,099. On 8 KiB batches, CommandPool measured 8,215/15,461, V1 12,457/137,309 and UNNEST 7,666/15,965. These inputs show a memory-allocation advantage over V1 and a throughput tradeoff at the larger payload.

The broker comparison additionally selects the actual optional `CommandPoolOutboxStore`, with the same compatibility producer and common publisher as the ordinary Princz store. This isolates the prepared dispatch-store integration from producer changes. It has its own bounded retention budget and retains prepared connections; allocation reductions must not be relabeled as absence of retained resources.

## Broker-inclusive adapter workflow

RabbitMQ runs in a dedicated container with durable default topology, persistent default messages and publisher confirmation enabled explicitly. The operation includes producer commit, native storage retrieval/claim, confirmed publish, native outbox acknowledgment and waiting for a real consumer. Every measured operation then checks exactly the expected application IDs, no duplicates, unchanged payload and no pending rows.

MassTransit runs its native EF bus-outbox delivery service. The other four use explicit adapters around real storage APIs and a common MassTransit RabbitMQ publisher. Wolverine uses the official serverless-outbox ownership mode; its public global-owner load does not perform a multiprocess lease claim. The manual dispatchers send sequentially; this workload does not establish the performance of the frameworks' own scheduling, parallel transport batching, native envelopes, resilience pipeline or multi-instance ownership. Native MassTransit completion is observed by PostgreSQL polling while the other adapters await their acknowledgment calls directly.

An initial smoke run delivered and checked all five implementations. It exposed a benchmark reset deadlock: truncating `OutboxMessage` before `OutboxState` conflicted with the native delivery service's state-first lock order. The harness resets state first; the failure was in benchmark cleanup, not evidence of a production delivery defect.

The [completed isolated-adapter broker tables](2026-10-31-library-comparison-results.md#broker-isolated) contain five samples of 20 operations for all four requested libraries plus the compatibility, COPY and CommandPool custom variants. These are shared-host interim measurements. All transactions passed the delivery identity/payload and pending-count checks. RabbitMQ's observed version was 4.4.0; immutable container image IDs are saved with the results.

The [final broker run](2026-10-31-library-comparison-results.md#broker-final) completed
all seven adapters from the frozen writer/storage build. At batch 100 with 512 B
inputs, compatibility / COPY / CommandPool-store measured 818 / 830 / 828 msg/s;
Erickson 824, Slim 626, Wolverine 844 and native MassTransit 672. At 8 KiB those
observations were 920 / 895 / 932, Erickson 824, Slim 634, Wolverine 902 and MassTransit
725. Small differences among the leading adapters are shared-host observations.
The common sequential publisher dominates this lane; it does not benchmark the
production dispatcher's default parallelism or native alternative-framework transports.

The earlier incomplete `broker-confirmed` run is explicitly marked `INVALIDATED.txt`: all native MassTransit services had been initialized up front, leaving an unrelated idle poller active during other adapters' measurements. It is excluded from the result tables. The corrected harness initializes, measures and disposes one broker adapter at a time. Final rankings require a run after production verification has finished and source is frozen.

## Retained-memory boundary

Allocated B/op cannot establish the user's retained-memory target. The separate `--retained` diagnostic selects exactly one producer in a fresh process, records a managed-heap snapshot before initialization, warms all four scenarios, and records the live adapter's warm heap after collection. These diagnostic collections are outside throughput/latency runs. The snapshots include runtime/JIT/provider/serializer caches and shared array pools; native memory and PostgreSQL/RabbitMQ resource attribution remain separate limitations. Any resulting tables are labeled independently from allocation measurements.

## Frozen-source final producer observations

The final run used the verified production implementation, the corrected prepared V2,
one Release build, five samples of 40 operations, and three fresh-process retained
observations per producer. PostgreSQL 17.11 had `fsync=on` and `synchronous_commit=on`.
The [raw final producer results](../../benchmarks/Outbox.Comparisons/results/producer-final/summary.json)
include all single-message and batch cases. For batches of 100:

| Writer / library | 512 B msg/s | 512 B allocated B/transaction | 8 KiB msg/s | 8 KiB allocated B/transaction |
| --- | ---: | ---: | ---: | ---: |
| Princz compatibility | 27,792 | 137,378 | 10,795 | 137,314 |
| Princz corrected prepared V2 | 27,346 | 45,163 | 11,047 | 45,276 |
| Princz UNNEST | 28,092 | 16,020 | 7,845 | 15,977 |
| Princz COPY | 28,217 | 17,064 | 8,969 | 16,923 |
| Actual CommandPool producer candidate | 29,255 | 15,521 | 7,409 | 15,461 |
| EricksonLopez | 25,803 | 93,539 | 7,168 | 861,497 |
| SlimMessageBus | 2,550 | 578,992 | 2,007 | 1,346,956 |
| Wolverine | 31,168 | 748,280 | 8,073 | 3,052,397 |
| MassTransit | 8,380 | 3,616,963 | 3,960 | 5,164,089 |

For 512 B messages in batches of 100, the CommandPool candidate reduced compatibility-writer allocation
by approximately 88.7%, with approximately 5.3% more median throughput. Wolverine
still led that throughput cell. For 8 KiB inputs the corrected prepared V2 combined
roughly comparable throughput with 67.0% less allocation than compatibility, while
UNNEST and CommandPool traded throughput for lower allocation. Sample ranges remain
visible; these percentages are descriptive, not statistical significance claims.

The three-process diagnostic median **total warm managed heap** was 4,986,784 B for
compatibility, 5,229,664 B for V2, 5,288,152 B for UNNEST, 5,107,048 B for COPY,
5,266,680 B for CommandPool, 1,072,496 B for Erickson, 799,960 B for Slim, 1,229,792 B
for Wolverine and 3,610,808 B for MassTransit. These warm totals include initialization:
Princz initializes its schema through EF migrations and retains shared/runtime caches;
the direct SQL implementations have different initialization costs. They are neither
incremental library sizes nor a retained production-memory ranking. They do establish
that this diagnostic **does not show lower retained heap for Princz**, despite its
allocation reductions. A runtime-only attribution would need externally initialized
schemas and comparable cache baselines, plus native/server accounting.

## Direct RabbitMQ and buffer experiments

> **2026-11-03:** the publisher now shares channels on RabbitMQ.Client 7.2.2. The description and direct-publisher figures below predate that change; see `2026-10-31-implementation.md`.

`RabbitMqOutboxPublisher` uses RabbitMQ.Client 7.2.0 with exclusive channels, persistent
messages, mandatory routing and built-in publisher confirmation tracking. It retains
the dispatch batch until publication finishes. This follows the client's channel
ownership and confirmation model: [official .NET API guide](https://www.rabbitmq.com/client-libraries/dotnet-api-guide)
and [publisher-confirm tutorial](https://www.rabbitmq.com/tutorials/tutorial-seven-dotnet).
It sends stored bytes directly; the default MassTransit publisher deserializes them
and publishes through MassTransit's normal serialization/envelope pipeline.

The separate `--publishers` lane times stored compact JSON through four concurrent
confirmed publishes and real consumer arrival. PostgreSQL and initial serialization
are excluded. Both routes use persistent messages and durable queues; the direct
route uses raw JSON and a simple RabbitMQ consumer, while the MassTransit route uses
its envelope and consumer pipeline. Exactly expected IDs, no duplicates and exact
payload equality are checked outside timing. One publisher/receiver pair is active
at a time. This measures the replacement tradeoff, not equivalent transport contracts
or a native-framework ranking. Results include receiver-side managed allocation.
The final publisher lane was rerun after the independent review's broker-closed
channel recovery fix and has its own source/assembly hashes. The producer and common
MassTransit broker lanes retain their frozen writer/storage build; neither uses the
direct RabbitMQ adapter, and their measured implementation did not change.

The refreshed five-sample publisher comparison, batches of 100, observed:

| Compact JSON input | MT envelope msg/s | Direct raw msg/s | MT allocated B/batch | Direct allocated B/batch |
| --- | ---: | ---: | ---: | ---: |
| 512 B | 2,811 | 7,408 | 2,750,219 | 354,790 |
| 8 KiB | 3,760 | 5,149 | 8,847,896 | 1,896,154 |
| 50 KiB | 2,545 | 3,113 | 43,283,954 | 10,514,146 |

For 512 B inputs that is approximately 2.64 times the median throughput and 87.1%
less process-wide managed allocation in this boundary. It includes receiver-side
deserialization/framework work, so it does not attribute the full difference to
publish-side command or buffer pooling. The larger cells also favor the direct route,
with visible host variation. The raw adapter retains caller ownership and recreates
broker-closed channels on later attempts; it does not provide MassTransit middleware,
topology conventions or envelope compatibility.

The [buffer experiment](../../benchmarks/Outbox.Buffers/README.md) uses 4,608 / 17,408 /
51,200 bytes around the user's signature-size range, adds the uncleared ArrayPool baseline used here, and saves
BenchmarkDotNet timing/error/allocation evidence. At 50 KiB, this local short run
observed 276 ns for uncleared ArrayPool, 265 ns for a reused managed array, and 271 ns
for a reused InlineArray field. A reused NativeMemory owner measured 164 ns in that
cell, while per-call native allocation/free measured 330 ns. It uses the platform
allocator, not mimalloc; those observations do not verify the user's separate PQC
NativeBuffer timings or justify changing asynchronous buffer ownership.

## Publication-readiness judgment

Local durable producer comparisons, actual adapter broker delivery, the measured allocation reductions and the stated throughput tradeoffs are reviewable and reproducible from the saved inputs and raw samples. Host/Docker scheduling variation is visible in sample ranges, especially during larger payload runs. The evidence does not establish retained-memory superiority, end-to-end superiority over all native framework dispatchers, crash recovery under all failure modes, or universal fastest/lowest-memory status. Those claims should not be published.
