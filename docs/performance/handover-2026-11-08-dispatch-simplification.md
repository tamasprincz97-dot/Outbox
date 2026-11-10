# Handover: dispatch simplification, Npgsql reuse and benchmarks (2026-11-07/08)

> **Historical.** A dated snapshot; paths, commits and results are stale. Current state: [README](../../README.md) and [release notes](release-notes.md).

This document lets another person or agent continue the work without the original conversation. It records what was done, why, what failed and was reverted, what was measured, and what is still open. The measured numbers and the benchmark code are in [benchmark-results-2026-11-08.md](benchmark-results-2026-11-08.md).

## 1. Where things are

| Item | Value |
|---|---|
| Repository | `tamasprincz97-dot/Outbox` |
| Working tree | `C:\Users\tamas\source\repos\Outbox-alloc` (git worktree) |
| Branch | `perf/dispatch-allocations`, pushed to `origin`; head `c7d4ab7` |
| Main working tree | `C:\Users\tamas\source\repos\Outbox` on `feature/outbox-dispatch-di-v2`. It holds another session's uncommitted named-argument edits; don't touch them. |
| Pull request | The agent could not create one (`gh` is not installed and the GitHub connector isn't authorized); the owner said they would open it. Check GitHub for its current state. |
| Local backup branch | `backup/perf-dispatch-allocations-pre-msgfix`: the branch before its commit messages were rewritten. It can be deleted. |
| Test database for benchmarks | Docker container `outbox-dataaccess-bench-pg`, `postgres:17-alpine`, `127.0.0.1:5432`, user and password `postgres`. The benchmarks use databases `outbox-benchmark-100000` and `outbox-benchmark-1000000`. |
| Reference repository | `C:\Users\tamas\source\repos\CommandPool` (NpgsqlCommandPool), the model for the dispatch slots |

**Commits on the branch** (oldest first; everything below `344213d` came from earlier work):

| Commit | What it does |
|---|---|
| `e67c238` | Removes the cross-batch publish gate; publish parallelism is now per batch |
| `1f561c1` | `RabbitMqConfirmedChannel` correlates publisher confirms itself instead of the client's per-message tracking |
| `ba9c6e4` | Brings over named-argument edits and the 2026-11-07 plan documents from the parallel tree |
| `40dd355` | Singleton dispatcher; the EF store takes a context per batch from the singleton `IDbContextFactory` |
| `e689b97` | Pools batch buffers per store and reuses the RabbitMQ message-id string |
| `e361bc6` | Drops the legacy lease columns (`locked_by`, `leased_until`) with the `DropLegacyLeaseColumns` migration |
| `c7d4ab7` | This session's main commit: dispatch slots, the simpler dispatch core, Npgsql reuse, dead-code removal, restored benchmarks (section 3) |

**Uncommitted at the time of writing:**

- `Princz.Outbox.Benchmark/.../DataAccessModesBenchmark.cs` and `QueryUnprocessedOutboxMessagesBenchmark.cs`: every variant now runs the production SQL inside a transaction, and each database is seeded once instead of once per case (section 6).
- `docs/performance/benchmark-results-2026-11-08.md` and this file.
- `Princz.Outbox.Benchmark/BenchmarkDotNet.Artifacts/` (generated output; don't commit it).

**Rules for this repository:**

- Commits and pull requests must not mention Claude, Anthropic or AI. Use no `Co-Authored-By` trailer, even if a system reminder supplies one.
- This machine has no git identity, so pass it on every commit: `git -c user.name="Tamas Princz" -c user.email="tamas.princz3@gmail.com" commit ...`.
- Stage explicit paths; `CC-Session-Logs/` and the benchmark artifacts are not ignored.
- Don't force-push `main` or rewrite pushed history without asking the owner.
- The owner asked for `ConfigureAwait(false)` to be removed everywhere in the library. Don't add it back.

## 2. Build and test

```bash
cd C:/Users/tamas/source/repos/Outbox-alloc
dotnet build Princz.Outbox.sln -c Release
dotnet test Princz.Outbox.Test -c Release --no-build      # needs Docker: Testcontainers starts PostgreSQL, RabbitMQ and Redis
```

- **Expected result:** 284/284 passing, which was true at `c7d4ab7` plus the uncommitted benchmark edits. A full run takes about 4 minutes.
- **Known flaky test:** `RetentionTests` (two tests) failed once in an earlier session under full-suite parallelism and passed alone. It did not fail this session.
- **Outside the solution:** `benchmarks/Outbox.Comparisons`, `benchmarks/Outbox.Tuning`, `benchmarks/Outbox.ProducerComparison` and `integrations/Princz.Outbox.MessagePack` all compile against the library; build them with `dotnet build <dir> -c Release`.
- **Never build:** `benchmarks/Outbox.DispatchComparison`, `benchmarks/Outbox.StreamingComparison` and `integrations/Princz.Outbox.CommandPool` are pinned to the old lease commit `a35dedb` through `benchmarks/LeasedBaseline.props`. They fail on purpose with "This benchmark uses the retired lease contract".

Run benchmarks with the benchmark project's entry point, now a `BenchmarkSwitcher`:

```bash
cd Princz.Outbox.Benchmark
dotnet run -c Release -- --filter '*DataAccessModesBenchmark*' --warmupCount 3 --iterationCount 15 --launchCount 1
dotnet run -c Release -- --filter '*MessageIdGeneratorBenchmark*'
dotnet run -c Release -- --debug-in-process --filter '*X*'   # in-process, for stepping through
```

## 3. What changed in the library, and why

### 3.1 Dispatch store: dedicated dispatch slots

| File | Change |
|---|---|
| `Outbox/Storage/NpgsqlBatchBuffers.cs` | Now a slot that owns its connection. `Attach(lease)` binds the read command and save batch once; `ReadAsync(transaction, ...)` and `SaveAsync(transaction, ...)` change only the transaction; `IsUsable` is true while `FullState == Open`; `Dispose` (idempotent) closes the connection. |
| `Outbox/Storage/NpgsqlOutboxStore.cs` | `ReadBatchAsync` rents a slot, drops it while `!IsUsable`, attaches a new connection only to a new slot, begins a transaction and reads. A failed read drops the slot. `Dispose` disposes the pool, which closes idle slots. `ConnectionLease` also implements `IDisposable`. |
| `Outbox/Storage/NpgsqlOutboxReadBatch.cs` | Holds the transaction and the slot (no lease). On dispose it ends the transaction, then drops the slot if the save failed, or returns it otherwise. |
| `Outbox/Storage/NpgsqlCommandPool.cs` | Deleted. The read command lives in the slot. |

**Why.** Npgsql tracks a prepared statement by name per physical connection. A reused `NpgsqlCommand` or `NpgsqlBatchCommand` keeps the name from its last connection, and `PrepareAsync` does not re-check it against the new one. So a pooled prepared object that moves between connections can run a statement that doesn't exist there, or that means something else. The V2 writer experiment reproduced both: `26000: prepared statement "_p1" does not exist`, and `08P01: bind message supplies 4 parameters, but prepared statement "_p1" requires 0`.

The old store took a pooled connection from the data source for every batch and rebound its pooled read command and save batch to it. It only worked because statement names happened to line up on each connection. CommandPool avoids the problem by binding each prepared object to one dedicated connection for life (`PreparedCommandSlot.AttachAsync`, and `SlotBatch` in `Experimental/CoalescingWriterOfT.Execute.cs`); the store now does the same.

**Effect, measured:**

- Time unchanged.
- Allocation 7.71 → 7.23 KB per 100-message read.
- Idle slots keep their connections open: at most as many as batches ran at once, so pool sizing must cover `ConcurrentBatches` plus admin calls (dead-letter listing and replay still open their own connections). This is in the release notes.

**Things that did not work, all reverted:**

1. Adding pooled `NpgsqlBatchCommand`s to a fresh `connection.CreateBatch()` in the V2 writer: fails with the errors above.
2. A pooled `NpgsqlBatch` that owns its commands, rebound to each unit's connection (`NpgsqlOutboxInsertBatch`): same errors.
3. Resetting prepared state by reassigning `CommandText` (`NpgsqlReuse.Detach`). `CommandText` does call `ResetPreparation()`, but the V2 tests still failed.

The cause behind 2 and 3 was never pinned down. Decompiling Npgsql with `ilspycmd` was blocked by the permission classifier; the GitHub source was read instead (`NpgsqlCommand.Prepare`, `NpgsqlBatchCommand.ExplicitPrepare`).

### 3.2 Writers

| File | Change |
|---|---|
| `UnitOfWork/Npgsql/NpgsqlOutboxUnitOfWorkV2.cs` | Unchanged in behaviour (only `ConfigureAwait` removed). It must keep moving the typed parameters from pooled holders into new batch commands per commit, because it runs on the caller's business connection and cannot own one. `V2_SeparateDataSources_DoNotReuseAnotherConnectorsPreparedStatement` guards this. |
| `UnitOfWork/Npgsql/Pooling/NpgsqlArrayWriteBuffer.cs` | Owns one reusable `NpgsqlBatch` with the insert `NpgsqlBatchCommand` (`Insert`) and a `COMMIT` command; `Bind(connection, transaction, content, commit)` returns it. The per-commit clone of four parameters into a new batch is gone. This is safe because the array insert is never explicitly prepared. |
| `UnitOfWork/Npgsql/NpgsqlArrayOutboxUnitOfWork.cs` | One line: `await _buffer.Bind(...).ExecuteNonQueryAsync(ct)`. |
| `UnitOfWork/Npgsql/Pooling/Extensions.cs` | Deleted the unused `SetValues(NpgsqlCommand, ...)` overload. |
| `benchmarks/Outbox.ProducerComparison/ArrayCommitPrototype.cs` | Uses the new `Bind` and `Insert`; its parameter-moving helper is gone. |

### 3.3 Dispatcher (`Outbox/BackgroundService/OutboxDispatcher.cs`)

- **Polly removed:** the `IsolatedPublishRetry` pipeline, the `firstAttempt` trick and `RetryInterruptedPublishAsync` are gone. An interrupted message is republished alone with `PublishAtAsync(i, ..., alone: true)`. The deadline check in that loop was redundant, because `PublishAtAsync` returns at once after the deadline and leaves the message Interrupted, so it is released without spending a retry.
- **Publishing is no longer wrapped in `try/finally`.** It cannot throw, so `OutboxPublishDuration` is recorded directly afterwards.
- **`failures` is rented up front** instead of lazily.
- **Outcome sorting is a `switch`:** `Published` saves; `Failed`, or `Unavailable` when another message reached the broker, spends a retry; `Unavailable` or `Outage` without that is an outage; `Unfinished` and `Interrupted` are released.
- **Kept, because tests depend on them:** the sequential path for one message or parallelism 1, the separate method that holds the `Parallel.ForAsync` closure, the outage rule, the save grace period after a host stop, the three per-batch CTSs (a `ponytail:` comment explains why they aren't pooled) and the pooling async builders (the allocation test allows ≤ 512 B per warm 100-message batch).
- **`OutboxDispatchResult.Published` is removed:** `Acknowledged` carries the same count, because a result exists only after the save committed. The record is now `(Acquired, Acknowledged, Retried, Released = 0, PublisherUnavailable = false)`.

### 3.4 Pipeline (`Outbox/BackgroundService/OutboxPipeline.cs`)

- **The dispatcher lifetime is resolved once:** a `Lazy<OutboxDispatcher?>` built in the constructor, still on the first batch rather than at startup. It replaces the racy `_singleton`/`_perBatchScope` pair. `null` means the dispatcher is scoped (`AddScopedMassTransitOutboxPublisher`), so each batch gets its own scope.
- **`DispatchAsync` (one wave of `ConcurrentBatches` batches):** `Task.Run` per batch plus `Task.WhenAll`. A faulted batch's exception is rethrown ahead of a cancellation. The duplicated `ConcurrentBatches` 1..4 check and the special case for one batch are gone. A cancellation now surfaces as the `TaskCanceledException` from `WhenAll`, not the original exception object.
- **`DrainAsync`:**
  - It runs one batch first, so an idle worker pays one read, then `ConcurrentBatches` lanes started with `Task.Run` and joined with `Task.WhenAll`.
  - The 64-batch cap and the `needsAnotherPass`/`stopStartingBatches` flags are gone; both flags are derived from `total`.
  - It keeps a single error, with a real failure ranked above a cancellation, instead of a list and an `AggregateException`.
  - Its returned `MayHaveMore` is `Released > 0 || Retried > 0 || PublisherUnavailable`.
- **`RunBatchAsync` is private now.**

### 3.5 Worker (`Outbox/BackgroundService/OutboxBackgroundService.cs`)

- **Constructor:** `(IOptions<OutboxOptions>, ILogger, OutboxNotifier, OutboxPipeline, TimeProvider? = null)`. Notifier and pipeline are required, so there are no fallback instances. `AddOutboxProcessorBackgroundService` now also `TryAdd`s `OutboxPipeline`.
- **No Polly:** both pipelines, `BatchProgress`, `RunSignaledDrainAsync`, the replay-the-first-outcome adapters, the linked lifetime CTS and the awaited poller are gone. The public `SignalNewMessages()` is gone; tests signal through the `OutboxNotifier`.
- **Main loop:** wait for a signal, then drain until idle. On an exception that is not a shutdown cancellation, log `LogProcessorTickFailed` with an attempt count, wait `Math.Min(2 * errors, 30)` seconds on the registered clock, and signal again.
- **Draining:** it always calls `DrainAsync`; there is no separate branch for `ConcurrentBatches == 1`. After an outage it waits `GetPublisherOutageDelay` (1, 2, 4, 8, 16, then 30 s) and keeps going while `mayHaveMore || _consecutiveOutages > 0`.
- **Fixed during testing:** an outage ends only after a drain with no error. A failed read had wrongly reset the counter, which restarted the outage backoff at 1 s. `HostedWorker_UsesRegisteredClockForRecoveryPollAndBrokerBackoff(true)` caught it.
- **Poller:** a plain `async Task` started fire-and-forget on `stoppingToken`.
- **Logging (`Utils/OutboxLogger.cs`):** `LogIterationCompleted` is now Debug and reads "Drain {n} completed"; `LogStartingIteration` and `LogOperationCancelled` are deleted.

### 3.6 Options, DI, packages, dead code

- **`OutboxOptions`:** `ConcurrentBatches` must be at least 1; the upper bound of 4 is gone. It dated from the removed cross-batch gate.
- **`Global.cs`:** `[module: SkipLocalsInit]`, plus `InternalsVisibleTo("Princz.Outbox.Benchmark")`. `AllowUnsafeBlocks` is on in `Princz.Outbox.csproj`. The library's only `stackalloc` is in `RequireOwned`, and it writes its buffer fully before reading it.
- **`ConfigureAwait(false)`:** removed from the library and the MessagePack integration, as the owner asked. Risk: a caller with a `SynchronizationContext` (a UI thread, classic ASP.NET) that blocks on these APIs can deadlock. This is in the release notes.
- **`OutboxMessageBatch`:** descriptors are a private reference-free `(Guid, TypeId, Offset, Length, RetryCount)`. The public `OutboxStoredMessage` is built on read, and growing the payload buffer no longer needs to re-point descriptors.
- **`RequireOwned`:** uses stack scratch space up to 256 Guids (4 KB) and rents above that.
- **Deleted:** `IAddOutboxMessage` and `OutboxProcessorConfig`. The library now references `Npgsql.EntityFrameworkCore.PostgreSQL` directly (version 10.0.0 in `Directory.Packages.props`), instead of getting it through `EFCore.BulkExtensions.PostgreSql`, which moved to the test project.
- **Kept, at the owner's request:** `OutboxDbMethods`, `GetUnprocessedMessagesService`, `ByteAetherUlidMessageIdGenerator`, `PooledOutboxMessageStructDto`, `PooledArray`, the DTOs and `SlicedMemoryOwner`. They were changed slightly to match the schema:
  - `GetUnprocessedMessagesService` SQL and LINQ now use the dispatch read's eligibility (`failed_permanently_on_utc IS NULL`, `next_retry_at`), `ORDER BY occurred_on_utc, id`, and `FOR UPDATE SKIP LOCKED` instead of `FOR NO KEY UPDATE`.
  - `OutboxMessageDto` and `PooledOutboxMessageDto` gain `RetryCount`.
  - `OutboxDbMethods`' Npgsql reader uses `NpgsqlOutboxStore.ReadSql`, reads the new column order, and has a new overload that takes a caller's `NpgsqlConnection` and `NpgsqlTransaction`.
- **Benchmarks updated:** `DataAccessModesBenchmark` restored (its commented-out variants enabled again, with the production read as baseline); `MessageIdGeneratorBenchmark` added; `Princz.Outbox.Benchmark/Program.cs` uses a `BenchmarkSwitcher` again.

### 3.7 Release notes

`docs/performance/release-notes.md` (1.2.0-preview.2) lists:

- dispatch slots and pool sizing,
- the removed `Published`,
- the unbounded `ConcurrentBatches`,
- the worker backoff without Polly and the log-level change,
- the reused array-writer batch,
- the package changes,
- the legacy readers on the production query,
- `SkipLocalsInit` and the `ConfigureAwait` deadlock risk.

## 4. Audit performed

A workflow ran 5 read-only auditors (dispatcher, pipeline, worker, Npgsql command use, unused classes), and every proposed change went to its own skeptic, 64 agents in total. The full output is in the agent's temp directory and is not in the repo. Verdicts that matter for future work:

- **Confirmed and applied:** everything in sections 3.3–3.6.
- **Refuted or not applied:**
  - Moving `IOutboxDbService` into the test project. About 25 test resolutions rely on its DI registration.
  - The V2 "pool whole commands" proposal. The verifier accepted it, but it is wrong; see 3.1.
  - Deleting `integrations/Princz.Outbox.CommandPool` and the two lease-baseline benchmarks. They hold recorded comparisons; that's the owner's decision.
- **Kept on purpose:**
  - Inbox and admin commands (dead letters, replay) still create commands per call; they aren't on a hot path.
  - The dispatcher still predicts dead-lettering itself, duplicating the store's rule, to feed `MessagesFailedPermanently`, because `OutboxSavedOutcomes` has no dead-letter count.

## 5. Findings from the benchmarks

Full tables and code: [benchmark-results-2026-11-08.md](benchmark-results-2026-11-08.md).

1. **Stack instead of pool in `RequireOwned`:** about 7% (1.5 ns per message) at 100 messages, within noise. `SkipLocalsInit` adds nothing measurable.
2. **InlineArray payloads:**
   - The two restrictions can be worked around: a generic buffer type viewed with `Unsafe.As` + `MemoryMarshal.CreateSpan`, inside a pooled `MemoryManager<byte>` that hands out `ReadOnlyMemory` without allocating, with pinning through `GCHandle`.
   - Even then it's only 9% faster at 64 B, the same at 256 B, and 7–15% slower at 1 KB, and each message reserves its full size. Not adopted.
3. **ByteAether ID generator:** 18% slower than Cysharp on the timestamp overload the writers use (8.06 vs 6.83 ns). Cysharp stays registered.
4. **Legacy readers against the production read:** the first runs showed them 7–34× slower, mostly because their SQL missed the partial index `IX_outbox_messages_pending` and they had no transaction. Those runs measured SQL, not pooling. **Corrected runs are in progress** (section 6).
5. **Dispatch slots:** no speed change, 6% less allocation per 100-message read, and no prepared objects moving between connections.
6. **Allocation per message overall:** after the earlier commits, about 235 B per message on the real stack (PostgreSQL + RabbitMQ), about 90% of it inside RabbitMQ.Client. The earlier session note `C:\Users\tamas\Obsidian\Vault\CodingVault\Coding\Princz Outbox\Sessions\2026-11-07-20_34-dispatch-allocation-reduction.md` has the breakdown.

## 6. Work in progress at handover

**Done 2026-11-08:** `DataAccessModesBenchmark` was rerun with the corrected SQL at batch 100; the owner asked to skip the other batch sizes and `QueryUnprocessedOutboxMessagesBenchmark`. Results are in section 4b of `benchmark-results-2026-11-08.md`: every Npgsql variant takes 1.11–1.32 ms (a tie within noise), and the production slab allocates the least (6.53 KB vs 7.6 KB for the struct DTO, 12.8 KB for `PooledArray` per row, 27.8 KB for plain commands). No pooling approach beats the slab.

The uncommitted benchmark edits:

- **Production SQL everywhere.** `SqlQuery` and `SqlQueryPooling` keep their column lists (so each variant's column numbers stay valid) but now use the dispatch read's `WHERE`, `ORDER BY occurred_on_utc, id` and `FOR UPDATE SKIP LOCKED`.
- **A transaction per call.** Every Npgsql variant opens a ReadCommitted transaction on `_connection` and rolls it back; the plain `NpgSqlCommand` variant now uses `_connection` too. The EF variants begin a transaction. The LINQ variant uses `.ForUpdate(LockBehavior.SkipLocked)` with the production filters, so the context options add `.UseQueryLocks()`.
- **`QueryUnprocessedOutboxMessagesBenchmark`:**
  - Its EF variants begin a transaction.
  - Its Npgsql variant uses the new `OutboxDbMethods` overload on a connection and transaction.
  - It now disposes each `PooledOutboxMessageDto`. Before, it never returned the rented arrays to the pool, which inflated its allocations.
- **Seed once.** Each benchmark's database is named by row count (`outbox-benchmark-{TotalItems}`). `IsSeeded` counts unprocessed rows and skips the drop and reseed when the count is right. This works because every variant rolls back, so the rows never change.

**To finish:** commit the benchmark files and both documents.

**Researched, not built: an unpinned command pool.** Npgsql already keeps prepared statements per physical connection (`PreparedStatementManager.BySql`, keyed by SQL text, persistent across `Close()`), and `NpgsqlCommand` detects a change of connection (`_connectorPreparedOn`) and resets itself. A plain `ObjectPool<NpgsqlCommand>` per operation, with `if (!cmd.IsPrepared) await cmd.PrepareAsync()` after binding the connection, therefore needs no dictionary keyed by connection id and no pinned connections. The cause of the earlier `_p1 does not exist` failures is unexplained and must be reproduced by a test before relying on this.

## 7. Open questions and next steps

- **Whether to delete the five listed classes.** The owner asked to keep them and "try to use" them. Their only production use would be a pooling technique that beats the slab, which the corrected run decides. If they lose again, deleting them removes about 400 lines and three packages (`ByteAether.Ulid`, `Pandatech.EFCore.PostgresExtensions`, `CommunityToolkit.HighPerformance`); the DTOs and `PooledArray` would move into the benchmark project.
- **Remaining allocation.** About 7.2 KB per 100-message read goes to the transaction, the reader and the async steps. Find out where with an allocation trace (`dotnet-trace` with the gc-verbose profile, or an `EventListener` on `GCAllocationTick`).
- **Table 7's +27 KB at batch 50 000** after slots is unexplained.
- **Idle slots keep their connections open forever** and have no keep-alive. If PostgreSQL kills an idle connection, the first batch on that slot fails, the worker backs off, and the slot is replaced. Add an idle trim or a keep-alive if that turns out to matter.
- **Scratch benchmarks behind tables 1–3** live only in the temp scratchpad (`scratchbench/Program.cs`, `scratchbench/InlinePayload.cs`). Their code is reproduced in the benchmark document. Move them into `benchmarks/` if they should stay runnable.
- **Pull request.** Open one from `perf/dispatch-allocations` to `main`. It also contains the seven `feature/outbox-dispatch-di` commits that aren't on `main`. A draft body exists from earlier in the session but predates `c7d4ab7`; rewrite it from sections 3 and 5.
