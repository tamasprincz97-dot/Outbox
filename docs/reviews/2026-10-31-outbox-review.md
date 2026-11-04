# Princz.Outbox review — 2026-10-31

> Historical review of the base commit below. The five critical findings have since
> been repaired in the working tree; see the [implementation record](2026-10-31-implementation.md)
> and [measured comparison](2026-10-31-library-comparison.md) for the resulting behavior.

**Decision:** Keep the library as a useful PostgreSQL outbox prototype, but fix the delivery and ownership defects before promoting its reliability or performance guarantees. For the existing MassTransit application, use MassTransit's own transactional outbox as the first comparison baseline. For a performance-focused alternative, evaluate Wolverine and EricksonLopez.Outbox against the same durable workload. No examined source established a zero-allocation, end-to-end PostgreSQL-to-broker outbox.

**Scope and evidence:** Reviewed commit `b910f6a764ed15735e34548843e6abf99a020807`, targeting `net10.0`. Scanned 60 handwritten library C# files / 3,375 lines, excluding migrations and generated `obj`/`bin` files from pattern counts. Separately inspected migrations, SQL deployment script, tests, benchmark sources/results, and sample application. The default runtime registrations use the EF Core repositories; the direct Npgsql repositories and V2 writer are not selected by those registrations. Library implementation files were not changed.

Used the explicitly requested analyzing-dotnet-performance, kokosa-dotnet-memory, microsoft-docs, and firecrawl-search skills, plus the GitHub connector. Applied the memory skill's measurement-first and explicit-buffer-ownership guidance. Book summaries stop at .NET 8; current runtime-specific claims below use current official documentation or local .NET 10 probes.

**Scan execution checklist — completed before classification.** Counts below are matching code lines, not confirmed defects or runtime allocation counts. Standalone comment lines are excluded; target-typed `new()` is not counted by the explicit List/Dictionary recipe. Recipes were implemented with equivalent regular expressions over the selected files.

| Recipe | Hit lines |
|---|---:|
| `IndexOf` with a string literal | 0 |
| `Substring` | 1 |
| `StartsWith`, `EndsWith`, `Contains` | 3 |
| Parameterless `ToLower` / `ToUpper` | 0 |
| `Replace` | 0 |
| `params` declaration | 0 |
| `Select`, `Where`, `OrderBy`, `GroupBy` | 15 |
| `All` / `Any` | 0 |
| Explicit `new Dictionary<...>` / `new List<...>` | 7 |
| `static readonly Dictionary<...>` | 0 |
| Unsealed public/internal nonabstract instance class declaration | 10 |
| Sealed class declaration, all visibilities | 23 |
| `IEquatable` implementation | 0 |
| Synchronous Task `.Result` | 0 |
| `.Wait()` / `.GetAwaiter().GetResult()` | 0 |
| `async void` | 0 |
| `Thread.Sleep` | 0 |
| `Task.Run` | 0 |
| `.AsTask()` | 2 |
| `ValueTask` | 26 |
| `ConfigureAwait(false)` | 11 |
| `await` | 67 |
| `stackalloc` | 0 |
| `.Rent()` | 3 |
| `.Return()` | 4 |
| `string.Format` | 0 |
| Compound `+=` | 1 |
| Explicit `new byte[...]` | 1 |
| `new HttpClient()` | 0 |
| `JsonSerializer` calls | 4 |
| `new Utf8JsonWriter` | 1 |
| `SerializeToUtf8Bytes` | 2 |
| Source-generated `[LoggerMessage]` | 13 |
| Extension `logger.Log...` calls | 4 |
| Regex signal | 0 |
| Explicit `GC.Collect` | 0 |
| Finalizer declaration | 0 |
| Synchronous `.Prepare()` | 7 |
| Synchronous `.Open()` | 1 |
| `IBufferWriter` | 3 |
| `Span` / `Memory` family | 19 |

**Inverse and compound checks:** 23 of 33 nonabstract instance classes are sealed; additionally there are 14 static classes and one intentional abstract consumer. `OutboxDbContext` is intentionally extensible. The three `Contains` hits are collection/SQL operations, so none is a missing string comparison. All 15 selected LINQ hits construct EF queries; they are not 15 in-memory enumeration defects. The sole `+=` adds integers. No branched Replace chains, string-concatenation loops, or literal `string.Format` opportunities were found. The one Substring truncates a failure string; replacing it with range syntax still allocates a string. Cross-file comparison found useful typed Npgsql parameters and static logging delegates alongside a default EF repository that still boxes command parameters and materializes payloads.

Reference coverage: reduced; unavailable: `references/critical-patterns.md`, `references/async-patterns.md`, `references/memory-and-strings.md`, `references/collections-and-linq.md`, `references/io-and-serialization.md`, `references/structural-patterns.md`; used inline recipes for missing references. The installed skill has no `references` directory. Regex-specific references were not selected because no regex signal was found. Supplemental checks covered blocking waits, async lifetime, pooled ownership, per-message allocations, and cross-method dispatch costs.

**Critical findings**

**C1. The inbox can permanently suppress work that never ran — one consumer pipeline.**

**Impact:** The dedup record commits before the handler; a process crash in that gap leaves a record that causes redelivery to return successfully without executing the handler. A concurrent duplicate can also be acknowledged while the original attempt is still unfinished.
**Files:** [InboxConsumer.cs:74](../../Princz.Outbox/Inbox/InboxConsumer.cs#L74), [IInboxRepository.cs:5](../../Princz.Outbox/Inbox/Repository/IInboxRepository.cs#L5), [EFCoreInboxRepository.cs:14](../../Princz.Outbox/Inbox/Repository/EFCore/EFCoreInboxRepository.cs#L14).
**Fix:** For database effects, insert the dedup marker, run the handler, save business changes and outgoing messages, and commit in the same transaction; for independently committed/external effects, use recoverable processing states/leases and stable idempotency keys.
**Caveat:** Deleting the record in an exception handler only covers caught failures, not abrupt process termination. An unfinished duplicate must not be treated as completed work. The boundary probe confirmed the committed marker survives repository disposal and suppresses the next claim; it did not kill a real consumer process.

**C2. A second asynchronous save inserts the same pending event again — one interceptor.**

**Impact:** `SavedChangesAsync` assigns `_pending.Value = null` in a child async execution context, while the caller retains the original nonempty List reference; a second save reserializes and inserts it under a new row ID.
**Files:** [OutboxSaveChangesInterceptor.cs:19](../../Princz.Outbox/EFCore/OutboxSaveChangesInterceptor.cs#L19), [OutboxSaveChangesInterceptor.cs:99](../../Princz.Outbox/EFCore/OutboxSaveChangesInterceptor.cs#L99), [OutboxSaveChangesInterceptor.cs:140](../../Princz.Outbox/EFCore/OutboxSaveChangesInterceptor.cs#L140).
**Fix:** Bind pending events and their lifecycle to the actual DbContext/unit of work, moving a specific snapshot into tracked entities once and handling failure/cancellation explicitly.
**Caveat:** Mutating a shared list to clear it can remove this immediate symptom, but static AsyncLocal mutable state still allows multiple contexts or child tasks to share pending work. A fresh-container probe produced one row after the first save and two after the second save with no new event.

**C3. An early wakeup can terminate the dispatcher — one wait loop.**

**Impact:** When the channel wins `WhenAny`, the timer wait remains pending; another `WaitForNextTickAsync` throws, and the outer handler logs the error and exits the service.
**Files:** [OutboxBackgroundService.cs:113](../../Princz.Outbox/Outbox/BackgroundService/OutboxBackgroundService.cs#L113), [OutboxBackgroundService.cs:85](../../Princz.Outbox/Outbox/BackgroundService/OutboxBackgroundService.cs#L85).
**Fix:** Use one durable timer-wait operation, or have a timer producer write to the same coalescing channel so the processing loop has one awaited source; if retaining a race, cancel and observe the losing operation before creating another wait.
**Caveat:** This occurs when the next iteration starts before the previous timer wait completes. The probe reproduced `InvalidOperationException`. Microsoft documents that only one timer wait may be in flight: [PeriodicTimer contract](https://learn.microsoft.com/dotnet/api/system.threading.periodictimer?view=net-10.0).

**C4. The payload covering index can reject valid messages — one index definition repeated in deployment assets.**

**Impact:** Including arbitrary `bytea` content duplicates payload bytes in the index, increases write/storage costs, and can make the original business/outbox transaction fail on index tuple size.
**Files:** [OutboxMessageEntity.cs:96](../../Princz.Outbox/Outbox/Database/OutboxMessageEntity.cs#L96), [lease migration:61](../../Princz.Outbox/Migrations/20260603000000_AddLeaseColumnsAndInboxTable.cs#L61), [outbox.sql:48](../../Princz.Outbox/outbox.sql#L48).
**Fix:** Remove `Content` from the covering index via a migration; start with a narrow partial index on `(occurred_on_utc, id)` for pending/nonpermanent rows and validate the actual lease query plan.
**Caveat:** The observed failure was SQLSTATE `54000`, `index row requires 8232 bytes, maximum size is 8191`, for an 8,192-byte random payload. This is an observed failure, not a universal safe-size threshold. PostgreSQL explicitly warns that wide INCLUDE columns can cause insertion failures: [CREATE INDEX](https://www.postgresql.org/docs/18/sql-createindex.html).

**C5. A public legacy helper can query the wrong database — one global connection pool.**

**Impact:** `RentOrCreateSlot(dataSource)` takes the first slot from a static queue without checking which data source created its connection, so a call for database B can execute against database A.
**Files:** [OutboxDbMethods.cs:26](../../Princz.Outbox/Outbox/Database/OutboxDbMethods.cs#L26), [OutboxDbMethods.cs:147](../../Princz.Outbox/Outbox/Database/OutboxDbMethods.cs#L147).
**Fix:** Retire this helper or scope the pool to the owning NpgsqlDataSource with deterministic disposal; prefer the driver's connection pooling rather than a process-global queue of permanently open connections.
**Caveat:** This helper is public but is not used by the default lease dispatcher. Two disposable PostgreSQL containers reproduced the problem: database B contained zero rows, but a query supplied with B's data source returned A's two rows after the pool had been warmed against A. The legacy queries also omit lease/retry/permanent-failure eligibility predicates.

**Moderate findings**

**M1. Timer pacing limits backlog drainage — one worker, zero production signal callers.**

**Impact:** One batch runs per trigger; defaults of 100 rows every five seconds imply about 20 messages/second per worker when cycles finish within that interval, regardless of available broker capacity.
**Files:** [OutboxBackgroundService.cs:54](../../Princz.Outbox/Outbox/BackgroundService/OutboxBackgroundService.cs#L54), [OutboxOptions.cs:7](../../Princz.Outbox/Outbox/Options/OutboxOptions.cs#L7), [ServiceCollectionExtensions.cs:21](../../Princz.Outbox/Outbox/BackgroundService/ServiceCollectionExtensions.cs#L21).
**Fix:** Continue acquiring work while eligible batches remain, yielding fairly as needed; wait/back off only when idle, and expose a shared notifier signaled after a successful transaction commit.
**Caveat:** The 20/s figure is code-derived, not measured throughput. `SignalNewMessages` has no callers in the library, the hosted implementation is internal, and no public notifier is registered. Batch results should expose leased/attempted counts as well as success counts so a failed batch does not look like an empty queue.

**M2. Lease duration is not enforced during publishing — one dispatch contract, two repository implementations.**

**Impact:** A slow or hung batch can outlive its five-minute lease and be published concurrently by another worker; outcome updates only compare the process identity and discard affected-row counts.
**Files:** [OutboxProcessor.cs:31](../../Princz.Outbox/Outbox/BackgroundService/OutboxProcessor.cs#L31), [IOutboxRepository.cs:12](../../Princz.Outbox/Outbox/Repository/IOutboxRepository.cs#L12), [EFCoreOutboxRepository.cs:29](../../Princz.Outbox/Outbox/Repository/EFCore/EFCoreOutboxRepository.cs#L29), [NpgsqlOutboxRepository.cs:84](../../Princz.Outbox/Outbox/Repository/Npgsql/NpgsqlOutboxRepository.cs#L84).
**Fix:** Add a publish timeout and bounded batch duration or lease renewal; use a per-acquisition claim token for outcome writes, compute lease times from a consistent database clock, and return/update actual row counts.
**Caveat:** At-least-once delivery still permits duplicates after successful broker publication but failed acknowledgement. Fencing prevents stale database acknowledgements, not a broker side effect already in progress. Keep independent per-message or batched outcome handling so one retry-update error cannot strand all later outcomes, and distinguish shutdown cancellation from a poison message.

**M3. The optional pooling path has incomplete reuse and unsafe ownership — one command pool and copyable owners.**

**Impact:** V2 rents a command per message but never returns it; copyable pooled structs and unguarded repeated disposal can return an array more than once, while retained command parameters can keep payload arrays alive if recycling is added carelessly.
**Files:** [NpgsqlOutboxUnitOfWorkV2.cs:86](../../Princz.Outbox/Outbox/UnitOfWork/Npgsql/NpgsqlOutboxUnitOfWorkV2.cs#L86), [NpgsqlBatchCommandPoolingPolicy.cs:29](../../Princz.Outbox/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlBatchCommandPoolingPolicy.cs#L29), [PooledArray.cs:6](../../Princz.Outbox/Utils/PooledArray.cs#L6), [PooledOutboxMessageStructDto.cs:50](../../Princz.Outbox/Outbox/OutboxMessage/PooledOutboxMessageStructDto.cs#L50).
**Fix:** Establish one owner per rented buffer, make disposal idempotent where possible, and recycle commands in a finally block only after confirming Npgsql batch ownership/reset behavior; clear memory-valued parameters before reuse.
**Caveat:** The normal Npgsql provider returns V1, not V2. Do not wire V2 into production merely because its name/comments suggest pooling. Validate pool misses, concurrency, exceptions, cancellation, and retained heap size before retaining the optimization.

**M4. Reduce database round trips and payload materialization before loop micro-optimizations — one dispatch cycle.**

**Impact:** Successful dispatch needs separate claim, payload-read, and acknowledgement operations; failed messages add one retry UPDATE each, while every leased row materializes a record and byte array and the processor copies the result list into another array.
**Files:** [OutboxProcessor.cs:41](../../Princz.Outbox/Outbox/BackgroundService/OutboxProcessor.cs#L41), [OutboxProcessor.cs:76](../../Princz.Outbox/Outbox/BackgroundService/OutboxProcessor.cs#L76), [EFCoreOutboxRepository.cs:61](../../Princz.Outbox/Outbox/Repository/EFCore/EFCoreOutboxRepository.cs#L61), [IOutboxRepository.cs:30](../../Princz.Outbox/Outbox/Repository/IOutboxRepository.cs#L30), [NpgsqlOutboxRepository.cs:126](../../Princz.Outbox/Outbox/Repository/Npgsql/NpgsqlOutboxRepository.cs#L126).
**Fix:** Benchmark an atomic claim using `UPDATE ... RETURNING id, type_id, content, retry_count` and batched success/retry writes; expose a supported Npgsql path with typed parameters and explicit batch buffer ownership, then measure whether a value-type lease record or removing the intermediate array helps.
**Caveat:** Commit/finish reading the claim before broker I/O. Do not publish concurrently on a shared reader or reuse a payload buffer before all asynchronous publishers finish. The current successful path makes three SQL operations; with F failures and S successes, it makes `2 + (S > 0 ? 1 : 0) + F`. Npgsql documents batching and preparation: [performance](https://www.npgsql.org/doc/performance.html), [prepared statements](https://www.npgsql.org/doc/prepare.html).

**M5. Redis adds permanent memory growth and extra I/O to every consumer — one cache design.**

**Impact:** Consumer-type Redis sets grow without expiry even when database inbox retention deletes old records, and RedLock plus membership lookup and cache update adds distributed operations to the ordinary first-delivery path.
**Files:** [InboxRedisClient.cs:19](../../Princz.Outbox/Inbox/InboxRedisClient.cs#L19), [InboxConsumer.cs:31](../../Princz.Outbox/Inbox/InboxConsumer.cs#L31), [InboxService.cs:8](../../Princz.Outbox/Inbox/InboxService.cs#L8), [EFCoreInboxRepository.cs:23](../../Princz.Outbox/Inbox/Repository/EFCore/EFCoreInboxRepository.cs#L23).
**Fix:** After correcting inbox transaction semantics, make Redis optional and use bounded per-message keys or expiring time buckets with an explicit deduplication window; benchmark the lock-free database path and use `INSERT ... ON CONFLICT DO NOTHING` instead of duplicate exceptions.
**Caveat:** Expiring an entire continuously updated set is not a per-message retention policy. The existing direct Npgsql inbox already uses ON CONFLICT, but the default registration uses EF exception handling. Cache and database retention must agree with the supported replay horizon.

**M6. Deployment assets do not match the current model — two deployment contracts.**

**Impact:** `outbox.sql` only installs the initial schema, and the initial migration gives message-type IDs GENERATED ALWAYS identity semantics while the current model expects caller-supplied IDs; EnsureCreated-based tests do not validate those upgrade paths.
**Files:** [outbox.sql:20](../../Princz.Outbox/outbox.sql#L20), [initial migration:24](../../Princz.Outbox/Migrations/20260101151551_OutboxInitialSchema.cs#L24), [OutboxMessageEntityType.cs:19](../../Princz.Outbox/Outbox/Database/OutboxMessageEntityType.cs#L19), [TestDbInDockerFixture.cs:34](../../Princz.Outbox.Test/TestUtils/PostgreSql/TestDbInDockerFixture.cs#L34).
**Fix:** Add the migration that reconciles identity/FK behavior, regenerate the idempotent deployment SQL, and verify fresh migration plus upgrade from the previously released schema using the documented type-registration flow.
**Caveat:** This is source-confirmed drift, not a failed live migration probe. The initial migration also uses CASCADE for type deletion while the current model uses RESTRICT. Do not edit an already-shipped initial migration as the sole repair.

**Informational finding**

**I1. Existing benchmarks do not establish production end-to-end allocation costs — one benchmark suite.**

**Impact:** The runner selects `DebugInProcessConfig` and one benchmark class, while the saved read benchmark returns IDs and omits deserialize/publish/acknowledgement; its allocation reductions cannot establish a zero-allocation durable outbox.
**Files:** [benchmark Program.cs:15](../../Princz.Outbox.Benchmark/Program.cs#L15), [DataAccessModesBenchmark.cs:155](../../Princz.Outbox.Benchmark/Benchmarks/Outbox/BackgroundService/DataAccessModesBenchmark.cs#L155), [DataAccessModesBenchmark.cs:450](../../Princz.Outbox.Benchmark/Benchmarks/Outbox/BackgroundService/DataAccessModesBenchmark.cs#L450), [saved results](../../Princz.Outbox.Benchmark/Results/DataAccessModesBenchmark.md).
**Fix:** Use the normal isolated Release BenchmarkDotNet job and BenchmarkSwitcher; measure the actual registered paths with MemoryDiagnoser, realistic payload sizes/concurrency, and a separate durable database/broker load test.
**Caveat:** The V5 experiment uses unbounded payload-sized stackalloc and ignores a stream read count; keep it out of production and use bounded buffers plus exact reads. Not all microbenchmark memory counters measure allocations across asynchronous work the same way; pair the load test with process-wide allocation and GC measurements.

**Missing capabilities worth implementing**

| Priority | Capability | Concrete behavior |
|---|---|---|
| First | Transactional/recoverable inbox | Business effects and completion marker commit together, or unfinished work has recoverable states and idempotent external effects. |
| First | Public post-commit notifier and active backlog draining | A committed write wakes the worker; a nonempty queue keeps it active without waiting five seconds between batches. |
| High | Lease renewal, publish deadline, claim token | Slow batches renew or stop before losing ownership; stale claim acknowledgements are rejected and observable. |
| High | Dead-letter inspection and controlled replay | Query failures, inspect errors, reset retry state safely, retain the original event ID, and define how replay interacts with inbox deduplication. A permanent-failure timestamp already exists. |
| High | Stable envelope and contract evolution | Persist event ID, content type/serializer ID, schema version, destination, correlation/causation IDs, and W3C trace context. Validate IDs are nonempty; distinguish storage-row identity from payload and broker identity. |
| High | Startup message-type registry | Load/validate the persisted type mapping, reject conflicting ID/type pairs, support stable aliases across assembly versions, and fail before dispatch if a required type cannot resolve. |
| Medium | Operational health and lag metrics | Pending/due/failed counts, oldest-message age, active/expired leases, publish/ack latency, lost-claim count, real batch fill, cleanup progress, and distributed spans. Current query-duration instrumentation is in legacy helpers rather than the active lease-read path. |
| Medium | Optional integrations and a runnable example | Split abstractions, PostgreSQL, EF, MassTransit, Redis, and serialization adapters where useful; show the actual atomic business-write flow. The sample currently exposes only a weather endpoint. |
| Medium | Full lifecycle configuration | Validate retry arrays and positive durations/retention, define whether MaxRetries counts failures or retries, support cancellation through UoW creation and consumer handler APIs, and clean up partially initialized resources if acquisition fails. |
| Optional | Per-aggregate ordering and tenant isolation | Add a partition/aggregate key and explicit ordering contract only if required; ORDER BY with parallel publishing does not guarantee broker completion order. Namespace/dedup keys by application or tenant when infrastructure is shared. |

**Performance work order and measurement boundary**

1. Repair C1–C5 and obtain deterministic failure/recovery regression coverage.
2. Remove payload bytes from the index; drain active backlogs; bound and observe leases.
3. Compare the registered EF implementation with a supported Npgsql implementation that combines claim/read and batches outcome writes. For write-heavy batches, compare the current NpgsqlBatch approach with UNNEST or binary COPY at realistic sizes; COPY is a separate option to evaluate, not an automatic improvement for tiny UoWs.
4. Measure the payload path: serialization → persisted bytes → materialized message → broker serialization. The `IBufferWriter<byte>` overload already removes a temporary payload copy in the Npgsql writer, but `new Utf8JsonWriter` still creates one writer per serialization and the broker path deserializes then serializes again. A raw-byte publisher needs a proper broker/envelope contract, not just bypassing MassTransit's serializer.
5. Only then consider pooled batch buffers, value-type metadata/lease descriptors, fewer collection copies, and source-generated logging at the four remaining extension-log sites. Keep MessageTypeHelper concurrent until registration becomes explicitly immutable; FrozenDictionary is appropriate only after that boundary.

Measure producer transaction latency, durable dispatch throughput, p50/p95/p99 commit-to-consume latency, process-wide allocated bytes per successfully delivered message, GC counts/pause time, retained heap/pool memory, PostgreSQL round trips/WAL/index size, and duplicate/lost-message behavior after injected failures. Test small, medium, and LOH-scale payloads, multiple producers/workers, broker downtime, cancellation, expired leases, and a backlog dominated by retries. Do not tune GC modes or replace every Task with ValueTask before identifying allocation stacks and synchronous completion rates.

The saved repository table reports 34.36 MB / 52.17 ms for EF raw SQL, 25.2 MB / 41.15 ms for plain Npgsql, and 17.93 MB / 56.03 ms for the pooled experiment at 50,000 rows. Those are existing checked-in measurements, not rerun results. They show why fewer allocations must be assessed alongside latency: the pooled result used less allocated memory but took longer. The table lacks enough environmental/run metadata to serve as a current performance guarantee.

**Current NuGet alternatives — checked 2026-10-31**

| Library/package | Why evaluate it | Evidence and limitation |
|---|---|---|
| [EricksonLopez.Outbox 3.0.0](https://www.nuget.org/packages/EricksonLopez.Outbox), with `EricksonLopez.Outbox.Storage.PostgreSql` and optional MassTransit adapter | Closest explicit match to a near-zero-allocation/NativeAOT design; pooled serialization, typed registry, adaptive dispatcher, SQL providers. | Its own [benchmark report](https://github.com/ericksonlopezf/dotnet-outbox/blob/main/docs/benchmark-results.md) reports **448 B** for one StoreAsync, **32 B** for the buffer-writer serializer case, and **8,800 B** for an in-process synthetic E2E case. Storage is InMemoryOutboxStore and the transaction is fake; real SQL and broker I/O are excluded. These are author-reported results, not independently reproduced here. |
| [WolverineFx.Postgresql 6.59.1](https://www.nuget.org/packages/WolverineFx.Postgresql), with Wolverine's EF Core/Marten integration as appropriate | Strong candidate when throughput, PostgreSQL durability, and a broader messaging framework are acceptable. | Official [PostgreSQL integration docs](https://wolverinefx.net/guide/durability/postgresql) describe durable inbox/outbox and message-store optimization. No examined source proved a zero-allocation durable cycle; changing frameworks is a larger decision than replacing a persistence helper. |
| [MassTransit.EntityFrameworkCore 9.2.5](https://www.nuget.org/packages/MassTransit.EntityFrameworkCore) | First baseline for this repository because the broker abstraction is already MassTransit. | Official [outbox configuration](https://masstransit.io/documentation/configuration/middleware/outbox) documents the consumer/bus transactional outboxes, PostgreSQL support, bounded delivery, and QueryDelay applying while idle. Match the repository's **8.5.7** dependency line or explicitly plan a major-version migration; 9.2.5 is the currently observed NuGet version, not a drop-in version recommendation. No zero-allocation claim was established. |
| [SlimMessageBus.Host.Outbox.PostgreSql 3.5.0](https://www.nuget.org/packages/SlimMessageBus.Host.Outbox.PostgreSql), optionally `.DbContext` | Lighter bus/outbox option with a direct Npgsql integration. | Official [outbox plugin documentation](https://github.com/zarusz/slimmessagebus/blob/master/docs/plugin_outbox.md) documents batching, cleanup and the ordering/throughput tradeoff through MaintainSequence. No examined source supplied a zero-allocation durable benchmark. |

For EricksonLopez.Outbox, the GitHub repository metadata observed during this review says it was created on 2026-08-08. Treat it as a promising evaluation candidate and audit the relevant storage/inbox paths and run your own failure/load tests before selecting it. The README's broad speedup comparisons are not proof that it will outperform MassTransit or this custom library on the same real PostgreSQL and RabbitMQ workload. [Repository and source](https://github.com/ericksonlopezf/dotnet-outbox).

**Positive findings**

- Atomic `UPDATE` with `FOR UPDATE SKIP LOCKED` in both lease repositories, with broker I/O outside the default acquisition operation.
- Bounded publish concurrency and batched successful acknowledgements.
- Retry eligibility and permanent-failure filtering in the active lease path; expired leases can be reclaimed.
- Deterministic pooled writer disposal in the Npgsql UoW and reference-free OutboxContentMetadata.
- Typed positional Npgsql parameters on direct paths and static-state callbacks in Redis resilience calls.
- Thirteen source-generated logging declarations; metrics, retention cleanup in batches, serializer abstraction, and bring-your-own-DbContext support.
- No synchronous Task waits, async void, Thread.Sleep, explicit GC, finalizers, or regex churn in the scanned library source.

**Validation performed**

- SDK: `10.0.302`; Docker engine available locally.
- `dotnet build Princz.Outbox.sln -c Release --nologo -v quiet`: passed, **0 errors, 484 warnings**. Build log: `%TEMP%/outbox-review-build.log`.
- `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --no-build`: **45 passed, 0 failed, 0 skipped**, test duration 1m49s. TRX: `%TEMP%/outbox-review-test-results/outbox-review.trx`.
- Separate temporary console probe referencing the built library/test helpers ran against fresh, disposable PostgreSQL containers. It used reflection only to reach the internal worker/private wait method. No existing application database was used. Probe project: `%TEMP%/outbox-review-probes/ReviewProbes.csproj`; log: `%TEMP%/outbox-review-probes.log`.
- The temporary scan script wrote exact locations/counts to `%TEMP%/outbox-review-scan.json`.
- No full BenchmarkDotNet throughput/allocation run was performed. Performance benefits proposed above are hypotheses except for existing saved measurements explicitly identified as such.

Observed probe output:

```text
TIMER: InvalidOperationException: Operation is not valid due to the current state of the object.
INTERCEPTOR: rows after first save = 1; after second save with no new event = 2
INBOX BOUNDARY: first insert = True; redelivery after repository disposal with handler never run = False
INDEX: 54000: index row requires 8232 bytes, maximum size is 8191
DATASOURCE POOL: database B count = 0; query B after warming pool against A returned = 2
```

The existing tests passing does not invalidate these probes: they cover a single successful wakeup/save or caught handler failure, not repeated asynchronous saves, the next iteration after an early wakeup, the abrupt-crash gap, large incompressible indexed payloads, or cross-data-source pool reuse.

**Recommended next deliverable:** A reliability repair with deterministic regression cases for C1–C5, followed by an isolated Release benchmark comparing the actual registered EF and direct Npgsql pipelines. Hold the production at-least-once inbox claim and any end-to-end zero-allocation claim until those checks pass.

| Severity | Count | Top issue |
|---|---:|---|
| Critical | 5 | Committed inbox claim can suppress work that never executed |
| Moderate | 6 | Timer-limited drainage, lease lifecycle, database/materialization overhead |
| Info | 1 | Benchmark suite does not establish durable E2E allocation costs |

> Disclaimer: These results are generated by an AI assistant and are non-deterministic. Findings may include false positives, miss real issues, or suggest changes that are incorrect for your specific context. Always verify recommendations with benchmarks and human review before applying changes to production code.
