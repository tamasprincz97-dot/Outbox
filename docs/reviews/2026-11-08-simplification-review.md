# Simplification review: PR #6 `perf/dispatch-allocations`

Reviewed 2026-11-08 at `c7d4ab7`, which is PR #6 stacked on PR #5. It covers the library `Princz.Outbox` only, about 5,250 lines without migrations. Nothing was changed, built or run. Every finding names its callers, found by grep. The package removals need a build to confirm.

## Method

1. The graphify graph in `graphify-out/` was rebuilt from this branch: 3,181 nodes and 9,637 edges, up from 2,587 nodes at `a155d9c`. Every library symbol was classified by where its incoming `calls`, `references`, `implements` and `inherits` edges come from:
   - library: 195
   - tests only: 24
   - benchmarks only: 12
   - tests and benchmarks: 14
   - sample or integrations: 4
   - nothing outside its own file: 488

   The graph does not resolve DI registrations, generics or interface dispatch, so "nothing" is only a lead.
2. Three reviewers each read one area line by line: the dispatch path, the write path, and the inbox and database code. Each followed every candidate to its **root user**: production, public API, tests only, benchmarks only, or nobody.
3. Each candidate was then checked against the delivery guarantees:
   - at-least-once delivery
   - no lost saved message
   - the business write and the outbox row commit together
   - claims are safe with several dispatchers
   - an outage does not spend retries
   - inbox deduplication and retry

   A cut that would weaken any of these is listed under [Keep](#keep).

The pattern the request asked for is "A exists only so B works, and B isn't needed". Those chains are written as `A → B → root user`.

## Outcome (applied 2026-11-08, uncommitted)

Every finding below was handled as follows. Public API that already shipped is marked `[Obsolete]` and still works in 1.x; internal code was deleted.

| Finding | Done |
|---|---|
| H0 message identity | Fixed. `Utils/OutboxEventId.cs` rejects `Guid.Empty`. Every writer, the interceptor, `OutboxDbService` and `InboxConsumer` use it, so the event id is the row id and the inbox key. The interceptor reads the id once, when the message is added. `MassTransitOutboxPublisher` sets MassTransit's `MessageId` to the row id. Generator-free constructors were added; the old ones and the generators are obsolete. |
| H1 | Fixed with `LazyThreadSafetyMode.PublicationOnly`. The scoped mode (S-D2) is kept. |
| H2 | Fixed. A fresh id string per message; the in-place rewrite and its tracing probe are gone. Returns still match on the id string, which is now safe. |
| H3 | Documented in the README ("Synchronization context") instead of restoring `ConfigureAwait(false)`. |
| H4 | The metric is obsolete; dispatch already records `outbox.read_duration`. |
| H5 | Lock key now includes the consumer type. The Redis layer is obsolete (S-C4); the set TTL is not added, since the layer is removed in 2.0. |
| H6 | Fixed by H0. |
| A1, A4, A6, A8, A10 | Deleted. A4's `OutboxMessageTypeName` is obsolete. A7 was superseded by F2. |
| A5 | **Wrong, reverted.** With no outcome to save, the probe is what makes an aborted transaction fail the save; `AbortedTransaction_CannotReportSaveAsCommitted(confirm: false)` fails without it. |
| A2, A3, A11 | Obsolete with their families (S-C1, F9, S-B1). |
| A9 | Seven packages removed, plus `Serilog.Extensions.Logging` (the consumer uses `ILogger.BeginScope`). The benchmark project now references `DotNext.Unsafe` and the test project `Serilog.Extensions.Logging` directly. |
| A12 | The old public constructor is obsolete; its nullable-pool branch stays until 2.0, because a shared static pool would move prepared statements between data sources. |
| S-C1, S-C2, S-B2, S-B3, S-C3 | Obsolete. |
| S-B1 | COPY moved into `NpgsqlOutboxUnitOfWork` (`UseBinaryCopy`). `Prepared` now selects `Compatibility`. V2 and its pooling helpers are obsolete. The provider validates its mode once, in the constructor. |
| S-C4 | Redis types and overloads obsolete; `InboxConsumer` has a constructor without `IInboxService`. |
| S-D2 | Kept; H1 fixed in place. |
| S-D3 | The dispatcher always calls `PublishAsync`; `PublishIsolatedAsync` is obsolete. |
| F1 | **Wrong, reverted.** An empty read must return its connection at once (`EmptyAndCanceledReads_ReturnTheirConnection` runs with a pool of one), and disposing a batch twice is safe. The comment now says so. |
| F2, F3, F4, F6, F7, F9, F10, F12, F13, F14, F15 | Applied. F10 clones the context's connection, which keeps its data source (checked: the same `NpgsqlDataSource` instance), and disposes the context at once. |
| F5 | Covered by S-C1. |
| F8 | Not applied. Replacing `ConfirmWaiter` would replace the two-owner count that stops a stale confirm from settling a reused waiter (D9). |
| F11 | Not applied. It trades connection pinning for re-preparing per batch and needs the allocation and throughput benchmarks first. |
| D6, D9, W11, W12 | Product decisions, unchanged. |
| D7b | Counters widened to `long`. |
| Outside the library | Comparison harnesses updated to the event-id model. `CommandPool`, `StreamingComparison` and `DispatchComparison` still use the removed lease API and were left alone. |

## Hazards found along the way

These aren't simplifications, but the simpler version also fixes them. They should be fixed first.

| # | Where | Problem | Simpler fix |
|---|---|---|---|
| H0 | message identity, see [below](#message-identity-one-id-from-start-to-finish) | The owner confirmed that the id must not change, but a message has up to three ids: the row id, the transport id and the inbox key. An event whose `OutboxMessageId` was never set (`Guid.Empty`) makes every later message look like a duplicate, so they are acknowledged and **silently dropped**. | Use the event's id as the row id, and reject `Guid.Empty`. |
| H1 | `OutboxPipeline.cs:21-34` | `new Lazy<OutboxDispatcher?>(factory)` uses `ExecutionAndPublication`, which **caches an exception** ([Microsoft Learn](https://learn.microsoft.com/dotnet/framework/performance/lazy-initialization#exceptions-in-lazy-objects)). Suppose the first resolve throws, for example because a publisher factory opens RabbitMQ while the broker is down. Then every later batch rethrows that exception, and the worker backs off until the process restarts. | Resolve the singleton dispatcher from DI each batch. DI does not cache a failed singleton. See S-D2. If the scoped mode stays, `LazyThreadSafetyMode.PublicationOnly` fixes it with one argument. |
| H2 | `RabbitMqConfirmedChannel.cs:168, 193, 201-216` | The message-id string is overwritten in place with `MemoryMarshal`. That breaks string immutability, and the code's own `ponytail:` comment says so. If anything keeps `MessageId`, the id changes under it: a client upgrade, a logger, or a listener on a different source. The inbox deduplicates on the message id, so a wrong id lets a duplicate through or drops a distinct message. | `id.ToString("D")`, which costs one 36-character string per message. Delete `MessageIdText` and the `PublisherTracing` probe. Microsoft classes string mutation as [undefined behaviour](https://learn.microsoft.com/dotnet/standard/unsafe-code/best-practices#17-string-mutations). The in-place rewrite exists because returned messages are matched by parsing the id string back to a `Guid` (`RabbitMqConfirmedChannel.cs:131-145`). That match also scans every pending waiter while holding the lock. Matching by sequence number removes the reason for the rewrite. |
| H3 | whole library | PR #6 removed every `ConfigureAwait(false)`: 102 on `main`, none now. This was **deliberate**: commit `c7d4ab7` says so, and CA2007 and MA0004 have been off in `.editorconfig` since the first commit. It still goes against Microsoft's library guidance ([TAP consumption](https://learn.microsoft.com/dotnet/standard/asynchronous-programming-patterns/consuming-the-task-based-asynchronous-pattern), [CA2007](https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/ca2007)). The risk is limited to a caller that blocks synchronously on a public async API, such as `BeginProcessingAsync`, `CommitAsync` or `ReplayAsync`, while a UI or legacy ASP.NET synchronization context is active. | An owner decision, not a defect. Either restore them on public entry points, or state in the README that the library assumes no synchronization context. |
| H4 | `Telemetry/OutboxInstrumentation.cs:85-93` | The `outbox.query_unprocessed_duration` metric is recorded only by the legacy readers, never by the dispatcher. A dashboard built on it shows nothing. | Delete it with the legacy readers (S-C1), or record it around `NpgsqlOutboxStore` reads. |
| H5 | `Inbox/InboxService.cs:28` | The Redis lock key is the message id alone, but the dedup key is message id plus consumer type. Different consumers of one message therefore block each other for up to 2 s. The per-consumer Redis set also has no TTL and is never cleaned up. | Removing the Redis layer (S-C4) fixes both. |
| H6 | `Database/OutboxDbService.cs:18` | `IOutboxDbService` hard-codes `NewId.NextSequentialGuid()` and ignores the configured `IOutboxMessageIdGenerator`. | Remove it (S-C2). |

## Message identity: one id from start to finish

Checked in the code. Today a message can carry three unrelated ids:

| Where | Id | Source |
|---|---|---|
| Row `outbox_messages.id` | Minted by each writer through `IOutboxMessageIdGenerator` | `NpgsqlOutboxUnitOfWork.cs:47`, `NpgsqlArrayOutboxUnitOfWork.cs:59`, V2:56, `EFCoreOutboxUnitOfWork.cs:55`, `OutboxSaveChangesInterceptor.cs:174`. `OutboxDbService.cs:18` uses `NewId` instead. |
| Transport id | The row id with `RabbitMqOutboxPublisher`. With MassTransit, a third id minted by MassTransit, because `endpoint.Publish(payload, type, ct)` never sets one. | `MassTransitOutboxPublisher.cs:17` |
| Inbox dedup key | `IOutboxEvent.OutboxMessageId`, set by the caller and never checked | `InboxConsumer.cs:23` |

Consequences:
- **Unset id:** an unset `OutboxMessageId` (`Guid.Empty`) makes every later message for that consumer a "duplicate", and nothing logs it as an error.
- **Reused id:** reusing an event instance has the same effect on the second copy.
- **Interceptor retries:** the EF interceptor mints a new row id on each retry of the same message.
- **EF clock:** the EF unit of work reads the clock twice, so the time inside the id and `occurred_on_utc` differ.

**Fix: the event's id is the row id, and the library stops minting ids.**
1. **Writers:** use `message.OutboxMessageId` as `Id`. Reject `Guid.Empty` with an `ArgumentException` when the message is added. Put the guard in one helper, called from every `AddOutboxMessage` and from the interceptor's `ValidateMessage`. That also covers the `(Type, object)` overloads.
2. **Interceptor:** read the id once, in `AddPendingMessage`, and keep it on the pending message. Retries then reuse it, and later mutation of the event can't change it.
3. **MassTransit publisher:** set `ctx.MessageId = message.Id` through a small `IPipe<PublishContext>`, so MassTransit's id matches as well. `RabbitMqOutboxPublisher` needs no change.
4. **Inbox:** keep the key on `OutboxMessageId`. Add a guard in `InboxConsumer` against an empty id from producers outside this library. Fail rather than deduplicate.
5. **Duplicate adds:** adding the same event twice now fails the transaction on the primary key. That is correct, because a duplicate is a caller bug. Do not add `ON CONFLICT DO NOTHING`, which would hide it.
6. **Id generators:** `IOutboxMessageIdGenerator`, both ULID generators and both ULID packages leave the write path. Offer `Guid.CreateVersion7()` (.NET 10) as the documented way to create ids. Dispatch order is unaffected, because `ReadSql` orders by `occurred_on_utc, id`. Random v4 ids would only cost the primary-key index some locality.
7. **Compatibility:** in 1.x, keep the public constructors that take the generator, ignore the parameter, and mark it `[Obsolete]`.

The fix touches about 14 files. They are listed in the altitude reviewer's notes: every writer and provider, the interceptor, `ServiceCollectionExtensions.cs:93-96`, `MassTransitOutboxPublisher`, `InboxConsumer`, `OutboxThrowHelper`, `IOutboxEvent` docs, and the generators. A regression test is needed for each of these:
- an empty id is rejected
- the row id equals the event id equals the AMQP `MessageId`
- an interceptor retry keeps the same id

## Tier A: dead code, safe to delete now

**How to remove them.** No public-API gate exists (no `PublicAPI.*.txt`, no package validation), and every public item below already shipped on `main`.
- **Delete outright:** the internal items A1, the `ThrowAggregate` overload in A4, A5, A6, A7 and A10.
- **Mark `[Obsolete]` and delete in 2.0:** the public items A2, A3, `OutboxConstants.OutboxMessageTypeName`, A11 and A12.
- **Change on its own:** A8 changes the EF model, so check the migration snapshot. A9 changes the package's dependencies.

No production caller and no public feature depends on these. Removing them changes no behaviour.

| id | Where | Remove | Chain → root user | ~Lines |
|---|---|---|---|---|
| A1 | `Utils/OutboxLogger.cs` 7, 19-20, 25-26, 37-38, 61-68 | `InboxUniqueCheckLogMessage`, `LogError`, `LogProcessingPerformance`, `LogMessageDeadLettered`, and the `LogDispatchLockAcquired/Ended/Lost` trio. The trio is left over from the advisory-lock dispatcher. | defined, never called → nobody (internal) | 16 |
| A2 | `GetUnprocessedMessagesService.AsyncEnumerable.cs:25-56` | The two `…CompiledQuery` static fields | → nobody, tests and benchmarks included | 32 |
| A3 | `Inbox/InboxRedisClient.cs:59-64` | `RedisExceptions` FrozenSet. Its only use was inlined at lines 75-79. | → nobody | 6 |
| A4 | `Utils/OutboxThrowHelper.cs:14`, `Utils/OutboxConstants.cs:6` | The `ThrowAggregate(params Exception[])` overload and `OutboxMessageTypeName` | → nobody. The only `ThrowAggregate` call binds to the `IEnumerable` overload. | 2 |
| A5 | `NpgsqlBatchBuffers.cs:30, 131-132` | The `_probe` `SELECT 1` staged before COMMIT when a save has no outcomes | Defensive only. With no outcomes, commit and rollback do the same thing: rows unlocked, nothing written. | 3 |
| A6 | `BackgroundService/ServiceCollectionExtensions.cs:43-44, 27-31` | Duplicate `TryAdd` registrations that `AddOutboxDispatcher()` (106-108, 116) already makes | idempotent duplicates | 5 |
| A7 | `OutboxBackgroundService.cs:66` | `\|\| _consecutiveOutages > 0`, which `result.PublisherUnavailable` already implies (`OutboxPipeline.cs:103`) | redundant condition | 1 |
| A8 | `Database/OutboxMessageEntity.cs:27-36`, `OutboxMessageEntityType.cs:19-28` | `Id` configured twice in each file. Merge each pair into one chain, then confirm with `dotnet ef migrations has-pending-model-changes`. | duplicate model config | 6 |
| A9 | `Princz.Outbox.csproj` + `Directory.Packages.props` | Packages with no type used anywhere: `DotNext.IO`, `DotNext.Unsafe`, `KZDev.PerfUtils`, `ReflectionIT.HighPerformance`, `SerilogTimings`, `StringPool`, `ZLinq`. Every consumer restores them today, because the library is packed. | → nobody. The only DotNext namespaces in use are `DotNext.Buffers` and `DotNext.Threading`. | 14 |
| A10 | `Repository/Npgsql/NpgsqlInboxRepository.cs` 18-19, 30-34, 39-40 and the `_transaction` arguments | The `(NpgsqlConnection, NpgsqlTransaction?)` constructor and every branch it feeds. The class is internal. | constructor → one test (`InboxProcessingTests:386`), which passes `transaction: null`, so `_transaction` is always null → tests only | 20 |
| A11 | `NpgsqlOutboxUnitOfWorkV2.cs:24, 38, 137` | The `commandPool` constructor parameter and the duplicate payload clear it requires | → `TrackingCommandPool` in one test → tests only. Skip this if S-B1 deletes V2 anyway. | 4 |
| A12 | `NpgsqlArrayOutboxUnitOfWork.cs:23, 33-36, 50, 99` | Unused public constructor, the nullable pool it forces, and the `_pool is null` branch | public constructor → nobody. The provider uses the internal constructor. | 6 |

A9 needs one check. `DotNext.IO` and `DotNext.Unsafe` may contribute types under the `DotNext.Buffers` namespace. Remove them, then run `dotnet build`. If the build passes, they're unused.

## Tier B: whole chains whose root is only tests or benchmarks

These are public types, so the safe route is `[Obsolete]` in 1.x and deletion in 2.0. The tests that exercise only these chains go with them.

### S-C1: the legacy reader family (~400 lines, 2 packages)

```
Pandatech.EFCore.PostgresExtensions (PackageReference, added explicitly in PR #6)
  → .ForUpdate(SkipLocked)              GetUnprocessedMessagesService.AsyncEnumerable.cs:45, 63
  → QueryAsAsyncEnumerableForUpdateLinq → OutboxDbMethods.QueryUnprocessedOutboxMessagesLinq:46-67
  → QueryUnprocessedOutboxMessagesBenchmark.cs:140                       root: benchmark
SqlQueryBatched → QueryAsAsyncEnumerable:11-14 → benchmark:109           root: benchmark
OutboxDbMethods.QueryUnprocessedOutboxMessages (EF and data-source overloads; the data-source overload passes transaction: null)
  → OutboxProcessorTests:75-99, OutboxStorageRegressionTests:128-133, benchmark:124, 154   root: tests and benchmarks
OutboxDbMethods.DrainPool (empty body) → OutboxStorageRegressionTests:113, 139             root: tests
All of the above return SlicedMemoryOwner<…Dto>
  → SlicedMemoryOwner, PooledArray, OutboxMessageDto, PooledOutboxMessageDto, IOutboxMessage
  → CommunityToolkit.HighPerformance (only SlicedMemoryOwner.cs:1, OutboxDbMethods.cs:1)
PooledOutboxMessageStructDto → DataAccessModesBenchmark only                           root: benchmark
OutboxQueryUnprocessedDuration metric → only these readers                             (H4)
```

Production reads through `NpgsqlOutboxStore.ReadSql` and uses none of this. Removing it **makes the library safer**. The EF overload and the data-source overload run `FOR UPDATE SKIP LOCKED` in autocommit, so the locks are released when the statement ends. A user who dispatched from them across instances would publish messages twice.

### S-C2: `IOutboxDbService`, a second write path (~45 lines)

```
TryAddSingleton<IOutboxDbService<T>> (ServiceCollectionExtensions.cs:45)
  → CreateDbContext / AddOutboxMessage / CreateOutboxMessageObject
  → TestDataFactory:84-162 (~30 test call sites), InsertSingleOutboxMessage, DataAccessModesBenchmark
```

Root: tests and benchmarks. It isn't in the README, and it bypasses the configured ID generator (H6). Seed tests through `AddPendingMessage` or the unit of work instead.

### S-B1: the `Prepared` writer (`NpgsqlOutboxUnitOfWorkV2`) (~170 lines)

```
NpgsqlBatchCommandPoolingPolicy + Pooling/Extensions.SetValues
  → V2 batch branch (94-148) → NpgsqlOutboxUnitOfWorkProvider.cs:58-60 → OutboxWriterMode.Prepared
  → docs/performance/options.md and benchmarks
```

The repository's own numbers show Prepared losing on both axes (`docs/performance/results-2026-11-04.md:61-66`):

| Writer | Time, 512 B / 8 KB, batch 100 | Allocated |
|---|---|---|
| Prepared | 4.65 / 8.64 ms | 4,471 B/msg |
| Array | 3.35 ms at 512 B | 4,183 B/msg |
| COPY | 7.69 ms at 8 KB | |

The default writer already prepares its statements. To remove V2:
1. Move `WriteCopyAsync` (V2:162-177) into a small COPY writer.
2. Mark `Prepared` `[Obsolete]` and map it to `Compatibility`.
3. Delete V2 and the pooling policy.

This also removes the riskiest pooled-object code, where parameter holders move between batch commands. Two related clean-ups:
- **Validation:** `NpgsqlOutboxUnitOfWorkProvider.cs:35-44` repeats on every unit of work the validation that registration already did. Validate once in the constructor and switch on a single `OutboxWriterMode`.
- **README:** README:184-185 is stale on this point.

### S-B2: `ByteAetherUlidMessageIdGenerator` (~29 lines, 1 package)

Root: benchmarks only. The default is `CysharpUlidMessageIdGenerator`. The benchmarks would need their own `ByteAether.Ulid` reference.

### S-B3: `MessageTypeHelper` name API (~50 lines)

`GetNameFromType`, `GetTypeFromName` and `TryGetTypeFromName` are used only by `UtilitiesTests` and `TestDataFactory`. `TryGetTypeFromName` has no caller at all. The library works only on integer ids: `Add`, `GetIdFromType` and `GetTypeFromId`. `ClearCache` can become internal, because the benchmarks see internals.

### S-C3: inbox replay members (~50 lines)

`IInboxRepository.RemoveAsync` has **no caller**, tests included. `TryAddAsync` and `SetRemoveAsync` each have one test caller. As a replay feature they are incomplete, because a replay needs both the database delete and the Redis removal. Either document and test them as an operator feature, or mark them obsolete.

## Tier C: optional layers whose cost exceeds their value

### S-C4: the Redis inbox layer (~250 lines, 3 packages)

```
StackExchange.Redis, RedLock.net, Polly.Core (used only under Inbox/)
  → InboxRedisClient, RedLockFactoryHelper, InboxService (+ DatabaseOnlyInboxService null object)
  → IInboxService → InboxConsumer lock/cache/mark (28-48, 52-72, 109-125)
  → InboxRedisCheckDuration/MarkDuration metrics, OutboxLogger:41, 44
  → the Redis overloads of AddInboxServices / AddNpgsqlInboxServices
```

Root: public API and tests. The README calls it "best-effort", and the sample app and comparison harness use the database-only path.

Deduplication and retry live entirely in the uncommitted marker transaction, so removing this layer **weakens no guarantee**. The lock only advises, and falls back to the database when it fails. Removing it:
- fixes H5
- saves 3-5 Redis round trips per message
- stops the metrics recording about 0 ms per message in database-only mode
- drops `RedLockNet.IRedLock` from the public `IInboxService`

The cost is a breaking change to the `InboxConsumer<T>` constructor for every user consumer. Mark it obsolete in 1.x and remove it in 2.0.

A smaller change in the same area: `InboxConsumer.cs:10, 26` is the library's only use of Serilog (`LogContext.PushProperty`). Replace it with `logger.BeginScope(...)`, which works with any logger, and drop `Serilog.Extensions.Logging`.

### S-D2: the scoped dispatch mode (~35 lines, fixes H1)

```
AddScopedMassTransitOutboxPublisher (ServiceCollectionExtensions.cs:115-131)
  → OutboxDispatchLifetime { PerBatchScope }
  → Lazy<OutboxDispatcher?> + throwaway scope + RunInScopeAsync (OutboxPipeline.cs:17-35, 117-131)
```

Root: public API that hasn't shipped. It was added in this PR stack (`40dd355`) and isn't on `main`. No test, sample or document uses it except the release notes. Dropping it means the singleton dispatcher is resolved directly. On `main` every batch got a DI scope, so users who relied on MassTransit scoped publish filters would lose them. Decide that before the release, not after.

### S-D3: `IOutboxPublisher.PublishIsolatedAsync` (~6 lines)

Its only real override was the publish gate, which `e67c238` removed. It now always equals `PublishAsync`, and the only overrides left are two test fakes. Always call `PublishAsync`, but keep the `alone` flag, because the `catch … when (!alone)` filter needs it. The method itself is public API from `main`, so mark it obsolete.

## Tier D: product decisions, not dead code

| id | What | Trade-off |
|---|---|---|
| D9 | `RabbitMqConfirmedChannel.cs` (255 lines): custom confirm correlation with pooled waiters, replacing the client's own confirm tracking | It cuts allocation from about 1,436 to 346 B per message on the real stack. But a waiter settled by mistake marks an unconfirmed message processed, and that is a **lost message**. Only the two-owner reference count prevents it. Keep this only if the allocation target is a requirement. |
| W11 | `MemoryPackOutboxSerializer` in core | Moving it into an integration package, as MessagePack already is, removes MemoryPack from every consumer's restore. It is documented as supported. |
| D6 | `OutboxPipeline.DispatchAsync` "wave", a second dispatch path used only by tests | It is public on `main`, and the 2026-11-05 plan kept it on purpose. |
| W12 | `PoolingAsyncValueTaskMethodBuilder` on methods that run once per transaction | The gain is too small to matter either way. |
| D7b | `_totalIterations` and `_totalProcessedMessages`, which only feed two log lines | `int` overflows after 2^31 messages. Either delete them or widen them to `long`. |

## Outside the library

- `integrations/Princz.Outbox.CommandPool`, `benchmarks/Outbox.StreamingComparison` and `benchmarks/Outbox.DispatchComparison` use the removed lease API: `ClaimAsync(claimToken, leaseDuration)` and `OutboxLeasedMessage`. They don't compile against this branch and aren't in the solution. `Global.cs:4` keeps `InternalsVisibleTo` only so that they can reach an internal constructor. Either update them or delete them, together with the `InternalsVisibleTo`.
- `NpgsqlOutboxReadBatch.cs:47-48`: the `internal Connection` exists only as a seam for failure tests. That's acceptable.

## Found by the `/simplify` pass

Four more reviewers covered reuse, simplification, efficiency and altitude, and reported only what this report had missed.

**Simplification**

| id | Where | Finding | Simpler form |
|---|---|---|---|
| F1 | `NpgsqlOutboxStore.cs:92` + `OutboxDispatcher.cs:39-43` | An empty batch is disposed in the store and again by the dispatcher. A caller of the public `ReadBatchAsync` gets an already-disposed batch. | Delete line 92. The dispatcher already disposes the batch on every path. |
| F2 | `OutboxDrainResult.MayHaveMore`, `OutboxPipeline.cs:79, 103, 110-111` | Outage gets folded into "may have more" and then taken back out at each layer. | `MayHaveMore = Acquired >= batchSize \|\| Released > 0`, with outage handled only by the worker. Retried rows wait for `next_retry_at`, so they don't justify an immediate re-read. |
| F3 | `NpgsqlBatchBuffers.cs:24, 53, 62, 146` | `Connection` duplicates `_lease.Connection`. | `Connection => _lease.Connection` |
| F4 | `Global.cs:8-10`, csproj `AllowUnsafeBlocks` | Module-wide `SkipLocalsInit` and unsafe blocks exist for one fixed 256-Guid `stackalloc`. | `stackalloc Guid[size]`, then drop both settings. |
| F5 | `GetUnprocessedMessagesService*.cs` | The new eligibility predicate was pasted into five places, two of them dead (A2). The LINQ copies use the app clock and the SQL copies use `clock_timestamp()`. | Covered by S-C1. If S-C1 waits, use one shared expression. |

**Reuse**

| id | Where | Finding | Simpler form |
|---|---|---|---|
| F6 | `OutboxMessageBatch.cs:19-21, 61-66, 118-132` | A hand-written growable pooled buffer | `DotNext.Buffers.PoolingArrayBufferWriter<byte>`, which the write path already uses |
| F7 | `NpgsqlOutboxReadBatch.cs:77-105` | A hand-written stack-or-pool scratch buffer | `DotNext.Buffers.SpanOwner<Guid>` |
| F8 | `RabbitMqConfirmedChannel.cs:166-254` | `ConfirmWaiter` hand-writes an `IValueTaskSource` with cancellation | `DotNext.Threading.Tasks.ValueTaskCompletionSource`, plus `DefaultObjectPool`. This applies only if D9 is kept. |
| F9 | `InboxRedisClient.cs:~70-80` | A hand-written exception filter | Polly `PredicateBuilder().Handle<…>()`. This applies only if S-C4 is not taken. |

**Efficiency**

| id | Where | Finding | Simpler form |
|---|---|---|---|
| F10 | `NpgsqlBatchBuffers.cs:24, 59-62`, `NpgsqlOutboxStore.cs:44-51` | On the EF path, each pooled slot keeps a whole `DbContext` alive indefinitely, only to hold its connection. With a pooled context factory, its pool lease is never returned. | Resolve one `NpgsqlDataSource` at registration and use the data-source constructor. That also removes the second store mode and the singleton-factory rule. |
| F11 | `NpgsqlBatchBuffers`, `NpgsqlOutboxStore.cs:68, 82-86` | The slots pin physical connections because reused commands carry prepared-statement state. That forces `IsUsable`, a drop loop and drop-on-failure, and it bypasses Npgsql's connection lifetime and pruning. | Pool only the managed arrays and lists. Open per batch through the data source. Npgsql keeps prepared statements on the physical connector, so re-preparing costs no round trip. Measure the change against the allocation benchmark. |
| F12 | `OutboxPipeline.cs:69, 98` | `TryDispatchNextBatchAsync` became `async Task<bool>`, and lanes now start through `Task.Run`. That adds one allocation per batch plus a thread-pool hop per lane. | Pooled `ValueTask<bool>` with lanes started directly, as `main` did |
| F13 | `OutboxDispatcher.cs:47, 140` | `failures` (about 4 KB for a batch of 100) is rented and fully cleared on every batch. | Rent it lazily, or clear only `[0..failed)`. |
| F14 | `RabbitMqConfirmedChannel.cs:115-120` | A multiple-ack walks all pending confirms under the lock that sends also need, so a full window costs quadratic time. | A queue ordered by sequence number, popped while `Sequence <= tag` |
| F15 | `OutboxDispatcher.cs:162` | `new ParallelOptions` on every batch in a singleton | A readonly field |

## Keep

These look removable, but each one protects a guarantee.

**Dispatch**
- `OutboxErrorText.ForStorage`: an error text that PostgreSQL rejects fails the save, so a poison message would never dead-letter.
- `RequireOwned` (`NpgsqlOutboxReadBatch.cs:77-106`): the SQL guards don't catch an unlocked row that belongs to another dispatcher, which would be marked processed without being published.
- Outage, Unavailable and Failed classification, and `IndependentOfMessage`: without them a broker outage spends every message's retries.
- The Interrupted alone-republish loop: a message that kills a channel must not spend its neighbours' retries.
- The save timeout with its grace period, independent of host stop: an unrecorded publish gets sent again.
- The `BatchReadTimeout` deadline, and the cancellation handling that releases messages without charging them on host stop.
- The publisher's `_active`, `_drained` and `_disposeTask`, and `ReplaceClosedChannelAsync`: a publish during disposal, and a closed channel, both count as an outage rather than a retry.
- `NpgsqlBatchBuffers` drop-on-failure, the `Messages`-after-dispose guard, and `_reusable`: they keep pooled buffers from being reused while still in use.
- The throw guards for `singleDispatcher` and `PublishAfterCommit`: these are shipped overloads, and failing loudly is better than silently ignoring them.

**Write path**
- `OutboxWriterLifetime`: it stops a pooled buffer going back to the pool while an insert still uses it.
- `Committed()` swallowing notifier errors: the rows are already durable.
- Signalling only after the transaction commits: this is the "no signal before commit" rule.
- The Compatibility, Array and COPY writers, which are each the measured winner somewhere.
- `CommitWithInsert`, and its rejection for COPY.
- The provider `catch` that disposes the connection when `BeginTransaction` fails.
- `SystemTextJsonOutboxSerializer` pooling: it is on the production write path, at 0 B per message.
- The interceptor's lease reset, claim/release, and detach-on-failure. Each one protects pooled contexts or retries.
- `MessageTypeHelper.Add`, `GetIdFromType` and `GetTypeFromId`: consumers must call `Add`, so these are required API.

**Inbox and database**
- The `ConsumeMessage(T)` compatibility overload.
- The throwing `BeginProcessingAsync` default.
- `ExecuteProcessingAsync` and the EF execution-strategy override.
- The `processed = false` reset and `ChangeTracker.Clear()` on retry.
- The `_committed` guards.
- `ownsContext`.
- `ON CONFLICT DO NOTHING`.
- `OutboxCleanupService`, `OutboxModelConventions`, the `Type` foreign key, and `DesignTimeOutboxDbContextFactory`.
- The shipped migrations. A squash is possible only once every database has applied `20261107195246`. It would reuse that id for a baseline migration, rewrite the upgrade test, and regenerate `outbox.sql`.

## Suggested order

Each step is one commit, and each has a check that must pass.

1. **H0: message identity.** Check: the three regression tests above pass, and `dotnet test` stays green.
2. **H1, H2 and F1.** Check:
   - a test where publisher resolution fails once and the next batch succeeds
   - `RabbitMqOutboxPublisherTests` stays green
   - the allocation contract tests are updated to the new per-message string
3. **H3:** an owner decision, either restore `ConfigureAwait` or document the assumption.
4. **Tier A** (A1-A12). Check: `dotnet build` passes with 0 errors, and the test count doesn't change except for the removed A10 test overload. Before A8, check `dotnet ef migrations has-pending-model-changes`.
5. **S-D2 and S-D3:** decide before PR #6 merges, because S-D2 isn't released yet.
6. **F10-F15:** check each against the existing allocation and throughput benchmarks. Keep a change only if it doesn't regress them.
7. **Tier B and S-C4:** mark them `[Obsolete]` in 1.x and delete them in 2.0. That is about 1,000 lines and 6 more packages.
8. **Tier D:** product decisions, to settle with measurements.

## Architecture diagram

- After the fixes: `.archify/architecture-outbox-after-fixes-20261108-180000/outbox-after-fixes.html`, cited at `953ba3a`. Obsolete branches are dashed.
- Before the fixes: `.archify/architecture-outbox-simplify-20261108-100242/outbox-simplify.html`, cited at `c7d4ab7`.

Both passed schema, delivery and provenance checks. The browser check didn't run, because no Chrome is installed on the host.
