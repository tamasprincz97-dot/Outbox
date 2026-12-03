> **Archived 2026-12-02.** Copied from `docs/2026-11-23-dropped-items.md` at commit `aad4fe8`, branch origin/feat/health-checks (head b78c7f6) and origin/bench/unmeasured-items-workstation-results (head b3797e5), identical on both, with `git show aad4fe8:docs/2026-11-23-dropped-items.md`. Until this copy it existed only on unmerged branches. The text below is unchanged apart from light rewording: it is a historical record, not current guidance, and its relative links may not resolve here.

# Dropped items: ideas, fixes and checks that fell out of the trackers (2026-11-23)

Every Markdown file under `docs/` (96 files) was read against the code of `feat/masstransit-wolverine-interop` at
`9a6ff3d`. This list holds what an earlier document asked for and is now in none of these places: the code, a current
tracker, or a written rejection. The current trackers are `remaining-ideas.md`, `release-notes.md`,
`not-measured-2026-11-12.md`, `ideas-review-2026-11-22*.md`, `handover-2026-11-22-review-round3.md`,
`reviews/2026-11-23-review-of-round3.md` and the 2026-11-22 plans. It also lists items that a tracker carries but
whose entry lost a detail that matters.

Items the owner already tracks are not repeated: R-2, R-3, R-4, EF-1, EF-2, the N25 runner size, the M-3 ruling, the
inbox allocation bound, the flaky `OutboxLayoutCrossTests`, ADR-1 as a decision, Dekaf shipping, and the
RabbitMQ.Client GA decision.

Method: ten parallel readers, one per slice of `docs/`, each told to report only items it could not find in code or in
a tracker. These code claims were checked again by hand: the XX000 catch, the unawaited poll task, the Error log
level, the `Multiplexing = false` harnesses, the missing tier-1 setting, the MassTransit `PublishAloneAsync`. The other
claims were not re-verified one by one. Nothing was built or run. Divergences between documents and code (stale names,
paths, defaults) are in `docs/2026-11-23_DRIFT_REPORT.md`.

Size: S is under a day, M a few days, L needs its own plan or an owner run of hours.

Done since: section 1 items 1, 2, 4 and 7 (the opt-in `ChargeUnavailableAfter`, the narrowed XX000 catch, the awaited
poll loop with a limit on the gauge query, the three interop minors); see the top of `performance/release-notes.md`.
Item 4's gauge query still runs inside the poll loop, now with a 5-second limit.
Then items 3, 6, 8, 10 and 11 (owner decisions of 2026-11-25): 3 raises on unreadable node text instead of a bounds
table; 6 and 8 are documented (8's abort-without-dispose stays, as the code comment explains); 10 keeps the slab size;
11 keeps the table and fixes the docs. Item 5 is done with Option B of the ADR-1 design: the publisher owns its connection,
replaces it after a failed open, and alone recovers its links (`docs/superpowers/plans/2026-11-25-amqp10-owned-connection.md`).
Item 9: deferred to just before the first publication.

## 1. Reliability and correctness fixes in the library

1. **The fresh lane has no time limit on outages caused by hanging messages** (S doc, M fix). Suppose every message of
   a fresh batch fails by publish timeout or Unavailable and none succeeds. That happens when as many messages hang as
   `PublishParallelism` allows, or when a whole small batch hangs under sparse traffic. The batch then counts as an
   outage: it is released, no retry is spent, and the worker backs off and re-reads the same head rows, with no cap.
   The retry lane was fixed for this case; the fresh lane was not. It survives only as a `ponytail:` comment at
   `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:148-149`.
   Source: `reviews/2026-10-31-implementation.md:203-206`, `reviews/2026-11-03-wolverine-work-handoff.md:119`.
2. **Partition maintenance catches SQLSTATE XX000 as "another instance dropped it"** (S). XX000 is PostgreSQL's
   generic internal error, so the catch can hide a real fault.
   `OutboxPartitioning.cs:539`: `when (e.SqlState is "42P01" or "XX000")`.
   Source: `reviews/2026-11-09-full-library-review.md:683-685`.
3. **Partition bounds are read with a regex over `pg_node_tree` text** (M). That text is an internal format and can
   change between PostgreSQL major versions; maintenance would then silently get NULL bounds. The review proposed a
   bounds table written by `create_partitions` (`OutboxPartitioning.cs:60-75`). The verification put this "after E12".
   E12 has run, and no tracker picked it up. Source: `full-library-review.md:813-818`.
4. **The poll loop is not awaited, and the gauge query runs inside it** (S). `_ = PollAsync(stoppingToken)`
   (`OutboxBackgroundService.cs:29`): the task is never awaited at shutdown. `RefreshOldestPendingAgeAsync` runs inline
   in the timer loop, so a hung database delays the next wake. This was also "after E12".
   Source: `full-library-review.md:670-674`, `:1550`.
5. **AMQP 1.0: a failed link open leaks a client publisher entry** (M). This is the leak detail missing from the ADR-1
   tracker line. Under today's Option A, each failed link open on an ended session registers one client publisher
   entry that is never removed. That happens once per second per link while rows are due, and the entries slow the
   client's next recovery. This is unbounded growth in a shipped package, not only a design choice.
   Source: `design/2026-11-15-amqp10-connection-ownership.md:126-143`; the tracker is
   `handover-2026-11-22-review-round3.md:223`.
6. **MassTransit publisher: a channel failure is charged to every in-flight message** (S doc, or fix).
   `MassTransitOutboxPublisher` does not override `PublishAloneAsync`. `options.md:43` says a publisher keeps the
   isolation guarantee only if it overrides that method, but the README's MassTransit section never says that
   MassTransit does not. Source: `reviews/2026-10-31-implementation.md:231`.
7. **Interop: three of the six Task 8 minor fixes were lost in the handover** (S). The round3 handover (`:209-210`)
   carries three of them. These three are still in the code and in no tracker:
   - no test for the start-up refusal of a zstd-wrapped JSON serializer;
   - `WolverineWireFormat.TypeName` with `RawJson()` and no `Publish()` is ignored without an error, and so is
     `RetryMissingDestinationAfter` with no destination;
   - the two-step `AddOutboxWireFormats` plus `options.WireFormats` trap: a host that forgets the second step logs the
     formats and sends plain messages.

   Source: `superpowers/plans/2026-11-19-interop-steps-4-to-6.md:304-309`.
8. **RabbitMQ 0.9.1, the rows "left, reported" in the 7.3 plan** (S).
   - A `RoutingKeyForType` result over 255 bytes throws on every publish and is charged to the message. No
     documentation mentions the limit.
   - `ReplaceClosedChannelAsync` aborts the closed channel but does not dispose it (`RabbitMqOutboxPublisher.cs:699-701`).

   Source: `superpowers/plans/2026-11-14-rabbitmq-client-7.3.md:120-123`, `handover-2026-11-15.md:195`.
9. **No exact version range across the packages before first publication** (S). The packages depend on each other with
   `>=`, so a host that mixes versions can fail at run time on a missing internal member.
   Source: `superpowers/plans/2026-11-12-package-split.md:34`.
10. **The batch slab size is forgotten after a slab above 1 MiB** (S). `TryReset` returns a slab larger than the
    retained size but does not set `_slabHint`, so the next large batch grows again from 128 bytes
    (`OutboxMessageBatch.cs:197-210`). Source: `performance/micro-optimization-audit.md:378` (the N05 lead).
11. **The `outbox_message_types` table is never read or written but is required on `IOutboxDbContext`** (S). The
    review's options were to drop the table or to load the type registry from it. `storage-layouts.md:58` still calls
    it the type registry. Source: `full-library-review.md:395-400`, `:1574`.

## 2. Tests

1. **Never-tracked suite failures** (S to M). Each of these appears only in the 11-19 and 11-20 documents:
   - the AMQP 1.0 broker container closed in the middle of a class ("amqp:connection:forced", 37 failures; the cause
     was never examined);
   - `Publish_WhileTheConnectionIsDown_IsAnOutage_AndWorksAgainAfterRecovery` failed with "Resource is reconnecting";
   - `SplitOutboxWriterPerformanceContractTests.BatchWriter_SteadyState_AllocatesNoParameterPerMessage` measured 127 B.
     It reads the process-wide counter, the same kind of flake as `OutboxLayoutCrossTests`;
   - a MemoryPack byte comparison failed;
   - a run hung for 40 minutes.

   Source: `handover-2026-11-19-interop-prework.md:49-52`, `handover-2026-11-19-interop-step3.md:58-61, 121-124`.
2. **Partitioned databases in the contract suites** (M). `single_partitioned` and `split_partitioned` in
   `LayoutDatabases`, a CI job with `OUTBOX_TEST_PARTITIONED=1`, and an allocation-parity test (partitioned against
   plain, within 1%). None of these exists. Source: `design/2026-11-09-storage-layouts.md:589-591, 665`.
3. **AMQP 1.0 coverage gaps** (M): RabbitMQ before 4.4, a cluster, TLS, and concurrent first use of one type id (the
   link open and the per-type delay lookup racing). Source: `handover-2026-11-15.md:193-194`,
   `superpowers/plans/2026-11-14-rabbitmq-amqp10-publisher.md:992`.
4. **RabbitMQ.Client 7.3.0 GA: which tests to run again** (S, lost detail). The plan said not to merge before GA, and
   to run `RabbitMqClientBodyOwnerTests` (the body owner is disposed exactly once) and `RabbitMqClientTracingTests`
   again on the GA package. `ZeroCopyBody` is unsafe if the "exactly once" test fails. The tracker keeps only "decide
   before a release". Source: `superpowers/plans/2026-11-14-rabbitmq-client-7.3.md:20, 842`.
5. **Dekaf wire-format tests** (S): the multi-thread row-id test, the two-registries-on-one-thread test and the
   `Create` refusal test. The task is ticked, but `KafkaDekafWireFormatTests.cs` has none of them.
   Source: `superpowers/plans/2026-11-19-interop-steps-4-to-6.md:215`.
6. **Consumers of Dekaf's two `traceparent` headers** (S): how MassTransit, Wolverine and Confluent consumers treat the
   second header. Source: `handover-2026-11-16.md:225-226`.
7. **Retention cutoffs under a non-UTC session time zone (C6)** (S): `SET TimeZone` to a non-UTC zone must change
   neither `next_retry_at` nor the purge cutoffs. Source: `reviews/2026-11-09-research-adoption.md:75`.
8. **The E10 abort path for a broken delay has never been triggered** (S). `--self-test` covers only the verdict logic.
   Source: `handover-2026-11-22-review-fixes-round2.md:601`.
9. **Stryker filter for the container-free interop classes** (S). This branch has no `mutation/stryker-core.json`, so
   the filter is lost when the Stryker branch merges. Source: `superpowers/specs/2026-11-18-masstransit-wolverine-interop-design.md:711-712`.
10. **A reusable contract suite, `Princz.Outbox.Testing` (T4)** (M), for third-party stores and publishers. It was
    deferred "until the package split"; the split happened and the item was dropped.
    Source: `superpowers/plans/2026-11-12-package-split.md:64`.
11. **Test duplication** (S): `OversizedBytes` is still declared three times next to `RabbitMqPublisherFixture.OversizedBytes`,
    and `SharedChannelDispatchTests` starts its own broker. Source: `handover-2026-11-16.md:51-52`.

## 3. Measurements and harnesses

1. **Tier-1 JIT warm-up for the quiet-host gate and comparison runs** (S, and do it before the O-1/O-5 run). Set
   `DOTNET_TC_CallCountingDelayMs=0` in the gate arms, or warm up by time. Fifty calls do not guarantee optimized
   code: `ComparisonHarness.cs:106` and `BrokerComparison.cs:29` still assume they do. The inbox test diagnosis of
   2026-11-23 shows the effect is real (576 B per delivery in Npgsql). Source: `handover-2026-11-14.md:36`,
   `superpowers/plans/2026-11-14-integrate-overtake-into-samples.md:35`.
2. **The E12 partitioning arms and the L1-LP, lz4 and N11 arms have never run** (L, an owner run of about 5 h). The
   `-P`, `-P25`, `-P38` and `-DL` arms decide whether partitioning is recommended and what the `MaxPartitions`
   default should be. The default is 48 "until E12 sets it", and `OutboxPartitioning.cs:37` says "not measured yet".
   Only the user docs say "pending". `remaining-ideas.md:127` still calls partitioning future work, although it
   ships. Source: `design/2026-11-09-storage-layouts.md:667-716`.
3. **The `plan_cache_mode` decision lost its measurement** (S to record, M to restore). The `-gen` arms that were to
   decide it were deleted, and no document records that the decision is closed. Source: `design/2026-11-09-storage-layouts.md:710`.
4. **E11, commit the claim before publishing** (L). It is the only way to lower connections per in-flight batch and to
   end the xmin pin during a broker stall, and it decides GUIDANCE rule 1. It is named in three research documents and
   in no current tracker. Source: `research-2026-11-22-background-concurrency.md:111, 131`,
   `reviews/2026-11-09-research-adoption.md:72`.
5. **A foreign long transaction (E12 profile H)** (M): a second session pins the xmin horizon while dispatch keeps
   claiming. The profile exists in the harness and has never run. Source: `research-adoption.md:58, 80`.
6. **Stall comparison and the dedicated-runner rounds: their run instructions are stale** (S).
   `not-measured-2026-11-12.md` still says to use the label `benchmark-experiments` on GitHub and the variables
   `BENCHMARK_RUNNER` and `BENCHMARK_HOST_CLASS`. CI is now Latchkey: the trigger is a commit marker
   (`.latchkey/workflows/gates.yml:6`) and `HOST_CLASS` is hardcoded to `shared`. The Latchkey steps 6, 7 and 9 were
   never done either: the optional paths, the cost comparison, the comparison of benchmark numbers with GitHub's, and
   branch protection. Source: `ci/latchkey-migration.md:72-116`.
7. **Producer attribution for the PrinczArray gaps, then the O-4 writer-by-payload default** (M). Use
   `pg_stat_statements` and `dotnet-trace` on PrinczArray at 512×100 and 8K×100 to explain 56,484 B/op and cells 16 and
   18. Source: `superpowers/plans/2026-11-14-overtake-wolverine-and-allocations.md:467-470, 556`.
8. **E3 extensions, detail lost** (M). The tracker says only "E2/E3 extensions". What it dropped: vary the channel
   count together with `p`, run against a remote broker, and repeat the quorum-queue run that was skipped.
   Source: `performance/experiments-2026-11-08.md:77, 90`.
9. **E13 WAL watcher cost on a host with spare cores and on a database with other heavy writes** (S). The README quotes
   the 8% without its "CPU-bound host" caveat. Source: `experiments-2026-11-10-e13.md:57-59, 100-101`.
10. **Sample-app configuration arms** (S each): `CommitWithInsert` on Billing's capture, and `AddPooledDbContextFactory`
    against `AddDbContextFactory` in Orders.Api and Shipping. Source: `performance/sample-apps-2026-11-13.md:151-155`.
11. **Interop comparison row: raw publisher with the MassTransit envelope, next to the MassTransit publisher** (S). It
    is the number behind the spec's "2.6 times faster" argument. Source: `interop-design.md:749`.
12. **The 404 rule's cost on AMQP 0.9.1** (S, lost detail). `options.md:94-100` says "Not measured" but names no probe,
    and it drops the fallback: a passive pre-check on a side channel. Source: `interop-design.md:399-401, 867-869`.
13. **Dekaf: a mixed payload-size cell, and PostgreSQL transaction time under several lanes** (M). Also report the
    partial-batch stall upstream and read Dekaf's open issues. Source: `handover-2026-11-16.md:166-170, 180-181, 223-224`.
14. **Insert cost of the inbox retention index** (S). Without and with `IX_inbox_messages_processed`, the medians were
    599 and 703 ms for 20,000 inserts, with a spread as large as the gap, "unresolved". Source: `reviews/2026-10-31-implementation.md:166-170`.
15. **The `[Params(100, 1024)]` layout parameter (fix 15)** (S). It is marked applied, but only a comment was added
    (`MicroBenchmark.cs:30-34`). Source: `performance/micro-methodology-review-2026-11-16.md:185, 248`.
16. **`micro.py recommend` judges a refinement against the control, not the applied arm** (S). This is how
    `M02 DirectRead` got "apply" although the applied `InlineArray` arm is faster. Source: `handover-2026-11-16-micro-results.md:159`.
17. **A shared high-resolution pacer for open-loop harnesses (B8, B9)** (S). E10, E2 and E12 use `Task.Delay(1)`, so
    their p99 is the 15.6 ms timer floor. Only E6 and Gates use `timeBeginPeriod(1)`. Source: `full-library-review.md:1402-1411`.
18. **A `pg_prewarm` warm-start step in the harnesses** (S). Source: `reviews/2026-11-09-postgres-tooling.md:211`.
19. **M3: commands and durations lost** (S). With the default now 6 processes, the two unpinned commands run about 1.5
    times longer than the written 3.2 to 3.5 h. Source: `handover-2026-11-22-review-fixes-round2.md:297-300`.
20. **Fairness questions on the Wolverine comparison rows** (S; only if the comparison is published again): the
    Solo-with-confirms and Balanced modes, one ~360 msg/s run, the GitHub 8 KB difference, and Wolverine's release of a
    crashed node's rows. Source: `reviews/2026-11-03-wolverine-performance-options.md:81, 191, 306, 322-323`.

## 4. Documentation and tracker corrections

1. **`options.md` gives the wrong layout guidance** (S). `:151` says the E12 results are pending; the verdict (Split at 1
   to 4 KiB) is in `storage-layouts.md` and the release notes. `:11` still mentions the removed memory-publish path.
   `:275` names `PooledOutboxMessageStructDto`, which no longer exists. `:53` says Lanes drains the same as Pooled,
   while `release-notes.md:28` says Pooled was ahead in all five paired runs.
2. **`release-notes.md` has no entry for removing `OutboxDbMethods` and `GetUnprocessedMessagesService`** (S). `:194`
   describes them as kept and extended. Also stale: `:148` (`AddOutboxCleanupService<T>`), `:161`
   (`OutboxProcessorBatchSize`), and `:204` (benchmarks that no longer exist).
3. **`remaining-ideas.md` is wrong in places** (S). `:9` says the default is pooled MessagePack with LZ4 (the code is
   plain). `:98` still lists "boxed `CommandBehavior`". Other stale lines: row locks described as benchmark-only,
   single-dispatcher mode, a "local-only" notifier.
4. **The round3 handover lists next-ideas 6 as abandoned, but it is in the code** (`RabbitMqConfirmedChannel.cs:388`) (S).
5. **The micro audit and class inventory have stale decision columns** (S). M11, M14, M15, M17, M18, M20 and M23 are
   applied; M13 and M16 were rejected; M03 was applied and then reverted. The line "None is in the library" for N01 to
   N21 is false.
6. **The library rules file (line 52; deleted in `c685dd8`) makes a wrong claim about Global.cs in the codec projects** (S). Source:
   `handover-2026-11-16-micro-benchmarks.md:39`.
7. **Deployment and operations guidance never written** (S each):
   - the `DOTNET_SYSTEM_BUFFERS_SHAREDARRAYPOOL_MAXARRAYSPERPARTITION` setting as a deployment option
     (`next-ideas-2026-11-04.md:24-49`);
   - `transaction_timeout` or `statement_timeout` for the dispatch role (`research-adoption.md:75`);
   - quorum queues on the consumer side: the default delivery limit of 20, the dead-letter exchange, prefetch
     (`research-adoption.md:61, 78`).
8. **Micro id clash** (S). The ideas review names `N27_MassTransitTraceParent`, while the backlog plan reserves N27 for
   `N27_NatsPubAckParse`.
9. **Lost history of the inbox allocation bound** (S). It already failed at 1,880 B on 2026-11-19, on base `35493c2`
   (`handover-2026-11-19-interop.md:26-28`). That supports the timing explanation in round3 section 8.
10. **No one checked the round3 list of abandoned ideas** (M). The review of round3 (`:117`) asked for a check of the
    roughly 20 items; no later document does it.
11. **The November 7 storage plan still describes `NpgsqlBatchBuffers` and an unpooled batch owner** (S). Mark it as
    history. Source: `superpowers/plans/2026-11-08-merged-backlog.md:112`.
12. **Interop samples** (S). `samples/Billing.Service` and `samples/Shipping.Consumer` still call
    `UseRawJsonDeserializer`, although the envelope format exists for exactly this. Source: `interop-design.md:77`.

## 5. Ideas and owner decisions never answered

1. **Interop design, open calls 4 and 5**: computed names for nested, generic and attributed types; a bus send to a
   queue as a stated exception to decision 3; transcoding non-JSON rows. Source: `interop-design.md:830-833`.
2. **Several outboxes in one process**: a static `Meter`, static gauges and the static `MessageTypeHelper`. The
   proposal was `IMeterFactory`, instance gauge state, and an instance registry with `MapType<T>(id)` (M).
   Source: `full-library-review.md:389-413`.
3. **Dead letters**: paging or a filter on `GetDeadLettersAsync`, a bulk replay, and a `CorrelationId` on
   `OutboxDeadLetter` (M). Source: `full-library-review.md:259-266`.
4. **Inbox deduplication packaged only for MassTransit**: consumers of raw RabbitMQ, Kafka, NATS and AMQP 1.0 messages
   write the begin, handle and commit sequence by hand (M). Source: `full-library-review.md:417-419`.
5. **Consumer side: inbox and outbox in one transaction (option D), and batching several deliveries** (M and L).
   `reviews/2026-11-09-research-adoption-appendix.md:405` advised against inbox micro-batching, so a decision should
   be recorded either way. Source: `sample-apps-2026-11-13.md:147-158`, `handover-2026-11-13.md:120, 201-202`.
6. **A per-message delivery time for AMQP 1.0**: a column in both layouts and both migration sets (M). Source:
   `superpowers/plans/2026-11-14-rabbitmq-amqp10-publisher.md:984`.
7. **The research's shape for the end-of-drain fix**: N loops inside one hosted service with a cap of
   `ConcurrentBatches`, so that a faulted loop no longer trips `StopHost` (M). Plan decision E-2 carries only the
   in-drain wait. Source: `research-2026-11-22-background-concurrency.md:123-130`.
8. **Overlapping batches: failure checks across several instances, and an in-flight byte budget** (M). Source:
   `remaining-ideas.md:78-80`, section 3, which round3 did not reopen.
9. **Inbox business dedup key and payload hash (C19)** (M). Pause dispatch on RabbitMQ `connection.blocked` (S).
   Source: `research-adoption.md:78, 83`.
10. **Sample-app friction items 1, 2, 4, 5, 6, 7 and 13** (S each; items 1 and 2 are M):
    - (1) the EF unit of work cannot join business writes;
    - (2) the schema SQL is not packed, and there is no `OutboxSchema.CreateSql`;
    - (4) the README does not say that `traceparent` needs a recording listener;
    - (5) no warning when a writer has no notifier;
    - (6) no `Func<IServiceProvider, NpgsqlDataSource>` overload of `AddOutboxListenNotify`;
    - (7) every retried publish failure logs at Error (`OutboxLogger.cs:34, 37`);
    - (13) the README has no quick start.

    Source: `reviews/2026-11-13-sample-app-experience.md:66-123`.
11. **A pooling builder on the default `SaveAndReadNextAsync`** (S, `IOutboxStore.cs:64-65`), and the F7
    simplification (about −80 lines in `OutboxWriterLifetime` and `NpgsqlPreparation`) (S).
12. **Npgsql 11 removes multiplexing** (S, at the upgrade). Four harnesses set `Multiplexing = false`: e2, e4,
    ProducerComparison and Tuning. Source: `research-2026-11-22-background-concurrency.md:58`.
13. **Owner-chosen tracks that were never started**: a SQL Server store, and the pool-library swap (Reservoir) (L and
    S). Delete the rejected harnesses `Outbox.Serialization.WriterReuse` and `LeasedBaseline.props` (S).
    Source: `superpowers/plans/2026-11-08-merged-backlog.md:94-97`, `2026-11-05-pr4-review-and-fixes.md:449-462`.
14. **Not library work**: the PR #12 review's non-blocking feedback (`handover-2026-11-13.md:141-142`); a second
    interop design review (`handover-2026-11-19-interop.md:154`); the duplicate csproj under a nested worktree folder that blocks
    BenchmarkDotNet out-of-process runs (`review-fixes-round2.md:361-365`).

## Suggested order

1. Section 1, items 1 to 4 and 7. These are small reliability fixes with clear evidence.
2. Section 3, item 1 (tier-1 warm-up). It must be in place before the owner's quiet-host gate run, or that run measures
   unoptimized code.
3. The section 4 corrections to `options.md` and `release-notes.md`, because users read these files.
4. The rest, by the owner's priorities. Sections 3 and 5 need the owner's runs or decisions.
