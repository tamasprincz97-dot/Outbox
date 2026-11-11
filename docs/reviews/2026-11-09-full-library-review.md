# Princz.Outbox full review — 2026-11-09

Covers performance, the quality of interfaces and abstractions (how easy it is to replace storage, publishing, message
querying and cleanup), modern C# usage, complexity, maintainability, tests and benchmarks, plus a PostgreSQL schema and
query review and an over-engineering audit.

## 0. Scope, method and how far to trust each finding

| Item | Value |
|---|---|
| Working tree | `C:\Users\tamas\source\repos\Outbox-alloc` |
| Branch and commit | `perf/dispatch-allocations` at `c6cacaa` (2026-11-09 23:32 +0100) |
| Relation to `Outbox` | 16 commits ahead of `perf/dispatch-allocations-v3` (`e361bc6`), which is an ancestor |
| Tree state | Clean. Only untracked benchmark output (`BenchmarkDotNet.Artifacts/`, experiment `results/**/raw`, `plans/`, `reads.csv`) |
| Size | Library 7,867 lines of C#, tests 11,185, BenchmarkDotNet project 974, `benchmarks/` 14,129, `integrations/` 717 |

Method:

- **Library** (`Princz.Outbox/`, the two SQL scripts, both `integrations/` projects, project files): every file read in
  full, except the generated EF migration designer and snapshot files, which were skimmed.
- **Tests** (`Princz.Outbox.Test/`, `integrations/**/tests`, `tests.yml`): a separate read-only pass. About 25 of the 36
  `TestCases` files were read in full, the rest grepped or skimmed.
- **Benchmarks** (`Princz.Outbox.Benchmark/`, `benchmarks/`, `benchmarks.yml`, the performance write-ups): a separate
  read-only pass. The BenchmarkDotNet project, CI workflow, five write-ups, `Outbox.Comparisons`, `Outbox.Tuning`, E3,
  E6 and the measurement parts of E10 and E12 were read; the other harnesses were sampled.
- **Nothing was built, run or edited.** No test was executed and no benchmark was rerun. Every flakiness statement comes
  from reading code. Every performance statement is either a mechanism read from the code or a number already in the
  repository.

Each finding carries one of these labels:

| Label | Meaning |
|---|---|
| **[V]** | Verified by reading the code, SQL or log directly |
| **[S]** | Reported by the test or benchmark pass and spot-checked afterwards |
| **[A]** | Reported by the test or benchmark pass, not re-verified |
| **[H]** | Hypothesis with a stated mechanism. Needs a measurement before acting |

All paths are relative to the repository root. Line numbers refer to commit `c6cacaa`.

---

## 1. Executive summary

The dispatch design is sound and already close to its I/O floor: one round trip to claim a batch under
`FOR NO KEY UPDATE SKIP LOCKED`, the publishes, then one round trip that saves the outcomes and commits. What is left to
gain in the dispatcher's C# is small next to a broker confirm and a WAL flush.

The problems cluster in three places:

1. **Features shipped ahead of evidence.** The Split layout, id-range partitioning and the Lanes connection mode are in
   the library while the documents that would justify them say "results pending" or "measured no faster".
2. **Seams that exist as interfaces but not as packages or contracts.** Storage, publishing and serialization each have
   an interface, yet the core assembly hard-references PostgreSQL, EF Core, MassTransit's RabbitMQ transport, the
   RabbitMQ client and MemoryPack, and there is no working second implementation of any seam.
3. **Measurements too weak to justify the first two.** The most quoted number ("Lanes reads 24-30% faster") comes from
   benchmark arms measured at 1 against 1024 invocations per iteration.

### Top findings, most severe first

| # | Finding | Label | Detail |
|---|---|---|---|
| 1 | Seams exist as interfaces, not packages; no living second implementation | [V] | 3.1 |
| 2 | Retry policy lives inside store SQL and is duplicated in the dispatcher | [V] | 3.2 |
| 3 | The last configured retry interval is never waited (5 intervals = 5 attempts, 4 waits) | [V] | 3.2 |
| 4 | The publisher contract is an exception taxonomy with RabbitMQ semantics in it | [V] | 3.5 |
| 5 | In the recommended topology the dispatcher only polls: p50 about 2.5 s, and the poll cannot go below 1 s | [V] | 4.2 |
| 6 | The inbox is the neglected hot path and the largest table at scale | [V] | 4.4, 5.3 |
| 7 | The configuration matrix outruns the evidence | [V] | 7.1 |
| 8 | Partition maintenance parses `pg_node_tree` text with a regular expression | [V] | 5.6 |
| 9 | The Split layout can silently run without its fresh-lane index | [V] | 5.5 |
| 10 | Global static state: type registry, meter, gauges | [V] | 3.9, 3.10 |
| 11 | "Lanes reads 24-30% faster" is a measurement artifact | [S] | 11, B1 |
| 12 | The retry schedule is never asserted by any test | [S] | 10, T1 |
| 13 | Test regressions hang instead of failing; no timeouts anywhere | [S] | 10, T5 |
| 14 | CI cannot detect a time regression | [S] | 11, B5 |

### Suggested order of work

1. Withdraw the Lanes claim and rerun the read benchmark with equal invocation counts. If the gap is gone, delete the
   Lanes store (section 9).
2. Decide the retry semantics (finding 3), move the policy into the dispatcher (3.2), and add the delay-per-retry-count
   test (T1).
3. Add test timeouts and `--blame-hang` to CI (T5), and move the global-state tests into one non-parallel collection
   (T10).
4. Make the poll interval a `TimeSpan` and give the notifier a wait side, so a LISTEN/NOTIFY implementation can plug in
   (4.2, 3.7).
5. Fix the inbox schema and prepare its insert before shaving more bytes off the outbox path (4.4, 5.3).

Section 12 classifies every proposed change as behaviour-preserving or contract-changing.

---

## 2. What was reviewed (architecture in one page)

- **Write path.** Producers add rows inside their business transaction through one of six paths: three Npgsql writers
  (`Compatibility` batch of inserts, `Array` UNNEST, `Copy` binary COPY) behind `IOutboxUnitOfWork`, the EF Core unit of
  work, and the `OutboxSaveChangesInterceptor` in its ambient and context-bound forms. The event's `OutboxMessageId` is
  the row id, the transport message id and the inbox key. Ids are time-ordered (ULID or UUIDv7); no time column is
  stored.
- **Dispatch.** `OutboxBackgroundService` (fresh lane) and `OutboxRetryService` (due lane) drive `OutboxPipeline`, which
  runs up to `ConcurrentBatches` cycles of `OutboxDispatcher.DispatchAsync`: read under row locks, publish with
  `Parallel.ForAsync`, save outcomes and commit in one command. The transaction and its row locks are held while
  publishing, bounded by `PublishBatchTimeout`.
- **Stores.** `NpgsqlOutboxStore` (abstract) with `NpgsqlPooledOutboxStore` and `NpgsqlLaneOutboxStore`. SQL per layout
  in `OutboxLayoutSql` (`SingleTable`, `Split`), three completion modes (`MarkProcessed`, `DeleteMessage`,
  `DeleteState`), optional partitioning in `OutboxPartitioning`.
- **Publishers.** `RabbitMqOutboxPublisher` over `RabbitMqConfirmedChannel` (hand-written confirm tracking), and
  `MassTransitOutboxPublisher`.
- **Inbox.** `InboxConsumer<T>` (a MassTransit `IConsumer<T>` base class) over `IInboxRepository` (EF and Npgsql).
- **Operations.** `OutboxCleanupService` over `IOutboxRetention`; `OutboxSchemaCheck` at startup;
  `OutboxInstrumentation` (static meter and activity source).

What is solid and should be kept as is: the SKIP LOCKED claim over partial lane indexes; saving outcomes and COMMIT in
one round trip with a row-count guard; the single payload slab per batch (`OutboxMessageBatch`); pooled, explicitly
prepared commands; `TimeProvider` throughout the dispatch path; source-generated logging; options validation; column
ordering and the churn-table autovacuum parameters; comments that explain why, including the `ponytail:` markers on
deliberate shortcuts.

---

## 3. Interfaces and abstractions: how replaceable is each part?

### 3.1 Packaging and the overall shape [V]

**What has to be implemented to replace PostgreSQL** (for example with SQL Server):

| Seam | Types | File |
|---|---|---|
| Dispatch read and save | `IOutboxStore`, `IOutboxReadBatch` | `Outbox/Storage/IOutboxStore.cs` |
| Retention | `IOutboxRetention` | `Outbox/Storage/IOutboxRetention.cs` |
| Write path | `IOutboxUnitOfWorkProvider`, `IOutboxUnitOfWork` | `Outbox/UnitOfWork/` |
| Inbox | `IInboxRepository`, `IInboxProcessingSession` | `Inbox/Repository/` |
| Schema, partitioning, startup check | static `OutboxSchema`, `OutboxPartitioning`, `OutboxSchemaCheck` | `Outbox/Storage/` |

That is five seams with four naming schemes (Store, Retention, UnitOfWorkProvider, Repository) and no single provider
object that ties them together.

**Problems:**

1. **One assembly carries every dependency.** `Princz.Outbox.csproj:23-39` references `Npgsql.EntityFrameworkCore.PostgreSQL`,
   `Microsoft.EntityFrameworkCore(.Relational)`, `MassTransit.RabbitMQ`, `RabbitMQ.Client`, `MemoryPack`, `DotNext`,
   `DotNext.Threading`, `Polly.Core` and `Ben.Demystifier`. A user who wants SQL Server, Kafka or Azure Service Bus
   still installs all of them.
2. **`MassTransit.RabbitMQ` is referenced where only MassTransit abstractions are used.** The library needs `IBus`,
   `IPublishEndpoint`, `IConsumer<T>`, `ConsumeContext<T>` and `IPipe<PublishContext>`. Referencing the RabbitMQ
   transport package forces that transport on users of other MassTransit transports.
3. **Inconsistent placement of optional codecs.** MessagePack is an integration project
   (`integrations/Princz.Outbox.MessagePack`), MemoryPack is in the core (`Serialization/MemoryPackOutboxSerializer.cs`),
   and the core enum `OutboxContentEncoding` knows the integration's `MessagePackLz4BlockArray`
   (`Serialization/OutboxContentFormat.cs:10`).
4. **No living second implementation of any seam.** `integrations/Princz.Outbox.CommandPool/CommandPoolOutboxStore.cs`
   implements a retired `IOutboxStore` shape (`ClaimAsync`, `CompleteAsync`, `RetryAsync`, `RenewAsync`,
   `ReleaseAsync`) and references members that no longer exist (`NpgsqlOutboxStore.ClaimSql`, `CompleteSql`,
   `RetrySql`, `RenewSql`). Its project file imports `benchmarks/LeasedBaseline.props` and references the library at a
   pinned old commit, and it is not in `Princz.Outbox.sln`. The handover says this is intentional, but the consequence
   is that nothing proves the current seam can be implemented from outside.
5. **An outside implementer needs internals.** `Global.cs:3-7` grants `InternalsVisibleTo` to the CommandPool
   integration, a tuning harness, the benchmark project and one experiment. `OutboxMessageBatch` is public, but its
   constructor, `ReservePayload` and `Add` are internal (`Outbox/Storage/OutboxMessageBatch.cs:36,77,80`); the only
   public way to fill one is `CopyFrom`, which copies every payload a second time.
6. **DI discovers capabilities by casting.** `AddRetention` resolves the store and casts it to `IOutboxRetention`, and
   throws at resolve time when the cast fails (`ServiceCollectionExtensions.cs:190-192`). `OutboxSchemaCheck.cs:17`
   downcasts the store to the concrete `NpgsqlOutboxStore`.

**Proposed package split** (contract-changing):

| Package | Contents |
|---|---|
| `Princz.Outbox` | Abstractions, dispatcher, pipeline, hosted services, options, telemetry, System.Text.Json serializer |
| `Princz.Outbox.Postgres` | Npgsql store, writers, retention, inbox repository, schema and partitioning SQL |
| `Princz.Outbox.EntityFrameworkCore` | `OutboxDbContext`, entity configuration, migrations, interceptor, EF unit of work, EF inbox repository |
| `Princz.Outbox.RabbitMq` | `RabbitMqOutboxPublisher`, `RabbitMqConfirmedChannel` |
| `Princz.Outbox.MassTransit` | `MassTransitOutboxPublisher`, `InboxConsumer<T>` |
| `Princz.Outbox.MemoryPack`, `Princz.Outbox.MessagePack` | Codecs |
| `Princz.Outbox.Testing` | Contract test suites for store, publisher, serializer and inbox repository (see T4) |

### 3.2 Storage for dispatch: `IOutboxStore` and `IOutboxReadBatch` [V]

**What is good.** The interface is small. `ReadBatchAsync` returns a batch that owns its transaction, and the doc
comments state the ownership rules precisely ("Dispose the batch exactly when publishing has finished", "Never retry on
another connection, because a failed reply does not prove that the commit failed"). The wording "takes ownership ... for
the lifetime of the returned batch" does not force row locks on an implementer, so a lease-based store could satisfy it.

**Problems:**

1. **The retry policy is implemented inside each store.**
   - `IOutboxReadBatch.SaveAsync(confirmed, failures, TimeSpan[] retryIntervals, ct)` (`IOutboxStore.cs:49-50`) passes
     the raw interval array on every call.
   - The delay is chosen in C# inside the Npgsql command:
     `retryIntervals[Math.Min(failure.RetryCount, retryIntervals.Length - 1)]` (`NpgsqlOutboxCommands.cs:116`).
   - The dead-letter decision is made in SQL: `CASE WHEN r.count + 1 >= @max_retries THEN NULL ELSE clock_timestamp() + r.delay END`
     (`OutboxStorageLayout.cs:133-134` and `:250-251`), with `max_retries = retryIntervals.Length`
     (`NpgsqlOutboxCommands.cs:121`).
   - The dispatcher recomputes the same rule for its metric:
     `if (batch[i].RetryCount + 1 >= _options.RetryIntervals.Length) deadLettered++` (`OutboxDispatcher.cs:121`).

   A custom store has to copy this rule exactly or the `outbox.messages_failed_permanently` counter disagrees with the
   table. A different backoff (jitter, exponential, per-type) cannot be introduced without editing every store.

2. **The last configured interval is never waited.** A fresh row has `retry_count = 0`. Failure 1 sets the count to 1
   and waits `intervals[0]`; failure 2 waits `intervals[1]`; failure 3 waits `intervals[2]`; failure 4 waits
   `intervals[3]`; failure 5 makes the count 5, and `5 >= 5` dead-letters the row. With the default
   `[5 s, 30 s, 2 min, 10 min, 30 min]` (`OutboxOptions.cs:79`) the message gets 5 attempts and 4 waits, and the 30
   minute interval is computed (`Math.Min(4, 4)` selects it) but discarded by the SQL. The documentation says "Length
   determines max retry count" and `MaxRetries => RetryIntervals.Length` (`OutboxOptions.cs:78-82`), which reads as 5
   retries. Either the intent is "5 attempts" and the name and docs are wrong, or it is "5 retries" and the comparison
   is off by one. No test asserts the schedule (T1), so the suite cannot say which.

3. **Hot path and administration share one interface.** `IOutboxStore` holds `ReadBatchAsync` next to
   `GetDeadLettersAsync`, `ReplayAsync`, `GetOldestPendingAsync` and `GetBacklogAsync`. A custom store must implement
   dead letters and backlog to be usable at all.

4. **Two methods for one query.** `GetBacklogAsync` has a default implementation that calls `GetOldestPendingAsync`
   (`IOutboxStore.cs:24`), while `NpgsqlOutboxStore.GetOldestPendingAsync` calls `GetBacklogAsync`
   (`NpgsqlOutboxStore.cs:234`). Breaking changes are allowed on this branch, so `GetOldestPendingAsync` can go.

5. **`DateTime` on a public API that otherwise uses `TimeProvider`.** `GetOldestPendingAsync` returns `DateTime?`,
   `OutboxDeadLetter.FailedOnUtc` is `DateTime`, and `IOutboxRetention.PurgeAsync` takes three `DateTime` cutoffs. The
   Npgsql implementation binds them as `timestamptz`, which throws at run time for a `Kind` other than `Utc`.
   `DateTimeOffset` removes that class of error.

6. **`TimeSpan[]` as a parameter type.** A mutable array crosses the interface on every save. If the parameter stays, it
   should be `ReadOnlyMemory<TimeSpan>` or `ImmutableArray<TimeSpan>`.

**Proposed shape** (contract-changing):

```csharp
/// <summary>RetryAfter null means the message is dead-lettered.</summary>
public readonly record struct OutboxFailure(Guid Id, int Attempt, string Error, TimeSpan? RetryAfter);

public interface IOutboxReadBatch : IAsyncDisposable
{
    IReadOnlyList<OutboxStoredMessage> Messages { get; }
    ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed,
        ReadOnlyMemory<OutboxFailure> failures, CancellationToken ct = default);
}

public interface IOutboxStore            // what the dispatcher needs
{
    ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane, CancellationToken ct = default);
}

public interface IOutboxAdministration   // dead letters, replay, backlog
{
    ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, Guid? after = null, CancellationToken ct = default);
    ValueTask<int> ReplayAsync(ReadOnlyMemory<Guid> ids, CancellationToken ct = default);
    ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default);
}
```

The dispatcher then owns one function, `OutboxFailure Next(int retryCount, string error)`, the store only persists, and
`@max_retries` leaves the SQL.

### 3.3 Querying messages [V]

The user-facing query surface is three methods:

- `GetDeadLettersAsync(int limit)` returns the oldest `limit` dead letters. There is no cursor and no filter, so dead
  letters beyond the first page cannot be reached through the API, and they cannot be listed by type.
- `OutboxDeadLetter` (`IOutboxStore.cs:71`) carries id, type id, retry count, error and time. It does not carry the
  content, correlation id or traceparent, so an operator cannot inspect what failed without SQL.
- `ReplayAsync(Guid id)` replays one message per call, and each call costs a `BEGIN`, a
  `SET LOCAL synchronous_commit = on`, the update and a commit (`NpgsqlOutboxStore.cs:214-231`). Replaying a thousand
  dead letters of one type is a thousand calls.
- `GetBacklogAsync` returns the oldest pending time and a dead-letter count. There is no pending count, no lookup by id
  and no status query.

For a replacement store this is a small surface to implement, which is good. For operators it is thin: the
documentation in `docs/monitoring.md` has to fall back to SQL, and that SQL then depends on the layout.

### 3.4 Write path: `IOutboxUnitOfWork` and its provider [V]

1. **No cancellation on creation.** `IOutboxUnitOfWorkProvider.CreateUnitOfWork()` takes no `CancellationToken`
   (`Outbox/UnitOfWork/IOutboxUnitOfWorkProvider.cs:5`). The Npgsql provider opens a connection and begins a
   transaction without one (`NpgsqlOutboxUnitOfWorkProvider.cs:59-60`), and the EF provider does the same
   (`EFCoreOutboxUnitOfWorkProvider.cs:38,41`). A request that is aborted while waiting for a pooled connection keeps
   waiting for the pool timeout. The method also lacks the `Async` suffix the rest of the API uses.
2. **The provider constructor has eleven parameters**, three of which select one writer: `useArrayInsert`,
   `useBinaryCopy` and `writerMode` (`NpgsqlOutboxUnitOfWorkProvider.cs:15-26`). Invalid combinations are rejected at
   run time (`:37-49`). One enum is enough.
3. **`OutboxWriterMode.Compatibility` is the default and the name says nothing about what it does.** It is the
   per-message batch writer, which allocates the most (4.3).
4. **The writer SQL is not behind the store.** Insert statements live in `OutboxLayoutSql.Insert`, `InsertUnnest` and
   `Copy`, the same class as the dispatch SQL, so a new backend has to supply a provider, a unit of work and its own SQL
   holder.
5. **`INpgsqlOutboxUnitOfWork` exposes the connection and transaction** so business commands can enlist. That is the
   right design for the Npgsql path. It also means application code written against it is tied to Npgsql, which should
   be stated in the README.

### 3.5 Publishing: `IOutboxPublisher` [V]

1. **The contract is expressed through exception types.** A publisher communicates with the dispatcher by throwing one
   of:

   | Exception | Meaning to the dispatcher |
   |---|---|
   | `OutboxPublishInterruptedException` | Another message broke the shared channel; republish alone |
   | `OutboxPublishNotSentException` | Held back until the deadline; release without a retry |
   | `OutboxPublisherUnavailableException` | Could not reach the broker; charged only if another message in the batch succeeded |
   | the same with `IndependentOfMessage = true` | Broker-wide outage; never charged |
   | `OutboxUnknownMessageTypeException` | No type registered; release without a retry |
   | `OperationCanceledException` | Deadline or host stop, depending on which token fired |
   | anything else | A failure charged to the message |

   `PublishAtAsync` turns these into seven `PublishState` values through seven `catch` clauses
   (`OutboxDispatcher.cs:256-285`). A new publisher author has to learn this taxonomy from prose. It cannot be checked
   by the compiler, and exceptions are an expensive signalling path during the outages where they occur most.

2. **`PublishAloneAsync` is RabbitMQ's channel-sharing problem in the generic interface.** It exists because one message
   can close an AMQP channel and fail the others on it. Kafka, Service Bus and SNS publishers have no use for it, and
   the default implementation that forwards to `PublishAsync` carries a warning that it is unsafe for publishers that
   throw the interrupted exception (`IOutboxPublisher.cs:20-25`).

3. **Per-message only.** There is no batch method, so a transport with a native batch send (Kafka produce and flush,
   Service Bus `SendMessagesAsync`, SNS `PublishBatch`) cannot use it. The dispatcher's `Parallel.ForAsync` over single
   messages is the only strategy.

4. **Publishers reach a global static.** `MassTransitOutboxPublisher.cs:14` resolves the CLR type through the static
   `MessageTypeHelper`. See 3.9.

5. **The MassTransit path deserializes and reserializes every message** (`MassTransitOutboxPublisher.cs:16-18`) and
   allocates a `MessageIdPipe` per message. That is the price of keeping MassTransit's envelope and is fine, but the
   README should state the cost difference against the raw RabbitMQ publisher.

**Proposed shape** (contract-changing):

```csharp
public enum OutboxPublishStatus { Published, Failed, Unavailable, Outage, Interrupted, NotSent, UnknownType }
public readonly record struct OutboxPublishResult(OutboxPublishStatus Status, string? Error = null);

public interface IOutboxPublisher
{
    ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default);

    /// <summary>Default: publishes one by one with the configured parallelism. Batch transports override it.</summary>
    ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages,
        Memory<OutboxPublishResult> results, CancellationToken ct = default);
}
```

`PublishAloneAsync` then moves into `RabbitMqOutboxPublisher` as an internal detail of how it reports `Interrupted`
messages (it can republish them itself before returning), and the dispatcher's catch ladder becomes a `switch`.
Unexpected exceptions still map to `Failed`.

### 3.6 Serialization: `IOutboxSerializer` [V]

1. **Three serialize overloads must be implemented**: generic to `byte[]`, generic to `IBufferWriter<byte>`, and
   `object` plus `Type` to `byte[]` (`IOutboxSerializer.cs:19,22,25`). The EF paths use the array overloads, the Npgsql
   writers use the buffer overload. One required method, `Serialize(object, Type, IBufferWriter<byte>)`, with the others
   as default interface methods, would make a custom codec a single method.
2. **The System.Text.Json serializer's two paths can produce different bytes for the same options.** The buffer path
   rents a `Utf8JsonWriter` built with fixed `JsonWriterOptions { Indented = false, SkipValidation = true }`
   (`SystemTextJsonOutboxSerializer.cs:14-18,33-46`). When `JsonSerializer.Serialize` is given a writer, the writer's
   own options take precedence over `JsonSerializerOptions` for `Encoder`, `Indented` and validation. The array path
   (`SerializeToUtf8Bytes(value, options)`, `:28-31`) honours the options. So a user who sets
   `Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping` gets relaxed escaping through the EF paths and default
   escaping through the Npgsql writers. The JSON is equivalent, the bytes and sizes are not. The writer pool is also
   `static`, shared by every serializer instance regardless of its options. Fix: build the `JsonWriterOptions` from the
   instance's `JsonSerializerOptions` and make the pool an instance field.
3. **Every serializer validates format and encoding by hand** in `Deserialize` and throws `InvalidDataException`. That
   is acceptable; a shared helper would remove the repetition.

### 3.7 Notification: `IOutboxNotifier` [V]

The interface has one method, `SignalNewMessages()` (`IOutboxNotifier.cs:4-7`). The waiting side,
`OutboxNotifier.WaitAsync`, is internal, and `OutboxBackgroundService` takes the concrete `OutboxNotifier`
(`OutboxBackgroundService.cs:18`). A cross-process notifier (LISTEN/NOTIFY, which experiment E7 measured at p50 4.5 ms
against 2.5 s) therefore cannot replace the built-in one: it can be signalled, but the worker never waits on it. Either
add `ValueTask WaitAsync(CancellationToken)` to the interface, or drop the interface and keep the class.

### 3.8 Cleanup: `IOutboxRetention` [V]

1. **One method does four jobs.** `PurgeAsync(processedBefore, failedBefore, inboxBefore, batchSize)` purges processed
   outbox rows, dead letters and inbox rows, and in the Npgsql implementation it also creates and drops partitions
   (`NpgsqlOutboxStore.cs:252-273`).
2. **Partition creation is hidden inside retention.** Producers fail with SQLSTATE 23514 when no partition exists for
   their id. The thing that prevents that is a side effect of a method called "purge", run by a service called
   "cleanup". Replacing `IOutboxRetention`, or not registering the cleanup service, stops partition creation. The
   library mitigates this with Critical logs at startup (`OutboxSchemaCheck`, `OutboxLogger.cs:61-65`), but the
   responsibility belongs in its own hosted service.
3. **Inbox retention sits in the outbox retention interface.** A custom `IInboxRepository` has no say in how its rows
   are purged; `OutboxLayoutSql.InboxPurgeSql` is hard-coded to `outbox.inbox_messages`.
4. **The result type leaks the backend.** `OutboxPurged` has `PartitionsCreated` and `PartitionsDropped`
   (`IOutboxRetention.cs:17`).
5. **Tuning is fixed.** `DeleteBatchSize = 1000` is a private constant (`OutboxCleanupService.cs:28`), and the cleanup
   period is derived from the poll frequency (5.8).

### 3.9 Type registry: `MessageTypeHelper` [V]

- It is a `public static` class with two static dictionaries (`Utils/MessageTypeHelper.cs:9-10`). Two outboxes with
  different type maps cannot live in one process, and tests that register types affect each other (T10).
- `GetIdFromType<T>()` indexes the dictionary directly (`:18`), so an unregistered event type surfaces as a bare
  `KeyNotFoundException` from inside `AddOutboxMessage`, with no hint about registration.
- **Nothing in the library calls `MessageTypeHelper.Add`.** A grep finds calls only in tests and benchmarks. The README
  does not mention registration at all.
- **The `outbox_message_types` table is never read or written by the library.** It exists in both schemas, as an EF
  entity, and as a `DbSet` on the public `IOutboxDbContext` interface (`Outbox/Database/OutboxDbContext.cs:10`), which
  forces every bring-your-own context to declare it. `docs/storage-layouts.md:44` calls it "the registry", but the
  runtime registry is the static dictionary.

Fix: an `IOutboxTypeRegistry` singleton filled through the registration builder
(`o.MapType<ProductAdded>(1)`), a clear `InvalidOperationException` for unregistered types, and either load the table
into it at startup or drop the table.

### 3.10 Telemetry [V]

`OutboxInstrumentation` creates a static `Meter` and `ActivitySource` (`Telemetry/OutboxInstrumentation.cs:25,33`) and
keeps gauge values in static fields (`s_deadLetters :56`, `s_partitionHeadroomSeconds :73`,
`s_oldestPendingAgeSeconds :105`). The store writes `PartitionHeadroomSeconds` from inside partition maintenance
(`OutboxPartitioning.cs:479`). Consequences: the meter cannot be created through `IMeterFactory`, two outboxes in one
process overwrite each other's gauges, and metric tests must run serially. The meter version is the literal `"1.0.0"`
while the package is `1.2.0-preview.1`.

### 3.11 Inbox [V]

1. **Deduplication is only packaged for MassTransit.** `InboxConsumer<T>` is an abstract `IConsumer<T>`
   (`Inbox/InboxConsumer.cs:12`). The library ships a raw RabbitMQ publisher, but a consumer of those raw messages has
   to write the begin, handle, commit sequence by hand against `IInboxRepository`.
2. **Two contracts are enforced at run time instead of compile time.**
   - `InboxConsumer.ConsumeMessage(T message)` is `virtual` and throws `NotImplementedException`
     (`InboxConsumer.cs:68-69`); the session-aware overload forwards to it. A consumer that overrides neither compiles
     and fails on the first delivery. The session-aware overload should be `abstract`.
   - `IInboxRepository.BeginProcessingAsync` is a default interface method that throws `NotSupportedException`
     (`Inbox/Repository/IInboxRepository.cs:17-18`), kept "source compatible" for older custom repositories. On a
     preview branch that allows breaking changes it should be a plain interface member.
3. **The session abstraction is relational and EF-shaped.** `IInboxProcessingSession` exposes
   `Microsoft.EntityFrameworkCore.DbContext? DbContext` and `System.Data.Common.DbTransaction Transaction`
   (`IInboxProcessingSession.cs:18,21`). A non-relational inbox cannot implement it meaningfully.
4. **`AddNpgsqlInboxServices` registers the caller's data source as a DI singleton** as a side effect
   (`Inbox/ServiceCollectionExtensions.cs:44`). Other components that resolve `NpgsqlDataSource` will now get it.
5. **`NpgsqlInboxRepository` implements `IDisposable` only to set a flag** (`NpgsqlInboxRepository.cs:67`).
6. **Log-and-rethrow.** `InboxConsumer.cs:53-61` logs the exception and rethrows; MassTransit logs the fault again.
   `Ben.Demystifier` is referenced by the library for this one line.
7. **Duplicates are logged at Warning** (`OutboxLogger.cs:11`). Under at-least-once redelivery this is expected
   traffic; the counter already exists. Debug or Information is the right level.
8. **Clock source.** Both repositories stamp `processed_on_utc` with `DateTime.UtcNow`
   (`EFCoreInboxRepository.cs:44`, `NpgsqlInboxRepository.cs:63`) while the rest of the library uses `TimeProvider`. A
   column default of `clock_timestamp()` removes the parameter altogether.

### 3.12 Registration API [V]

1. **Fourteen extension methods, all returning `void`.** `AddOutboxServices<T>`, two `AddNpgsqlOutboxServices`
   overloads, `AddOutboxDispatcher`, `AddOutboxProcessorBackgroundService`, `AddOutboxCleanupService` and its generic
   twin, `AddOutboxCompletion`, `AddOutboxStorageLayout`, `AddOutboxPartitioning`, `AddScopedMassTransitOutboxPublisher`,
   `AddSystemTextJsonSerializer`, `AddMemoryPackSerializer`, two `AddInboxServices` and `AddNpgsqlInboxServices`. None
   can be chained.
2. **Configuration is carried by five marker singletons** resolved at first use: `CompletionMarker`, `LayoutMarker`,
   `OutboxPartitioningMarker`, `OutboxCleanupMarker` and `OutboxDispatchLifetime`. This is a hand-written options
   system. `IOptions<T>` already does it, with validation.
3. **The same object initializer is written four times** (`ServiceCollectionExtensions.cs:55-65` and `:106-116`).
4. **Boolean flags plus an enum for one choice**: `useArrayInsert`, `useBinaryCopy`, `writerMode`.
5. **A parameter that exists only to throw.** `singleDispatcher` is documented as "Retired ... Passing `true` throws"
   (`:82,101-102`).
6. **A compatibility overload** `AddOutboxCleanupService<T>` forwards to the non-generic one (`:292-294`).
7. **Two classes named `ServiceCollectionExtensions`**, one in `Princz.Outbox.Outbox.BackgroundService` and one in
   `Princz.Outbox.Inbox`.

**Proposed shape** (contract-changing):

```csharp
services.AddOutbox(o => o
    .UsePostgres(dataSource, pg =>
    {
        pg.DispatchDataSource = dispatchDataSource;
        pg.Layout = OutboxStorageLayout.SingleTable;
        pg.Completion = OutboxCompletion.DeleteMessage;
    })
    .UseRabbitMq(connection, rmq => rmq.Exchange = "events")
    .UseSystemTextJson(jsonOptions)
    .MapType<ProductAdded>(1)
    .AddDispatcher()
    .AddCleanup());
```

### 3.13 Options [V]

- `OutboxProcessorMaxParalleism` is misspelled in a public property (`OutboxOptions.cs:21`).
- `OutboxProcessorFrequencySeconds` is an `int` of seconds while every other duration is a `TimeSpan` (`:8`).
- Prefixes are inconsistent: `OutboxProcessorBatchSize` next to `ConcurrentBatches` and `BatchReadTimeout`.
- `RetryIntervals` is a settable `TimeSpan[]`.
- The cleanup period is a hidden function of the poll frequency (5.8).

A rename on this preview branch is cheap: `PollInterval`, `PublishParallelism`, `BatchSize`, `ConcurrentBatches`,
`CleanupInterval`, `CleanupBatchSize`.

---

## 4. Performance

### 4.1 Where the time goes

Per batch the dispatcher makes two database round trips (claim, then save plus COMMIT) and one broker confirm per
message, sixteen at a time by default. The repository's own numbers put a 100-row read at roughly 0.85 to 1.2 ms and
publish throughput at about 10.9k messages per second at parallelism 16 (experiment E3). Section 11 explains why those
figures are indicative only, but the ordering is not in doubt: broker confirms and the WAL flush on commit dominate, and
the completion `UPDATE` dominates WAL volume.

The consequence for this review: the dispatcher's C# has reached diminishing returns. The findings below are therefore
mostly about paths that were not optimised (the inbox, the default writer, wake-up latency), not about the dispatch
loop.

### 4.2 Wake-up latency when the dispatcher runs in its own process [V]

- `README.md:43` recommends running the dispatcher as its own deployment.
- A producer wakes the dispatcher through `IOutboxNotifier.SignalNewMessages()` after its commit
  (`Outbox/UnitOfWork/OutboxWriterLifetime.cs:33`). The notifier is an in-process channel
  (`Outbox/BackgroundService/OutboxNotifier.cs`), so in a separate deployment the signal reaches nobody.
- The dispatcher then depends on its poll timer: `TimeSpan.FromSeconds(_options.OutboxProcessorFrequencySeconds)`
  (`OutboxBackgroundService.cs:99`). The option is an `int` validated as greater than zero, so the shortest poll is one
  second and the default is five.
- Expected wait is half the interval: about 2.5 s by default, about 0.5 s at the minimum. Experiment E7 measured exactly
  this (p50 2.5 s) and 4.5 ms with LISTEN/NOTIFY.

Fixes, cheapest first:

1. Make the interval a `TimeSpan`. An empty claim is one probe of the partial fresh index plus a rollback, well under a
   millisecond, so polling every 100 to 250 ms is affordable.
2. Give the notifier a wait side (3.7) so a LISTEN/NOTIFY notifier can replace the in-process one.

The retry lane already uses a `TimeSpan` (`RetryPollInterval`), which makes the `int` on the fresh lane look like an
oversight.

### 4.3 Write path allocations [V]

Per unit of work on the Npgsql path, before any message:

| Object | Where |
|---|---|
| The unit of work | `NpgsqlOutboxUnitOfWorkProvider.cs:62-65` |
| `OutboxWriterLifetime` and its `SemaphoreSlim(1, 1)` | `OutboxWriterLifetime.cs:10` |
| `PoolingArrayBufferWriter<byte>` (the buffer itself is pooled) | `NpgsqlOutboxUnitOfWorkProvider.cs:54` |
| `List<OutboxContentMetadata>` and its growth arrays (`Compatibility` and `Copy` writers) | `NpgsqlOutboxUnitOfWork.cs:25` |

Findings:

1. **The default writer allocates the most.** `OutboxWriterMode.Compatibility` creates, for every message, an
   `NpgsqlBatchCommand` and three to five `NpgsqlParameter<T>` objects (`NpgsqlOutboxUnitOfWork.cs:79-93`), and calls
   `batch.PrepareAsync` on every commit (`:96`). The `Array` writer rents one pooled `NpgsqlArrayWriteBuffer` whose lists
   and command are reused, so a warm commit creates no per-message objects. On a branch named
   `perf/dispatch-allocations` the default should be the writer that allocates least, unless a benchmark that survives
   section 11 says otherwise.
2. **A semaphore per unit of work.** `OutboxWriterLifetime.Operation` serialises `CommitAsync` against `DisposeAsync` in
   all three unit-of-work classes. A unit of work is single-threaded by contract, as an EF `DbContext` is, and the
   `Interlocked` state machine in the same class already rejects use after commit or dispose. The semaphore is never
   disposed. Removing it deletes the `WaitAsync`/`try`/`finally`/`Release` wrapper from six methods.
3. **The EF paths allocate an exact-size `byte[]` per message** (`EFCoreOutboxUnitOfWork.cs:56`,
   `OutboxSaveChangesInterceptor.cs:186`). A payload of 85,000 bytes or more goes to the large object heap, once per
   message. EF needs an array for the entity property, so this cannot be pooled; the README should say that large
   payloads belong on the Npgsql writers.
4. **The ambient interceptor API costs three objects and an `ExecutionContext` copy per message.**
   `AddPendingMessage(message)` creates an `OutboxPendingMessage`, a `PendingMessage` and an `AmbientNode`, then writes
   an `AsyncLocal` (`OutboxSaveChangesInterceptor.cs:52-57`). Every write to an `AsyncLocal` replaces the flow's
   `ExecutionContext`, and from then on each `await` in that flow captures and restores a non-default context. At save
   time it adds a `SaveAttempt`, two lists and a temporary `List<PendingMessage>` to reverse the linked list
   (`:160-171`).

### 4.4 The inbox is the unoptimised hot path [V]

Every consumed message runs this sequence (`Inbox/InboxConsumer.cs:24-65`, `NpgsqlInboxRepository.cs:27-65`):

1. `messageId.ToString()` (a 36-character string) and a closure plus delegate for the processing lambda.
2. `OpenConnectionAsync`, `BeginTransactionAsync`.
3. A new `NpgsqlCommand` and three new `NpgsqlParameter<T>` objects.
4. An unprepared `INSERT ... ON CONFLICT DO NOTHING`. Unless the data source sets `Max Auto Prepare`, the server parses
   and plans it on every delivery.
5. The handler, then `COMMIT`.

The EF repository goes through `ExecuteSqlInterpolatedAsync` (`EFCoreInboxRepository.cs:42-46`), which builds a command
through EF's raw SQL pipeline each time.

Compare this with the dispatch path, where commands are pooled, bound per batch and prepared once per physical
connection. The inbox runs once per message on every consumer, the dispatch read once per hundred messages. The handover
already lists "inbox `message_id` uuid + pooled inbox command" as a planned track; this review ranks it above further
work on the dispatch path. The schema side is in 5.3.

Fix: reuse `NpgsqlCommandPool` and `EnsurePreparedAsync` for the insert, bind a `uuid` parameter instead of text, and
let the column default supply the time.

### 4.5 Dispatcher hot path: what is fine, and the small items [V]

Fine as is, listed so the questions are closed:

- Three `CancellationTokenSource` objects per batch, about 450 bytes, documented with a `ponytail:` comment
  (`OutboxDispatcher.cs:68-72`).
- The message list is read through `IReadOnlyList<OutboxStoredMessage>`, so each `batch[i]` is an interface call that
  builds a struct of about 72 bytes; the failure path does it three times per message (`:120-121`). This is tens of
  nanoseconds against a confirm that takes about a hundred microseconds.
- `RequireOwned` sorts two spans of ids on every save (`NpgsqlOutboxReadBatch.cs:90-111`). Microseconds per batch, and
  it protects a public contract that the SQL guard alone does not (an id that exists but belongs to another batch).
- `OutboxPipeline.DrainAsync` allocates a closure, a `Lock`, a `Task[]` and the lane state machines per drain, not per
  message.

Small items worth a line each:

1. **Error text is processed twice.** `OutboxErrorText.Describe` caps the text at 2048 characters
   (`OutboxErrorText.cs:12-16`); `ForStorage` caps it again and then round-trips it through UTF-8 bytes to remove lone
   surrogates (`:22-27`), which allocates a byte array and a new string for every failure. During a mass failure that
   is several kilobytes of garbage per failed message. Scan for surrogates first and re-encode only when one is found.
2. **`PoolingAsyncValueTaskMethodBuilder` is applied to 36 methods, about 20 of them cold**: `GetDeadLettersAsync`,
   `ReplayAsync`, `GetOldestPendingAsync`, `GetBacklogAsync`, both `PurgeAsync` methods, `CleanupAsync`,
   `RabbitMqOutboxPublisher.CreateAsync`, `ReplaceClosedChannelAsync`, the unit-of-work and inbox `DisposeAsync`
   methods and `DrainAsync`. Pooling builders make the returned `ValueTask` strictly single-await and keep
   state-machine boxes cached per core; on cold paths they buy nothing. Keep them on the per-batch and per-message
   methods (`ReadBatchAsync`, `ReadMessagesAsync`, `SaveAsync`, `DispatchAsync`, `PublishAtAsync`, the publisher's
   `PublishAsync` and `SendAsync`).
3. **Six attributes are separated from their method by a blank line**: `EFCoreInboxRepository.cs:72`,
   `NpgsqlInboxRepository.cs:84`, `RabbitMqOutboxPublisher.cs:79`, `EFCoreOutboxUnitOfWork.cs:85`,
   `EFCoreOutboxUnitOfWorkProvider.cs:34`, `NpgsqlArrayOutboxUnitOfWork.cs:84`. They still apply, but they read as
   belonging to the previous member.
4. **[H] One stream per row.** `ReadMessagesAsync` calls `reader.GetStream(4)` for every row
   (`NpgsqlOutboxStore.cs:186-187`). If Npgsql allocates a stream object per call, reading with `GetBytes` straight
   into the slab avoids it for rows already in the read buffer. The existing allocation test can answer this in a few
   minutes.

### 4.6 Publisher [V unless marked]

1. **Per-message strings.** `Properties.MessageId = id.ToString("D")` (`RabbitMqConfirmedChannel.cs:198`, about 96
   bytes, documented as deliberate); `message.TypeId.ToString(CultureInfo.InvariantCulture)`
   (`RabbitMqOutboxPublisher.cs:218`), which the runtime caches only for small values, so larger type ids allocate on
   every send; and the correlation id string (`RabbitMqConfirmedChannel.cs:203`). The type string can be cached beside
   the routing key in the existing `_routingKeys` dictionary.
2. **`object` locks.** `RabbitMqOutboxPublisher.cs:58` and `RabbitMqConfirmedChannel.cs:23` lock on `object` while
   `OutboxPipeline.DrainAsync` already uses `System.Threading.Lock`.
3. **One send at a time per channel** (`AsyncExclusiveLock`, `RabbitMqConfirmedChannel.cs:28`) and **publisher-wide
   isolation** during `PublishAloneAsync` (`RabbitMqOutboxPublisher.cs:134-138`). Both are documented with `ponytail:`
   comments and are acceptable ceilings.
4. **[H] The hand-written confirm tracking is the highest-risk code per byte saved.** `RabbitMqConfirmedChannel` (250
   lines) replaces the client's built-in publisher-confirmation tracking with a reference-counted, reusable
   `IValueTaskSource` (`ConfirmWaiter`, two owners, a settled flag, a cancellation registration that must be disposed
   before reuse). The reading found no defect in it. Its justification is an allocation saving per send, and the only
   end-to-end evidence would come from the publisher comparison, which section 11 rates as too weak to support timing
   conclusions. Keep it only if an equal-conditions run shows a throughput or pause-time gain, not just bytes per
   operation.

### 4.7 Cleanup and gauges [V]

1. **The purge loop re-parses its statement on every iteration.** `PurgeAsync` creates one `NpgsqlCommand` and executes
   it until a batch comes back short, without preparing it (`NpgsqlOutboxStore.cs:354-388`). At a thousand rows per
   statement a large backlog means thousands of parses of a multi-CTE statement. One `await command.PrepareAsync(ct)`
   before the loop fixes it.
2. **The gauge query counts every dead letter every five seconds, on every instance.**
   `(SELECT count(*) FROM outbox.outbox_messages WHERE failed_permanently_on_utc IS NOT NULL)`
   (`OutboxStorageLayout.cs:166`, `:278`). It is an index-only count, so it is cheap while dead letters are few. A
   poison storm that leaves a million dead letters for thirty days turns it into a million-entry scan per instance per
   refresh. Cap it: `SELECT count(*) FROM (SELECT 1 FROM ... LIMIT 10001) s` and report "10,000+".

### 4.8 Memory-management notes, by rule

The rule numbers are those of *Pro .NET Memory Management* (2nd edition).

| Rule | Status in this code |
|---|---|
| 5, 6 (measure first) | Followed in spirit, but the allocation tests cover only the synchronous dispatch path and one of them reads a process-wide counter (T2, T8) |
| 10 (avoid boxing) | Only on cold paths: `new KeyValuePair<string, object?>("outbox.type_id", ex.TypeId)` (`OutboxDispatcher.cs:262`) |
| 14 (no heap allocation in hot paths) | Met in dispatch. Not met in the default writer, the ambient interceptor and the inbox (4.3, 4.4) |
| 15 (avoid large-object allocations) | Met by the payload slab, which keeps up to 1 MiB per pooled batch. Not met on the EF paths for payloads of 85 KB or more |
| 16 (stack allocation) | `RequireOwned` uses up to 4 KB of stack in a synchronous leaf (`NpgsqlOutboxReadBatch.cs:87,95`); acceptable |
| 18 (avoid mid-life crisis) | Pooled batches, commands and waiters are long-lived by design. The per-batch `CancellationTokenSource` objects can be promoted during a 30 s broker stall, in negligible numbers |
| 21 (avoid leaks) | The pool retains at most `ConcurrentBatches + 1` batches, each up to about 1.07 MB, with no trimming when idle. Bounded and small (about 18 MB at the maximum of 16) |
| 23 (choose the GC mode consciously) | The BenchmarkDotNet classes force Server GC while every harness runs Workstation GC (B16) |
| 25, 26 (finalizers, explicit cleanup) | No finalizers. `SemaphoreSlim` in `OutboxWriterLifetime` is never disposed (harmless unless its wait handle is used) |

A detail on the slab: when a batch's payloads exceed 1 MiB the slab is returned after the batch
(`OutboxMessageBatch.cs:107`) and the next large batch grows it again from empty by doubling, copying what was read so
far each time. Remembering the last size as the initial capacity removes the regrowth.

### 4.9 Concurrency and lifetime observations [V]

1. **The poll loop is fire-and-forget.** `_ = PollAsync(stoppingToken)` (`OutboxBackgroundService.cs:32`). On shutdown
   `WaitForNextTickAsync` throws `OperationCanceledException` into a discarded task, which surfaces through
   `TaskScheduler.UnobservedTaskException` in hosts that log it. The loop also awaits the gauge query inline (`:103`);
   if the database hangs, the next poll signal waits for the command timeout (30 s by default). Await the task at
   shutdown and run the gauge refresh on its own timer or with its own time limit.
2. **Lanes mode clears the whole connection pool when one lane breaks.** `NpgsqlConnection.ClearPool(lane.Connection)`
   (`NpgsqlLaneOutboxStore.cs:67`). When no separate `dispatchDataSource` is given, the store shares the business data
   source (`ServiceCollectionExtensions.cs:107`), so one killed dispatch backend closes the application's idle business
   connections too.
3. **`UseOutboxDispatchSettings` overwrites pool sizes and keepalive unconditionally**; only `ApplicationName` respects
   an existing value (`NpgsqlOutboxDataSourceExtensions.cs:33-40`).
4. **An experiment switch lives in the production store.** `internal bool GenericPlans { get; set; }` is documented as
   "E12's `-gen` arm only" (`NpgsqlOutboxStore.cs:121-125`).
5. **`GuardAsync` treats SQLSTATE `XX000` as "another instance dropped the partition"**
   (`OutboxPartitioning.cs:499-502`). `XX000` is PostgreSQL's generic internal error; catching it can hide a real
   internal fault.
6. **`CatalogAsync` retries on `42P01` up to five times with no delay** (`OutboxPartitioning.cs:402-409`).
7. **The ambient interceptor writes an `AsyncLocal` from inside EF's asynchronous save**
   (`OutboxSaveChangesInterceptor.cs:240`). A change made inside an `async` method does not flow back to its caller, so
   on the asynchronous path that trim has no effect on the caller's list. The design copes with it (consumed nodes are
   skipped later through `IsConsumed`), but it is an example of what the ambient API costs in reasoning.
8. **`AddInboxServices()` shares the application's scoped `OutboxDbContext`**, and a failed attempt calls
   `ChangeTracker.Clear()` on it (`EFCoreInboxRepository.cs:87-88`), which drops everything the scope was tracking.
9. **No `ConfigureAwait(false)` anywhere in the library** (zero occurrences; CA2007 is disabled in `.editorconfig`).
   This is a recorded house rule. It is safe in hosts without a synchronization context (ASP.NET Core, workers). The
   README should say the library is not meant to be awaited from a UI thread or classic ASP.NET.

---

## 5. PostgreSQL schema and queries

### 5.1 What the schema gets right [V]

- Time-ordered `uuid` primary key and no separate time column; the enqueue time is derived from the id.
- Two partial lane indexes (`IX_outbox_messages_fresh (id)`, `IX_outbox_messages_due (next_retry_at, id)`) so neither
  claim walks the other's rows, and a partial dead-letter index.
- No foreign keys on the churn tables.
- Columns ordered by alignment (`Outbox/Database/OutboxMessageEntity.cs:76-77`).
- Churn-table storage parameters: `vacuum_truncate = off`, autovacuum by row count, no cost delay.
- `FOR NO KEY UPDATE SKIP LOCKED` and `statement_timestamp()` in the due predicate, both with the reasoning recorded.

### 5.2 Outbox table [V unless marked]

1. **The default completion mode rewrites the whole row.** `MarkProcessed` sets `processed_on_utc`, which appears in the
   predicates of the partial indexes, so the update can never be HOT. PostgreSQL writes a new row version, including an
   inline payload, and a new primary-key entry. The repository's experiment E4 measured 35 to 47% less WAL with
   delete-on-complete at 512-byte payloads, and the benchmark review considers that WAL figure credible because WAL
   volume is nearly deterministic. For a queue table, deleting on completion is the structurally cheaper default;
   keeping processed history could be the opt-in. This is a product decision.
2. **The error cap does not meet its stated goal.** `OutboxErrorText.MaxLength` is 2048 characters, with the comment
   "short enough not to be TOASTed" (`OutboxErrorText.cs:7-9`). The TOAST threshold is about 2 KB for the whole row. A
   2048-character ASCII error plus the row header is already above it, and a non-ASCII error can be up to four bytes
   per character. A cap near 1,500 bytes, measured in UTF-8 bytes, meets the intent.
3. **`traceparent` is stored as 55 characters of text** on every traced row. Stored as trace id, span id and flags it
   would be 25 bytes. Optional; it matters most for small payloads under the Split layout.
4. **Mixed CLR types for `timestamptz` columns on one entity**: `DateTime? ProcessedOnUtc`,
   `DateTimeOffset? NextRetryAt`, `DateTime? FailedPermanentlyOnUtc` (`OutboxMessageEntity.cs:22-26`).
5. **Inconsistent naming**: `processed_on_utc` and `failed_permanently_on_utc` beside `next_retry_at`. A `timestamptz`
   is an absolute instant, so the `_utc` suffix adds nothing.
6. **`outbox_message_types` is dead weight** (3.9).

### 5.3 Inbox table [V; sizes are estimates]

```sql
CREATE TABLE outbox.inbox_messages (
    processed_on_utc timestamptz NOT NULL,
    message_id text NOT NULL,
    consumer_type text NOT NULL,
    CONSTRAINT "PK_inbox_messages" PRIMARY KEY (message_id, consumer_type),
    CONSTRAINT "CK_inbox_messages_message_id_not_empty" CHECK (message_id <> '00000000-0000-0000-0000-000000000000')
);
CREATE INDEX "IX_inbox_messages_processed" ON outbox.inbox_messages (processed_on_utc);
```

1. **A `uuid` is stored as 36 characters of text**, and the check constraint compares text to a zero-uuid string.
2. **`consumer_type` holds the consumer's full type name** (`InboxConsumer.cs:78-82`) in every row and again in every
   primary-key entry.
3. **The primary key compares text under the database's default collation.** Collation-aware comparisons are slower
   than byte comparisons. A `uuid` column avoids the question; if the column stays text it should be `COLLATE "C"`.
4. **A B-tree on `processed_on_utc`** supports only the purge. The column is correlated with insertion order, so a BRIN
   index does the same job at a tiny fraction of the size.
5. **Retention deletes row by row** for a default of thirty days (`OutboxLayoutSql.InboxPurgeSql`). At volume this is a
   steady stream of deletes and vacuum work; daily partitions dropped whole would remove it.
6. **The table lives in the `outbox` schema.**

Rough size per row, assuming a 60-character consumer type name: about 140 bytes of heap plus about 115 bytes of
primary-key entry plus about 24 bytes in the time index, so about 280 bytes. With `uuid`, an `integer` consumer id and a
BRIN index it is about 60 bytes of heap plus about 36 bytes of key, so about 100 bytes. At 1,000 messages per second and
thirty days of retention (2.6 billion rows) that is roughly 725 GB against 260 GB. The inbox is the largest table in a
busy deployment and the least tuned.

Proposed shape:

```sql
CREATE TABLE outbox.inbox_messages (
    processed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    message_id   uuid        NOT NULL,
    consumer_id  integer     NOT NULL,
    CONSTRAINT "PK_inbox_messages" PRIMARY KEY (message_id, consumer_id),
    CONSTRAINT "CK_inbox_messages_message_id_not_empty" CHECK (message_id <> '00000000-0000-0000-0000-000000000000'::uuid)
);
CREATE INDEX "IX_inbox_messages_processed" ON outbox.inbox_messages USING brin (processed_at);
```

`consumer_id` can be a stable hash of the type name or a row in a small lookup table. Daily range partitions on
`processed_at` are a second step; they require the partition key in the primary key.

### 5.4 Queries [V]

| Query | Observation |
|---|---|
| Fresh and due claims | Correct shape. With `ConcurrentBatches` lanes each claim walks past the rows the other lanes hold locked (up to 15 x batch size heap visits at the maximum); acceptable. During any long transaction the index entries of completed rows cannot be marked dead, so every claim re-walks them; this is the known vacuum-horizon risk (5.7) |
| Save | The row-count guard raises division by zero (`1 / CASE WHEN count(*) = cardinality(...) THEN 1 ELSE 0 END`) so the `COMMIT` later in the same command never runs, and the client maps SQLSTATE 22012 to an `InvalidOperationException` (`NpgsqlOutboxReadBatch.cs:72-75`). It works and it is documented, but it is control flow through an arithmetic error |
| Backlog gauge | Unbounded dead-letter count (4.7) |
| Purge | Unprepared loop (4.7). Each run starts its keyset walk at the zero uuid. Batch size fixed at 1000 |
| Replay | One id per call, three to four round trips (3.3) |
| Dead letters | No cursor (3.3) |
| Inbox purge | Deletes by `ctid` from a `MATERIALIZED` pick with `FOR UPDATE SKIP LOCKED`; fine |

### 5.5 The Split layout can silently run without its fresh-lane index [V]

EF cannot express the Split layout's fresh index or remove the linking foreign key it generates, so
`OutboxSchema.PostCreateSql` exists to finish the schema (`Outbox/Storage/OutboxSchema.cs:5-10,59-66`). The shipped
migrations run it. A database created by `EnsureCreated`, or by a bring-your-own context's own migrations, does not,
unless the user remembers to.

Without it:

- `IX_outbox_message_state_fresh` is missing. The fresh claim (`WHERE processed_on_utc IS NULL AND ... ORDER BY id LIMIT n`)
  then walks the state table's primary key from the oldest id through every processed row. Cost grows with history, and
  nothing fails.
- The foreign key from state to records stays, adding a `KEY SHARE` lock per insert and an ordering dependency the
  delete statements were written to avoid.

The startup check (`NpgsqlOutboxStore.CheckSchemaAsync`, `:310-343`) verifies partitioning only. One more catalog query
there (`to_regclass('outbox."IX_outbox_message_state_fresh"')` and the absence of the foreign key) turns a silent
performance cliff into a startup error.

### 5.6 Partitioning [V unless marked]

`Outbox/Storage/OutboxPartitioning.cs` is 623 lines: about 130 lines of PL/pgSQL embedded as a C# string, a builder for
the enabling script, and a C# state machine for maintenance.

1. **Bounds are read by parsing `pg_node_tree` text with a regular expression.** `outbox.uuid_constant(expr pg_node_tree, n)`
   matches `:consttype 2950 ... :constvalue 16 [ ... ]` in the text form of a stored check constraint and rebuilds the
   uuid from the printed bytes (`:64-70`). That text format is an internal representation, not an interface, and it is
   not guaranteed to stay the same between major versions. If it changes, the function returns NULL bounds and
   maintenance misbehaves without an error. A small table written by `create_partitions`
   (`part regclass, lo uuid, hi uuid`) removes the parsing entirely and is trivially queryable.
2. **`MaintainAsync` is a two-table, four-state machine with a `goto`** (`:311-396`, `goto finish` at `:358`), a mutable
   `Pair` class, and status strings returned from SQL and compared in C# (`"dropped"`, `"reattached"`, `:371-372`).
3. **Five SQLSTATEs are tolerated as "skip this step"** (`:600-606`), plus `XX000` in `GuardAsync` (4.9).
4. **Templating by string replacement**: `.Replace("RECORDS_STORAGE", ...)` (`:181-182`) and the rule "contains no `{`
   or `}`" in two doc comments.
5. **[H] Every claim locks every partition.** The property comment says so: "Each claim locks every partition and its
   indexes" (`:40-41`). The fresh claim has no id bound, so plan-time pruning cannot help. With 48 partitions and four
   indexes each that is a couple of hundred lock acquisitions per claim, far beyond the per-backend fast-path lock
   slots on PostgreSQL 17 and earlier, so they go through the shared lock manager. Under many dispatchers that is a
   contention point. E12 should measure claim latency against partition count before `MaxPartitions` gets a real value.
6. **`MaxPartitions` defaults to "48 until E12 sets it"** (`:40-43`): a tuning constant shipped before its experiment.
7. **Two features solve the same problem.** Partition dropping exists to avoid retention deletes.
   `OutboxCompletion.DeleteMessage` already removes those deletes for the price of about ten lines of SQL. Partitioning
   pays only for deployments that need processed history at high volume.

### 5.7 The transaction held across publishing [V, known]

The dispatch transaction stays open, with an assigned transaction id, while messages are published. In steady state
that is tens of milliseconds. During a broker stall it is up to `PublishBatchTimeout` (30 s by default), and for that
time vacuum cannot remove dead rows anywhere in the database. Experiment E2 measured it, and the handover names it as
the design's main operational risk. Nothing new to add except that the options doc should recommend a short
`PublishBatchTimeout` for busy databases and state the interaction with `idle_in_transaction_session_timeout` (which
`OutboxOptions.cs:66` already mentions).

### 5.8 Cleanup period is a hidden function of the poll frequency [V]

`OutboxPartitioning.CleanupPeriod` returns `max(OutboxProcessorFrequencySeconds * 60, 60)` seconds (`:245-246`). With
the default of 5 that is five minutes; the doc comment on `OutboxCleanupService` says "check every ~1 min by default"
(`Outbox/Cleanup/OutboxCleanupService.cs:13`). The partition validator also depends on it
(`Interval * Ahead >= MaxIdClockSkew + 2 cleanup periods`, `:254`), so changing the dispatcher's poll frequency changes
whether a partitioning configuration is valid. Give cleanup its own `TimeSpan` option.

### 5.9 [H] Primary-key fillfactor 100 with `MarkProcessed`

Both layouts set `fillfactor = 100` on the primary keys (`OutboxSchema.cs:56-64`). For an append-only, time-ordered key
that is right. Under the default `MarkProcessed`, though, each completion is a non-HOT update (5.2), and a non-HOT
update inserts a second primary-key entry for the same key next to the first.

- When the dispatcher keeps up, a row is completed while its leaf page is still the rightmost page, so the second entry
  simply fills that page sooner. No harm.
- Under a backlog, completions arrive after their leaf page has stopped being the rightmost page. That page was left
  100% full, so the second entry forces a 50/50 page split, with the WAL of a split, and leaves two half-full pages that
  are never refilled because the key range is in the past.

The expectation is extra WAL and index bloat on the primary key exactly when throughput matters, and no effect under
`DeleteMessage` or `DeleteState`. Measure with the E12 harness: `pgstatindex` leaf density and WAL bytes for the primary
key at fillfactor 100 against 70, with a backlog deep enough that completions lag inserts by more than one leaf page
(about 290 entries).

---

## 6. Modern C# usage

The project targets `net10.0` with nullable reference types and implicit usings on.

### 6.1 Used well [V]

Primary constructors, collection expressions, raw string literals for SQL, `required` and `init` members,
`readonly record struct` for small value types, static lambdas to avoid captures, the `ThrowIf*` guard helpers,
`TimeProvider` (including the `Task.Delay` and `PeriodicTimer` overloads that take one), `System.Threading.Lock`,
`Parallel.ForAsync`, bounded `Channel<T>`, `IValueTaskSource` with `ManualResetValueTaskSourceCore<T>`, source-generated
`[LoggerMessage]` methods, `[StackTraceHidden]` and `[DoesNotReturn]` throw helpers, property and list patterns,
`Guid.TryWriteBytes(span, bigEndian: true, ...)` for PostgreSQL byte order, `stackalloc` into spans.

### 6.2 Inconsistent or missing [V]

| # | Finding | Where | Suggested fix |
|---|---|---|---|
| 1 | Primary constructors in some classes, classic constructors with field-by-field assignment in their siblings | `NpgsqlOutboxUnitOfWork` (primary) against `NpgsqlArrayOutboxUnitOfWork.cs:35-51` (ten assignments); also `EFCoreOutboxUnitOfWork`, `EFCoreOutboxUnitOfWorkProvider`, `InboxConsumer`, `OutboxSaveChangesInterceptor`, `NpgsqlInboxRepository` | Pick one style per kind of class |
| 2 | File-scoped and block-scoped namespaces mixed | Block-scoped in `OutboxOptions.cs`, `ServiceCollectionExtensions.cs` (both), `OutboxCleanupService.cs`, the unit-of-work files, the interceptor, `Inbox/*`, `Outbox/Database/*`, `MessageTypeHelper.cs`, `OutboxLogger.cs`, the serializers | `csharp_style_namespace_declarations = file_scoped:warning` and one `dotnet format` |
| 3 | A hand-written 36-line readonly struct | `Outbox/UnitOfWork/Npgsql/OutboxContentMetadata.cs` | `readonly record struct`, as elsewhere |
| 4 | `object` used as a lock beside `Lock` | `RabbitMqOutboxPublisher.cs:58`, `RabbitMqConfirmedChannel.cs:23` | `System.Threading.Lock` |
| 5 | Status passed as strings from SQL to C# | `finish_partition` returns `'dropped'`, `'reattached'`, `'skipped'`; compared at `OutboxPartitioning.cs:371-372` | Map once to an enum at the reader |
| 6 | `goto` | `OutboxPartitioning.cs:358` | A `switch` over the pair of states (7.3) |
| 7 | Public mutable array and weakly typed public tuple list | `OutboxOptions.RetryIntervals` (`TimeSpan[]`); `OutboxSchema.ChurnStorageParameters` is `IReadOnlyList<(string Name, object Value)>` (`OutboxSchema.cs:20`) | `ImmutableArray<TimeSpan>`; make the parameter list internal |
| 8 | `DateTime` and `DateTimeOffset` mixed on public types | 3.2, 5.2 | `DateTimeOffset` everywhere public |
| 9 | Interface properties with setters | `IOutboxDbContext` declares three `DbSet<...> { get; set; }` (`OutboxDbContext.cs:8-12`) | `{ get; }` |
| 10 | Contracts enforced by throwing default members | `InboxConsumer.ConsumeMessage(T)`, `IInboxRepository.BeginProcessingAsync` (3.11) | `abstract` member; plain interface member |
| 11 | Static meter and gauges | 3.10 | `IMeterFactory`, instance state |
| 12 | Inconsistent visibility of hosted services | `OutboxCleanupService` is `public sealed`; `OutboxBackgroundService` and `OutboxRetryService` are `internal sealed` | All internal |
| 13 | Two orchestration entry points | `OutboxPipeline.DispatchAsync` is public and documented as not used by the worker ("The background worker uses a drain instead", `OutboxPipeline.cs:39`); `DrainAsync` is internal | Keep one public path |
| 14 | Misspelled identifiers | `OutboxProcessorMaxParalleism` (public), `demistifiedException` (`InboxConsumer.cs:55`), `_IdToTypeCache` (`MessageTypeHelper.cs:10`), file `SerailizeOutboxMessageBenchmark.cs` | Rename |

### 6.3 Build and analyzer configuration [V]

- `Directory.Packages.props:6-7` sets `AnalysisLevel=latest` and `AnalysisMode=All`, and adds ten analyzer packages as
  global references (Meziantou, three Roslynator packages, SonarAnalyzer, MassTransit, xunit, VS Threading, Serilog, EF
  Core). That is a serious setup, but:
  - **Nothing fails the build.** There is no `TreatWarningsAsErrors` and no `WarningsAsErrors` list. The warning count
    is unknown because nothing was built for this review.
  - **`.editorconfig` is 16 lines** and only turns five rules down. It carries no code-style rules, which is why
    findings 1 and 2 above can coexist.
  - **`xunit.analyzers` and `SerilogAnalyzer` are global**, so they are applied to the library project, which uses
    neither xunit nor Serilog.
- **`Princz.Outbox.csproj:42-128` holds nine pairs of `PackageVersion Update` and `PackageReference Update` blocks** for
  those analyzers, 86 lines that override the central versions inconsistently:

  | Analyzer | Central version | Version in the project file |
  |---|---|---|
  | Roslynator (three packages) | 4.14.0 | 4.15.0 |
  | Meziantou.Analyzer | 2.0.222 | 2.0.264 |
  | SonarAnalyzer.CSharp | 10.15.0.120848 | 10.17.0.131074 |
  | xunit.analyzers | 1.24.0 | 1.26.0 |
  | Microsoft.EntityFrameworkCore.Analyzers | 10.0.8 | 10.0.1 (a downgrade) |

  Central package management exists to prevent exactly this. Bump the versions in `Directory.Packages.props` and delete
  the blocks.
- `GeneratePackageOnBuild` is `true` (`:14`), so every build packs.
- `CS1591` is suppressed (`:19`) with a note that full XML documentation is a later milestone.

---

## 7. Complexity

### 7.1 The configuration matrix outruns the evidence [V]

| Axis | Values | Count |
|---|---|---|
| Storage layout | `SingleTable`, `Split` | 2 |
| Completion | `MarkProcessed`, `DeleteMessage`, `DeleteState` (Split only) | 5 valid layout and completion pairs |
| Partitioning | plain, partitioned | 2 |
| Dispatch connections | `Pooled`, `Lanes` | 2 |
| Dispatch-side combinations | | 20 |
| Write paths | `Compatibility`, `Array`, `Copy`, EF unit of work, interceptor (ambient), interceptor (context-bound) | 6 |
| `CommitWithInsert` | on or off for two of the writers | +2 |
| Publishers | RabbitMQ, MassTransit singleton, MassTransit scoped | 3 |
| Serializers | System.Text.Json, MemoryPack, MessagePack (plain or LZ4) | 3 to 4 |

Every statement in `OutboxLayoutSql` exists twice, and every dispatch test that matters has to run in both layouts (CI
runs the whole suite twice for this reason, T12).

The state of the evidence for the optional axes:

| Feature | What the repository itself says |
|---|---|
| Split layout | `README.md:46`: which layout suits which payload size "is decided by experiment E12, whose **results are pending**" |
| Partitioning | `OutboxPartitioning.cs:40-43`: `MaxPartitions` "Default 48 until E12 sets it" |
| Lanes | `OutboxDispatchConnections.cs:10-12`: "End to end against a local server it measured no faster than Pooled". The microbenchmark claim of 24 to 30% is an artifact (B1) |
| Three Npgsql writers | The writer comparison rests on three samples of twenty operations (section 11) |
| Hand-written confirm tracking | No equal-conditions end-to-end evidence (4.6) |

The usual order is experiment first, then the feature. Here the features are merged and the experiments are pending,
which means every later change pays the cost of the full matrix.

### 7.2 Hot spots [V]

| File | Lines | Why it is hard |
|---|---|---|
| `Outbox/Storage/OutboxPartitioning.cs` | 623 | Embedded PL/pgSQL, catalog parsing by regular expression, a state machine with `goto`, six tolerated SQLSTATEs, advisory locks, DETACH CONCURRENTLY and FINALIZE recovery (5.6) |
| `Outbox/Storage/NpgsqlOutboxStore.cs` | 433 | One abstract class with six jobs: dispatch read, administration queries, retention, partition-mode detection, the startup schema check, and connection cloning from an EF context |
| `Outbox/Storage/OutboxStorageLayout.cs` | 435 | Two parallel SQL sets of about a hundred lines each; a twenty-line comment is the contract between them |
| `EFCore/OutboxSaveChangesInterceptor.cs` | 320 | Claim, complete and release across a lock, `Interlocked`, an `AsyncLocal` linked list, a `ConditionalWeakTable` and pooled-context lease detection |
| `Outbox/BackgroundService/RabbitMqOutboxPublisher.cs` | 303 | An isolation gate built from three completion sources and a counter under a lock |
| `Outbox/BackgroundService/ServiceCollectionExtensions.cs` | 296 | Fourteen registration methods coordinated through marker singletons |
| `Outbox/BackgroundService/OutboxDispatcher.cs` | 287 | `DispatchAsync` is 133 lines (`:45-177`); `PublishAtAsync` has seven `catch` clauses |
| `Outbox/BackgroundService/RabbitMqConfirmedChannel.cs` | 250 | Reference-counted reusable waiters (4.6) |

### 7.3 Suggested decompositions

1. **Extract the outcome classification from `DispatchAsync` as a pure function.** Lines 95 to 134 turn the array of
   publish results into the success list, the failure list and four flags. As
   `static Classification Classify(ReadOnlySpan<PublishResult> outcomes, IReadOnlyList<OutboxStoredMessage> batch, OutboxReadLane lane, ...)`
   it can be tested with a table of cases and no database or broker. This is a behaviour-preserving refactor.
2. **Split `NpgsqlOutboxStore` by job**: dispatch (`ReadBatchAsync`), administration (dead letters, replay, backlog),
   retention (`PurgeAsync`), partition maintenance and the schema check. They share only `OpenAsync` and the layout SQL.
3. **Replace the partition `goto` with a decision function.** `MaintainAsync` decides, per partition suffix, among
   finalize, detach, finish and skip from two small enums. A function `Next(State guard, State other, bool expired)`
   returning an action enum makes the transitions a table.
4. **Generate the statements that differ only by table name.** `Complete`, `Retry`, `Replay`, `OldestPending` and
   `DeleteState`/`DeleteMessage` are textually identical between the layouts apart from `outbox.outbox_messages` and
   `outbox.outbox_message_state`. `Purge(table, column)` (`OutboxStorageLayout.cs:318-325`) already shows the pattern.

---

## 8. Maintainability

1. **Namespace names fight the framework.** The namespace `Princz.Outbox.Outbox.BackgroundService` shadows
   `Microsoft.Extensions.Hosting.BackgroundService`, so three classes have to write the base type fully qualified
   (`OutboxBackgroundService.cs:21`, `OutboxRetryService.cs:20`, `OutboxCleanupService.cs:20`). `Princz.Outbox.Outbox`
   stutters. `OutboxLogger` lives in the `Utils` folder under the namespace `Princz.Outbox.Logging`. Suggested:
   `Princz.Outbox.Dispatch`, `.Storage`, `.Writing`, `.Inbox`, `.Serialization`. Renaming public namespaces is a
   source-breaking change. [V]
2. **Documents go stale within a day.** `docs/` holds 62 tracked files, including a 1,537-line design document and
   several handovers. `docs/handover-2026-11-09.md` describes commit `1189479`, says 314 of 315 tests pass and says the
   retry lane is "not in the library yet". HEAD is fifteen commits later with the retry lane, the Split layout and
   partitioning merged. Keep one living status page, or keep handovers out of the repository. [V]
3. **Results and logs are in version control.** 237 tracked files match `results/`, `*.log`, `runs-2026*` or
   `graphify-out/`, including about nine thousand lines of BenchmarkDotNet logs under `docs/performance/runs-2026-11-08/`
   and results the comparison README itself calls not comparable. The untracked `BenchmarkDotNet.Artifacts/` and
   experiment `raw/` directories are not in `.gitignore`, so they clutter `git status`. [V]
4. **Code that only builds against a retired baseline** sits beside current code: the CommandPool integration and its
   tests, and (per the benchmark pass) `benchmarks/Outbox.DispatchComparison` and `Outbox.StreamingComparison`. Move it
   to an archive branch. [V for CommandPool, A for the two harnesses]
5. **The sample application is the unmodified web API template.** `Princz.Outbox.SampleApplication/Program.cs` is 43
   lines of weather forecast and contains no reference to the outbox. A real sample would also catch the registration
   gaps in the README (3.9). [V]
6. **The README does not explain type registration**, which is the first thing a new user trips over (3.9). [V]
7. **Code comments cite experiments and document revisions**: "E12's `-gen` arm only (design 4.12 rule 4)"
   (`NpgsqlOutboxStore.cs:122`), "REVISION 6" (`OutboxPartitioning.cs:125`, `OutboxMessageEntity.cs:172`). These
   references rot when the documents move. State the reason in the comment and leave the history to git. [V]
8. **Five `InternalsVisibleTo` grants**, three of them to benchmark harnesses (`Global.cs:3-7`). Harnesses that need
   internals measure something a user cannot reach. [V]
9. **Version strings disagree**: package `1.2.0-preview.1`, meter and activity source `"1.0.0"`. [V]
10. **Positive:** comments explain why, deliberate ceilings are marked with `ponytail:` (twelve in the library), SQL
    statements carry their locking and ordering rationale, and public options carry measured guidance. [V]

---

## 9. Over-engineering audit

One line per finding, largest cut first. Tags: `delete` (dead code or speculative feature), `stdlib` (the standard
library ships it), `native` (the platform or dependency already does it), `yagni` (abstraction or option ahead of
need), `shrink` (same logic, fewer lines). Correctness and performance are out of scope here; they are in the sections
above. Line counts are estimates.

- `yagni:` id-range partitioning before E12 has results; `DeleteMessage` already removes retention deletes. Park it on a branch until an experiment needs it. [`Outbox/Storage/OutboxPartitioning.cs`, store hooks, `OutboxSchemaCheck.cs`, DI; about 720 lines] (conditional)
- `yagni:` three Npgsql writers behind two booleans and an enum. Keep the one a sound benchmark picks. [`Outbox/UnitOfWork/Npgsql/`, `Insert`/`Copy` SQL; about 280 lines] (conditional)
- `native:` hand-written publisher-confirm tracking. RabbitMQ.Client 7 tracks confirms when `publisherConfirmationTrackingEnabled` is true. [`RabbitMqConfirmedChannel.cs`; about 250 lines] (conditional on an end-to-end measurement)
- `delete:` the Lanes store, `IOutboxDispatchSession` and `OutboxDispatchConnections`; its own doc says no end-to-end gain. One sealed pooled store. [`NpgsqlLaneOutboxStore.cs`, base-class split, DI branches; about 200 lines]
- `delete:` the ambient `AddPendingMessage` overloads; the doc already says to prefer the context-bound ones. Removes the `AsyncLocal`, the linked list and half the claim logic. [`EFCore/OutboxSaveChangesInterceptor.cs`; about 100 lines]
- `delete:` nine analyzer `Update` blocks. Bump the central versions. [`Princz.Outbox.csproj:42-128`; 86 lines]
- `delete:` the foreign-key index convention for a foreign key that no longer exists ("The outbox tables have no foreign keys, so this is a safety net"), and with it the rule that bring-your-own contexts must call `AddOutboxConventions`. [`Outbox/Database/OutboxModelConventions.cs`; 85 lines]
- `shrink:` `Complete`, `Retry`, `Replay`, `OldestPending` and the delete statements differ between layouts only by table name. Generate them as `Purge(table, column)` already is. [`Outbox/Storage/OutboxStorageLayout.cs`; about 60 lines]
- `delete:` the sample application, or replace it with a real one. [`Princz.Outbox.SampleApplication/`; 43 lines plus project]
- `delete:` the `outbox_message_types` entity, both `DbSet` declarations and the table, or make it the registry's source. [`Outbox/Database/OutboxMessageEntityType.cs`, `OutboxDbContext.cs`; about 40 lines]
- `delete:` `singleDispatcher` (exists only to throw), `AddOutboxCleanupService<T>`, `IOutboxStore.GetOldestPendingAsync`, `OutboxConstants` (no references), `MessageTypeHelper.ClearCache`, `NpgsqlInboxRepository`'s `IDisposable`, `GenericPlans`. [about 40 lines]
- `stdlib:` five marker records carrying configuration through DI. `IOptions<T>` with validation. [`ServiceCollectionExtensions.cs`, `OutboxPartitioning.cs:619-622`; about 30 lines]
- `yagni:` a `SemaphoreSlim` per unit of work guarding misuse the state machine already rejects. [`OutboxWriterLifetime.cs` and six methods; about 30 lines]
- `yagni:` `OutboxMessageBatch.CopyFrom` and the non-reusable mode, used only by tests and the stale integration. [`Outbox/Storage/OutboxMessageBatch.cs`; about 30 lines]
- `yagni:` `IOutboxNotifier` has one implementation and no wait side. Complete it (3.7) or drop it. [`IOutboxNotifier.cs`]
- `delete:` about twenty `[AsyncMethodBuilder]` attributes on cold methods (4.5).
- `delete:` `Polly.Core` (no references in the library) and `Ben.Demystifier` (one log line). [`Princz.Outbox.csproj:23,39`]
- `stdlib:` `DotNext.Threading` is referenced for one `AsyncExclusiveLock`. `SemaphoreSlim(1, 1)`. [`RabbitMqConfirmedChannel.cs:28`]
- `native:` `MassTransit.RabbitMQ` where `MassTransit` suffices; MemoryPack belongs in an integration project like MessagePack. [`Princz.Outbox.csproj:28,30`]

net: about -745 lines firm, up to about -2,000 (a quarter of the library) with the three conditional items; -3
dependencies removed and 2 moved out of the core.

---

## 10. Tests

Scope: `Princz.Outbox.Test/` (36 files under `TestCases`, about 25 read in full), `TestUtils`, the CommandPool tests and
`.github/workflows/tests.yml`. Nothing was run, so every flakiness statement is a reading of the code.

**Verdict.** The store, row-lock ownership, the dispatcher's outcome classification, partition maintenance and the
RabbitMQ failure modes are covered against real PostgreSQL and RabbitMQ in both layouts. The retry schedule, the read
and save time limits and hosted-service shutdown are not. The suite stays green because it runs fully serial, in
Release, with no timeouts: process-wide allocation and metric assertions, wall-clock bounds and waits that cannot be
cancelled will flake or hang once parallelism, a Debug build or a slow runner is involved. The replaceable parts have
no contract suite that a third-party implementation could run.

### 10.1 Findings, most severe first

**T1 [S] High. The retry schedule is never asserted.** Every assertion on `next_retry_at` is `NotNull` or `Null`
(`OutboxStoreContractTests.cs:167,202`, `OutboxDispatcherContractTests.cs:83,371`), and tests force the column into the
past with raw SQL (`OutboxDispatchContractTests.cs:66`). The delay selection at `NpgsqlOutboxCommands.cs:116` could be
off by one, or always pick the first interval, and the suite would stay green. This is why finding 3.2 item 2 (the last
interval is never waited) has no test on either side. Add a store test with distinct intervals (1 minute, 10 minutes, 1
hour) that asserts `next_retry_at - now()` for each retry count within a tolerance, plus the last-interval case.

**T2 [S] High, flaky. A process-wide allocation assertion.** `OutboxLayoutTests.cs:416`
(`SteadyStateReadAndSave_AllocatesTheSameInBothLayouts`) compares `GC.GetTotalAllocatedBytes(precise: true)` (`:454`,
`:461`) across real asynchronous Npgsql I/O with a 3% tolerance. Its own comment puts that at about 120 bytes against
80 bytes of observed noise. Any background thread counts, including the undisposed MassTransit harnesses of T13. Delete
it and rely on the allocation gate in `benchmarks.yml`, or measure at least a thousand batches and assert one-sided
with a few hundred bytes of slack.

**T3 [S] High. The CommandPool tests test a frozen copy of the library.**
`integrations/Princz.Outbox.CommandPool/tests/CommandPoolOutboxStoreTests.cs` exercises the retired lease API against
the library at a pinned commit (`benchmarks/LeasedBaseline.props`). The project is not in `Princz.Outbox.sln` and is
not run by `tests.yml`, so it says nothing about this branch. It also hand-copies store-contract cases and hard-codes
`TRUNCATE outbox.outbox_messages`. Port the adapter to `ReadBatchAsync` and run the shared contract suite (T4), or
delete the adapter and its tests.

**T4 [A] High. There is no contract suite a third-party implementation can run.**
- The store "contract" factory is `private protected abstract NpgsqlOutboxStore CreateStore(NpgsqlDataSource, OutboxCompletion)`
  (`OutboxStoreContractTests.cs:16`), bound to the layout fixtures, EF seeding (`:28`), raw SQL on the state table
  (`:100`, `:130`), `PurgeAsync` and casts to `NpgsqlOutboxReadBatch` (`:406`).
- It lives in a test project that is not packed, while the README documents custom `IOutboxStore` implementations.
- `IOutboxPublisher`, `IOutboxSerializer` and `IInboxRepository` have no shared suite. The publishers share one ad-hoc
  loop (`RabbitMqOutboxPublisherTests.cs:860`), and the inbox tests use a `bool directNpgsql` switch
  (`InboxProcessingTests.cs:37`).

Extract `OutboxStoreContract<TFixture>` with `CreateAsync`, `SeedAsync`, `MakeDueAsync` and `ReadRowAsync` hooks that
use only public types, ship it as `Princz.Outbox.Testing`, and derive the Pooled, Lanes and any external store suites
from it. Do the same for the publisher and the serializer.

**T5 [S] High. Regressions hang instead of failing.**
- `OutboxRowLockOwnershipTests.cs:74` checks "must not wait" with a stopwatch after a `ReadBatchAsync` that cannot be
  cancelled. Without `SKIP LOCKED` it blocks forever.
- The same shape appears at `OutboxDispatcherContractTests.cs:66,103`, `OutboxRowLockOwnershipTests.cs:276`,
  `OutboxDrainAndMetricsTests.cs:85` and `OutboxPartitioningTests.cs:663`.
- No test has `[Fact(Timeout = ...)]`, and `tests.yml` has no `--blame-hang`, so a hang costs the thirty-minute job
  timeout and names no test.

Pass a ten-second cancellation token (or `.WaitAsync(TimeSpan)`) to every awaited read and dispatch, and add
`--blame-hang-timeout 5m --blame-hang-dump-type none` to the CI test command.

**T6 [A] Medium. A test that passes without the thing it tests.** `OutboxSignalWakeupTests.cs:68`
(`SignalWakeup_TriggersProcessorWithinThreshold`) commits its message before the service starts (`:35`), and
`OutboxBackgroundService.ExecuteAsync` signals itself at startup (`OutboxBackgroundService.cs:33`). Delete it
(`OutboxWorkerRegressionTests.cs:109,251` cover the behaviour), or wait for an idle read before inserting and
signalling.

**T7 [A] Medium, flaky. A wall-clock bound around DDL.** `OutboxPartitioningTests.cs:665` asserts
`watch.Elapsed < 1 s` around partition create and attach on a shared runner. A real block would hang, not exceed one
second. Use `SET lock_timeout` or a cancellation token on the purge and assert that it completes.

**T8 [S] Medium. An absolute allocation bound.** `OutboxDispatcherAllocationTests.cs:134` asserts
`perBatch <= 512` against about 448 bytes measured.
- A runtime servicing update that adds more than 64 bytes per batch fails it with no library change.
- The handover records that this test fails under a Debug build (12.9 to 16.9 KB against the 512-byte limit), where
  asynchronous state machines are classes. CI passes because it builds Release.
- It covers only the synchronous path (parallelism 1, a publisher that completes synchronously, a fake store). The
  `Parallel.ForAsync` path and real suspension have no guard.
- The mechanics are sound: per-thread counter (`:122`, `:129`), fifty warm-up iterations, synchronous completion
  asserted.

Assert relatively (a 100-message batch minus a 1-message batch is at most about 100 bytes), skip unless Release, and
leave absolute numbers to BenchmarkDotNet.

**T9 [S] Medium. Shutdown and time limits have no test.**
- `BatchReadTimeout` appears in tests only inside options validation (`OutboxPartitioningTests.cs:135,162`). The path
  that turns it into a `TimeoutException` (`OutboxDispatcher.cs:228-231`) is not exercised.
- `SaveTimeout` and `OutcomeGracePeriod` (`OutboxDispatcher.cs:139-140`) have no references in tests.
- `StopAsync` appears only in cleanup code, never as the thing under assertion.

Add: a host stop while the save is blocked by `LOCK TABLE` (the outcome is saved within the grace period, otherwise
rolled back and redelivered); a read blocked past `BatchReadTimeout`; `OutboxBackgroundService.StopAsync` with a gated
publisher.

**T10 [S] Medium. The suite is forced serial by process-global state.** `Princz.Outbox.Test/xunit.runner.json` sets
`parallelizeTestCollections` to `false`, and nothing documents why. The causes:
- Exact-count assertions on the static meter (`OutboxDrainAndMetricsTests.cs:208-212,225-227`).
- `Assert.False(ActivitySource.HasListeners())` as a precondition (`OutboxIntegrationBundleTests.cs:131`).
- Static gauge reads (`OutboxOldestPendingAgeTests.cs:25,37`).
- Static consumer counters (`InboxIdempotencyTests.cs:30,44,58,74`).
- The static `MessageTypeHelper` (`TestUtils/TestDataFactory.cs:70`).
- `TestUtils/ParallelTestHelper.cs:9` (a semaphore of four) is dead code under this setting.

This is the test-side cost of findings 3.9 and 3.10. Put the global-state tests in one collection with
`DisableParallelization = true`, filter listeners by a per-test tag, then enable collection parallelism and delete the
semaphore.

**T11 [S for the builder count, A for the totals] Medium. Dozens of containers per run, started serially.** There are
ten `PostgreSqlBuilder`/`RabbitMqBuilder` construction sites; the test pass estimates about 37 PostgreSQL and 9
RabbitMQ container starts per run.
- `NpgsqlCommandReuseTests.cs:17` starts a container per test and runs a migration no test needs (`:24`).
- `OutboxStorageRegressionTests.cs:17,37,61` start a new container inside a class that already has one.
- `RabbitMqOutboxPublisherTests.cs:554,591,660,692,733,771,811` start a broker per test beside an existing fixture;
  only `:847` needs its own.
- The schema is rebuilt per test in `OutboxContentColumnsTests.cs:36-39`, `OutboxPartitioningTests.cs:241` and
  `OutboxPhysicalSchemaTests.cs:40`.

Use one PostgreSQL and one RabbitMQ container per assembly, a database per class through
`CREATE DATABASE x TEMPLATE migrated_<layout>`, and a virtual host or exclusive queue per broker test.

**T12 [A] Medium. The layout matrix runs the whole suite twice.** `tests.yml:17` runs every test for `SingleTable` and
`Split`, but only suites that read `TestLayout.Current` differ; twelve layout-based suites and the internally
parameterised partitioning, schema and content-column suites already run both layouts in each job. There is no trait
or filter, no coverage collection, no NuGet cache and no `concurrency` cancellation. Image tags float
(`postgres:17-alpine` in `TestUtils/PostgreSql/DbInDocker.cs:20`, `rabbitmq:4-alpine` in
`RabbitMqOutboxPublisherTests.cs:27`) while tests depend on broker defaults and on PostgreSQL's `indexdef` text. Tag
the environment-driven suites, run everything in one job and only those in the other, pin image digests, add coverage.

**T13 [A] Medium. Service providers and harnesses are never disposed.**
- Undisposed providers: `OutboxProcessorTests.cs:26,75,127`, `RetentionTests.cs:37,106`,
  `OutboxDispatchContractTests.cs:35,94,145`, `OutboxWriteTests.cs:49,72,107`, `InboxEndToEndTests.cs:41`,
  `OutboxSignalWakeupTests.cs:29`.
- Harnesses started and never stopped: `OutboxProcessorTests.cs:82,134`, `RetentionTests.cs:48`.

Use `await using` everywhere and have `TestDataFactory.BuildServiceProvider` return a disposable wrapper that stops
the harness.

**T14 [A] Medium. Reflection on private fields.**
- RabbitMQ.Client's `_channels` (`RabbitMqOutboxPublisherTests.cs:323`); a rename in the client becomes a
  `NullReferenceException`.
- The library's own `_shapes` (`OutboxLayoutTests.cs:82-83`) and store members
  (`OutboxRegistrationCompatibilityTests.cs:119-121`), despite `InternalsVisibleTo`.
- `DispatchProxy` fakes keyed on member names (`RabbitMqOutboxPublisherTests.cs:425,454,516-517`,
  `InboxProcessingTests.cs:411-416`).

Count channels through the existing counting proxy or the broker, and expose internal accessors for the parameter
names and the SQL.

**T15 [A] Medium. Sleeps as proof of absence, and real-time waits.**
- `Delay(100)` and `Delay(200)` followed by `Assert.Equal(1, store.Reads)` (`OutboxDrainAndMetricsTests.cs:43-52`).
- `Delay(1500)` to show that no lease expires (`OutboxDispatcherContractTests.cs:98`).
- `Delay(200)` then `InFlight == 64` (`OutboxDispatcherContractTests.cs:298-299`).
- `WhenAny(second, Delay(300))` (`InboxProcessingTests.cs:84`).
- A one-second polling budget to reach a lock wait (`OutboxWriterPerformanceContractTests.cs:295-306`).
- `maxUnconfirmed > 1`, which depends on broker speed (`RabbitMqOutboxPublisherTests.cs:289`).
- A real two-second error backoff (`OutboxDrainAndMetricsTests.cs:150-151`).

Track the maximum in flight and assert after completion; gate on `pg_stat_activity` or `pg_locks` with a ten-second
budget; inject the fake `TimeProvider` that `OutboxWorkerRegressionTests.cs:159` already has.

**T16 [A] Medium. `harness.InactivityTask` as the synchronisation** (`InboxIdempotencyTests.cs:166,208`,
`InboxEndToEndTests.cs:68`). The same file's comments explain why that can pass or fail for the wrong reason. Wait on
`harness.Consumed.Any<T>(...)` for the specific message id, or on a completion source per consumer.

**T17 [A] Medium. SQL text and planner output asserted as strings.**
- A regular expression over the SELECT list and the literal `FOR NO KEY UPDATE SKIP LOCKED`
  (`OutboxLayoutTests.cs:49-51`); the guard text (`:71`); a COPY expression (`:101`).
- Fragments such as `"id > $4 AND"` and the exact `SET LOCAL` prefix (`OutboxPartitioningTests.cs:65-72,89-100,114`).
- `EXPLAIN` text on small tables, seeded with `random() < 0.05` (`OutboxPartitioningTests.cs:532,552-569`;
  `OutboxPhysicalSchemaTests.cs:219-220`; `OutboxLayoutTests.cs:365-370`).
- Exact `indexdef` text and column order, duplicated in `OutboxPhysicalSchemaTests.cs:119-121` and
  `OutboxStorageRegressionTests.cs:29,107-113`.

Keep the behavioural twins (the count guard at `OutboxRowLockOwnershipTests.cs:138`, the column round trips, the
`pg_locks` count at `OutboxPartitioningTests.cs:601`). Reduce plan checks to "uses index X" on deterministic seed data,
and keep one schema snapshot.

**T18 [A] Low. Tests that require a dependency's defect or wording to persist.**
- `NpgsqlCommandReuseTests.cs:112` asserts that an Npgsql batch bug still exists.
- `OutboxStoreContractTests.cs:468,489` require the first read after a killed lane to throw.
- `OutboxWriterPerformanceContractTests.cs:476` matches EF Core message text.
- `RabbitMqOutboxPublisherTests.cs:253` matches "404" in `ToString()`.

Move dependency characterisations to a trait that does not gate pull requests, assert SQLSTATE or exception type, and
let the lane test accept recovery within two reads.

**T19 [A] Low. Assertions that prove little.**
- `ThrowsAnyAsync<Exception>` passes on a test bug (`OutboxRowLockOwnershipTests.cs:212`).
- A duplicated assertion (`OutboxDispatcherContractTests.cs:303-304`).
- `Acknowledged >= 2` (`OutboxDrainAndMetricsTests.cs:165`).
- `MultiInstanceProcessor_NoDoublePublish` uses batch size 100 for 20 rows, so one dispatcher usually takes everything
  (`OutboxDispatchContractTests.cs:116-122`).
- `OutboxProcessor_Should_ProcessOutboxMessages` never runs a processor and asserts the same equivalence twice
  (`OutboxProcessorTests.cs:23,55,64`).
- A theory row silently runs a different test (`OutboxStoreContractTests.cs:178-182`).

**T20 [A] Low, unverified. Wall-clock seeding against partition bounds.** `OutboxPartitioningTests.cs:322-333,403,442-443,691-722`
seed and compute expectations from `DateTime.UtcNow` against day and hour bounds, although a `ManualClock` exists
(`:962`). A run that straddles midnight UTC or an hour boundary can route rows to a different partition than the
assertions assume. Seed from a fixed instant.

**T21 [A] Low. Oversized tests and files.** `OutboxPartitioningTests.cs:874` checks eight scenarios in seventy lines,
so the first failed assertion hides the rest; the file mixes pure unit tests (`:62-230`) with container tests.
`RabbitMqOutboxPublisherTests.cs` holds three test classes and six public proxy types. One scenario per test; split the
files; move the proxies to `TestUtils`.

**T22 [A] Low. Duplicated test infrastructure.**
- Five hand-written in-memory `IOutboxStore` fakes (`OutboxDrainAndMetricsTests.cs:344`,
  `OutboxDispatcherAllocationTests.cs:180,195`, `OutboxIntegrationBundleTests.cs:219`,
  `OutboxOldestPendingAgeTests.cs:71`).
- Eight or more near-identical gated, blocking or counting publishers.
- `SeedAsync` written about eight times; scalar and execute helpers three to four times.
- Four clock fakes (`OutboxPartitioningTests.cs:962`, `OutboxOldestPendingAgeTests.cs:65`, `RetentionTests.cs:97`,
  `OutboxWorkerRegressionTests.cs:159`).
- The writer-key `InlineData` block repeated eight times with a string-switch factory
  (`OutboxWriterPerformanceContractTests.cs:37-39,66-72`).

One in-memory store, one gated publisher, one seeder, `FakeTimeProvider` from
`Microsoft.Extensions.TimeProvider.Testing`, and a writer enum with `MemberData`.

**T23 [A] Low. xunit 2.9.3.** No assembly fixtures (the cause of T11), no `TestContext.Current.CancellationToken` (T5)
and no console capture. Migrate to xunit v3 when doing T5 and T11.

**T24 [A] Low. Naming and staleness.** A comment in `TestUtils/PostgreSql/DbInDocker.cs:10` claims a container per
test, while isolation is actually `TRUNCATE` at arrange. Lease-era wording remains (`TestUtils/TestDataFactory.cs:137`,
`OutboxProcessorTests.cs:85`). File names do not match content (`OutboxWriterPerformanceContractTests` has no
performance assertions; `OutboxDispatchContractTests` beside `OutboxDispatcherContractTests`; `OutboxProcessorTests`
tests `OutboxDispatcher`). Three naming styles coexist. Classes in `TestUtils` use the namespace
`Princz.Outbox.Test.TestContainers`. `ExampleServices/SecondMicroservice/*` has no usages.

### 10.2 Missing tests

1. `next_retry_at` equals now plus the interval for that retry count, including the last-interval case (T1).
2. `BatchReadTimeout` expiry gives a `TimeoutException` and returns the connection; `SaveTimeout`; a host stop during a
   slow save (T9).
3. `OutboxBackgroundService.StopAsync` with publishes in flight: confirmed outcomes are saved and the rest released.
4. The outage path and recovery of `OutboxRetryService` (`OutboxRetryService.cs:39-49`). The thirty-second caps of
   `GetErrorDelay` and `GetPublisherOutageDelay` are unreferenced.
5. `OutboxCleanupService.ExecuteAsync`: runs once at start, survives a throwing `IOutboxRetention`, stops on cancel.
   Tests call the internal `CleanupAsync` only.
6. A PostgreSQL backend killed while the hosted worker is mid-publish: rows are published again and the worker stays
   alive. Today this exists only at store level and with a simulated read failure.
7. The `MassTransitOutboxPublisher` happy path over the real RabbitMQ transport; all MassTransit tests use the
   in-memory harness except the stopped-broker case.
8. A real-broker confirm stall (memory alarm, `connection.blocked`) and a broker restart followed by publisher resume.
9. Inbox: eight or more concurrent deliveries of one id give exactly one handler run on both repositories (today two
   contenders); a connection killed mid-handler.
10. End to end: the commit fails after the publish, the message is republished, the inbox absorbs the duplicate.
11. Ordering under `ConcurrentBatches > 1` and after a retry; only single-batch read order is pinned.
12. A dispatch allocation guard for the parallel and suspended paths (T8).
13. A startup check test for the Split layout without `PostCreateSql` (5.5), once that check exists.

---

## 11. Benchmarks

Scope: the BenchmarkDotNet project, `benchmarks/` (experiments E1 to E12 and the comparison harnesses),
`.github/workflows/benchmarks.yml` and the performance write-ups. Read with the rules of *Pro .NET Benchmarking*.
Nothing was rerun.

**Verdict.** Allocation figures from BenchmarkDotNet runs with equal invocation counts, WAL byte counts, buffer counts
and the very large effects (the E1 retry scan, the E2 vacuum horizon) can be trusted in direction. No timing difference
under about two times, and no ratio against another library, is supported by the current methods. The most quoted
number, "Lanes reads 24-30% faster", comes from arms measured at 1 against 1024 invocations per iteration and should be
withdrawn until rerun. CI gates allocations only and stores no history, so nothing in the repository would catch a
latency or throughput regression.

### 11.1 Findings, most severe first

**B1 [S] High. The arms of the read benchmark ran with different invocation counts.**
`QueryPendingOutboxMessagesBenchmark` has no `[InvocationCount]`. In the untracked log
`Princz.Outbox.Benchmark/BenchmarkDotNet.Artifacts/...QueryPendingOutboxMessagesBenchmark-20261108-180608.log`:

| Arm | First (jitting) call | Operations per measured iteration |
|---|---|---|
| `FreshPrepared`, `PooledPrepared`, `PooledPreparedNoReset` | 40.55 s (lines 38, 104, 172) | 1 (lines 45, 111, 179) |
| `PooledPreparedLaneConnection`, `Pinned` | about 22 ms (lines 240, 348) | 1024 (lines 288, 397) |

So fifteen single shots after a few warm-up calls are compared with steady-state averages. The summary table that
produced the claim: `FreshPrepared` 1,120.8 us against `PooledPreparedLaneConnection` 853.1 us at concurrency 1. Where
`[InvocationCount(100)]` forces equal counts (the mark-processed benchmark), the gap disappears (1.861 ms against
1.869 ms). The repository's own end-to-end experiment E10 found no read difference. The 40.5 seconds appears whenever a
new physical connection is opened; its cause is unverified (`Host = "localhost"` at `OutboxDatabaseBenchmarkBase.cs:89`
is a suspect, for example an IPv6 attempt timing out before IPv4). The claim is repeated in `README.md:207`, the
release notes and the handover.

Fix: open and close the needed connections on both data sources in `[GlobalSetup]`, use `127.0.0.1`, put the same
explicit `[InvocationCount]` on every arm, fail the run if operations per iteration differ, and rerun before quoting
any number.

**B2 [A] High. A 1.2 ms operation timed with one call per iteration.** Sections 4, 4b and 7 of
`docs/performance/benchmark-results-2026-11-08.md`. The same method reports 7.71 KB (line 318), 6.53 KB (line 357) and
7.23 KB (line 504) across runs. The "slab wins" conclusion (6.53 against 7.64 KB, lines 371-375) and the "-6%" (line
511) are inside that run-to-run variation, and section 7 compares two separate single-launch runs. The read rolls back,
so it needs no `[IterationSetup]`: seed once, let the pilot stage choose the count, and compare before and after as two
jobs in one run.

**B3 [A] High. Percentiles and throughput from tiny samples.** In `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:106`
p95 is nearest-rank over 10 to 40 operations; CI passes `--iterations 10` for three lanes (`run-ci.sh:25,27,28`), so
"p95" there is the maximum. There are three samples per cell. "Messages per second" is the batch size divided by the
latency of a serial loop. The harness's own note says identical code moved relative throughput by a factor of 0.13 to
7.6 (`compare_results.py:13-14`). Use at least thirty samples of at least one second each, report the median with a
bootstrap interval of the ratio, and drop p95 unless there are at least a thousand operations.

**B4 [A] High. The end-to-end comparison does not compare like with like.**
- The Princz rows are the real parallel dispatcher, called directly with no wake-up delay.
- The reference rows for the "vs others" median are hand-written adapters that publish one message at a time
  (`ComparisonHarness.cs:252,294,327`).
- MassTransit is charged a 10 ms poll delay (`ComparisonHarness.cs:346`).
- In the read lane, the Princz read commits nothing while two of the other adapters write a lease
  (`OperationComparisons.cs:95`).
- An unexplained anomaly in `results/broker-final`: adapter rows are faster at 8 KB than at 512 B.

Compute "vs others" only against rows with equal guarantees, report read plus complete as one number, and explain the
anomaly before publishing any ratio.

**B5 [S] High. CI cannot detect a time regression.** The only gate is allocations, at 10% and 2 KB
(`benchmarks/Outbox.Comparisons/compare_results.py:25-26`); the script's header says throughput is "reported, not
judged". Pushes to main and the weekly run store no baseline. The BenchmarkDotNet project is built by `tests.yml` but
never executed, and the latest local artifacts for two of its classes are build failures with no results. Add a
`--job Dry --filter *` step so every benchmark at least runs; add no-I/O benchmarks (the dispatcher over an in-memory
store, the serializers, the batch buffers) and compare them with the base commit using a Mann-Whitney test plus a 10 to
20% threshold on a dedicated runner; keep weekly results as history.

**B6 [A] High. The decision rule is "ranges do not overlap" with three processes per arm.** With no real difference
that happens in 2 of 20 orderings, 10% per comparison, and many metrics are compared. Runs were cut to 15 to 45 seconds
with `checkpoint_timeout=5min`, so most windows contain no checkpoint, and autovacuum never fired in E5. The code under
test was a working tree with 128 to 153 uncommitted files on a shared database with other containers running
(`docs/performance/experiments-2026-11-08.md:14-20,123,206-209`). Use at least five processes per arm with an effect
threshold, windows of at least two checkpoint intervals (or `checkpoint_timeout=30s` as E12 does), and commit before
measuring.

**B7 [S for the constants, A for the rest] Medium. Database state drifts inside and between iterations.**
`OutboxDatabaseBenchmarkBase.cs`:
- One iteration consumes `Invocations x Concurrency x BatchSize` rows: a quarter of the 40,000 seeded rows at
  concurrency 1 and all of them at concurrency 4.
- The reset deletes and updates up to 40,000 rows and runs `VACUUM` without `ANALYZE`.
- Autovacuum stays on, and the library's own migration sets threshold 1000, scale factor 0 and cost delay 0 on the
  table, so it can start during a measured iteration.
- Visible damage: one arm of the retry benchmark at concurrency 4 is 4.03 +/- 1.39 ms, which turns every other ratio
  into 0.76 to 0.79.

Seed at least ten times the per-iteration consumption, disable autovacuum on the benchmark table, reset with
`VACUUM (ANALYZE)` or from a template database, use three launches, and treat anything under 10% as no difference.

**B8 [S] Medium. The open-loop producers pace with `Task.Delay(1)`.** `e10-pooled-vs-lanes/Program.cs:509-519`,
`e2-broker-stall/Program.cs:339-350` and `e12-split-layout/Probes.cs:287-298` all carry a `ponytail:` comment
acknowledging that `Task.Delay(1)` ticks at about 15.6 ms on Windows. Latency is counted from the intended time, so the
E10 end-to-end p99 (about 20 ms in every arm) and the E2 commit p99 are the pacer, and the E2 budget "p99 at most 3x
baseline" is built on that floor. E6 has the fix (`timeBeginPeriod(1)` at `e6-open-loop-latency/Program.cs:220` and pacing
against the high-resolution clock at `:334`) but it was not shared. Move E6's pacer into `Experiments/Shared`.

**B9 [A] Medium. Coordinated omission in E12.** `e12-split-layout/Probes.cs:263` times inserts from the start of the
commit call with at most 32 commits in flight. When the database stalls, fewer commits are issued, so the stall is
under-sampled. The E12 decision rules use this bound. Time each commit from its scheduled start.

**B10 [A] Medium. The E6 capacity probe is wrong.** It returned 5,820 messages per second while the closed-group arm
reached 12,523, so the 50/90/110% labels are wrong (the "110%" arm has a lower median p99 than the "90%" arm). Line 183
inspects containers named `outbox-tuning-*`, which do not exist, so limits are not recorded. Step the rate up until
latency diverges, use 120-second arms, enable `log_checkpoints`.

**B11 [A] Medium. "Messages per second" for a serial cycle.** `benchmarks/Outbox.Tuning/Program.cs:276`, the harness
behind `docs/performance/results-2026-11-04.md`, saves a group, dispatches and waits for every receipt with one group
in flight. Percentiles are over 20 to 30 operations, so p99 is the maximum. The client was limited to two cores while
the database and broker were not. Run a sustained multi-producer or open-loop load for at least sixty seconds per case,
or label the column as group latency.

**B12 [A] Medium. Arm order is not randomised.** The producer lane rotates by `sample % n`; with three samples that
shifts twelve adapters by 0, 1 and 2 places. The storage and broker lanes run in fixed order with Princz first.
Warm-up is 15 writes or 3 operations, so JIT tiering falls inside the samples and differs per library. Every sample
starts from `TRUNCATE`. Allocation is measured process-wide while three started Wolverine hosts stay alive. Use a
seeded shuffle per sample, one library per process, warm up until two samples agree within 5%, and seed the table to a
realistic size.

**B13 [A] Medium. Benchmarks behind published tables are not in the repository.**
`docs/performance/benchmark-results-2026-11-08.md:525` says the benchmarks behind tables 1 to 3 "live only in a
temporary folder". Tables 1 and 2 are `ShortRun` with error up to 38% of the mean (line 75: 2,093 ns +/- 793 ns). The
7% saving and the decision at lines 86-89 sit inside that error. Commit them, rerun with the default job, or delete the
tables.

**B14 [A] Medium. Results are published for benchmarks that no longer exist.** `DataAccessModesBenchmark`,
`QueryUnprocessedOutboxMessagesBenchmark` and `MessageIdGeneratorBenchmark` were deleted in commit `1189479`, yet they
are cited in the results document and in a handover's run commands. Section 5 of the results decides "Cysharp stays",
but the shipped `Utils/OutboxMessageIds.cs` uses ByteAether, and no benchmark covers `OutboxMessageIds.New()`. Delete
`Princz.Outbox.Benchmark/Results/*.md` or stamp them historical with a commit, and add the shipped id generator to
`GuidBenchmark`.

**B15 [S] Medium. One batch size and one payload.** `BatchSize = 100` and `PayloadBytes = 150` are constants
(`OutboxDatabaseBenchmarkBase.cs:37,51`); only `Concurrency` varies (`:54`). The published claims concern 512 B to
8 KiB. At concurrency 4 one operation is four units, so rows are not comparable across concurrency values. The baseline
is `Pinned`, described in the file as the removed slot design. Add `[Params]` for payload (150, 1024, 8192) and batch
(1, 100), report per unit, and make the production path the baseline.

**B16 [S for the attribute, A for the rest] Medium. GC mode differs between suites.** The BenchmarkDotNet database
classes use `[GcServer(true)]` (`OutboxDatabaseBenchmarkBase.cs:32`); every harness runs Workstation concurrent GC, by
default or explicitly. The comparison harness does not record it. Set Server GC in the harness projects or run both,
and write `GCSettings.IsServerGC` into every environment file.

**B17 [A] Medium. The environment is not captured or checked.** The benchmarks connect to whatever listens on
`localhost:5432` and never assert `fsync` or `synchronous_commit`, although the class comment says the WAL flush is
measured. The write-up's environment table has no CPU, operating system, Docker or PostgreSQL settings. In
`[GlobalSetup]`, assert the durability settings and write `pg_settings` and the container inspection to the artifacts
folder; `Experiments/Shared/PgDiagnostics.cs` already has most of this.

**B18 [A] Medium. E12 runs all cells in one process.** E1 to E10 use a fresh process per run; E12 uses ABBA order in
one process. Its rule "allocations within 1%" uses a process-wide counter that includes the harness's own ledger and
samplers, and E8 saw a four-fold spread across processes on the same kind of metric. Only a smoke result exists. One
process per cell, and widen or drop the 1% rule.

**B19 [A] Medium. The allocation gate is biased toward passing.** The base commit is measured once; the candidate can
be measured twice with the lower reading kept (`compare_results.py:165-168`). If the base cannot be measured, the gate
is skipped with a warning (`benchmarks.yml:83-87`). Recheck both sides, and fail when the base cannot be measured
unless a label waives it.

**B20 [A] Low. Legacy benchmark classes that measure little.**
- `Serializer/SerailizeOutboxMessageBenchmark.cs:122-150`: two methods with identical bodies; methods named
  MessagePack that call MemoryPack; unused fields; a manual thousand-item loop that mixes serialize and deserialize; no
  baseline.
- `OutboxMessageDbService/InsertOutboxMessageBatch.cs`: one benchmark, single-value `[Params]`, an unused prepared
  command, commented-out arms, `MaxAutoPrepare = 10` where the other class says production uses 0.
- `Utils/GuidBenchmark.cs` and `Utils/StringPoolBenchmark.cs` hide the standard deviation; `StringPool` is not used by
  the library, and its benchmark methods discard their results.

**B21 [A] Low. Harness code is copy-pasted.** Across `benchmarks/`: a nearest-rank percentile is defined in 14 files
plus 4 inline copies, a median in 10, a CPU-model reader in 10, a scalar helper in 14, child-process orchestration in
10, and an environment writer in 16. Between 14% and 33% of the non-trivial lines of each `eN/Program.cs` appear
verbatim in another experiment. Only `Shared/PgDiagnostics.cs` is shared. The drift already shows in B8 and B10. One
linked `Shared/Harness.cs` for arguments, statistics, environment, the child runner and the pacer.

**B22 [A] Low. Dead projects and stale results.** Two comparison projects fail to build on purpose but keep READMEs
with results. Only the BenchmarkDotNet project is in the solution; CI compiles two harnesses and never compiles the
rest (E4 had a compile error found at run time). 222 result files are tracked, including results the README calls not
comparable and one directory marked invalidated. `BenchmarkDotNet.Artifacts/` and 125 MB of E6 raw data are untracked
but not ignored. A solution filter for the harnesses built in CI, an archive for retired projects and results, and two
`.gitignore` lines.

**B23 [A] Low. Benchmarks reach into internals.** `InternalsVisibleTo` for three benchmark assemblies; reflection on
private members at `e1-retry-index/Program.cs:107-110`, `e9-include-split-size/Program.cs:152-155` and
`e12-split-layout/Program.cs:634`; the benchmark project references the test project
(`Princz.Outbox.Benchmark.csproj:27`). Add a public diagnostics hook for the SQL text and the plan mode, and move shared
fixtures out of the test project.

**B24 [A] Low. A hand-rolled Stopwatch microbenchmark.** `benchmarks/Outbox.CodecComparison/Program.cs:66` reports
nanoseconds per message from a loop with a delegate call per operation, a 250 ms warm-up and one measurement per
process. Make it a BenchmarkDotNet class.

### 11.2 Published claims that should not be relied on

All [A] except the first.

| Where | Claim | Why not |
|---|---|---|
| `README.md:207`, `docs/performance/release-notes.md:30`, `docs/handover-2026-11-09.md:54` | "Lanes reads 24-30% faster", "allocation 2.1 vs 7.5-8.4 KB", "4-lane spread +/-35 vs +/-300 us" | B1 [S]; the project's own end-to-end run found no read difference |
| `benchmark-results-2026-11-08.md:371-375` | "the slab allocates the least ... wins on allocation" | B2 |
| `benchmark-results-2026-11-08.md:511-512` | "-6%" allocation and an unexplained +27 KB | Two separate single-launch runs |
| `benchmark-results-2026-11-08.md:86-89` | "the stack saves about 150 ns" (7%) | `ShortRun`; the error is larger than the effect |
| `benchmark-results-2026-11-08.md:237-239` | Inline 9% faster at 64 B, 7 to 15% slower at 1 KB | About 0.5 ns per message; the code is not in the repository |
| `benchmark-results-2026-11-08.md:410-412` | "ByteAether is 18% slower ... Cysharp stays" | The benchmark source is deleted and the shipped code uses ByteAether |
| `benchmark-results-2026-11-08.md:316-337`, `:447-455` | Ratios of 7 to 9 and "13-34x slower" | Different SQL and a baseline run separately; the document says so itself |
| `README.md:285`, `docs/performance/options.md:53`, `release-notes.md:35` | "16 is about 2x faster than 4 at about the same confirm p99" | Five drains of 20,000 messages, 2 to 4 s each, 4 channels on localhost. The p99 moved from 0.85 to 1.21 ms (+42%), and it is confirm time, not message latency. A default was changed on this |
| `release-notes.md:23`, `options.md:61` | "3.2k to about 29-30k msg/s, read p99 62 to about 1.7 ms" | The three runs were 19,563, 29,277 and 30,178; prototype SQL in the harness with one more connection than the control. The direction and rough size (at least six times) are credible; the figures are not. `README.md:84` ("22-30k") is the honest version |
| `README.md:94`, `options.md:69`, `release-notes.md:26` | E4 delete-on-complete | Measured on a harness prototype store, 45-second windows, three runs. The WAL reduction is credible; "cleanup 225 to 28 ms" and "12% slower" are not (the ranges overlap) |
| `experiments-2026-11-08.md:163` | LISTEN/NOTIFY "cuts p50 about 550x" | The ratio is the 5-second poll interval; the p99 is from 180 samples |
| `experiments-2026-11-08.md:199` | "closed-loop measurement hides it" | The closed arm's maximum of 1,539 ms shows the same episodes |
| `experiments-2026-11-08.md:246-251`, `:298-319` | Every commit p99 and end-to-end p99 figure | Pacer floor (B8); the second E10 run overlapped two Docker image builds |
| `docs/performance/results-2026-11-04.md:15-25` | "3.56x", "1.67x", "about 16%" and the p95 column | Three samples of thirty serial cycles; the document says `fsync` was not recorded |
| `results-2026-11-04.md:59-66` | Writer selection (4.89 against 3.35 ms) | Three samples of twenty operations |
| `benchmarks/Outbox.Comparisons/README.md` and every CI "vs others" column | Any ratio against another library | B3, B4 |
| `docs/handover-2026-11-09.md:55` | "COMMIT costs 0.3-0.7 ms over ROLLBACK" | Appears to subtract results of different benchmark classes |

---

## 12. Proposed changes, classified

A refactor changes structure and never observable behaviour. The table separates the two kinds so that
behaviour-preserving work can be merged on the strength of the existing tests, and contract changes get their own
review, release note and, where the schema changes, their own migration.

### 12.1 Behaviour-preserving (safe to do first)

| Change | Section | How to verify |
|---|---|---|
| Delete the internal `GenericPlans` switch (after moving the E12 arm to a harness hook) and the unused `Polly.Core` reference | 9 | Build |
| Delete the nine analyzer `Update` blocks, bump central versions | 6.3 | Build; compare warning lists before and after |
| Delete the convention class behind `AddOutboxConventions` and leave the public method as a no-op | 9 | The EF model snapshot and generated SQL scripts are unchanged |
| Generate the table-name-only SQL from one template | 7.3 | A test that the generated text equals the current text for both layouts |
| Extract `Classify` from `DispatchAsync` | 7.3 | Existing dispatcher tests; add table-driven tests |
| Split `NpgsqlOutboxStore` by job behind the same public types | 7.3 | Existing store tests |
| Replace the partition `goto` with a decision function; map SQL status strings to an enum | 7.3 | Existing partitioning tests |
| `object` locks to `Lock`; file-scoped namespaces; primary constructors; `OutboxContentMetadata` to a record struct | 6.2 | Build and tests |
| Remove `[AsyncMethodBuilder]` from cold methods | 4.5 | Tests; the allocation test still passes |
| Prepare the purge command; scan before re-encoding error text | 4.5, 4.7 | Existing tests |
| Remove the per-unit `SemaphoreSlim` (unchanged for correct callers; a caller that races commit against dispose now gets the state-machine error instead of waiting) | 4.3 | Existing unit-of-work lifecycle tests (they pin the state machine) |
| Await the poll task at shutdown; give the gauge query its own time limit | 4.9 | A shutdown test (T9) |
| Test-only work: timeouts, `--blame-hang`, disposal, one non-parallel collection, shared fakes | 10 | The suite itself |
| Benchmark-only work: equal invocation counts, shared pacer, shared harness code, `.gitignore` | 11 | Rerun |

### 12.2 Contract-changing (each needs a decision)

| Change | Section | What breaks |
|---|---|---|
| Decide the retry semantics; move the policy to the dispatcher; `OutboxFailure` with `RetryAfter` | 3.2 | `IOutboxReadBatch.SaveAsync`, custom stores, possibly the number of attempts |
| Publisher returns `OutboxPublishResult`; batch method; `PublishAloneAsync` leaves the interface | 3.5 | `IOutboxPublisher` and every implementation |
| Split `IOutboxStore` into dispatch and administration; add cursor and bulk replay | 3.2, 3.3 | `IOutboxStore`, DI registration |
| `IOutboxNotifier` gains a wait side | 3.7 | Custom notifiers |
| Poll interval and cleanup interval as `TimeSpan`; rename the misspelled and inconsistent options | 3.13, 4.2, 5.8 | Configuration binding names |
| `CreateUnitOfWorkAsync(CancellationToken)` | 3.4 | `IOutboxUnitOfWorkProvider` |
| One registration builder with options instead of fourteen methods and five markers | 3.12 | Every caller's startup code |
| Instance type registry instead of the static helper | 3.9 | `MessageTypeHelper` callers |
| `IMeterFactory` and instance gauges | 3.10 | Code that reads the static instruments |
| Remove Lanes, the ambient interceptor overloads, two of the three writers, `singleDispatcher`, the compatibility overloads, and the public but unreferenced `OutboxConstants`, `MessageTypeHelper.ClearCache` and `AddOutboxConventions` | 9 | Callers of each |
| Startup check fails when the Split fresh index is missing or the linking foreign key is present | 5.5 | Hosts that start today on an incomplete schema will stop starting (which is the point); needs a test (10.2 item 13) |
| Cap the dead-letter count in the gauge query | 4.7 | The `outbox.dead_letters` gauge saturates at the cap |
| Abstract `ConsumeMessage`; plain `BeginProcessingAsync` | 3.11 | Consumers that override the one-argument overload; old custom repositories |
| Package split | 3.1 | Package references; namespaces |
| Namespace rename | 8 | Every `using` |
| Inbox schema (`uuid`, consumer id, BRIN, column default) | 5.3 | A data migration for existing inbox rows |
| Drop `outbox_message_types`, or load the registry from it | 3.9 | Schema; `IOutboxDbContext` |
| Default completion mode | 5.2 | Behaviour for users who rely on processed history |
| Error cap in bytes | 5.2 | Stored error length |
| System.Text.Json writer options taken from the serializer options | 3.6 | The exact bytes written by the Npgsql writers when a custom encoder or indentation is configured |

### 12.3 Order of work

1. **Measurement first.** B1 (equal invocation counts, rerun the read benchmark), B8 (shared pacer), B5 (run the
   BenchmarkDotNet project in CI with a dry job). Withdraw the Lanes claim from the README, release notes and handover
   until the rerun.
2. **Make the suite able to fail fast.** T5 (timeouts and `--blame-hang`), T10 (one non-parallel collection), T13
   (disposal), T1 (retry schedule test, which will force the decision in the next step).
3. **Decide the retry semantics** and move the policy into the dispatcher (3.2).
4. **Delete what the evidence does not support**: Lanes if the rerun shows no gap; the ambient interceptor overloads;
   the behaviour-preserving deletions of 12.1.
5. **Latency in split deployments**: `TimeSpan` poll interval and the notifier's wait side (4.2, 3.7).
6. **Inbox**: prepared pooled insert first (no schema change), then the schema (5.3).
7. **Interfaces**: publisher result type, store split, registration builder, type registry, in one breaking release
   with the option renames.
8. **Packaging**: split the assembly once the interfaces have settled, and ship `Princz.Outbox.Testing` with it.
9. **Then** return to E12 with the fixed harness to decide the Split layout, partitioning, the fillfactor hypothesis
   and the partition lock count.

---

## 13. Appendix

### 13.1 What was checked directly

- Git state: branch, head commit and date, ancestry against `perf/dispatch-allocations-v3`, working-tree status,
  worktree list.
- Every file under `Princz.Outbox/` except generated migration designers and snapshots; `outbox.sql`,
  `outbox-split.sql`; `Princz.Outbox.csproj`, `Directory.Packages.props`, `.editorconfig`, `Princz.Outbox.sln`; the
  CommandPool store and its project files; `tests.yml`; `docs/handover-2026-11-09.md`; the sample application.
- Greps: uses of `Polly`, `Demystify`, DotNext types, `OutboxConstants`, `MessageTypeHelper.Add`, `ClearCache`,
  `outbox_message_types`, `ConfigureAwait`, `AsyncMethodBuilder` (36), `ponytail:` (12), `CopyFrom`, index-existence
  checks, README mentions of ordering and type registration.
- Test spot checks: `xunit.runner.json`; absence of `[Fact(Timeout)]` and of `blame` in `tests.yml`; every assertion on
  `next_retry_at`; the two allocation counters; container builder sites; references to the three time limits.
- Benchmark spot checks: the jitting and per-iteration operation counts and the summary table in the read benchmark
  log; the attributes and constants of the database benchmark base class; the `Task.Delay(1)` pacers; the CI gate
  constants and header in `compare_results.py`; the Lanes claim in the README.

### 13.2 What was not checked

- Nothing was compiled, so the analyzer warning count is unknown and no claim here depends on compiler output.
- No test was run. The statement that the allocation test fails under Debug comes from the repository's own handover.
- No benchmark was rerun. Section 11 judges method, not results.
- The hypotheses marked [H] (the stream per row, the confirm-tracking benefit, the partition lock count, the
  fillfactor effect) are mechanisms, not measurements.
- Findings marked [A] in sections 10 and 11 were not re-verified line by line.
- The generated EF migration designer and snapshot files were skimmed only.
- The `docs/design/2026-11-09-storage-layouts.md` design document (1,537 lines) was not read; where this review
  disagrees with a decision recorded there, the design document may hold a reason this review did not see.

### 13.3 Size estimates used in section 5.3

PostgreSQL heap tuple header 24 bytes, line pointer 4 bytes, index tuple header 8 bytes, `uuid` 16 bytes, `timestamptz`
8 bytes, `integer` 4 bytes, short `text` values stored with a 1-byte length header, 8-byte alignment. A 36-character
id and a 60-character type name were assumed for the current schema. The figures are for comparison between the two
shapes, not for capacity planning.
