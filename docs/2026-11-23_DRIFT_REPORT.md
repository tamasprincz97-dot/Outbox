# Drift report, 2026-11-23

Every Markdown file under `docs/` (96 files) checked against the code of `feat/masstransit-wolverine-interop` at `9a6ff3d`. Read-only: nothing was built or run. Only divergences are listed. Older documents are history; their stale facts are listed briefly. Items that were dropped rather than drifted are collected in `docs/2026-11-23-dropped-items.md`.

Found by ten parallel readers, one per slice of `docs/`. Each bullet cites the document line and the code evidence. Spot-checked, not re-verified one by one.


## 2026-11-09-storage-layouts.md

A plan document; almost every revision (1 to 7 and the spike fixes) is implemented. Stale facts only:

- Paths and package: 4.2/4.14 (`:136`, `:748-756`) put `OutboxPartitioning`, `OutboxSchemaCheck`, `AddOutboxPartitioning` and `PartitioningMarker` in `Princz.Outbox/Outbox/...` and `ServiceCollectionExtensions`. Code: `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxPartitioning.cs`, `.../Storage/OutboxSchemaCheck.cs`, `NpgsqlOutboxServiceCollectionExtensions.cs` (marker is `OutboxPartitioningMarker`). This is the package split, not an error in the code.
- `outbox.time_bound` (4.3, `:218`, `:263`) does not exist. It became `outbox.id_upper_bound` (release-notes.md:151). `partition_tables` reads bounds with a new `outbox.uuid_constant(conbin, n)`, not `pg_get_constraintdef` (`:229-230` against OutboxPartitioning.cs:60-75).
- Validator rule 2 (`:195`, `:197`) uses `CleanupPeriod = max(OutboxProcessorFrequencySeconds*60 s, 60 s)`. Code uses `OutboxOptions.CleanupInterval` (5 min default; OutboxPartitioning.cs:258; release-notes.md:336). `OutboxProcessorBatchSize`/N7 (`:92`) is now `BatchSize`/`MaxBatchSize` (OutboxOptions.cs:46-52).
- REVISION 6 item 5 (`:37-55`): `OutboxCompletion.DeleteState` was removed after E12 (storage-layouts.md:24). Code has `MarkProcessed`, `DeleteMessage` and a new `DeleteInline` (OutboxStorageLayout.cs:17-28), which the plan never mentions. 4.12 `-gen` arms and the "internal test switch" (`:682`) were removed with the GenericPlans switch (e12 Arms.cs:62).
- 4.5 FINALIZE form (b), `pg_locks` pre-check and `LOCK TABLE` without ONLY (`:369-410`): replaced as the spike section says (`:1802-1806`). Code uses form (a) and `LOCK TABLE ONLY` (OutboxPartitioning.cs:596-618). History, consistent.
- Header (`:3`) names repo `Outbox-alloc` and says "plan only. Nothing was edited". Stale status line.

## 2026-11-15-amqp10-connection-ownership.md

No drift detected. The ADR is still "Proposed". The code is Option A: `CreateAsync(IConnection ...)`, `LeftBehind`, `NotOpenSince` and `SenderRecoveryGrace` 30 s (RabbitMqAmqp10OutboxPublisher.cs:76, :167, :415; Options.cs:64). `DefaultMaxMessageBytes` is 16 MiB less 64 KiB (Options.cs:52). The pinning test exists (RabbitMqAmqp10OutboxPublisherTests.cs:508).

## 2026-11-18-masstransit-wolverine-wire-research.md

No drift detected. The section 3.5 test (`WolverineGuardFactsTests.cs`) and the NewId alias (`Princz.Outbox.Benchmark/*.csproj:37-42`) exist. Section 7 ("the library's publishers today") still matches the default wire (RabbitMqConfirmedChannel.cs:400-407: `type` = type id, `message_id`, `timestamp`, `correlation_id`, `traceparent`). The opt-in interop formats that came after it are not mentioned. The doc is dated research, so this is expected.

## storage-layouts.md

- `:77`: "E12 ... decides whether the `SET LOCAL plan_cache_mode` prefix stays". It cannot. The `-gen` arms and the library's GenericPlans switch were removed (e12 Arms.cs:62: "the -gen arms went with the library's DeleteState mode and GenericPlans switch"). `customPlans` is now hardwired to `Partitioning is not null` (NpgsqlOutboxStore.cs:152). Either the decision was made or it can no longer be made; the doc should say which.
- Everything else checked matches the code: `AddOutboxStorageLayout`, `ChurnFillFactorSql`, `ChurnStorageParameters`, `PostCreateSql`, `OutboxPostCreate`/`OutboxSplitPostCreate`, `DeleteInline` 2,000 bytes (NpgsqlOutboxStore.cs:87), the validator rules and `CleanupInterval`, `DetachTimeout`, `PartitionLockKey`, `uuid_constant`, the interceptor `maxIdAge`, the e12 `--smoke`/`--profile`.

## monitoring.md

- `:9`: `outbox.dead_letters` is described as a plain count. It is capped at `DeadLetterCountCap = 10001` and saturates there (OutboxStorageLayout.cs:109-110, :183; release-notes.md:340 says so). The doc does not.
- `:96`: "E12 measures them [the churn-table autovacuum defaults] per layout, results pending". No E12 arm varies those reloptions; only N11 `vacuum_index_cleanup` and fillfactor do (Arms.cs:62-71). E5's `shipped`/`threshold`/`pgdefault` arms measure them (release-notes.md:27).
- Section 0 (`:5-19`) lists what the library reports, but omits instruments that exist: `outbox.messages_failed_permanently`, `outbox.messages_acquired`, and the `read_duration`, `save_duration`, `rollback_duration` and `transaction_duration` histograms (OutboxInstrumentation.cs:99-105, :175-177). `:16` names only `DeleteMessage` as leaving no processed row; `DeleteInline` also deletes small rows (OutboxStorageLayout.cs:23-27).

## latchkey-migration.md

- `:3` and `:113` (and release-notes.md:134) say "Nothing has run on a Latchkey runner". Runs did happen: handover-2026-11-13.md:161-172 (tests, samples, compare, benchmarks-dry green) and handover-2026-11-16-micro-results.md:7 (micro on Latchkey `small`).
- The "What was moved" table (`:8-12`) lists three workflows. `.latchkey/workflows/` also has `micro.yml` and `samples.yml`, with `ci/micro-*.sh` and `ci/samples-decide.sh`.
- `:53`, `:76`: the PR branch `perf/remaining-lanes` and PR #11 are history; the current branch is `feat/masstransit-wolverine-interop`.


## handover-2026-11-09.md

- History (says so at :3). Stale name: `OutboxProcessorMaxParalleism` (:38) is now `OutboxOptions.PublishParallelism` (`Princz.Outbox/Outbox/Options/OutboxOptions.cs:31`). The planned `FOR NO KEY UPDATE` (:107) and retry lane (:136) are done (`NpgsqlOutboxStore.cs:60`, release-notes:164). Not chased further.

## handover-2026-11-12.md

- :29 names `.github/workflows/gates.yml`; the repo has no `.github` folder, the workflow is `.latchkey/workflows/gates.yml`.
- :66 `RabbitMqOutboxPublisher.TypeName` no longer exists; the cache moved to `OutboxWireText.TypeName` (`RabbitMqOutboxPublisher.cs:615`). Superseded by `handover-2026-11-16.md:29` (checked).

## handover-2026-11-13.md

No drift detected. The `EfInsertOutboxMessagesBenchmark` wording nit (:204) is fixed (`EfInsertOutboxMessagesBenchmark.cs:103` says "before fcb2f73").

## handover-2026-11-14.md

- :36 asks to set `DOTNET_TC_CallCountingDelayMs=0` in the gate arms or warm up by time before the O-1/O-5 run. Not done: warm-up is still 50 operations (`benchmarks/Outbox.Comparisons/BrokerComparison.cs:29`, `PublisherComparison.cs:177`), and no `TC_CallCountingDelayMs` / `TieredCompilation` setting exists in `benchmarks/`, `ci/` or `.latchkey/`. (See forgotten #1.)

## handover-2026-11-15.md

No drift detected. (Package counts "twelfth" at :77 are history; CLAUDE.md now says fourteen.) Constants match: `MaxAbandonedSends = 128`, `RetryOpenAfter` 1 s, `SenderRecoveryGrace` 30 s, `DefaultMaxMessageBytes` 16 MiB - 64 KiB; RabbitMQ.Client still `7.3.0-beta.0` (`Directory.Packages.props:51`, tracked in round3 handover:220).

## handover-2026-11-16-micro-benchmarks.md

- :39 `.claude/rules/library.md` still wrong: library.md:52 says "Each project except the Abstractions has a `Global.cs`"; `Princz.Outbox.Serialization.MemoryPack`, `Princz.Outbox.Serialization.MessagePack` and `Princz.Outbox.Compression.Zstd` have none. Not in the round3 goals audit (see forgotten #2).
- :38 (`[module: SkipLocalsInit]`, release-notes:195) and :41 (`BENCHMARK_HARNESS_CPUS`, Gates README:97) still stand; both are tracked in round3 handover:214-215.

## handover-2026-11-16-micro-results.md

- :159 gap still in code: `micro.py:99` `REFINEMENTS` only relabels `M02 DirectRead`, `M21 SpanIndexOf/Vector128Compare`, `N01 MergeWalk` as "follow-up" (`micro.py:370`); `recommend` still judges them against the control, not the applied arm (see forgotten #3).

## handover-2026-11-16.md

No drift detected. Every named type, test, row and E17 flag exists (`OutboxWireText`, `OutboxErrorText`, `PublishCoreAsync`, `FailedOpen`, `KafkaDekafRecordHeaders`, `KafkaDekafDeliveryWaiter`, `KafkaDekafHandOverTests`, `KafkaDekafDispatchTests`, `PrinczDispatcher-kafka-linger0-p16`, `Dekaf-confirmed-raw-linger5-fsync-batch-p16`, `--lanes`, `--slow-neighbour`); `ConsistentRandom` with keys (`KafkaDekafOutboxPublisher.cs:187`), Dekaf `MaxMessageBytes` 1 MiB - 16 KiB (`KafkaDekafOutboxPublisherOptions.cs:36`).

## article-review-2026-11-04.md

- History. :11 "our MassTransit 8.5.7" is now 8.5.12 (`Directory.Packages.props:43`); :13 "leased dispatcher", :55 "token fencing" describe the lease design removed in `b1c94aa`.

## competition-rows-2026-11-04.md

- :27-50 rows `PrinczDispatcher-p64-aftercommit` and `PrinczAfterCommit*` and the publish-after-commit queue no longer exist (no match for `aftercommit`/`AfterCommit` in `benchmarks/Outbox.Comparisons` or the library; removed with leases in `b1c94aa`). `PrinczOneTrip` rows survive as `*OneTrip` (`ComparisonHarness.cs:130`). The :3 note already says to re-run.

## copy-commandpool-comparison-2026-11-04.md

- :139 links `benchmarks/Outbox.DispatchComparison/README.md`; the folder does not exist. release-notes:204 still says "the dispatch and streaming comparison benchmarks" build against `benchmarks/LeasedBaseline.props`, but neither benchmark exists and no `.csproj` imports that props file (it is referenced only from docs and `.claude/rules/benchmarks.md:20,39`).

## json-writer-reuse-2026-11-04.md

- :9,:15 say the JSON writer is rented from `Microsoft.Extensions.ObjectPool`; it is now one `[ThreadStatic]` writer per thread (`Princz.Outbox/Serialization/SystemTextJsonOutboxSerializer.cs:31-33`). Superseded by N09 (release-notes:54, checked). Side effect: `Princz.Outbox.csproj:26` still references `Microsoft.Extensions.ObjectPool` while no source file in `Princz.Outbox/` uses it (the Npgsql persistence project does).

## next-ideas-2026-11-04.md

- :109 link `Princz.Outbox/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlArrayWriteBuffer.cs` moved to `Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlArrayWriteBuffer.cs`.
- Item 6 (reuse `BasicProperties` per in-flight send, :117-123) is done: each waiter owns a reused `BasicProperties` (`RabbitMqConfirmedChannel.cs:388`). Yet `docs/handover-2026-11-22-review-round3.md:188` lists "next-ideas 5 and 6" among abandoned ideas (tracker error, see forgotten #12).
- Items 3, 4, 8 and the LISTEN/NOTIFY note are done (`OutboxOptions.CommitWithInsert`/`ClaimWithSave`, `PoolingAsyncValueTaskMethodBuilder` in `OutboxDispatcher.cs:66`, `NpgsqlOutboxNotifier.cs`).

## results-2026-11-04.md

- History. :68 "keep the compatibility writer as the general default"; the default is now `OutboxWriterMode.Array` and the enum has three values (`OutboxWriterMode.cs:8-13`). Committed-memory rows describe the removed mode.

## simplification-results-2026-11-04.md

No drift detected (history; the benchmark-only row-lock store became the only dispatcher, `row-lock-dispatch-results-2026-11-05.md`, `b1c94aa`).

## stack-native-codec-evaluation-2026-11-04.md

- History. :25 `OutboxLeasedMessage` no longer exists (no match in repo; now `OutboxStoredMessage`). :127 says `OutboxWriterMode` has values 0..4; it has three (`OutboxWriterMode.cs`).

## row-lock-dispatch-results-2026-11-05.md

- :3 baseline via `benchmarks/LeasedBaseline.props`: the file exists but no project imports it, so the comparison cannot be rebuilt as described. Otherwise history.

## rabbitmq-codecs-streaming-2026-11-05.md

- :5,:11 say the RabbitMQ default is MessagePack/LZ4; `CreateRabbitMqDefault(bool useLz4 = false, ...)` (`MessagePackOutboxSerializer.cs:73`) is plain. Superseded by the plain-default decision (`handover-2026-11-09.md:115`). The tracker `remaining-ideas.md:9` still states the LZ4 default (see forgotten #12).
- :9 link `integrations/Princz.Outbox.MessagePack/README.md` and :66,:99 `benchmarks/Outbox.StreamingComparison/` do not exist (`benchmarks/Outbox.CodecComparison/run-comparison.py` and the `docs/performance/data/*.csv` files do).


## handover-2026-11-19-interop-prework.md

- History. Stale only: `:12-17` "on the remote: no" for `243994c` and the handover commit; everything up to `9a6ff3d` is on
  origin now (`git branch -r --contains 9a6ff3d`). Already noted as a contradiction in round3 section 5.

## handover-2026-11-19-interop-step3.md

- No drift detected (the probe-claim text at `:37-39` is corrected by the same doc's section 5a; `IsMarked`, `Found`,
  `MarkMissing`, `TryWire`, `RabbitMqFormatDestinationException`, the I01/I02 items and both test classes exist).

## handover-2026-11-19-interop.md

- History. `:7` and `:31` use `C:\Users\TamásPrincz\...\Outbox-wt\interop`; the repos now live under `C:\Users\tamas`.
- `:39` plans `RabbitMqFormatDestinationException : OperationInterruptedException`; it derives from `Exception`
  (superseded by step3 `:30-31`, decision 2).
- `:135-140` "blocker for the Wolverine end-to-end tests": resolved, `WolverineFx.RuntimeCompilation` 6.59.1 is in
  `Directory.Packages.props:47` (D1).

## handover-2026-11-19-skills-research.md

- `:149` says only the Rogov book is converted and the rest of 2.3 is "not started" (`:198`). This session's skill list
  holds `akinshin-benchmarking`, `lahdenmaki-index-design`, `vitillo-distributed-systems`, `maoni-dotnet-memory-analysis`,
  `toub-async-await-internals`, `database-performance-at-scale`, i.e. several sources of 2.3 were converted later; the
  doc (which `CLAUDE.md` describes as the list "still to convert") was not updated. Not verified on disk (outside the repo).
- All paths use `C:\Users\TamásPrincz\`; the machine user is now `tamas`.

## handover-2026-11-20-interop-task6.md

- `:23-25`, `:88` "four commits not on the remote": stale (known, round3 section 5). No other drift: `TraceParentUtf8`,
  the 7-case `MassTransitOutboxPublisherTests`, D3 (`README.md:495`, release notes `:217-218`) and D4 (`ponytail:` at
  `KafkaDekafOutboxPublisher.cs:608-609`, release notes `:219`) are in place.

## handover-2026-11-22-allocation-review.md

- No drift detected. Thread-static `(Guid Id, string? Parent)` at `WolverineOutboxPublisher.cs:12`,
  `RestoreStoredParent.ApplyCorrelation` at `WolverineOutboxGuard.cs:21-25`, `IndexOfAnyInRange` at
  `OutboxErrorText.cs:32`, ValueTaskSupplement only in `Princz.Outbox.Benchmark.csproj:25`. Section 2's
  `FaultSave` design is marked superseded by A1 in the doc itself.

## handover-2026-11-22-perf-review.md

- No drift detected. Findings 1, 2, 4 are closed by round 2 B1 (`SendRaw` is `internal static`, no `MetadataPool`),
  C1 (N24 calls the shipped scratch) and A1 (test `ConcurrencyFailure_ThenSaveAnsweredByEarlierInterceptor_...`).

## handover-2026-11-22-review-fixes-round2.md

Sections 1 to 3 are not marked history but several facts were overtaken by round 3 (superseded, listed for the record):

- `:161` N25 "Threads 1, 4 and 8" vs `Amqp10SendGateBenchmarks.cs:35` `[Params(1, 2, 4, 8)]`.
- `:292` E5 `--processes` defaults to 4 vs `e5-autovacuum/Program.cs:62` default 6.
- `:82` "`SaveChangesFailed` and `SaveChangesCanceled` overrides stay" vs only `SaveChangesCanceled` overrides at
  `OutboxSaveChangesInterceptor.cs:182-185`.
- `:92` `FinishSave` takes `int written` vs `FinishSave(DbContext?, bool succeeded)` at `OutboxSaveChangesInterceptor.cs:348`.
- `:260` `KafkaMessageScratchTests` "3 tests": now 4 (`A_small_alternate_survives_a_large_array_when_on`).
- `:137-139` old `--stall every` 0.95 rule (already listed in round3 section 3).

## handover-2026-11-22-review-round3.md

- `:292` "The inbox failure is new" and "It passed in the `b94d611` suite": the same test failed with the same 1,880 B
  on 2026-11-19 at `0c1d441` and on base `35493c2` (`handover-2026-11-19-interop.md:26-28`), and did not reappear in
  step 3's runs (`step3.md:61`). So it is intermittent across sessions, not new; this supports the tiering/timing
  diagnosis in `:305-348`.
- Code comment drift related to M-5: `Amqp10SendGateBenchmarks.cs:17-19` remarks still speak of "the Threads 4 and 8
  rows" and the Threads 1 row only; the `Threads=2` case added in `6aaa033` (the one that decides N25) is not mentioned.

## reviews/2026-11-23-review-of-round3.md

- No drift detected. D-3 comment fixed (`OutboxSaveChangesInterceptor.cs:160-165`), EF pinned 10.0.8
  (`Directory.Packages.props:67`), E5 label at `Program.cs:627` as described. Line numbers in section 3 shifted with
  `5d140b0`, as expected.


## benchmark-results-2026-11-08.md

- Self-declared historical (line 3). Stale facts only: section 5's decision "Cysharp stays registered" (line ~419) is already
  marked superseded at line 421; matches code (`ByteAether.Ulid` in `Princz.Outbox.Abstractions.csproj:20`,
  `OutboxMessageIds.New()` at `Princz.Outbox.Abstractions/Utils/OutboxMessageIds.cs:43`, `GuidBenchmark.Shipped` at
  `Princz.Outbox.Benchmark/Benchmarks/Utils/GuidBenchmark.cs:50`).
- Sections 4, 6, 7 name `DataAccessModesBenchmark`, `QueryUnprocessedOutboxMessagesBenchmark`, `NpgsqlBatchBuffers`,
  `OutboxDbMethods`, `GetUnprocessedMessagesService`, `NpgsqlOutboxUnitOfWorkV2`: no match in repo. Removal is recorded
  (line 3; `docs/handover-2026-11-09.md:47`), so not drift, only stale names.
- Open item "+27 KB at batch 50 000" (line ~535): batch 50 000 is no longer a valid setting
  (`OutboxOptions.MaxBatchSize = 1000`, `Princz.Outbox/Outbox/Options/OutboxOptions.cs:52`); the item is moot.

## claim-free-dispatch-implementation-handoff-2026-11-05.md

Design doc ("design only", line 3); implemented and since evolved. Divergences between its proposed contract and code:

- SQL lock strength: doc lines 13, 87 use `FOR UPDATE SKIP LOCKED`; code uses `FOR NO KEY UPDATE SKIP LOCKED`
  (`Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs:119,126`).
- Ordering: doc line 86 `ORDER BY occurred_on_utc, id`; code orders fresh lane by `id` only and due lane by
  `next_retry_at, id`, with no time column stored (`OutboxStorageLayout.cs:43-44,119,126`).
- Contract: doc lines 48, 56-60 `ReadBatchAsync(int, ct)` and `SaveAsync(confirmed, failures, TimeSpan[] retryIntervals, ct)`;
  code has `ReadBatchAsync(batchSize, OutboxReadLane lane, ct)` and `SaveAsync(confirmed, failures, ct)` with the delay
  carried per `OutboxRetry.RetryAfter` (store holds no retry policy) plus `SaveAndReadNextAsync`
  (`Princz.Outbox.Abstractions/Outbox/Storage/IOutboxStore.cs:17,45,59`). `OutboxStoredMessage` has 9 members, doc shows 4
  (line 64-65 vs `IOutboxStore.cs:84`). Evolution, not a gap.
- Every relative link in the "Current state" table (lines 31-37) is dead: `Princz.Outbox/Outbox/Storage/*` moved to
  `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/` and `Princz.Outbox.Abstractions/Outbox/Storage/`;
  `benchmarks/Outbox.Tuning/RowLockOutboxStore.cs`, `RowLockChecks.cs` and `benchmarks/Outbox.StreamingComparison` (line 145)
  no match in repo. Doc carries no "historical" banner although its design is done.

## experiments-2026-11-08.md

- E2 verdict (lines 69, 195, 255) keeps "commit the claim before publishing (E11 lease claim)" as the structural fix. Leases
  are listed dormant ("do not revive", `docs/handover-2026-11-09.md:146`) and the shipped design holds row locks across
  publish. Doc not updated to say superseded.
- E4 verdict (lines 113, 197) "opt-in when ProcessedRetention = 0": no such knob; retention is `ProcessedRetentionDuration`
  and must be positive (`OutboxOptions.cs:128,205`); delete-on-complete ships as `OutboxCompletion.DeleteMessage`
  (`OutboxStorageLayout.cs:22`). Stale name.
- E9 line 264 says the library's `ReadSql` locks with `FOR UPDATE SKIP LOCKED`; code is `FOR NO KEY UPDATE`
  (`OutboxStorageLayout.cs:119`). Historical snapshot.

## experiments-2026-11-10-e12.md

- No drift detected. (Verdict "fillfactor 50 is not worth documenting", line 99, is superseded by
  `experiments-2026-11-12-pr10.md:276-277`, which ships `OutboxSchema.ChurnFillFactorSql` as opt-in,
  `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxSchema.cs:76`. `S-DS`/DeleteState arm removed; enum now
  MarkProcessed/DeleteMessage/DeleteInline, `OutboxStorageLayout.cs:17-27`, consistent with pr10:281.)

## experiments-2026-11-10-e13.md

- No drift detected (`OutboxOptions.NotifyChannel` gone; `AddOutboxListenNotify`/`AddOutboxWalWatcher` at
  `NpgsqlOutboxServiceCollectionExtensions.cs:25,45`; post-commit NOTIFY with `synchronous_commit` off at
  `NpgsqlOutboxNotifier.cs:55`).

## experiments-2026-11-11-e14.md

- No drift detected.

## experiments-2026-11-11-e15.md

- No drift detected (self-declared dated record, line 5; `outbox.sql` path matches harness,
  `benchmarks/Experiments/e15-pipeline-allocations/Program.cs:56`).

## experiments-2026-11-12-pr10.md

- Line 306: "The CI experiments job runs the 30-second sweep with 5 reps." Stale: the E12 sweep left the experiments job
  (`decision-gates-2026-11-12.md:30`); `.latchkey/workflows/gates.yml` and `ci/*.sh` have no E12 step (no match for `e12`).
- Row names `-permessage`, `raw-p16`/`raw-batch-p16` (RabbitMQ) used throughout (lines 82-123) no longer exist: no match
  for `permessage` in `benchmarks/`; RabbitMQ rows are now `PrinczDispatcher-p16` (per message) and `-p16-batch`
  (`benchmarks/Outbox.Comparisons/BrokerComparison.cs:85-89`). The rename is recorded in `decision-gates-2026-11-12.md:23-25`;
  pr10 itself does not say so.
- C2 verdict "Drop" (line 45) superseded by owner decision "option, off by default" (`decision-gates-2026-11-12.md:18`,
  `OutboxOptions.ClaimWithSave` at `OutboxOptions.cs:93`). Not drift.

## handover-2026-11-08-dispatch-simplification.md

Self-declared historical (line 3). Stale facts only:

- Line 139 "`ConcurrentBatches` ... the upper bound of 4 is gone" (unbounded); code bounds it at 16
  (`OutboxOptions.MaxConcurrentBatches = 16`, `OutboxOptions.cs:73,171`).
- Section 3.1 dispatch slots (`NpgsqlBatchBuffers`, store-owned slot connections) no longer exist: no match for
  `NpgsqlBatchBuffers`; dispatch is `NpgsqlPooledOutboxStore` (default, holds no connection) or `NpgsqlLaneOutboxStore`
  (`OutboxDispatchConnections.cs:6-15`).
- Section 3.6 "Kept, at the owner's request" (`OutboxDbMethods`, `GetUnprocessedMessagesService`, `PooledArray`, DTOs,
  `SlicedMemoryOwner`, `ByteAetherUlidMessageIdGenerator`) and `IOutboxDbService` (section 4): all gone, removal recorded in
  `docs/handover-2026-11-09.md:47`.
- Line 57 build note: `integrations/` directory and `benchmarks/Outbox.DispatchComparison` no match in repo.

## decision-gates-2026-11-12.md

- Line 29-30: "`gates.py` `STEPS`, `ITEMS` and `CHECKS` are empty and the gates job is skipped". Stale: they now hold O3,
  O1 and R3 (`benchmarks/Outbox.Gates/gates.py:57-107`). Consistent with the stated rule ("until an undecided change adds"),
  but the doc reads as current.
- Lines 341-349 ("GitHub stopped starting jobs", Open 1 "CI does not start", Open 2 "label `benchmark-experiments`"):
  CI moved to Latchkey (`docs/performance/release-notes.md:127`); labels are now commit markers `[benchmark-experiments]`
  (`.latchkey/workflows/gates.yml:6`). Open item 1 is obsolete; item 2's instructions are wrong.
- Line 260 `--buildTimeout 600` "both workflows": workflows now in `.latchkey/`, the flag lives in `ci/gates-bdn.sh` and
  `ci/micro-measure.sh`. Minor.

## not-measured-2026-11-12.md

- Lines 23 and 67: "label `benchmark-experiments`" and "has not run on GitHub ... GitHub stopped starting jobs". Stale:
  Latchkey CI, commit marker `[benchmark-experiments]` (`.latchkey/workflows/gates.yml:6,103-130`,
  `release-notes.md:127`). The "how to measure" column points to a mechanism that no longer exists.
- Line 22: `BENCHMARK_RUNNER`, `BENCHMARK_HOST_CLASS`: no match outside docs. The Latchkey workflow has a fixed
  `HOST_CLASS: shared` (`.latchkey/workflows/gates.yml:30`, fed to `gates.py --host-class`) and no runner selector, so the
  dedicated-runner instruction cannot be followed as written.
- Line 31: "`PrinczDispatcher-p16-batch` and `-p64-batch` are in `run-ci.sh`'s broker lane". `run-ci.sh` names no rows; they
  come from `BrokerComparison.cs:87,89` via `--broker`. Wording only.

## comparison-2026-11-11.md

- No drift detected (rows, env var `OUTBOX_COMPARISON_LIBRARIES`, versions MassTransit 8.5.12 / WolverineFx 6.59.1 /
  CAP 10.0.2 / Slim 3.5.0 / Erickson 3.0.0 match `Directory.Packages.props:43-50` and `Outbox.Comparisons.csproj:14-22`;
  `PrinczArray` default matches `OutboxWriterMode.Array`).

## sample-apps-2026-11-13.md

- Line 143: cites `OutboxSaveChangesInterceptor.cs:262-268` for the claim release; the release logic is now around lines
  276, 369, 419 (`Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs`). Stale line reference.


## ideas-review-2026-11-22.md

- Idea 5 names its micro class `N26_NatsPubAckParse` (`ideas-review-2026-11-22.md:155`), but N26 is now `N26_RabbitMqSendLock` (`Princz.Outbox.Benchmark/Benchmarks/Micro/RabbitMqSendLockBenchmarks.cs:22`). The parked entry in the plan already renames it N27 (`plans/2026-11-22-review-fixes-and-perf-backlog.md:618`), so the stale name appears only in this doc. Idea 6's `N27_MassTransitTraceParent` (`:185`) now clashes with that N27.
- The file:line anchors are stale. Example: `KafkaOutboxPublisher.cs:177-191` (`:10`); the defaults now sit at `KafkaOutboxPublisher.cs:199`. The doc also cites `options.md:41` as overstating the barrier (`:36`, `:42`), but options.md:41 has since been corrected and is pinned by a test.
- Idea 4 (`:96-126`), the AMQP 1.0 N17 port, is still not in the code: `RabbitMqAmqp10OutboxPublisher.cs:137,234` still use `AsyncReaderWriterLock`. Only the micro `N25_Amqp10SendGate` exists. This is consistent with the plan (workstream I is micro only).

## ideas-review-2026-11-22-second-pass.md

No drift detected. Its facts still hold: `autovacuum_vacuum_threshold = 1000` (`OutboxSchema.cs:24`), the index names and FreshRead. The corrections that plan Z1 asked for in sections 3 and 4 are applied (`:94-96`, `:120-121`).

## micro-methodology-review-2026-11-16.md

- Section 4 (`:232`) says fixes 1 to 20 are applied. Fix 15's second half, "add `[Params(100, 1024)]` to the layout items that will decide something" (`:248`, `:185`), was not done. The only change is a comment in `MicroBenchmark.cs:30-34` that asks for such a parameter. No `Params(100, 1024)` exists in `Princz.Outbox.Benchmark/Benchmarks/Micro` (the only `Params` in `LayoutBenchmarks.cs:413` is `(1, 100)`).
- Fix 6 (`:239`) was applied as a fixed `timeout-minutes: 180`, not scaled with `rounds`. That is stated in `.latchkey/workflows/micro.yml:44-47` and release-notes:72, so it is consistent. Listed only for completeness.

## micro-optimization-audit.md

- The "Decision" column of the ranked table (`:12-35`) is stale against the code and the release notes:
  - Ranks 11, 14, 15, 17 and 23 still read "Follow-up" but are applied: `KafkaDekafRecordHeaders` is gone; there is a `PendingEntry` value at `OutboxSaveChangesInterceptor.cs:460`; `OutboxDeadLetter` is a `readonly record struct` at `IOutboxStore.cs:114`; `CopyIdsTo` exists.
  - Rank 18 (SkipInit) reads "Left out", but `OutboxMessageIds.cs:56` uses `Unsafe.SkipInit`.
  - Rank 20 reads "Left out", but M20 is applied: `OutboxRetry` stores ticks and a flag (`IOutboxStore.cs:95-111`).
  - Rank 3 (M03) reads "Follow-up", but it was applied and then reverted (release-notes:62).
- "New ideas: None is in the library" (`:368`) is false. N01 to N21 were mostly applied (release-notes:51-60).
- The doc says "the eleven library projects" (`:410`), while CLAUDE.md lists fourteen.

## micro-optimization-class-inventory.md

- These production rows are stale:
  - `OutboxDeadLetter` "Candidate" (`:~296`) is applied (M15, `IOutboxStore.cs:114`).
  - `OutboxSaveChangesInterceptor.PendingMessage` "Partial candidate" is applied as `PendingEntry` (`OutboxSaveChangesInterceptor.cs:460`).
  - `KafkaDekafRecordHeaders` "Candidate" is applied: the type no longer exists (M11).
  - `RabbitMqOutboxPublisher.ChannelSlot` (M13) and `OutboxPartitioning.Pair` (M16) still read "Candidate", but measurement rejected both (handover-2026-11-22-review-round3.md:193).
- The doc presents itself as a baseline snapshot of `74d5d20`, so these are low priority.

## options.md

- `:151` says E12 "results are pending ... no size band is recommended yet". That is stale. `storage-layouts.md:23,43` and release-notes:146 say E12 recommends Split at 1-4 KiB with MarkProcessed or retries. options.md contradicts both.
- `:11` says rollback and commit "together with the new memory-publish path are covered by integration tests". The memory-publish path was removed (options.md:29 itself; `b1c94aa`).
- `:275` names "the old span-based `PooledOutboxMessageStructDto`". The type no longer exists anywhere in the repository. remaining-ideas.md:109 has the same stale name.
- `:53` says Lanes' drain "was the same as Pooled's". Release-notes:28 reports that at localhost with `ConcurrentBatches` 4, Pooled was ahead in all five paired runs (40,310 against 38,157 msg/s) and that the sweep "does not show equal throughput". The two docs disagree.
- Everything else matches the code:
  - **Option names and defaults:** BatchPublish, ClaimWithSave, CommitWithInsert, ConcurrentBatches 1..16, PublishParallelism 16, RetryPollInterval 1 s positive, the retention rules, the 30 s save, ZeroCopyBody, WireFormats, MissingExchangeRetryDelay 5 s positive.
  - **AMQP 1.0:** the IdFormat Text default, MaxMessageBytes 16 MiB - 64 KiB, 128 abandoned sends, 1 s open retry, 30 s recovery grace.
  - **Dekaf:** 20 s delivery, 10 s block, 64 MiB buffer, auto-create off, ConsistentRandom only with KeyByCorrelationId, acks and idempotence after the delegate, MaxMessageBytes 1 MiB - 16 KiB.
  - **Kafka:** message.timeout.ms 20000, ReuseAlternatePayloadArray default true.
  - **NATS:** 10077 and 10158.
  - **SQL:** DeleteInline at 2,000 bytes, the 1/CASE guard.
  - **Registration:** the `AddNpgsqlOutboxServices` signature, the Copy + CommitWithInsert rejection.
  - **Tests:** every named test exists.

## release-notes.md

- `:195` "The library is compiled with `[module: SkipLocalsInit]` (unsafe code enabled)" is false. No library project or source file has it; only benchmark methods carry `[SkipLocalsInit]`. This is already listed as a known doc error in handover-2026-11-22-review-round3.md:214.
- `:194` describes the legacy readers `OutboxDbMethods` and `GetUnprocessedMessagesService` as present and changed. Both are gone from all `.cs` files, and no release-note entry records their removal. This is a missing breaking-change entry for public API.
- `:146` says Split "is recommended at 1-4 KiB", while options.md:151 says no band is recommended (see options.md above).
- `:148` says "`AddOutboxCleanupService<T>()` forwards to it" (still present), while `:338` says it was removed. The code has only the non-generic `AddOutboxCleanupService` (`OutboxServiceCollectionExtensions.cs:74`), so `:148` is stale.
- `:161` "`OutboxProcessorBatchSize` must be 1 to 1000" uses the pre-rename name. The option is `BatchSize` (`OutboxOptions.cs:49`; the rename is at `:336`).
- `:5`, `:30`: N25 and N26 exist as described (`Amqp10SendGateBenchmarks.cs:21`, `RabbitMqSendLockBenchmarks.cs:22`). E5 defaults to `--processes 6` (`e5-autovacuum/Program.cs:62`). `--slack-ms` defaults to 1000 (`StallArm.cs:231`). Listed only to note these were checked and match.
- All other public members, tests, benchmarks, packages and versions named in the notes were found. These include the EF interceptor tests, `OutboxPhaseDeadline`, `OutboxWireCache`, the package versions in `Directory.Packages.props`, the `UseOutboxDispatchSettings` pool sizes (+1 and +3) and the DotNext removal from the core.

## remaining-ideas.md

- The file says it is stale (`:5`: "the rest of the file was not re-checked"). These facts contradict the code:
  - `:3` says the row-lock design is benchmark-only; it is the only dispatcher.
  - `:56` mentions single-dispatcher mode, which is retired (release-notes:183).
  - `:80` uses `OutboxProcessorBatchSize`, which is now `BatchSize`, and mentions lease renewal, which is gone.
  - `:100` mentions the synchronous `GetBytes` path, which was removed (options.md:273).
  - `:109` mentions `PooledOutboxMessageStructDto`, which no longer exists.
  - `:123` mentions the "pending index", now `IX_outbox_messages_fresh` and `_due`.
  - `:127` calls partitioning "a later schema experiment"; it is implemented (REVISION 4).
  - `:131` says "the current notifier is local to the process"; `AddOutboxListenNotify` and `AddOutboxWalWatcher` exist.
- The file is still listed as a current tracker. Its unchecked status makes it unreliable as one.

## research-2026-11-22-background-concurrency.md

- No drift in the facts about this library: `OutboxBackgroundService` and `OutboxRetryService` are internal, `DispatchAsync` is public at `OutboxPipeline.cs:34`, and Npgsql is 10.0.3. Its local paths point at `C:/Users/tamas/source/repos/Outbox` (`:216-220`), another branch, and its line numbers (`DrainAsync 77-85`; `DrainAsync` is now at `:84`; `options.md line 122` for the retry lane, now `:126`) have shifted. Minor.


## 2026-10-31-agent-review-handoff.md

- Marked historical (line 3). Stale facts only: `integrations/Princz.Outbox.CommandPool` (lines 50, 114) does not exist (no `integrations/` dir; adapter survives as `#if COMMAND_POOL_CANDIDATE` in `benchmarks/Outbox.Comparisons/CommandPoolAdapter.cs:1`). Source links `Princz.Outbox/Inbox/InboxConsumer.cs`, `Princz.Outbox/Outbox/Storage/NpgsqlOutboxStore.cs` (lines 44-51) moved to `Princz.Outbox.Transport.MassTransit/Inbox/InboxConsumer.cs` and `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/`.
- "Atomic claim/read, per-acquisition token, renewal/deadline" (line 48) and "Exclusive lanes" RabbitMQ (line 51): replaced by row lock (`OutboxStorageLayout.cs:119,126` `FOR NO KEY UPDATE SKIP LOCKED`) and shared channels (`ChannelCount`). "Compatibility writer remains the default" (line 184): default is now `Array` (`release-notes.md:338`). Redis (line 181): removed (no `Redis`/`RedLock` in any library csproj or `Directory.Packages.props`).

## 2026-10-31-implementation.md

- No historical banner, but every dispatch fact is superseded: lease renewal, fencing token, `LostClaims` (lines 23-26, 150: no match in repo), `OutboxPublisherUnavailableException` / `OutboxPublishInterruptedException` (lines 193, 220: no match; now `OutboxPublishResult` statuses in `OutboxDispatcher.cs:42`), `OutboxProcessorMaxParalleism` (line 216: no match; now `PublishParallelism`, default 16 at `OutboxOptions.cs:31`, not 4).
- Migration `RetentionIndexes` with `IX_outbox_messages_processed` (line 153): no match; migrations squashed into `Persistence.EFCore/Migrations/20261109204411_OutboxInitialSchema.cs`, and the processed index is gone (test asserts absence, `OutboxStorageRegressionTests.cs:69`). Only `IX_outbox_messages_dead_letters` and `IX_inbox_messages_processed` remain.
- V2 prepared writer, typed parameter holders (lines 33-36): `NpgsqlOutboxUnitOfWorkV2` no match (retired per simplification review). Commands at lines 101-106 reference the removed CommandPool test project.

## 2026-10-31-library-comparison-results.md

- Generated measurement tables; rows for `PrinczV2`, CommandPool store and the leased claim describe code that no longer exists. No further drift checked (measurement snapshot).

## 2026-10-31-library-comparison.md

- Same as above: describes the leased claim store, V2 writer and `CommandPoolOutboxStore` (lines 66, 70) that are removed; harness scripts it names (`run-final-comparisons.ps1`, `summarize-results.ps1`) still exist in `benchmarks/Outbox.Comparisons/`. No banner.

## 2026-10-31-outbox-review.md

- Marked historical (line 3). All file links (`Princz.Outbox/Outbox/...`, `Princz.Outbox/Migrations/...`, `Princz.Outbox/outbox.sql`) are stale: e.g. `outbox.sql` is now `Princz.Outbox.Persistence.Npgsql/outbox.sql`. Expected for a base-commit review; not chased.

## 2026-11-03-serialization-and-read-options.md

- No banner. "One idea became library code: single-dispatcher mode, `NpgsqlSingleDispatcherOutboxStore`" (lines 5, 11, 84) and "Keep single-dispatcher mode as an opt-in" (line 158): retired and deleted (`release-notes.md:183`, parameter removed `release-notes.md:338`; no `SingleDispatcher` in any `.cs`).
- "Don't build delete on complete" (line 160): superseded, built as `OutboxCompletion.DeleteMessage` after E4 (`options.md:134`).
- Rows `Princz-single`, `PrinczDispatcher-p64-single` (line 167): no longer in `BrokerComparison.cs`.

## 2026-11-03-wolverine-performance-options.md

- No banner, and still linked from current README (`README.md:311`). "the default is back to 4" (lines 26, 171) and "Why the default is 4" (line 310): default is now 16 (`OutboxOptions.cs:31`, rationale `options.md:118`).
- "Princz's read is an atomic leased `UPDATE`" (lines 215, 224) and "commits an atomic lease" (line 73): now a `SELECT ... FOR NO KEY UPDATE SKIP LOCKED` held across publish (`OutboxStorageLayout.cs:119`). A README reader following the link gets the old mechanism.

## 2026-11-03-wolverine-work-handoff.md

- Marked historical (line 3). "Default parallelism 64 (done)" (line 35): reverted to 4 by the options doc, now 16. Otherwise no drift; all named harness files and `OutboxDispatchDataSourceTests.cs` exist.

## 2026-11-08-research-corpus-vs-code.md

- Snapshot at `c7d4ab7` (title). Stale facts: "There is no NOTIFY anywhere" (line 11; now `AddOutboxListenNotify`, `release-notes.md:107`), "No Gauge in OutboxInstrumentation" (line 28; now `outbox.oldest_pending_age`, `outbox.dead_letters`), inbox default 7 d (line 26; now 30 d, `options.md:155`), Redis "removal in 2.0" (line 16; already removed), "Trace context ... No ActivitySource" (line 62; now implemented, `Telemetry/TraceParentUtf8.cs`). Paths under `Princz.Outbox/Outbox/...` moved to the transport/persistence packages.

## 2026-11-08-simplification-review.md

- Snapshot at `c7d4ab7` with its own outcome table. Stale: "F11 Not applied" (line 56): later applied, the dispatch store no longer pins connections (`release-notes.md:185`). "the set TTL is not added, since the layer is removed in 2.0" (line 40): Redis layer is already deleted. `IOutboxMessageIdGenerator` obsolete (line 35): now removed (`README.md:60`). No other drift found.


## 2026-11-09-full-library-review.md

- History document: every path is pre-package-split (`Princz.Outbox/Outbox/Storage/...`, `Inbox/InboxConsumer.cs`,
  `integrations/...`); the code now lives in `Princz.Outbox.Persistence.Npgsql/`, `Princz.Outbox.Transport.MassTransit/`
  etc. Superseded by the package split (`docs/superpowers/plans/2026-11-12-package-split.md`); not chased further.
- 3.9.4 / 5.2.6 still hold in code, and `docs/storage-layouts.md:58` contradicts code: it says "`outbox_message_types`
  stays the registry", but no library code reads or writes the table (only EF mappings and migrations,
  `OutboxDbContext.cs:10,27`, `ModelBuilderExtensions.cs:30`); the runtime registry is the static
  `Princz.Outbox/Utils/MessageTypeHelper.cs`.
- 3.10 / 8.9 still hold: meter and activity source version literal `"1.0.0"` (`Princz.Outbox/Telemetry/OutboxInstrumentation.cs:27,35`)
  while the package is `1.2.0-preview.1` (`Princz.Outbox/Princz.Outbox.csproj:9`).

## 2026-11-09-outbox-articles-review.md

- No drift detected. (Assumption at :13 "RabbitMQ is the only transport" is stale: six transports exist. N1, N2
  (`RabbitMqConfirmedChannel.cs:407`), N3-N5, N7 (`OutboxOptions.cs:52,165`), N9 (README.md:76-80), C1 traceparent are in code.)

## 2026-11-09-postgres-tooling.md

- §4.2 (:181) plans partitioning on `occurred_on_utc`; the column was dropped and partitioning is by id range
  (`OutboxPartitioning.cs`). Superseded by the storage-layouts design, history only.

## 2026-11-09-research-adoption-appendix.md

- History (paths pre-split, `MessageTypeHelper.cs:9-40` "ConcurrentDictionary pair", no ActivitySource, no traceparent);
  most "not adopted" rows were adopted since (traceparent, batch span, LISTEN/NOTIFY, WAL watcher, zstd dictionaries,
  package split). No further drift chased.

## 2026-11-09-research-adoption.md

- §2 :31 "no AMQP 1.0" and §6 :95 "one transport" are stale: `Princz.Outbox.Transport.RabbitMqAmqp10` and five other
  transports exist. History; superseded by later plans.

## 2026-11-10-library-review-verification.md

- No drift detected beyond pre-split paths; all "Do" rows (:11-107) match code.

## 2026-11-10-review-do-items.md

- No drift detected; all 104 items are implemented (see header).

## 2026-11-13-sample-app-experience.md

- No drift detected in its facts; most of its suggestions are not implemented (see below).

## 2026-11-15-dekaf-evaluation.md

- No drift detected. Superseded by `docs/superpowers/plans/2026-11-16-kafka-dekaf-transport.md`; the cost items
  (MaxBlock `KafkaDekafOutboxPublisher.cs:95,180`, BufferMemory `:97,181`, per-delivery header arrays
  `KafkaDekafDelivery.cs:26-54`, duplicate traceparent documented `:45-46`) are handled.


## 2026-10-31-reliability-performance.md

- History (all 7 tasks ticked). Task 5 (`:21`) "lease ownership" and the token/lease model are superseded by the row-lock dispatcher (`b1c94aa`, `e361bc6`; `remaining-ideas.md:5`). No `RenewAsync` anywhere in code. Not drift, only stale.

## 2026-11-05-pr4-review-and-fixes.md

- `:13` says Issues 1 to 11 are applied, but all 47 task checkboxes (`:483-593`) are still `- [ ]`. A reader of the plan sees open work.
- Stale names against code: `OutboxCommittedBatchQueue`, `MarkDispatcherStopped`, `HasQueued`, `RenewAsync`, `CommandPoolOutboxStore`, `UseSynchronousPayloadReads`, `UnconfiguredContentType` (`:203-300`, `:478`): no match for any in `*.cs`. They were removed with the lease/committed-memory design (`b1c94aa`) or replaced (content type now comes from `OutboxContentTypes` per format, `RabbitMqOutboxPublisher.cs:22`). Test names were renamed: `OneMessageOnAnIdleWorker_CostsOneClaim` is `..._CostsOneRead` (`OutboxDrainAndMetricsTests.cs:21`); `FailedPublish_CountsOnlyExhaustedMessagesAsPermanentFailures`, `QueueHit_RecordsNoClaimDuration`, `NothingToComplete_RecordsNoCompleteDuration`, `SingleDispatcherRegistration_StillValidatesEveryOption`: no match (successors at `OutboxDrainAndMetricsTests.cs:217,262`).
- `BatchesPerDrain = 64` (`:140`): no match in code.

## 2026-11-07-remove-cross-batch-publish-limiter.md

- `:63` says `PublishIsolatedAsync` isolates only from sibling publishes in the same batch. Superseded: `PublishAloneAsync` now holds back every send of the publisher from all batches (`release-notes.md:178,189`; test `IsolatedRetry_IsNotChargedWhenAnotherBatchClosesTheSharedChannel`). The plan has no "superseded" note.
- Stale names: `OutboxProcessorMaxParalleism` is `PublishParallelism` (`OutboxOptions.cs:31`, default 16, not 4); `PublishIsolatedAsync` is `PublishAloneAsync`; `Pipeline_OverlapsBatches_RespectsGlobalConcurrencyAndOwnership` is `..._RespectsPerBatchConcurrencyAndOwnership` (`OutboxPerformanceOptionsTests.cs:184`); `OverlappingBatches_EachHoldTheirOwnTransaction_WithinThePublishLimit` is `...WithinTheirOwnPublishLimit` (`OutboxRowLockOwnershipTests.cs:252`).

## 2026-11-07-storage-simplification-and-allocation-opportunities.md

- `:3`, `:9`, `:106-112`: "except the batch-owner object (E), still allocated per batch". Now `OutboxMessageBatch` is pooled per store (`NpgsqlOutboxStore.cs:69`, `OutboxMessageBatch(capacity: 1, reusable: true)`); only `NpgsqlOutboxReadBatch` is still `new` per batch (`NpgsqlOutboxReadBatch.cs:150`).
- `:7`: "`NpgsqlBatchBuffers` owns the outcome `NpgsqlBatch`, its four fixed statements". `NpgsqlBatchBuffers`: no match; the merged backlog (`2026-11-08-merged-backlog.md:15`) says it was deleted and saves became one multi-statement command (`NpgsqlOutboxCommands.cs`). `ConnectionLease`: no match.
- `:36`: "`NpgsqlCommandPool` is now used only by `_read`". It is now a generic `ObjectPool` factory used by the inbox insert, batches, saves, reads and write buffers (`NpgsqlCommandPool.cs:22`, callers in `NpgsqlPooledOutboxStore.cs:21,25`, `NpgsqlOutboxUnitOfWorkProvider.cs:38,40`).

## 2026-11-08-merged-backlog.md

- Experiment numbers collide with later docs: here E9 is "pooled vs lane" and E10 "allocation attribution" (`:66-67`), but the harnesses are `e10-pooled-vs-lanes` and `e15-pipeline-allocations`; here E11 is "empty-read and EF allocations" (`:68`), while `experiments-2026-11-08.md:195` and the research appendix use E11 for the lease-claim experiment. `handover-2026-11-09.md:139` noticed the collision; this file was not corrected.
- `:31`: `OutboxPublishNotSentException` is removed; it is now `OutboxPublishStatus.NotSent` (`release-notes.md:190,334`).
- `:18`: migration `RejectEmptyIds`: no match; the migrations were squashed into `20261109204411_OutboxInitialSchema` (the "migration squash" item in `:104` is therefore done).
- `:60`: `OutboxProcessorMaxParalleism` renamed `PublishParallelism`.

## 2026-11-11-overtake-remaining-lanes.md

No drift detected. F1, A1, A2, B1 (`PublishWindow`, `OutboxDispatcher.cs:412`), C1 (`PublishBatchAsync`, `IOutboxPublisher.cs:58`), C2 (`SaveAndReadNextAsync`), D1 (`experiments-2026-11-12-pr10.md:157`) and E1 (`NpgsqlInboxRepository.cs:28-30`) are in code or measured.

## 2026-11-12-package-split.md

- `:13`, `:61`: "eleven packages" / "Nine packages have to be published together". There are 14 package projects now (Wolverine, KafkaDekaf, RabbitMqAmqp10 added); the decision table (`:15-27`) lacks those three.
- `:18`: the runtime references `DotNext`. It no longer does (`Princz.Outbox.csproj:23-27`); overtake item 12 removed it.

## 2026-11-14-integrate-overtake-into-samples.md

- F6 (`:35`) is not done and the code still states the claim F6 refuted: `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:106` comment says 50 calls promote past tier 0. No `TC_CallCountingDelayMs` in any harness, gate script or workflow. See the dropped list below.
- F1 to F5 and D1 are in code (`OutboxDispatcherWindowTests.cs:250`, `NpgsqlOutboxUnitOfWorkProvider.cs:38,40` `WriteBuffersRetained`, `IInboxRepository.cs:25` no default body, `RabbitMqConfirmedChannel.cs:410`).
- F7 (`:36`) not done: `_preparedOn` and `_boundTo` are unchanged (`NpgsqlOutboxCommands.cs:85,88`). It was optional; see the dropped list below.

## 2026-11-14-overtake-wolverine-and-allocations.md

- Item 2 (`:162`) and item 3 rows exist (`Princz-deleteinline`, `Princz-readbuffer`, `ReadBehavior`). Items 1, 4, 6, 7, 8, 9b (`RabbitMqConfirmedChannel.cs:357,548`), 10, 12, 13, 14, 16, 17 are in code. Item 11 (cancelable notifier wait), part of 15 (Batch/Copy writer payload buffers) and the `NpgsqlOutboxReadBatch` enumerator from 12 are deferred, as `handover-2026-11-14.md` says and `handover-2026-11-22-review-round3.md:185` carries.
- Section 3 (`:480`): the default `IOutboxStore.SaveAndReadNextAsync` still has no pooling builder (`IOutboxStore.cs:64-65`, plain `async ValueTask`). Not carried forward anywhere.
- Section 3 (`:513`): `remaining-ideas.md:98` still lists "boxed `CommandBehavior`", which this plan said to drop (HasFlag is a JIT intrinsic).

## 2026-06-13-outbox-phase-b-write-path-design.md

- Design for another repository; history. Library names it relies on are gone: `IOutboxMessageIdGenerator`, `OutboxProcessor`, `OutboxPendingMessage`, `OutboxMessageTypeSeeder`: no match. The serializer interface shape (`:39-42`) differs: `Serialize(object, Type)` returns `OutboxSerializedContent` (`IOutboxSerializer.cs:25`). Version is `1.2.0-preview.1`, not 1.1.1 (`Princz.Outbox.csproj:9`). The interceptor no longer adds rows to the business `SaveChanges` the way `:24-25` describes; see README "EF interceptor" limits.

## 2026-10-31-reliability-performance-design.md

- History. Superseded parts: lease renewal and ownership token (`:40`) by row locks (`b1c94aa`); the Redis completed-message layer (`:30`) was deleted (`2026-11-08-merged-backlog.md:23`). No further drift checked.

## 2026-11-07-rabbitmq-caller-correlated-confirms-design.md

- `:7-8`: "Not yet covered by a dedicated test: a cancellation before the ack followed by a late ack". Now covered: `RabbitMqPublisherFastPathTests.CanceledConfirmWait_EndsTheSend_AndItsLateConfirmReachesNoLaterMessage` (`:186`) and `StaleConfirm_OnASlotALaterSendHolds_SettlesNothing` (`:283`).
- `:49`: "Capacity equals the in-flight limit". The ring grows to the largest window seen and never shrinks (`RabbitMqConfirmedChannel.cs:29-30`).
- `:52-59`: nacks and shutdown "fault the waiter with `PublishException` / `OutboxPublishInterruptedException` / `OutboxPublisherUnavailableException`". Those exceptions are removed; publishers return `OutboxPublishResult` statuses (`release-notes.md:334`).
- `:73`, `:75`: `PublishIsolatedAsync` renamed `PublishAloneAsync`, and it is now the publisher's property, not the dispatcher's. `MassTransitOutboxPublisher` is no longer "the default registration" (no default publisher, `2026-11-12-package-split.md:41`).


## 2026-11-14-rabbitmq-amqp10-publisher.md

- Every step checkbox is still `- [ ]` (`:228` to `:966`), but `:5` and the implementation record (`:995`) say all nine tasks are done. Every deliverable checked is present: package files under `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/`, the Task 4 to 7 tests in `RabbitMqAmqp10OutboxPublisherTests.cs` and `RabbitMqAmqp10MessageTests.cs`, the lane rows (`benchmarks/Outbox.Comparisons/PublisherComparison.cs:36,39`), README `:506`, options.md `:179`. The checkboxes are stale tracking only.
- The File Structure (`:181`) names `Princz.Outbox.Test/TestUtils/RabbitMqAmqp10Fixture.cs`. No match in the repo. The broker helper is `Princz.Outbox.Test/TestUtils/Amqp10TestBroker.cs:10`, a plain `IAsyncDisposable`, not a fixture. The implementation record does not mention the rename.
- Stale versions. The Tech Stack (`:11`) says `DotNext.Threading` 5.26.2, and `Directory.Packages.props:41` has 6.12.1. The Task 9 text (`:943`, `:958`: "ten projects", "a tenth package") is superseded by the record's "twelfth package" (`:1001`), and `CLAUDE.md:17` now lists fourteen.
- `MaxMessageBytes_Unset_SendsWhateverItIsGiven` (`:838`) does not exist. The default became `DefaultMaxMessageBytes` (`RabbitMqAmqp10OutboxPublisherOptions.cs:52,60`), and the test is now `MaxMessageBytes_AtItsDefault_IsBelowTheBrokersDefaultLimit_AndSendsWhatFits`. The implementation record explains the change (`:1003`).
- The options class has members the plan does not list: `WireFormats`, `ContentType`, `Serializer` and `RoutingKeyForType` (`RabbitMqAmqp10OutboxPublisherOptions.cs:16-36`), plus the extra file `Amqp10WireFormat.cs`. These came from later interop work (release-notes `:223`), so they are not a defect.

## 2026-11-14-rabbitmq-client-7.3.md

- Every step checkbox is still `- [ ]` (`:169` to `:803`), but `:5` and the record (`:821`) say all seven tasks are done. All deliverables are present: `IOutboxContentLease.cs`, `OutboxPayloadHold.cs`, `ZeroCopyBody`, `RabbitMqClientBodyOwnerTests.cs`, `RabbitMqClientTracingTests.cs`, `RabbitMqZeroCopyTests.cs`, `PausableTcpProxy.cs`, the `-zerocopy` lane rows, options.md `:63` and README `:86-87`.
- The probe path in the task body (`:348-399`, "E14", `benchmarks/Experiments/e14-body-owner`) is wrong. The code has `benchmarks/Experiments/e16-body-owner`, and `e14-payload-storage` is a different experiment. The record notes this (`:827`), but the GATE 1 command at `:399` still names e14.
- Stale facts: the Tech Stack (`:11`) says `DotNext` 5.26.2 with `PoolingArrayBufferWriter.DetachBuffer`, but the code uses a pooled `byte[]` (record `:828`) and the package is 6.12.1. `MassTransit.RabbitMQ` 8.5.7 (`:184`) is 8.5.12 in `Directory.Packages.props:44`. `Directory.Packages.props:40` (`:161`) is now line 51.

## 2026-11-16-kafka-dekaf-transport.md

No drift detected. The package, its options and `DefaultMaxMessageBytes`, `KafkaDekafOutboxHeaders` with the equality test (`KafkaDekafOutboxPublisherTests.cs:65`), the defaults (20 s delivery timeout, 10 s max block, 64 MiB buffer, auto-create off, acks all with idempotence after the delegate: `KafkaDekafOutboxPublisher.cs:93-100,179-190`), the six `Dekaf-*` lane rows, the two `PrinczDispatcher-kafkadekaf-*` rows, the E17 flags (`--paths`, `--lanes`, `--arm`, `--slow-neighbour`, `--traced`) and `KafkaClientMessageBenchmark` all match the plan.


## 2026-11-18-masstransit-wolverine-interop-design.md

- **Envelope buffer on AMQP 0.9.1 is a different mechanism.** Spec :209 (one pooled buffer rented per message), :438-439
  (`ZeroCopyBody` through the `bodyOwner` overload) and :698-699 (test that "each rented buffer is returned exactly
  once"). Code: a grow-only buffer per confirm waiter, and the envelope never takes the zero-copy path
  (`Princz.Outbox.Transport.RabbitMq/.../RabbitMqConfirmedChannel.cs:79, 373-375`). This is recorded in
  `release-notes.md` ("The envelope never takes the `ZeroCopyBody` path"), but the spec was never updated. AMQP 1.0
  matches the spec (`RabbitMqAmqp10OutboxPublisher.cs:301-309`, ArrayPool rent and return).
- **Spec text contradicted by later decisions and never marked.**
  - §7 :457-462 and Calls :804, :896-897 say `MassTransitOutboxPublisher` catches a lost connection and returns
    `Unavailable`. The code catches nothing (release notes, MassTransitOutboxPublisher entry; plan 4-to-6 Task 6).
  - §8 :519-520, guard condition 4, accepts `ServerlessWithOutbox` as a source of confirms. The code refuses it (test
    `ServerlessWithOutbox_RefusesADurableEndpointEvenWithAutomaticConfirms`; plan 4-to-6 :21).
  - Open call 1 (:822) is settled: `WolverineOutboxGuard.IsDisconnected` reads the sending-endpoint health
    (`WolverineOutboxGuard.cs:74-97`, `WolverineOutboxPublisher.cs:58`). The spec still lists it as open.
  - All three were superseded by later documents. The spec stays stale.
- **The write-path benchmark for the per-row format is missing.** §11 :747-748 asks for "one serializer versus a
  selector with overrides in the existing write benchmarks". Only micro `N22_PerTypeSerializerWrite` exists
  (`Princz.Outbox.Benchmark/Benchmarks/Micro/SerializerBenchmarks.cs:8-15`). Its override is for another type, so
  every row keeps the scalar statement. Nothing measures the mixed-format `smallint[]` statements
  (`OutboxStorageLayout.cs:72-76`, `InsertUnnestFormats*`) or a database write with them. The release notes call the
  allocation gates "the check" instead.
- **Stryker item and branch fact are stale.** Spec :3 says the branch was cut from `feature/stryker-mutation-testing`,
  and §10 :711-712 says to add the new classes to `mutation/stryker-core.json`. The worktree has no `mutation/` folder,
  and Stryker commit `1978e01` is not an ancestor of `HEAD`.

## 2026-11-19-interop-steps-4-to-6.md

- **Task 4 (Dekaf) is checked, but its test set is short.** Step 1 (:215) asks for "those of Task 3 except
  auto-creation". `KafkaDekafWireFormatTests.cs` has three tests. These Task 3 counterparts are absent:
  - concurrent publishes from several threads keep their own row ids (Review Focus 6);
  - two publishers with different registries on one thread;
  - `Create` refusing a registry for another transport (the Wolverine `MassTransitInterop`, or a type with only a
    RabbitMQ destination).

  No other Dekaf test file sets `WireFormats` (only `WireFormatConsumerTests.cs:118`, an end-to-end helper).
- **Task 8 is unchecked, and all six minors are still in the code.**
  - `Merge` keys on `first.Framework == second.Framework`, and a merged registration has the framework "MassTransit and
    Wolverine", so a third registration merges (`OutboxWireFormats.cs:166-167, 181`).
  - `Describe` prints `AmqpHeaders` only (`:236-238`).
  - `MassTransitWireFormat`, `WolverineWireFormat` and `OutboxSerializersBuilder` are public sealed classes with
    implicit public constructors (`OutboxWireFormatBuilders.cs:10, 79`; `OutboxSerializers.cs:8`).
  - No test covers the start-up check's refusal of a zstd-wrapped serializer: `StartUpCheck_RefusesAnInteropTypeWhoseSerializerIsNotJson`
    uses MessagePack only (`OutboxWireFormatsTests.cs:431-441`).
  - A `TypeName` with `RawJson()` and no `Publish()` is silently dropped (`OutboxWireFormatBuilders.cs:143-146`).
  - The registry is still set in two steps: no publisher's DI helper references `OutboxWireFormats`.

## 2026-11-22-review-fixes-and-perf-backlog.md

- **Every checkbox is unchecked, although most of the ready work shipped.** `CLAUDE.md:75` says A, B, C1, D1-D3, E1,
  I1, K4 and the RabbitMQ line of K5 are done, and the code agrees:
  - `OnSaveChangesFailed` exists and `Faulted` is gone (`OutboxSaveChangesInterceptor.cs:176`);
  - `SendRaw` captures its values in a closure, and `MetadataPool` is gone (`WolverineOutboxPublisher.cs:64-84`);
  - N24 has the `Burst` and `Skewed` streams (`AllocationPassBenchmarks.cs:130`);
  - E5 copies `FreshRead` and has `--pin-seconds` and `--claim after-last`;
  - `StallArm.cs` and `Amqp10SendGateBenchmarks.cs` exist;
  - the E1 test is at `OutboxDrainAndMetricsTests.cs:78`.

  The plan does not show any of this.
- **K7 is still listed as "ready" and "needs nothing"** (:53, :596, :599). The round-2 handover dropped it
  (`handover-2026-11-22-review-fixes-round2.md:174`: it reverts M17, measured +45.1%). The code keeps the
  `Utf8Formatter` form (`OutboxWireText.cs:35-40`).
- **C-1 (:376, :644) still says "drop".** The owner kept the second array as an option:
  `ReuseAlternatePayloadArray` defaults to true (release notes :24). The round-3 handover §5 already flags this.
- **The N23 state contradicts itself.**
  - Task C3 (:382): when CI confirms the smoke result, delete the `WhenAny` arm and the `ValueTaskSupplement`
    reference.
  - The round-3 handover §4 lists N23 `WhenAny` as "rejected by measurement".
  - The release notes say "it and the package reference were removed".
  - Yet `Princz.Outbox.Benchmark.csproj:25` and `Directory.Packages.props:84` still reference `ValueTaskSupplement`,
    the `WhenAny` arm is still there (`AllocationPassBenchmarks.cs:18-59`), and `micro.py:86` still marks N23 `new`.
  - M1, which gates C3, is listed as not run (`handover-2026-11-22-review-fixes-round2.md:485`).
- **Task A2's count guard (:234-241) is not in the code.** The evidence rule of the round-3 plan replaced it, as the
  release notes say. Superseded; noted only because the plan text was not updated.

## 2026-11-22-review-round3-ef-nested-saves.md

- **Every checkbox is unchecked, although every task is in the code.**
  - All A1 to A3 tests exist in `OutboxInterceptorLifecycleTests.cs`.
  - `Enclosed`, `SuppressedSaves` and `EndSave` are in the interceptor.
  - `MaxAlternatePayload` is at `KafkaDelivery.cs:131, 206-207`.
  - The stall arm takes a fixed `--rate`, and E5 prints "not comparable" (`Program.cs:607-627`).
  - N26 is `informational` (`micro.py:90`), and `Cbs(Settings s)` lost its `results` parameter.
- **Small shape changes in Task A1, not reflected in the plan.** `SaveAttempt.FirstEntry` became
  `ContextPendingMessages.AttemptEntry`, and `IsWritten` takes the state (`OutboxSaveChangesInterceptor.cs:290`). The
  failure handler is a cached instance delegate stored on the attempt (`attempt.OnFailed`, `:249`), where the plan had
  a static method. Same behaviour.

