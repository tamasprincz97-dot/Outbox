## Facts

**Definition and API (quoted from source)**
- The option is `public bool CommitWithInsert { get; set; }`, default false (Princz.Outbox/Outbox/Options/OutboxOptions.cs:88). Its XML doc (lines 80-87) says:
  - It applies to "the Npgsql writers other than binary COPY".
  - "the EF writer ignores this".
  - The cost is a wider ambiguous window: if the client dies, loses its connection or gives up without a successful cancel while the insert waits on a lock, the transaction can still commit after the caller stopped waiting.
  - "use this only where retries are idempotent".
- There is no connection-string key. The setting is read from `IOptions<OutboxOptions>` when the provider is built (Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlOutboxServiceCollectionExtensions.cs:82-87).
- The opt-in line in the repository is `services.Configure<OutboxOptions>(options => options.CommitWithInsert = true);` (docs/performance/options.md:20).
- The writer is chosen with `AddNpgsqlOutboxServices(dataSource, writerMode: OutboxWriterMode.Array)`. The parameter defaults to `OutboxWriterMode.Array` (NpgsqlOutboxServiceCollectionExtensions.cs:61, 71; options.md:10). `OutboxWriterMode` has `Array`, `Batch`, `Copy` (OutboxWriterMode.cs:5-13).
- README.md:219 registers with `AddNpgsqlOutboxServices(dataSource)`, so the default writer is Array.

**What it does in code**
- Array writer: `Bind(..., CommitWithInsert)` builds one batch of insert plus COMMIT. The commit is skipped when the unit has no messages or the option is off (NpgsqlArrayOutboxUnitOfWork.cs:71-76).
- Batch writer: same logic (NpgsqlOutboxUnitOfWork.cs:106-117).
- The code comment says "The insert and any combined COMMIT return no rows, so Npgsql reads both before returning" (NpgsqlArrayOutboxUnitOfWork.cs:72, NpgsqlOutboxUnitOfWork.cs:107).
- A unit with no messages still commits separately (`_count == 0`, NpgsqlOutboxUnitOfWork.cs:117).
- options.md:23-25 states that PostgreSQL still flushes before replying, and a failed insert skips the COMMIT.

**Drawbacks and behaviours**
- **Copy writer:** it is rejected. `SelectMode` throws `InvalidOperationException("Binary COPY has no batch to carry COMMIT...")` (NpgsqlOutboxUnitOfWorkProvider.cs:42-47).
  - The provider is built in a singleton factory (NpgsqlOutboxServiceCollectionExtensions.cs:82), so the throw happens when `IOutboxUnitOfWorkProvider` is first resolved.
  - The Billing sample checks earlier and throws at start-up (samples/Billing.Service/Program.cs:40-42).
  - Test: `OneTrip_WithBinaryCopy_IsRejected` (OutboxWriterPerformanceContractTests.cs:829-833).
  - Allowing it for Split-layout Copy was recorded as a separate owner decision (docs/archive/2026-11-22-review-fixes-and-perf-backlog.md:559, 646). I found no implementation.
- **Work after the insert in the same transaction:** the insert and COMMIT go out in `CommitAsync` (Array unit lines 71-76).
  - Anything the caller does through `INpgsqlOutboxUnitOfWork.Connection` or `.Transaction` before `CommitAsync` is unaffected.
  - Nothing can be added between the insert and the commit, because they are one batch. This follows from the code. I found no doc or test that says it.
  - After `CommitAsync` the transaction is over.
  - Messages are only added with `AddOutboxMessage` and buffered until `CommitAsync` (Array unit lines 55-59). So there is no outbox-then-business-SQL ordering on the unit.
  - I found no test of that ordering either.
- **Error reporting:**
  - A failed insert skips the COMMIT (options.md:23).
  - A deferred constraint failing at COMMIT surfaces as `PostgresException` with FK violation, saves nothing, and the notifier is not called (`OneTrip_DeferredConstraintFailingAtCommit_SavesNothing`, OutboxWriterPerformanceContractTests.cs:706-731).
  - An earlier swallowed error surfaces as `InFailedSqlTransaction` and never reports success (`OneTrip_SwallowedErrorBeforeCommit_NeverReportsSuccess`, :736-754).
  - The pooled connection stays usable (:757).
  - Cancelling an insert blocked on a lock is covered by the Dispose-during-blocked-commit theory (:650-690).
- **Failed cancel / lost connection:**
  - This is the case that widens the ambiguity. It is documented (options.md:25) but not tested.
  - Open items: docs/performance/open-changes-2026-12-02.md:56 (#32) and results-review-2026-12-02.md:70 (row 44, which proposes a TCP-proxy test).
  - competition-rows-2026-11-04.md:64 says the tests "don't cover a failed cancel".
- **EF path:** `EFCoreOutboxUnitOfWork.CommitAsync` is `SaveChangesAsync` then `_dbTransaction.CommitAsync` (Princz.Outbox.Persistence.EFCore/Outbox/UnitOfWork/EFCore/EFCoreOutboxUnitOfWork.cs:60-70). It has no CommitWithInsert path and ignores the option.
- **Notify/LISTEN after commit:**
  - `_lifetime.Committed(notifier, count)` runs only after the batch returns. That means the COMMIT has been read, since the insert and COMMIT results are both consumed before it returns.
  - `Committed` then calls `SignalNewMessages()`, and an exception from it is swallowed (OutboxWriterLifetime.cs:70-84). The wake-up path is unchanged by this option.
  - In the ambiguous-window case (client gives up, transaction still commits) no signal is sent. The row waits for `PollInterval` (default 5 s, guide.md:74).
  - A deferred-constraint failure sends no signal (test at :706-731).

**Measurements.** Most were taken on a Windows workstation whose OS and CPU were not recorded. There are no Linux, server-GC or quiet-KVM CommitWithInsert numbers (grep for KVM and OneTrip found none).

| Source | Host | Cell | Without | CommitWithInsert |
|---|---|---|---|---|
| comparison-2026-11-11.md:40-82 (shared workstation, OS/CPU unrecorded; times are a lead only per :17-18; medians of 5 samples of 40 transactions, `fsync` and `synchronous_commit` on) | workstation | 512 B x1 | Princz 682 msg/s [659-696], PrinczArray 640 [625-668] | PrinczOneTrip 850 [813-870], PrinczArrayOneTrip 795 [773-806] |
| same | same | 512 B x100 | Princz 38,796 [36,055-39,169], PrinczArray 41,557 [38,465-44,759] | PrinczOneTrip 43,323 [38,304-46,685], PrinczArrayOneTrip 51,908 [48,756-52,924]; ranges overlap |
| same | same | 8 KB x1 | Princz 621 [440-640], PrinczArray 607 [525-628] | PrinczOneTrip 780 [679-788], PrinczArrayOneTrip 758 [645-791] |
| same | same | 8 KB x100 | Princz 12,817 [10,709-13,602], PrinczArray 9,576 [8,588-10,418] | PrinczOneTrip 13,190 [11,069-15,167], PrinczArrayOneTrip 10,353 [9,346-10,660]; ranges overlap |

- Commit p95, 512 B x1: 1.30 ms for PrinczOneTrip against 1.57 ms for Princz; 1.53 ms for PrinczArrayOneTrip against 1.67 ms for PrinczArray (comparison-2026-11-11.md).
- Allocation per commit, 512 B x1: PrinczOneTrip 2,400 B against Princz 2,678 B; PrinczArrayOneTrip 3,000 B against PrinczArray 3,311 B. At 8 KB x1: 2,404 B against 2,627 B, and 3,000 B against 3,288 B. Allocation stands per :17-18.
- competition-rows-2026-11-04.md:18-27 (five runs, one Windows host, PostgreSQL 17 and RabbitMQ 4 in Docker):

| Cell | Result |
|---|---|
| 512 B x1 | 1.25x against Wolverine (5/5 wins) |
| 8 KB x1 | 1.30x (5/5) |
| 512 B x100 | 1.00x (3/5), level |
| 8 KB x100 | 1.44x (5/5) |
| Time saved | 1.518 to 1.240 ms at 512 B x1 (about 0.28 ms); "from timing, not a packet capture" (:29) |

  - That file marks its figures as predating later commits (:7) and says GitHub's runners disagreed with local runs before (:9).
  - The 1.44x at 8 KB x100 "comes from the compatibility writer", not from the option (:23).
- copy-commandpool-comparison-2026-11-04.md:70-99 (benchmark-only paired adapters, not the production writer; one shared Windows host; 3 process-level repeats):
  - Producer, 100 x 8 KiB repeated text: one-trip array 19.687 ms [18.951-22.582] against two-trip array 25.204 ms [24.060-33.939], so about 22% less. The summary says its range did not overlap the two-trip control's (:60-ish text in "Producer: initial screen").
  - 8 KiB seeded base64 x100, one-trip 40.778 ms against 54.178 ms (:97). At 128 KiB text x100 the one-trip adapter was slower at the median: 224.830 ms against 212.008 ms (:97).
  - The doc says "no universal crossover threshold" (:97). Allocation per message at 100 x 128 KiB was about 16,310 B for both adapters (:99).
  - Single 8 KiB text: Array 4.021-4.723 ms against COPY 4.904-6.048 ms (this is Array versus COPY, not the one-trip option).
- Sizes in 1-4 KB or 128 KiB single-message: not measured for CommitWithInsert. 128 KiB x1: not measured. Batch 100 x 128 KiB with production writers: not measured. 4 KB: not measured.
- docs/performance/data/unmeasured-items-2026-11-27/appendix-lanes.md (Windows 11, Ryzen 9 9900X, WSL2 Docker, workstation GC):
  - The A/A noise floor in the producer lane is a p90 of 174% and a max of 652% (:25-31), so every number there is a lead. The same build's PrinczArray 8192 x100 moved 1,317 to 9,905 msg/s between runs (:37).
  - PrinczArrayOneTrip 8192 x100 is listed as 8,457 against 3,626 between the base and head builds (r2), ranges apart, "no difference shown on this host" (:533). This is not a CommitWithInsert slowdown, because the cell is noise-limited. Do not cite it as evidence.
- Sample apps (sample-apps-2026-11-13.md:151-153): the Billing arm "is not set today", is "not a measured speedup", and "On localhost a round trip is small, so expect little". The switch `Billing:CommitWithInsert` was added (samples/Billing.Service/Program.cs:40-54; samples/README.md:89). The SA3 measurement is planned in measurement-plan-2026-12-02.md:1046-1056, with a 1 ms delay proxy. No results yet.
- Round-trip scaling: by construction it saves one network round trip per commit. On a quiet localhost the saving is about 0.28 to 0.3 ms (competition-rows-2026-11-04.md:29). Higher latency measurements: not measured.
- Not measured at all: Linux/server GC, a real remote server, a 1 ms-delay proxy, 4-8 KB specifically.

**Other**
- Wiring test: `CommitWithInsertOption_ReachesTheRegisteredWriter` (Princz.Outbox.Test/TestCases/OutboxPerformanceOptionsTests.cs:70-76).
- Writer-contract tests that use `commitWithInsert: true`: OutboxWriterPerformanceContractTests.cs:36 (helper, with "v1-onetrip"/"array-onetrip" theory rows), :706, :736, :757, :806, :829. OutboxContentColumnsTests.cs:103 builds "-onetrip" writers. NpgsqlBatchCommandResetTests.cs:70-92 theory.
- Docs that mention the default: options.md:21-25 ("Off by default"), competition-rows-2026-11-04.md:16, benchmarks/Outbox.Comparisons/README.md:238, ComparisonHarness.cs:133, release-notes.md:113-114, samples/README.md:89, samples/Billing.Service/Program.cs:38-54, benchmarks/Outbox.SampleApps/README.md:56-57.
- Archive 2026-11-14-overtake-wolverine-and-allocations.md:67, 531 calls it "a rejected default".
- Memory: the notes index in session memory has one note (ProtoPromise decisions D1-D9, own-lock arm C). I did not open it; it does not bear on this option.

## README draft

### Commit with the insert (`CommitWithInsert`)

By default a save costs two database round trips on the producer: the insert, then `COMMIT`. `OutboxOptions.CommitWithInsert` sends both in one batch, so the commit waits on one round trip. PostgreSQL still flushes the WAL before it replies. The save is still atomic and durable, and a failed insert skips the commit.

Measured effect (workstation, OS/CPU not recorded, `fsync` and `synchronous_commit` on, medians of 5 samples; time columns are a lead only):

| Message | Messages per commit | Writer | Default (msg/s) | With option (msg/s) | Notes |
|---|---:|---|---:|---:|---|
| 512 B | 1 | Batch | 682 [659-696] | 850 [813-870] | commit p95 1.57 to 1.30 ms |
| 512 B | 1 | Array | 640 [625-668] | 795 [773-806] | |
| 8 KB | 1 | Batch | 621 [440-640] | 780 [679-788] | |
| 8 KB | 1 | Array | 607 [525-628] | 758 [645-791] | |
| 512 B | 100 | Array | 41,557 [38,465-44,759] | 51,908 [48,756-52,924] | |
| 512 B | 100 | Batch | 38,796 [36,055-39,169] | 43,323 [38,304-46,685] | ranges overlap |
| 8 KB | 100 | Batch | 12,817 [10,709-13,602] | 13,190 [11,069-15,167] | ranges overlap |
| 8 KB | 100 | Array | 9,576 [8,588-10,418] | 10,353 [9,346-10,660] | ranges overlap |
| 128 KiB | 100 | benchmark adapter | 212 ms/save | 225 ms/save | one-trip slower at the median; not the production writer |

Source: `docs/performance/comparison-2026-11-11.md` (rows above 128 KiB) and `docs/performance/copy-commandpool-comparison-2026-11-04.md:97` (128 KiB). The saving is about one network round trip (about 0.28 ms measured on localhost). The gain is largest at one message per commit and grows with the distance to the database. 4 KB, 128 KiB single-message, higher latencies and Linux with server GC are not measured.

**Drawbacks**
- A wider ambiguous window. If the client dies, loses its connection, or gives up without a successful cancel while the insert waits on a lock (for example behind a migration's table lock), the transaction can still commit after the caller stopped waiting. The save stays atomic and nothing is lost, but a caller that retries can repeat its business writes and message. Use it only where retries are idempotent. This case has no integration test yet.
- Binary COPY (`OutboxWriterMode.Copy`) cannot carry it and is rejected with `InvalidOperationException`.
- The EF Core writer ignores the option.
- The insert and COMMIT are one batch inside `CommitAsync`. Do your business SQL on `INpgsqlOutboxUnitOfWork.Connection`/`.Transaction` before `CommitAsync`.
- Errors surface from `CommitAsync` as `PostgresException` (deferred constraints, an aborted transaction). Nothing is saved and no notifier signal is sent.

**When to use it:** single-message or small-batch saves on a network with a measurable round trip, with idempotent retries. **When not to:** callers that retry non-idempotent work, Copy-writer users, EF Core users (no effect).

**Opt in** (`Princz.Outbox/Outbox/Options/OutboxOptions.cs:88`)
```csharp
builder.Services.AddNpgsqlOutboxServices(dataSource, writerMode: OutboxWriterMode.Array); // or Batch, never Copy
builder.Services.Configure<OutboxOptions>(options => options.CommitWithInsert = true);
```

## Default recommendation

**Keep it off for now, and decide after two missing pieces exist.**

For 4-8 KB messages the benefit is real but small: about 0.28 ms and a 1.2x to 1.3x rate on a workstation at one message per commit, level at batch 100. These are leads, not Linux or quiet-host numbers.

- The cost is not just the doc's "ambiguous window" but an unproven one. The failed-cancel / lost-connection case is untested (open-changes-2026-12-02.md:56; results-review-2026-12-02.md:70), and it changes retry safety for every default user.
- Making it the default would silently change what a lost connection means for code that retries non-idempotently.
- It would also make Copy-with-defaults an error, since the Copy writer is rejected with the option on.
- The SA3 Billing arm and a delay-proxy measurement (measurement-plan-2026-12-02.md:1046-1056) are not run. Without them the real benefit at a 1 ms round trip is unknown.

If the owner still wants it as the default, these are the changes:
- **Option default:** `OutboxOptions.cs:88`, `{ get; set; } = true`, and rewrite the XML doc at :80-87 so it describes opting out, since the ambiguity now applies by default.
- **Copy writer:** `NpgsqlOutboxUnitOfWorkProvider.cs:42-47`. Either let Copy ignore the option, or throw only when it was set explicitly. As written, `AddNpgsqlOutboxServices(ds, OutboxWriterMode.Copy)` would start failing unless the user disables the option.
- **Billing sample:** `samples/Billing.Service/Program.cs:38-54`. Change `GetValue("CommitWithInsert", false)` to true, and :40-42 so Copy sets it false.
- **Tests:** `OutboxPerformanceOptionsTests.cs:70-76` (assert the default). `OutboxWriterPerformanceContractTests.cs:36` and its "v1"/"array" rows (they would now be one-trip). Add an in-test TCP-proxy test for the failed-cancel window (open-changes #32; results-review row 44) before shipping.
- **Docs:** options.md:21-25, competition-rows-2026-11-04.md:16, comparison-2026-11-11.md:26, benchmarks/Outbox.Comparisons/README.md:238, ComparisonHarness.cs:133 (the row naming), release-notes.md (add an entry), samples/README.md:89, benchmarks/Outbox.SampleApps/README.md:56-57, guide.md:877-880 (writer description; add the new default), and README.md (add the new subsection).
- **Measurements first:** SA3 (measurement-plan-2026-12-02.md:1046-1056) on a quiet Linux host with server GC, interleaved on and off, at 1 ms delay and at 4-8 KB.