# Handover 2026-11-22: review round 3 (EF nested saves), its review, abandoned perf ideas, goals audit

For a reviewer or the next agent. Read this first; then the plan
`docs/superpowers/plans/2026-11-22-review-round3-ef-nested-saves.md` for the design and the tests.

## 0. State

- Branch `feat/masstransit-wolverine-interop`, worktree `C:\Users\tamas\source\repos\Outbox-wt\review-round3` (created from
  `c0173a3`, outside the main checkout). The main checkout `C:\Users\tamas\source\repos\Outbox` is on
  `ccr-8a016b22-p3stqa` with uncommitted ProtoPromise work and was not touched.
- Commits on top of `c0173a3`, not pushed, no pull request:
  - `6aaa033` "fix: review round 3 of c0173a3, EF nested saves, Kafka alternate array, harness fixes": the plan's tasks A1
    to A3, B1, H1 to H3, D1.
  - `b94d611` "fix: review of 6aaa033, EF context leak and failure signal, harness validity, handover": fixes from the
    five-lens review of `6aaa033` (section 3) and this document.
  - `96fb934` (the owner's): the independent review `docs/reviews/2026-11-23-review-of-round3.md`.
  - `0184753` "docs: full suite result at b94d611, flaky Split allocation test" (sections 2 and 7).
  - `5d140b0` "fix: review of b94d611, stall arm overload rule, micro.py verdicts, interceptor tests, docs": the fixes
    from that review (section 8).
  - A docs commit with the diagnosis of the inbox allocation test (section 8, last part).
- Everything above is pushed (origin at `84d09bc` or later, 2026-11-23); no pull request.
- Owner decision R-1 (fix forward) was taken by the owner's "implement all tasks". R-2, R-3, R-4 and the rest wait
  (section 6).

## 1. What changed in `6aaa033`

### EF interceptor (`Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs`)

- **Evidence rule.** An attempt ends as saved only when EF wrote its rows: the first outbox entity's entry is `Unchanged`.
  With `acceptAllChangesOnSuccess: false` (rows stay `Added` after a real write) the saved count of EF's
  `DbContext.SavedChanges` event decides instead.
- **Callbacks.** Success and failure come from EF's `DbContext.SavedChanges` and `DbContext.SaveChangesFailed` events;
  cancellation from the interceptor's `SaveChangesCanceled`. The interceptor's `SaveChangesFailed` overrides are gone
  (EF calls them and raises the event for one failure). The interceptor's own `SavedChanges` stays as the early exit
  when the evidence is there: interceptors registered after it, which may save again from their `SavedChanges`, then find
  the attempt closed.
- **Suppressed saves.** A `SuppressWithResult` seen in `SavingChanges` while an attempt is open is counted
  (`SuppressedSaves`); its terminal callback is swallowed (it may end the attempt as saved on evidence, never as failed).
- **`Enclosed`.** An attempt built right after ending an unwritten attempt as failed keeps its rows tracked when its own
  save fails: the save that owned the old attempt may still write (a nested save inside that save's `SavingChanges`).
- Verified against EF Core `DbContext.SaveChangesAsync` at tag v10.0.0; the independent review checked the same order in
  10.0.8, the version the repository pins, for sync and async saves (with one exception, EF-2 in section 8): `SavingChanges` and
  `DetectChanges` run before the `try`; inside it the write, the interceptors' `SavedChanges`, then the event; the
  concurrency catch raises only the event; the general catch calls the interceptors' `SaveChangesCanceled` for a
  cancellation, else their `SaveChangesFailed` then the event.

Findings closed, each with a test that failed first (`OutboxInterceptorLifecycleTests`):

| Finding | Test |
|---|---|
| Suppressed nested save detached the outer save's rows (product committed without its outbox row) | `SuppressedNestedSave_DoesNotDetachTheOuterSavesOutboxRows`, sync twin, `SuppressedNestedSave_FromSavedChangesOfAnEarlierInterceptor_LeavesTheOuterSaveSaved` |
| Swallowed nested failure had its messages marked saved by the outer save | `SwallowedNestedFailure_KeepsItsMessagesForTheRetry` |
| A suppressor returning a positive count consumed the messages | `SaveAnsweredWithAPositiveCount_KeepsAmbientAndBoundMessages` |
| An interceptor throwing from `SavedChanges` after the write: retry wrote the ids again (23505 at `c0173a3`) | `EarlierInterceptorThrowsInSavedChanges_TheRetryDoesNotWriteTheMessageAgain` |
| Real nested failure inside the outer `SavingChanges`, swallowed: business rows without outbox rows | `NestedSaveFailsInSavingChangesAndIsSwallowed_TheOuterSaveStillWritesItsOutboxRows` |

### Kafka (`KafkaDelivery.cs`, `KafkaMessageScratch.GetOrAllocatePayload`)

With `ReuseAlternatePayloadArray` on, an outgoing array too large to keep as the alternate (over 16 KiB) leaves the
alternate as it is. Test `KafkaMessageScratchTests.A_small_alternate_survives_a_large_array_when_on` (512 B, 32 KiB,
1 KiB, 512 B).

### Harnesses (built by three background agents, then reviewed)

- Stall arm (`benchmarks/Outbox.Gates/StallArm.cs`): wake timed at the commit's notifier signal (`SignalClock` wrapper);
  idle wait between reps; `--stall first` stalls the batch holding the backlog's lowest id; `--stall every` without
  `--rate` only measures capacity, so one `--rate` serves both builds.
- E5 (`benchmarks/Experiments/e5-autovacuum`): an arm enters the read-p99 comparison only when every run kept the rate
  (achieved within 5%, final backlog at most 2 s of production); `--claim after-last` prints the rows each claim returned.
- `micro.py`: status `informational` for N26 (never "apply"); oversubscribed N25 cells reported, not judged. E10: unused
  `Cbs` parameter removed.

### Docs

Release notes, README interceptor paragraph (limits), `options.md` Kafka paragraph, round-2 handover corrections
(pushed state, the "nit" that was event loss, E10 wording: Pooled led Lanes in all five paired localhost runs at cb4,
40,310 against 38,157 msg/s median), earlier plan corrections (D1, D2, E3, K1), `CLAUDE.md` pointer.

## 2. Verification

| What | Result |
|---|---|
| `OutboxInterceptorLifecycleTests`, SingleTable and Split | 39/39 each (after the follow-up) |
| Full suite at `6aaa033`, SingleTable and Split | 1,379/1,379 each (14 min 50 s, 15 min 18 s) |
| Full suite at `b94d611`, SingleTable and Split | SingleTable 1,380/1,380 (15 min 16 s); Split 1,379/1,380 (15 min 28 s), one allocation test failed, see section 7 |
| `--filter Kafka` | 121/121 |
| `micro.py` tests (`python -I benchmarks/Outbox.Micro/test_micro.py`) | 22/22; the two changed tests fail on the old `micro.py` |
| Builds: solution, Gates, e5, e10, Comparisons, Tuning | 0 errors |
| Stall arm smokes (container `outbox-stall-smoke2`, stopped) | refusal of overloaded settings works; `--stall first` reps valid (wake to other batch about 308 ms at a 300 ms stall) |

TDD note: every library test in the table failed before its fix and passed after it, except
`SuppressedNestedSave_FromSavedChangesOfAnEarlierInterceptor_LeavesTheOuterSaveSaved` (failed with 23505 before A1). One
trap met: restoring a file with `Copy-Item` kept an old timestamp, so MSBuild reused a stale assembly; touch a file
after restoring it.

## 3. Review of `6aaa033` (five lenses) and what was done

Lenses: a whole-branch reviewer (code-reviewer), ponytail (over-engineering), .NET performance and memory
(analyzing-dotnet-performance, Kokosa, Maoni), async internals (Toub), distributed systems (Vitillo), benchmarking
(Akinshin). Severity is the reviewer's, re-graded by effect.

### Fixed in the follow-up commit (each test failed first)

| Finding | Fix | Test |
|---|---|---|
| Memory, medium: a stuck attempt's `EntityEntry` rooted the discarded `DbContext` and its tracked graph through a claimed ambient node in a long-lived flow | the evidence entry moved to the per-context state (`ContextPendingMessages.AttemptEntry`), which dies with the context; cleared in `FinishSave` and `ResetForLease`. It frees the `DbContext` only: a stuck attempt still roots the interceptor instance through its `OnSaved` and `OnFailed` delegates, and the serialized payloads as before (independent review, low; matters only with one interceptor instance per context) | `StuckAttempt_OnADiscardedContext_DoesNotKeepTheContextAlive` (Release only) |
| A failed or canceled save whose rows were written sent no notifier signal | failure handler is an instance handler kept on the attempt (`OnFailed`); failure and cancellation call `SignalOrDefer` | assertion added to `EarlierInterceptorThrowsInSavedChanges_...` (expected 1, was 0) |
| e5 `Program.cs` saved with broken encoding (sparkline and "first⅓" headers garbled in summary.md) | the three lines restored | diff against base |
| Benchmarking, high: documented `--stall every --rate 5000` kept 10 of 4 lanes stalled | refuses settings above half the lanes; overloaded run is invalid; README command uses `--every 10000` | smoke: refusal printed, exit 2 |
| Benchmarking/async: `--stall first` delayed before the idle check; no warm-up; a poll wake could precede the signal; `Waiting` set before a wait that completes at once | idle check then `--idle-ms`; one warm-up rep not counted (a failed one is reported, not fatal); rep invalid when the poll woke the worker while armed; `Waiting` set only on the suspending path (pooled builder) | smoke |
| Benchmarking, high: N25 gave "apply" from the one-thread case only | a contended item with no judged case above one thread is `not measured`; the single-thread row says "uncontended cost only"; judged threads at most cores minus one, physical cores where recorded, smallest over the files; N25 gains `Threads=2` | `test_n25_...`, `test_the_processor_count_...` |
| Benchmarking: E5 default 4 processes, below five runs per arm | default 6 | build |
| Distributed: README missed limits | README lists: failed retry and suppressed-count cases keep ambient claims; the nested serialization failure (R-4); ambient adds from `async` interceptors are dropped | docs |
| Distributed: notifier doc said `TransactionScope` gives no signal | it signals early, before the scope commits | XML doc |

### Not fixed (rulings; owner may overturn)

- **R-4, important, pre-existing at `c0173a3`:** a nested save inside the outer save's `SavingChanges` whose own messages
  fail `EnsureTimeOrdered` or serialization, swallowed, leaves the outer save without its outbox rows (the heal detached
  them before the build threw). Fix sketch: check and serialize the candidates before the heal. Documented in README and
  the release notes.
- **`acceptAllChangesOnSuccess: false` + `SavedChanges` throw after the write:** the attempt ends as failed and releases
  ambient ids that were written; another context in the flow then hits 23505. Documented.
- **Async, low:** the shared cached `SavedChanges` handler lets an outer save's event end a nested attempt left open by a
  swallowed throw before `try`, judged written only under `acceptAllChangesOnSuccess: false` with a large enough count.
  Not documented in README; a per-attempt handler (one allocation per save) would close it.
- **Pooled contexts: safe.** `ResetForLease` drops the attempt without unsubscribing. The independent review confirmed
  from EF Core 10.0.8 that `DbContext.SetLeaseInternal` reassigns `SavingChanges`, `SavedChanges` and `SaveChangesFailed`
  from the configuration snapshot on every lease, so the handlers a dropped attempt left are gone.
- **Ponytail:** about 30 lines of possible trims (stall arm `WaitIdle` duplicating `WaitFor`, `micro.py` small
  simplifications, e5 repeated literals). Its top cut, deleting the interceptor's `SavedChanges` override, is rejected.
  Corrected reason (independent review): the heal path in `AddPendingMessages` already covers an interceptor registered
  after the outbox one that saves again from its `SavedChanges`; the override changes an outcome only when a later
  `SavedChanges` detaches the outbox entities before EF's event. Not tested with the override removed.

### Deferred minors

- Evidence lost after `ChangeTracker.Clear()` on an open written attempt (the retry writes the ids again).
- `FinishIfWritten` then `FinishSave`: two table lookups and two lock entries per save (estimate 10 to 30 ns); a
  `FinishSaveLocked` split removes one.
- A second event subscription per save: allocates about 104 B per save only when the application has its own
  `SavedChanges` handler. Nothing measures the bytes per `SaveChanges` with the interceptor; proposed: a Release-only
  allocation test and an "Interceptor" arm in `EfInsertOutboxMessagesBenchmark`.
- `Pending.Value` write in `FinishSave` matters only for sync saves; on async saves it allocates an ExecutionContext
  that is discarded. A comment would do.
- Kafka: two lengths alternating in the 85 KB to 1 MiB range allocate a large-object-heap array at each switch
  (existing); add a `LargeAlternating` stream to N24.
- Harnesses: E5 checks the rate only at the end (a run that fell behind and caught up passes); its read p99 is a
  closed-loop service time that mixes vacuum and non-vacuum windows and includes the first 10 s; the EXPLAIN probe takes
  real `SKIP LOCKED` locks and its `Actual Rows` is capped at 100; message age has a 1 ms floor; the stall arm has no
  written decision rule (propose: per-run healthy p99, at least 5 interleaved runs, ranges apart; first mode: other batch
  within stall/2 in every rep).
- Handover round 2, section 2.4 still describes the old `--stall every`.

### Found while smoke-testing, not investigated

Not reproduced by the independent review: the same command ran three times on a fresh PostgreSQL 17 container and
confirmed 1,000 msg/s (p99 about 290 ms); the notifier wiring is correct. Probable cause: host load from the suite that
ran in the background. The original note:

`--stall every --rate 1000 --every 2000 --stall-ms 300 --warmup 1 --duration 4` reports confirmed 0 msg/s, fresh reads
0 per second and ages of about 5 s (the poll interval), with both the old (`6aaa033`) and the new stall arm. So in that
smoke the worker did not wake on producer signals or was held for the whole window. The H1 agent reported a passing
run at `--warmup 2 --duration 5 --stall-ms 500 --every 500`. This needs a look before M8: it is either a harness
problem (the producer's notifier is not the wrapped one in every mode, start-up) or the end-of-drain barrier E2 is meant
to measure.

## 4. Perf ideas abandoned at some point

Answer: yes, about 20 ideas were dropped without a measurement behind the decision. Ids are the documents' own.

**Worth reopening first:**

| Id | Idea | Where | Value |
|---|---|---|---|
| EF-2 | EF unit of work writes through UNNEST on the context's transaction instead of EF's ~15 KB per row | overtake plan 2026-11-14 (O-6 "defer") | high for EF users |
| O-1 / O-5 | `DeleteInline` as the default completion; 64 KiB read buffer | `handover-2026-11-14.md:32-35`; waits on a quiet-host 10-round lane run that is not in M1 to M8 | high (a default) |
| E6 | Open-loop rerun with `log_checkpoints` and `pg_stat_wal` to explain the 0.25 to 2 s tail | `experiments-2026-11-08.md:129-146` | medium to high |
| Lead 6 | Zstd dictionary frame above 16 KiB may copy the dictionary tables per compress | `micro-optimization-audit.md:397-408` | medium |
| Lead 1 | RabbitMQ batch: settle parked waiters inline | same list | medium |

**Others (low to medium):** audit leads 2, 3, 4, 7, 8 (`SaveAsync`'s `Task<int>`, the Default read arm handicap,
`ReadExactlyAsync` per column, one pooled scratch per batch, the drain lock twice per batch); overtake items 11, 12, 15
(cancelable notifier wait, read-batch iterator, payload buffer per unit); overtake section 3 (ReadAsync box, in-flight
boxes above 2 lanes, `NpgsqlCommandPool` retention, one exception per failed RabbitMQ message, MassTransit
`MessageIdPipe` pool); M24 and M10 at 10 rounds; the under-5% items on a dedicated host; E2/E3 extensions;
`remaining-ideas.md` sections 1, 2, 4, 5 (production-shaped baseline, joint sweep, generated resolvers, allocation
stacks); next-ideas 5 and 6; the pooled EF `SaveAttempt` (reverted for complexity); the Wolverine closure per send
(unmeasured cost); the AMQP 1.0 encode buffer growth.

**Gated (named run or owner decision):** E2 and E3 (M8, Q1, Q5), F0 to F2 (M3), G `linger.ms` (M6), H Split COPY (M7),
N25 port and I01 to I06 (M1, needs a push and a PR), about 30 applied micro items shipped "not measured in the library"
(M1, M2: high value), M4 profile of the 3.3 ms publish and 2.1 ms save gaps (high value), M5 Server GC, E16
`ZeroCopyBody`, P01 to P06 ProtoPromise (quiet host; verdict stays `Task`/`ValueTask`), K1 Lanes (Q14).

**Rejected by measurement:** about 35 (micro M12, M16, M13, M03, M02 `DirectRead`, M19, M22, M21 `Vector128`, N23
`WhenAny`, lower N24 `MaxKeptPayload`; probes such as save by `ctid`, TOAST-forced content, NOTIFY in the producer
transaction, LZ4 default, CommandPool, Lanes; 11 refuted by reasoning in `ideas-review-2026-11-22.md`).

Side finding: `micro.py` still marks N02 to N21 `new` and M11, M14, M15, M17, M23 `follow-up` although `06eb566`
applied them.

## 5. Audit of earlier session goals

Every handover and plan from 2026-11-09 to this round was checked against the code at `6aaa033`. The plans' own tasks
are done or gated; the gaps below are not gated by a measurement or decision.

**Not accomplished and not gated:**
1. Interop Task 8 minors: `OutboxWireFormats.Merge` accepts a third registration after a merge (`OutboxWireFormats.cs:180`);
   `Describe` prints AMQP headers only; builder classes still public "before the first release".
2. Micro-results bookkeeping: M12 and M16 not in `remaining-ideas.md`; M01, M02, M04, M05, M08 not recorded as
   measured; stale `micro.py` statuses; no byte floor (M16) or "cases disagree" verdict (N01) in `recommend`; `micro.yml`
   still `runs-on: small` (the `medium` trial was not done).
3. Known doc errors: `release-notes.md` claims `[module: SkipLocalsInit]` (no project has it); the Gates README names
   `BENCHMARK_HARNESS_CPUS` while the scripts read `GATES_HARNESS_CPUS`.
4. ProtoPromise work (`31a73ea` to `3d091e8` plus uncommitted `ControlAgain` and `MICRO_COUNTERS` changes) lives only on
   `ccr-8a016b22-p3stqa`, not merged into the feature branch.
5. Sample harness (2026-11-13): the config arms (`CommitWithInsert`, pooled factories) and the `smoke.sh` R1 and R3
   checks were never added.
6. RabbitMQ.Client is still `7.3.0-beta.0` (11-15 asked to decide before a release).

**Owner-gated, still open:** Q1, Q2, Q5, Q8 to Q14 of the round-2 handover; M1 to M8; R-2, R-3, R-4; `PublishBatchTimeout`
default; ADR-1; Dekaf shipping; `Found` in the RabbitMQ publisher; the `sentTime` clamp.

**Contradictions found:** the memory file says `3ace9ba` is not pushed (origin has `c0173a3`); the task-6 handover says
four commits are not on the remote (they are); the backlog plan's C-1 line still says "drop" (owner chose "keep,
optional"); the E10 `summary.md` the docs cite is git-ignored and exists only in the main checkout; README line 205
("does not signal from `SavedChanges`") reads against line 81 (Q12); the two branches' `CLAUDE.md` files list different
handovers.

## 6. Owner decisions waiting

| Id | Question | Recommendation |
|---|---|---|
| R-2 | Keep `Enclosed` (a failed retry after an early throw keeps its ambient claims until the next save) | keep: it closes an atomicity gap; the cost is a delay, and loss only if the context is then discarded |
| R-3 | Release ambient claims of a disposed context or ended lease | later, its own change |
| R-4 | Fix the nested serialization-failure path by checking candidates before the heal | done 2026-11-25 (`EnsureWritable` before the heal; tests `NestedSaveWithAnInvalidMessage_*`) |
| Push / PR | push `feat/masstransit-wolverine-interop` and open a PR (also needed for M1, the CI micro run) | owner |
| Every-mode smoke | investigate section 3's every-mode result before M8 | done: not reproduced (section 3) |

## 7. Not run, not checked

- Full suite on 2026-11-25 with the round-3 open items (R-4, the inbox and layout allocation warm-ups, the harness
  warm-up) and the AMQP 1.0 owned-connection work, uncommitted on top of `df3522e` (`dotnet test -c Release`, both
  layouts): SingleTable 1,409/1,409 (15 min 33 s), Split 1,409/1,409 (15 min 19 s). The layout allocation test now
  allows 5% and passed 10 of 10 runs alone; the flaky result below is not seen again.

- Full suite at `b94d611` (`dotnet test -c Release --no-build`, both layouts): SingleTable passed 1,380/1,380. Split
  passed 1,379/1,380; `OutboxLayoutCrossTests.SteadyStateReadAndSave_AllocatesTheSameInBothLayouts`
  (`OutboxLayoutTests.cs:505`) failed with "Per batch, Split minus SingleTable: median 66 B of about 1746 B; pairs -134,
  31, 45, 63, 66, 72, 83, 88." The test's limit is 3% of the batch (about 52 B).
  - Judged flaky, not a regression: `git diff c0173a3` over `Princz.Outbox.Persistence.Npgsql`, `Princz.Outbox` and
    `OutboxLayoutTests.cs` is empty; the test passed on both layouts in the `6aaa033` suite; run alone on Split three
    times after the suite, it passed each time.
  - Likely cause, not proven: the test reads the process-wide allocation counter (its own comment says so), so work left
    running by earlier tests in a 15-minute run can move the median past 3%.
  - Not changed (outside this round's scope). Options for the owner: run the test in its own process, use a per-thread
    counter (misses Npgsql's continuations on pool threads), or widen the limit.
  - The full suite was not rerun after this finding.
- No benchmark or experiment beyond sub-minute smokes; no BenchmarkDotNet job for N25's new `Threads=2` case.
- E5 "not comparable" output never produced; E5 not run after the default changed to 6.
- `LogicalCoreCount` and `PhysicalCoreCount` presence in the CI runner's JSON not checked.
- EF pool reset clearing context events: confirmed by the independent review (section 3).
- The ponytail trims and deferred minors above were not applied.

## 8. Fixes from the independent review of `b94d611`

The review is `docs/reviews/2026-11-23-review-of-round3.md`; its section 3 is the list. Status per id:

| Id | Change | Verified |
|---|---|---|
| H-1 | stall arm `--stall every`: overloaded when a message scheduled in the window is confirmed after the window's end + one stall + `--slack-ms` (default 1000); the count of confirmations in the window is printed only | Gates build 0 errors. Smokes (not measurements; 15 s window, fresh `outbox-stall-smoke3`, removed): `--rate 1000 --every 2000` twice, confirmed in the window 800 and 929 msg/s (the old 95% rule would have rejected both), 0 late, valid, exit 0; `--rate 5000 --every 10000` (the README's), 3,354 msg/s confirmed, healthy p50 3.2 s, 5,004 late, OVERLOADED, exit 2: this host does not keep up at that rate. Not measured |
| M-1 | `micro.py`: only faster, level or slower cases above one thread count as judged | `test_a_contended_case_not_measured_is_not_a_judged_one`, failed first |
| M-2 | a contended item's state comes from its judged cases above one thread; its one-thread row always reads "uncontended cost only" | `test_a_contended_item_is_judged_by_its_contended_cases`, failed first |
| M-3 | exit code from the summary (`unmeasured`); a contended item with no contended case judged shows `oversubscribed: not judged`, not `not measured` | `test_the_exit_code_follows_the_summary`, failed first |
| M-4 | wording: "cores minus one" in the code comment, the docstring, the row text and the legend | assertion in `test_n25_...`, failed first |
| M-5 | release note: N25 needs three or more physical cores, so it is not judged on the `small` runner | docs |
| T-1 | `SaveWithoutAcceptingChanges_InATransaction_ThenAcceptAll_WritesEachMessageOnce` and its sync twin | pass on the unchanged code; with the `acceptAllChangesOnSuccess: false` branch disabled both fail with 23505 |
| T-2 | `NestedSaveFailsInSavingChangesAndIsSwallowed_...` is a theory with an ambient case | passes on the unchanged code; with the ambient re-claim after the heal disabled the ambient case fails (`["outer"]` for `["ambient", "outer"]`) and the bound-only case still passes |
| T-3 | the leak test's helper asserts one tracked `OutboxMessageEntity` after the throw | passes; with the throwing interceptor registered before the outbox one it fails (`Assert.Single`: empty) |
| D-1 to D-4 | release notes (old N25 rule and thread list), README `TransactionScope` line, the terminal-callback comment (EF-2), this handover (sections 0, 1, 3, 6, 7) | docs |

`python -I benchmarks/Outbox.Micro/test_micro.py`: 25 of 25.

Ruling (M-3): the review asks that the exit code and the summary agree. Exit 2 for every run where N25 has no contended
case judged would fail every CI run on the 1-core `small` runner, so the summary shows such an item as
`oversubscribed: not judged` (exit 0), and `not measured` stays for missing rounds (exit 2). Cost if wrong: a CI run on
a small runner passes without N25 being judged; the summary says so.

`OutboxInterceptorLifecycleTests` on SingleTable: 42 of 42. Each break was restored and the file compared with its copy.

Full suite with these changes (`dotnet test -c Release --no-build`, 2026-11-23):

- SingleTable: 1,382 of 1,383 (16 min 3 s). Failed: `InboxProcessingTests.NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound`, "A warm delivery allocated 2064 B" (limit 1,800 B).
- Split: 1,383 of 1,383 (15 min 1 s). `OutboxLayoutCrossTests.SteadyStateReadAndSave_AllocatesTheSameInBothLayouts` passed.

The inbox failure is new and not from this change. It is steady: the class rerun three times gave 1,880 B each time, and
`96fb934`, built in a temporary worktree, gives 2,064 B twice. It passed in the `b94d611` suite. The inbox and Npgsql
code did not change since, and the PostgreSQL image is the same (`postgres:17.11-alpine`, `266d3c257594`). What changed
is the host: Docker Desktop was restarted after the socket failure below, and its port publishing misbehaved once. The
test reads the process-wide `GC.GetTotalAllocatedBytes`, so more reads that complete asynchronously (smaller network
reads through a different port forwarder) would raise it. Not proven; not investigated further. Rerun the suite after a
reboot before judging the bound.

Docker Desktop did not start on 2026-11-23 between 20:13 and 20:22 (every AF_UNIX socket it created was unreadable,
error 1920); the stale sockets of 2026-11-21 were moved to `%LOCALAPPDATA%\Docker\run.stale-20261123` and
`%LOCALAPPDATA%\docker-secrets-engine.stale-20261123`, which can be deleted. After the owner restarted it, a container
published on host port 55440 got no binding; a random host port worked.

### The inbox allocation test, diagnosed (2026-11-23)

`InboxProcessingTests.NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound` still fails. Rerun of the class alone
(`--filter "FullyQualifiedName~InboxProcessingTests"`, SingleTable, no reboot before it), three times: 1,880 B each time,
25 of 26 passed. Nothing in the library or the bound was changed.

Cause: the test measures Npgsql code that the JIT has not yet optimized. Npgsql 10.0.3 calls `Enum.HasFlag` on
`ConnectionState` and `CommandBehavior` in the delivery's path. Optimized (tier-1) code turns `HasFlag` into a bit test;
unoptimized code boxes the enum and its argument, 2 × 24 B per call. 25 deliveries are too few for those methods to be
promoted, so every one of the test's deliveries pays for the boxes.

Evidence (probe, not committed: a console in the session scratchpad that takes the `Outbox.Tuning` assembly name for the
internals grant, against a disposable `outbox-alloc-probe` container, `postgres:17.11-alpine`, random host port; the
same steps as `NpgsqlInboxRepository`, with a counter per step):

1. The bytes are the delivery's own. For deliveries that end on the thread they started on,
   `GC.GetAllocatedBytesForCurrentThread` equals `GC.GetTotalAllocatedBytes` (median 1,504 B both); the open and dispose
   steps, which complete synchronously, read the same on both counters.
2. Per step, base case: open 184 B, begin 48 B, insert 576 B, commit 280 B, dispose 0 B. There are two additions:
   - **+576 B in one set: open +240 B, insert +240 B, dispose +96 B.** That is 5, 5 and 2 `HasFlag` calls at 48 B
     each. The sampled-allocation trace (EventPipe, `Microsoft-Windows-DotNETRuntime:0x1280001:5`, 20,000 deliveries,
     parsed with TraceEvent) names the objects: boxed `System.Data.ConnectionState` (24 B) allocated in
     `NpgsqlConnection.set_FullState` (two `HasFlag` calls, from `OpenAsync` and `CloseAsync`) and in
     `NpgsqlConnection.CheckClosed`, and in `NpgsqlCommand.CheckAndGetConnection`; and boxed `System.Data.CommandBehavior`
     (24 B) in `NpgsqlCommand.ExecuteReader` (`CloseConnection`, `SchemaOnly`), `NpgsqlDataReader.Init` (`SchemaOnly`,
     `SequentialAccess`) and `NpgsqlDataReader.Cleanup`. The call sites match Npgsql's source at the `v10.0.3` tag.
   - **+184 B in the insert, in 30 to 45% of deliveries:** `PoolingAsyncValueTaskMethodBuilder` box
     `StateMachineBox<IBackendMessage, NpgsqlConnector.ReadMessageLong>` (184 B), allocated under
     `NpgsqlDataReader.NextResult` when the builder's per-thread and per-core cache misses. It depends on the thread
     the network read resumes on. The insert's read and the commit's read complete asynchronously in every delivery.
3. The +576 B set is a warm-up effect, not a random one. In 2,000 deliveries after 10 warm-up ones, the first 423 (and
   453 in a second run, about 1.5 s) all have it, and none after that. In a run of 25 deliveries, the test's size, all
   25 have it. With `DOTNET_TieredCompilation=0` it is gone (1,999 of 2,000 open at 184 B). `DOTNET_TieredPGO=0`,
   `DOTNET_ReadyToRun=0` and `DOTNET_JitObjectStackAllocation=0` do not remove it; they only change how long it lasts.
4. The test itself, the same class filter, `--no-build`: it passes 26 of 26 with `DOTNET_TieredCompilation=0`, and also
   with `DOTNET_TC_CallCountingDelayMs=0` (promotion is not held back while other methods are still being compiled). It
   fails with the defaults (three times, above).
5. So the test's four results are base + 576 (1,880 B) and base + 576 + 184 (2,064 B), against a bound of 1,800 B.
   Optimized deliveries cost 1,320 or 1,504 B in the probe, close to the 1,580 B in the bound's comment.

Why it passed at `b94d611` and fails now is not shown. The likely reason: tier-1 promotion waits until no new methods
have been compiled for 100 ms (`TC_CallCountingDelayMs`). Whether Npgsql's methods are already optimized when the test
starts then depends on the earlier tests in the same process and on the host's timing. The Docker Desktop restart
changes that timing. The host as it was before is gone, so this cannot be compared.

Options for the owner (nothing changed):

- **Warm up enough that the code is optimized, then measure.** Run deliveries until the per-delivery bytes stop falling,
  or for a fixed time well past promotion (about 2 s here), and keep the bound. This measures what production pays, but
  the test becomes slower and still depends on timing.
- **Run the test's process without tiering** (`DOTNET_TieredCompilation=0`, or `TC_CallCountingDelayMs=0`), for example
  as a test run of its own in CI. Deterministic, and it keeps the bound. It changes the JIT for every test in that
  process, so it belongs in a separate run, not in the main suite's environment.
- **Raise the bound to about 2,200 B, with the reason** (unoptimized Npgsql `HasFlag` boxing, 576 B). It keeps the test
  short. It measures warm-up cost, not steady state, and lets a 576 B steady-state regression pass unseen.
- **Assert on the lowest of the 15** (or the 20th percentile) with a bound near 1,400 B. This does not help here: all 25
  deliveries have the boxes, so the lowest is 1,880 B.
- Upstream: Npgsql could replace `HasFlag` with bit tests (`(state & ConnectionState.Open) != 0`). This costs nothing in
  tier-1 code and removes the boxes in unoptimized code. It is outside this repository.
