# Handover 2026-11-22: review fixes, owner decisions round 2, open questions

This file records one long session that worked through `docs/superpowers/plans/2026-11-22-review-fixes-and-perf-backlog.md`
(the plan written from the external review of `977238d`). It lists every change, every result, the decisions the owner made,
what did not work, the assumptions, the open questions (written so they can be asked as they stand) and the next steps.

Branch `feat/masstransit-wolverine-interop`, base commit `8e043cd`.

## 0. Latest state (end of session, 2026-11-22 evening): read this first

- **Committed:** everything in one commit, `3ace9ba` ("fix: review fixes of 977238d, Kafka reuse option, E10 latency
  sweep, new benchmarks"), 35 files, owner decision Q3 = B. No AI attribution. **Pushed:** `git ls-remote origin feat/masstransit-wolverine-interop`
  on 2026-11-22 (review round 3) found origin at `c0173a3`, this handover's commit. No pull request.
  `auto-vasarlas/` (untracked, unrelated) left out on purpose.
- **No background job is running.** `bctab5kv3` finished at 16:32:59 with exit 0; container `outbox-e10-pg` removed.
- **E10 latency sweep: done.** 5 runs per arm and delay, delays 0, 0.5, 1, 2 and 5 ms one way (SELECT 1 p50 0.29, 1.35,
  2.44, 4.45, 10.46 ms), `ConcurrentBatches` 1 and 4, 2 h 9 min, Windows workstation. Result: **no delay met the rule
  for either cb**. Clause 1a (drain not slower) passed everywhere; 1b (read p50 lower, ranges apart) "insufficient"
  everywhere. Per-run lanes/pooled read p50 ratios 0.96 to 1.17 at 0 ms, 0.97 to 1.02 from 0.5 ms on. The data supports
  "none of the five sampled round trips met the E10 rule" and Pooled as the default; it does not show equal throughput:
  at localhost with cb4 Pooled's median was 40,310 msg/s against 38,157 for Lanes, ahead in all five paired runs (cb1:
  13.1k at 0 ms down to 3.5k at 5 ms; cb4: 40k down to 13.7k). Two msg/s ratios of 1.60/1.61 are single slow
  Pooled reps, not a Lanes gain. Nothing lost in P4 (backend kill) or P5 (restart) at any delay; neither interrupted a publish in flight. One claim costs about
  one round trip + 0.4 to 0.5 ms in both modes. Not measured: cb above 4, round trips above 10.5 ms, jitter or loss,
  a real remote server, a pooler.
- **Docs written with the E10 result:** `docs/performance/experiments-2026-11-08.md` (E10, "Latency sweep" with the full
  table and verdict), `docs/performance/options.md` (new section "Dispatch connections: Pooled or Lanes"), README Lanes
  paragraph ("keep Pooled unless your own measurement shows otherwise"), release notes (E10 harness line).
- **N26 (K3 lock benchmark): dry job passed**, 12 cases, 2 s; dry timings are noise. Default job not run.
- **N24:** default-job lead recorded (section 3.6; options.md; release notes).
- **Full suite:** last run 1,371 passed on both layouts. Not re-run after the final edits, which touched only docs.
- **New open question Q14** (section 6): K1 after the sweep, delete `Lanes`? Options (a) delete (breaking),
  (b) keep opt-in with the "no gain" note (current state), (c) measure cb 8/16 and a 20 to 50 ms round trip first.
- **Still open to ask, in the owner's style** (business operation first, simple terms, concrete numbers, reasons and
  evidence per option): Q14, Q1 (end-of-drain fix: E2 or several workers with a shared cap), Q2 (stall settings),
  Q5 (E3), Q8 (K6), Q9 (K5 rest), Q10 (K8), Q11 (assumptions A4 to A8), Q12 (stale README sentence about
  `SavedChanges`), Q13 (gated items, informational). Decided: Q3 = B (done), Q4 = later, Q6 = keep ULID, Q7 = keep the
  DotNext lock, benchmark built.
- **Current actions (2026-11-22, review round 3; the only action list):** the review of `c0173a3` found three EF
  interceptor event-loss paths, one Kafka regression and harness errors. Plan and state:
  `docs/superpowers/plans/2026-11-22-review-round3-ef-nested-saves.md`. Owner decisions R-1 (fix forward, taken),
  R-2 (keep the `Enclosed` rule), R-3 (release ambient claims of a disposed context, later). Sections 7 to 9 are history.
- **Next:** ask those questions; then act on the answers. Push or a pull request only on the owner's word. Long
  measurements (M1 to M8, N26 default job) only when the owner starts them.

---

## 1. State at the time of writing (history; superseded by section 0)

Two background jobs were still running when this file was written. After a context compaction, check them first.

| Job | What | Where to read the result |
|---|---|---|
| `bctab5kv3` | `round2-runs.ps1`: builds (done, all 0 errors), E10 self-test (passed), full suite SingleTable (**done: 1,371 passed, 0 failed, 0 skipped, 15 min**), full suite Split (**done: 1,371 passed, 0 failed, 0 skipped**), N24 BenchmarkDotNet default job, then the E10 latency sweep (about 2.5 to 3 h) | `C:\Users\tamas\AppData\Local\Temp\claude\b260a55c8f88bfcb\bd144e20-7fa8-46ee-a01a-a2a8d6fe7883\scratchpad\round2\` (`progress.txt`, `tests-single.txt`, `tests-split.txt`, `n24.txt`, `n24\`, `e10.txt`); E10 results also in `benchmarks/Experiments/e10-pooled-vs-lanes/results/summary.md` and `results/delay-<d>ms/` |
| `wunhb03oc` (**done**; synthesis saved as `docs/performance/research-2026-11-22-background-concurrency.md`) | Research workflow: how to register N background services on .NET 10, how other outbox relays (MassTransit, Wolverine, CAP, Brighter, NServiceBus, Rebus) and job libraries (Hangfire, Quartz) run concurrent work and use DB connections; each topic fact-checked, then a synthesis | the workflow's task output; journal under `C:\Users\tamas\.claude\projects\C--Users-tamas-source-repos-Outbox\bd144e20-7fa8-46ee-a01a-a2a8d6fe7883\subagents\workflows\wf_c00001ab-642\journal.jsonl` |

The script that runs the benchmarks: `...\scratchpad\round2-runs.ps1`. It starts a container `outbox-e10-pg`
(postgres:17.11-alpine with `benchmarks/postgresql.conf`) for the sweep and removes it at the end.

Housekeeping still to do:
- `p.html`, a Microsoft Learn page a research agent saved into the repository root, was deleted after the research ended.
- The image `outbox-e10-netem` (alpine plus `tc`) stays on the machine; the E10 harness builds it when missing.
- `auto-vasarlas/` is untracked and unrelated to this work; it was there before the session.

---

## 2. Round 1: the ready tasks of the plan

The plan's ready tasks ran as eight workstreams. Each ran in its own worktree, and an independent reviewer checked each
patch. The patches were then applied to the main checkout, the review findings were fixed, the shared documents were
updated (Task Z1), and the whole diff had a final three-lens review with an adversarial check of each finding.

### 2.1 Workstream A: EF interceptor (`OutboxSaveChangesInterceptor`)

**A1, keep the claim until EF reports a real failure.**
- The save attempt now ends on EF's `DbContext.SaveChangesFailed` event, subscribed when the attempt is created and
  unsubscribed in `FinishSave`. EF raises that event for every save that fails inside its update `try`, the concurrency path
  included, after every interceptor has had its say.
- Deleted: both `ThrowingConcurrencyException` overrides, `FaultSave`, `SaveAttempt.Faulted`, the lazy detach and the
  re-claim, and the wrong `ponytail:` comment that claimed a second context would only write a duplicate (the id is the
  primary key, so it waits on the lock or fails with 23505).
- The interceptor's `SaveChangesFailed` and `SaveChangesCanceled` overrides stay as a second net.
- Tests, from the external review's probes: `ConcurrencyFailure_ThenSaveAnsweredByEarlierInterceptor_KeepsAmbientAndBoundMessages`
  (failed before the fix with an empty outbox) and `ConcurrencyFailure_SuppressedAfterAnotherContextSavedInTheFlow_WritesTheMessageOnce`
  (failed before with PostgreSQL 55P03). Plus `SyncConcurrencyFailure_SuppressedByLaterInterceptor_WritesTheMessageOnce`,
  `ConcurrencyFailure_OnPooledContext_NextLeaseWritesItsMessageOnce` (renamed, see 2.10),
  `ConcurrencyFailure_InsideUserTransaction_ThenRetry_WritesTheMessageOnce` and
  `ConcurrencyFailure_DetachesTheOutboxEntitiesAtOnce` (failed before the fix). Three of these pass on the old code too and
  pin existing behaviour.

**A2, a save answered by an interceptor without writing.**
- `FinishSave` takes `int written = int.MaxValue`; both `SavedChanges` overrides pass `EntitiesSavedCount`. When fewer
  entities were saved than the attempt added, the attempt ends as failed and the messages stay pending.
- Limit, marked with `ponytail:`: a suppressor that returns a count at least as large as the outbox rows still looks like a
  save.
- Test: `SaveAnsweredByLaterInterceptor_KeepsAmbientAndBoundMessages` (failed before the fix).

**A3, the attempt left open when EF never calls back** (round 1 wrote and ran the test only; round 2 fixed it, see 3.1).

### 2.2 Workstream B: Wolverine envelope id hand-off

- `WolverineOutboxPublisher.SendRaw` is `internal static` and captures the message id and correlation id in its own closure.
  `MetadataPool`, `SendMetadata` and the `Microsoft.Extensions.ObjectPool` using are deleted. The id is the consumer's
  dedup key; before, the pooled holder went back to the pool when `SendRawMessageAsync` returned, so the id was right only
  because WolverineFx 6.59.1 calls the callback before its first await.
- Cost: one closure and one delegate per send, about 100 B by estimate. Not measured.
- Test: new file `Princz.Outbox.Test/TestCases/WolverineSendMetadataTests.cs`,
  `ACallbackInvokedAfterTheNextSendStarted_StillStampsItsOwnId`, with a fake `IDestinationEndpoint` that stores the callback.
  It failed before the change (the first envelope carried the second id).
- The release note of `8c20985` that said the ids "come from a pooled holder" is marked withdrawn.

### 2.3 Workstream C1: N24 measures the shipped code

- `N24_KafkaPayloadReuse` (`Princz.Outbox.Benchmark/Benchmarks/Micro/AllocationPassBenchmarks.cs`): the candidate arm calls
  the shipped `KafkaMessageScratch`; the control is a hand-written keep-last-only path with the same header work, moved
  into a `[MethodImpl(NoInlining)]` helper so both arms pay a call.
- New length streams, seeded and deterministic: `Burst` (runs of 8 over four lengths, never the previous run's) and `Skewed`
  (90% 1,024 B, 10% over 16 lengths from 600 to 2,100 B).
- `micro.py`: N24 status `new` to `applied`.

### 2.4 Workstream D: measurement harnesses

**D1 and D2, E5 (`benchmarks/Experiments/e5-autovacuum`).**
- The claim probe is a copy of the shipped `FreshRead` (SingleTable, `FOR NO KEY UPDATE SKIP LOCKED`, `LIMIT 100`), sampled
  every window, with shared blocks hit and read recorded separately.
- No verdict below 3 autovacuum runs.
- `--pin-seconds N` holds an xid in a separate session from a third of the run; `--claim after-last` adds a probe bounded by
  the highest processed id (the completed-prefix floor, which differs from workstream F's highest-claimed floor).
- Fixed in passing: the parent crashed on NaN in child JSON; PostgreSQL 17 has no `max(uuid)`, so the floor uses
  `ORDER BY id DESC LIMIT 1`.
- Smoke result (single runs): during a 10 s pin the unbounded probe rose from about 40 to 1,285 hit blocks and fell back
  after it; the bounded probe stayed at 42 to 73.

**D3, a single-lane stall arm (`benchmarks/Outbox.Gates/StallArm.cs`, `Outbox.Gates.dll stall`).**
- Real worker, pipeline and Npgsql store at `ConcurrentBatches` 4 and batch 100, with a stub publisher that confirms at once
  except every N-th message (default 1 in 1,000), which waits `--stall-ms` (default 2,000).
- `--stall every`: open-loop producer at `--load` (default 0.5) of the capacity it measures first, 512 B payloads. Reports
  `outbox.message_age_at_publish` p50, p99 and p99.9 for batches without a stall, fresh reads per second, offered and
  confirmed rates, and `OVERLOADED` when confirmed < 0.95 x offered. Samples are chosen by scheduled time, percentiles only
  when the run drained, exit code 2 when it did not.
- `--stall first`: a 10-batch backlog after an idle period, the first batch's first message stalls; reports the time from
  the wake to the first confirmed message of any other batch (the measurement for E3).
- Ids carry each message's scheduled time, so there is no coordinated omission. The pacer ticks every 1 ms.
- `gates.py` `STEPS` and `CHECKS` were not touched. (The plan said they were empty; at `8e043cd` they hold the O-3 steps.)
- Smoke: capacity about 3,297 msg/s, offered about 1,648, confirmed about 1,445, so the plan's defaults overload the system
  (question Q5).

### 2.5 Workstream E1: pin the end-of-drain wait

- `OutboxDrainAndMetricsTests.ARowCommittedWhileOneLaneHangs_IsNotClaimedUntilTheHangEnds`: `ConcurrentBatches` 2, one
  batch held on a `TaskCompletionSource`, the other lane exits; a row committed and signalled afterwards is not claimed for
  500 ms; it is claimed after the release. It passes today. The assertion that E2 would flip is marked. A mutation check
  showed the test fails if the row were claimed early.
- `options.md` now says that a slow message delays only its own lane while the drain runs, and that rows committed after the
  other lanes went idle wait until the slow batch has published and saved, at most `PublishBatchTimeout` plus the save.

### 2.6 Workstream I1: N25, the AMQP 1.0 send gate

- New `Princz.Outbox.Benchmark/Benchmarks/Micro/Amqp10SendGateBenchmarks.cs`, class `N25_Amqp10SendGate`: control is the
  DotNext 6.12.1 `AsyncReaderWriterLock` read lock as the AMQP 1.0 publisher uses it; candidate `CountThenCheck` mirrors the
  0.9.1 publisher's `TryEnter` and `Leave`. Threads 1, 4 and 8 through a barrier.
- Remarks say: the Threads 4 and 8 rows include barrier and scheduler cost and are an upper bound on contention; on the
  2-vCPU CI runner only Threads 1 shows the gate itself.
- `micro.py`: new line `N25`, status `new`.
- The library port stays out until N25 says "apply" in CI and a profile shows the lock.

### 2.7 Workstream K: complexity cuts

- **K4 done:** `MessageTypeHelper.ClearCache` and the generation stamp are deleted; the per-type static cache is marked by a
  set bit (bit 32) instead, so id 0 still caches. The test class `MessageTypeHelperClearCacheTests` is deleted. Release notes,
  the N08 line and the audit row are updated.
- **K5, RabbitMQ line only:** the unused `CommunityToolkit.Diagnostics` reference is removed from
  `Princz.Outbox.Transport.RabbitMq`. MemoryPack and Zstd are untouched (question Q12).
- **K7 dropped:** it would have reverted M17, which was measured faster (+45.1%, 5 of 5 rounds, 4,504 B to 2,048 B).

### 2.8 Task Z1: shared documents

- `docs/performance/release-notes.md`: the EF fixes, Wolverine fix, removals, harness entries; the `8c20985` Wolverine line
  withdrawn; N08 and `ClearCache` lines updated.
- `docs/performance/options.md`: the drain-wait limit (E1).
- `benchmarks/Outbox.Micro/micro.py`: N24 `applied`, N25 added. Its 19 tests pass (`python -m unittest test_micro`).
- `docs/performance/ideas-review-2026-11-22-second-pass.md`: section 3 corrected (a Worker Service template does not turn on
  Server GC; checked on Microsoft Learn, "Worker services in .NET", template defaults; ASP.NET Core does); section 4 says the
  93% is incremental file growth in that sequence of arms, not retained size.
- `docs/handover-2026-11-22-allocation-review.md`: the wrong `ponytail:` claim is marked and points to A1.
- `docs/performance/micro-optimization-audit.md`: the N08 row.
- `CLAUDE.md`: a "Where to look" line for the plan.

### 2.9 Round 1 results

- Solution and all eight harnesses build with 0 errors.
- Full suite, both layouts: 1,361 passed, 0 failed, 1 skipped (the A3 test, skipped on purpose at that point).
- After the final fixes: the lifecycle class 24 passed and 1 skipped on both layouts.
- N24 and N25 dry jobs, in process: all 18 cases ran. Dry times are single invocations and mean nothing; allocation figures
  are exact.

### 2.10 Final review of the combined diff (three lenses, each finding checked by a skeptic)

Confirmed and fixed:
- The comment that the `SaveChangesFailed` event covers "every failed save" was wrong: a throw before EF's `try` reaches
  nothing. Corrected in code and release notes.
- `ConcurrencyFailure_OnPooledContext_LeavesNoHandlerForTheNextLease` could not fail: EF clears a context's events when it
  returns it to the pool. Renamed to `..._NextLeaseWritesItsMessageOnce` and its comment says what it pins.
- E5's README and validity footer still described the default arm as having no reloptions; corrected.
- `CLAUDE.md` said K5 was done; it now says only the RabbitMQ line is.

Rejected: a missing test for the `MessageTypeHelper` set bit (the code is correct; coverage gap only).

---

## 3. Round 2: the owner's decisions and what they changed

The owner's answers, in order:
1. **A-3: (c)**, heal a leftover attempt and document the interceptor order.
2. **C-1: keep the second Kafka array, make it optional by configuration, and run benchmarks to evaluate.**
3. **K1: do not delete `Lanes` yet. Run E10 at several database latencies to find where Lanes starts to help, so users can
   choose by their latency.**
4. **E5: (c)**, three arms.
5. The stall question was unclear. The owner asked for concrete numbers, the part of the system, the business operation and
   simple terms in every question. This is saved as a feedback memory (`decision-questions-style`).

### 3.1 A-3 heal (`OutboxSaveChangesInterceptor`)

- `AddPendingMessages` no longer throws "An outbox SaveChanges operation is already in progress on this context." A leftover
  attempt is ended by the context's next save, also one with nothing to write:
  - as **saved** when every outbox entity of the attempt is `Unchanged` (EF accepted the save; this is a nested save, see
    below), with the notifier signalled for it;
  - otherwise as **failed**: ambient claims released, outbox entities detached, context-bound messages kept.
- The nested-save case came from the review: an interceptor registered before the outbox one that calls `SaveChanges` again
  from its `SavedChanges` (audit interceptors do) used to end the outer attempt as failed and write its messages twice
  (23505). Tests `NestedSaveFromEarlierInterceptorsSavedChanges_WritesEachMessageOnce` and its sync twin failed with 23505
  before the fix.
- Other new tests: `LaterInterceptorThrowsInSavingChanges_ThenRetry_WritesTheMessageOnce` (no longer skipped) and its sync
  twin, `LaterInterceptorThrowsInSavingChanges_OnPooledContext_NextLeaseWritesOnce` (passed before too: `ResetForLease`
  already drops a stale attempt), `DetectChangesThrows_ThenRetryOnSameContext_WritesTheMessageOnce`,
  `StaleAttempt_HealedByAnEmptySave_LetsAnotherContextWriteTheAmbientMessage`. Four of them failed before the fix with the
  "already in progress" error.
- Limits, documented:
  - A context discarded after such a throw, without another save, keeps its ambient messages claimed; no other context
    writes them.
  - With `SaveChanges(acceptAllChangesOnSuccess: false)` a nested save re-inserts every entity the outer save left `Added`,
    outbox rows included, and fails with 23505. That is EF's behaviour for any nested save in that mode.
  - A nested save that throws before EF's `try` and is swallowed by an earlier interceptor can be completed by the outer
    `SavedChanges` as saved; the entities stay `Added`, so the next save writes them once, but the enqueued metric counts
    them early. Accepted by review as a nit. Correction (review of `c0173a3`): this was event loss, not a nit: a context
    discarded after that save lost the nested messages. Fixed by plan `2026-11-22-review-round3-ef-nested-saves.md`.
  - The library no longer detects two saves at once on one context; EF's concurrency detector still reports them unless
    `EnableThreadSafetyChecks(false)`.
- README: register the outbox interceptor after any interceptor that suppresses or throws in `SavingChanges`, and what a
  discarded context loses.
- Results: the 8 classes that use the interceptor, 317 of 317 on both layouts.

### 3.2 Kafka option `KafkaOutboxPublisherOptions.ReuseAlternatePayloadArray`

- Public bool, default `true` (the behaviour of `8c20985`). The scratch is thread-static and shared by every Confluent
  publisher on a thread, so each publisher passes its setting per call (`Fill(..., reuseAlternatePayload)`); the flag is read
  only on the path that runs when the length differs from the last array. `PublishAloneAsync`'s isolated publisher copies it.
- XML doc: keeps one more array of at most 16 KiB per publishing thread; helps when lengths alternate or come in runs;
  nothing for one fixed length, a new length each time, or when both alternating lengths are over 16 KiB.
- Tests: new `Princz.Outbox.Test/TestCases/KafkaMessageScratchTests.cs` (3 tests: lengths A, B, A reuse the first array when
  on, allocate when off, and an "off" publisher does not reuse what an "on" one kept). All 120 Kafka tests pass.
- N24 gained an `AlternateOff` arm. Dry run, allocations per 1,024 messages: Alternating 1,304 KB control / 3.56 KB on /
  1,307 KB off; Burst 166.6 / 111.4 (0.67x) / 167.9 KB; Skewed 251.1 / 193.8 (0.77x) / 251.1 KB; Fixed 3.89 KB in all
  three; Jitter and Rotating equal. Times: section 3.6.
- Docs: release notes, `options.md` (Kafka paragraph), README (Kafka paragraph).

### 3.3 E10 latency sweep (`benchmarks/Experiments/e10-pooled-vs-lanes`)

- `--db-delay-ms <one-way ms>` adds a constant delay with `tc qdisc ... netem` from a sidecar container
  (`netem.Dockerfile`, alpine 3.20 plus iproute2-tc, built with an empty context) on the PostgreSQL container's network
  namespace. netem delays the server's replies, so the one-way value is applied doubled: a round trip grows by 2d.
- Each delay is checked: SELECT 1 p50 before and after applying it; the run aborts when the increase is outside a factor of
  1.5 of 2d, or above 0.5 ms at d = 0. Plain runs without a delay skip the check. A failing `qdisc del` prints a warning.
- The delay is reapplied after phase P5's `docker restart` and removed at the end.
- A delay needs an explicit `--pg-container`, and the shared `outbox-comparisons-pg` is refused.
- `--delays a,b,c` sweeps; results per delay in `results/delay-<d>ms/`, and `summary.md` with, per delay and
  `ConcurrentBatches`, SELECT 1 p50, msg/s and read p50 per arm, per-rep Lanes/Pooled ratios (`-` for timed-out runs), and
  one line per `ConcurrentBatches`: "Lanes helps from d ms one way on", "undecided: insufficient data at d" or "no delay in
  the sweep met the rule". Overlapping read ranges count as "rule not met", not as missing data.
- `--self-test` covers the verdict logic (11 checks).
- The README's container line matches `benchmarks/compose.yml` (postgres:17.11-alpine, `postgresql.conf`, init script,
  2,560 MB, `checkpoint_timeout=30min`).
- Smokes: +2.09 ms measured for 1 ms one way (+2 expected); +10.2 ms for 5 ms (+10 expected); nothing lost in P4 or P5.
- Sweep started in `bctab5kv3`: `--reps 5 --delays 0,0.5,1,2,5`, about 2.5 to 3 h.

### 3.4 E5 three arms

- Arms: `shipped` (the migrations' reloptions untouched), `threshold` (both vacuum triggers, dead tuples and inserts, at
  `--threshold`, scale factors 0), `pgdefault` (RESET every reloption the migrations set, eight of them, so PostgreSQL's
  defaults apply, cost delay 2 ms and `vacuum_truncate` on included; the child stops if one is left).
- Each run records `pg_class.reloptions` and both triggers in effect; `summary.md` lists them per arm.
- The "at least 3 autovacuum runs" rule is per arm. `--processes` defaults to 4 because the forward-and-reversed order
  balances only for an even count; an odd count warns.
- Smoke (about 40 s, `--processes 2`): order shipped, threshold, pgdefault then reversed; per-arm verdicts worked.
- Cycle arithmetic for pgdefault (PostgreSQL 17, 600k seed, 500 msg/s): dead-tuple trigger 120,050 (about 120 s), insert
  trigger 121,000 (about 242 s). A pgdefault verdict needs `--duration 900` at naptime 15 s and `--duration 1000` at 60 s.
- M3 commands (not started, question Q7), each about 3.2 to 3.5 h with 4 processes:
  `dotnet run -c Release --project benchmarks/Experiments/e5-autovacuum -- --naptime 60 --duration 1000`,
  `... --naptime 15 --duration 900`, and the pin run
  `... --naptime 60 --duration 1000 --pin-seconds 30 --claim after-last --processes 2` (about 1.8 h).

### 3.5 Round 2 review, and what it changed

Each round-2 change had an independent review, then a fix pass and a re-review.
- A-3: the nested-save double write (fixed, 3.1).
- Kafka: two doc wording nits (fixed).
- E10: the delay was recorded but never verified; it could land on the shared container; overlap counted as missing data;
  the delay check ran on plain runs; PowerShell note (all fixed).
- E5: `pgdefault` reset only two of eight reloptions; the trigger column showed only the dead-tuple trigger; an odd
  process count was unbalanced; README contradicted itself; the threshold arm was driven by the migrations' insert trigger
  and behaved like `shipped` (fixed by moving both triggers; see assumption A5).

### 3.6 Round 2 results so far

- N24 default job, in process, one run on the workstation (a lead, not a gate), time per 1,024 messages, control / option on / option off: Alternating 43.3 / 12.4 / 41.3 µs (0.29x on); Burst 19.1 / 18.0 / 18.5 µs (0.94x); Skewed 19.1 / 17.9 / 19.1 µs (0.94x); Fixed 12.6 / 12.1 / 11.9 µs; Jitter 36.6 / 38.2 / 36.7 µs (1.04x); Rotating 39.1 / 40.8 / 38.1 µs (1.04x). Allocations: Alternating 1,335,296 B to 0, Burst 0.66x, Skewed 0.77x, the rest 1.00x; option off equals the control everywhere. So the option saves time where lengths repeat and costs about 4% where every length is new (Jitter, Rotating). Raw output: `...\scratchpad\round2\n24.txt` and `n24\`.

- All builds 0 errors; E10 self-test passed.
- Full suite, both layouts: **1,371 passed, 0 failed, 0 skipped** each (15 min each). N24 finished (above). The E10 sweep
  finished at 16:32: no delay helps (Q14). It ran in background job `bctab5kv3` (started 14:24:12; progress log
  `...\scratchpad\round2\progress.txt`, output `...\scratchpad\round2\e10.txt`, result
  `benchmarks/Experiments/e10-pooled-vs-lanes/results/summary.md`; the script removes `outbox-e10-pg` at the end and logs
  `done`). If the session restarts and the job is gone, check `progress.txt` for `E10 exit` before rerunning.

---

### 3.7 Owner decisions, round 3 (answers to the numbered list of the "remaining questions" message)

The owner answered by the numbers of that chat message; mapped to section 6 below:

| Chat number | Section 6 | Decision | What follows |
|---|---|---|---|
| 6 | Q3, committing | **B: one commit for everything** | Commit once, after the E10 sweep has finished and its result is written into the docs, and after the N26 dry run. Stage explicit paths, no AI attribution (CLAUDE.md, memory `no-ai-attribution-in-outbox`). Branch is `feat/masstransit-wolverine-interop`, not `main`, so no new branch. Push and pull request stay separate decisions. |
| 7 | Q4, long measurements | **Later** | M1 to M8 not started. The running E10 sweep and the finished N24 run were already approved. |
| 9 | Q6, K2 | **Keep ULID** | No change. Close K2 in the plan. |
| 10 | Q7, K3 | **Keep the DotNext lock, but build the benchmark** | Done: `Princz.Outbox.Benchmark/Benchmarks/Micro/RabbitMqSendLockBenchmarks.cs`, class `N26_RabbitMqSendLock`, see below. |

Still unanswered from that list: 5 (stall settings, Q2), 8 (E3, Q5), 11 (K6, Q8), 12 (K5 rest, Q9), 13 (K8, Q10), and the
end-of-drain fix (Q1), plus Q11 to Q13.

**N26_RabbitMqSendLock (K3 benchmark).**
- Control: DotNext `AsyncExclusiveLock.AcquireAsync(ct)` then `Release()`, as `RabbitMqConfirmedChannel.SendAsync` and the
  publisher's send run use it. Candidate `Semaphore`: `SemaphoreSlim(1, 1).WaitAsync(ct)` then `Release()`. Both pass a
  cancelable token.
- One operation is 1,024 acquire and release pairs spread over `Tasks` concurrent loops (1, 4, 8). `Hold`: `Sync`
  releases at once (uncontended path); `Yield` awaits `Task.Yield()` inside the lock, as a send does when its sequence
  number or socket write completes later, so other loops queue and `SemaphoreSlim`'s allocating wait path runs.
- The real lock is taken once per send run, not per message, so a difference is an upper bound per message.
- `micro.py`: line `N26` added, status `new` (19 tests pass). The parked NATS PubAck micro in the plan is renumbered N27.
- Built with 0 errors. Dry job passed after the E10 sweep (12 cases executed, 2 s; dry timings are noise, no
  conclusion). Default job not run. Command:
  `dotnet run -c Release --project Princz.Outbox.Benchmark -- --filter "*N26*" --job Dry --inProcess`.

## 4. Things that did not work, and problems met

- **Worktrees started from the wrong commit.** The workflow's worktree isolation created worktrees from `main` (`35493c2`),
  not from the branch tip `8e043cd`. Each agent noticed and worked around it differently (detached checkout of `8e043cd`,
  `git archive` export, or checking that the files it needed were identical). Seven of eight patches applied cleanly to
  `8e043cd`; the K patch did not (its `MessageTypeHelper.cs` and `OutboxWireText.cs` hunks were against the old base), so
  K4 was redone by hand. Round 2 avoided worktrees: agents worked in the main checkout on disjoint files, each building with
  its own `--artifacts-path`.
- **BenchmarkDotNet refused to run out of process**: it found several `Princz.Outbox.Benchmark.csproj` files under
  `.claude/worktrees/` (the workflow's and an older `protopromise-evaluation-e95d3e` worktree) and stopped with "Benchmark
  project names needs to be unique". The workflow's eight worktrees and branches were removed; the other worktree is not
  this session's and was left. Benchmarks now run with `--inProcess`. In-process runs share one process and one thread
  for all arms, so they are less isolated than BDN's default toolchain.
- **Bash heredocs with quotes** broke a doc-edit script (known issue, memory `bash-tool-doubled-quotes`); the scripts were
  written as files instead.
- **`pytest` is not installed**; `micro.py`'s tests ran with `python -m unittest`.
- **A research agent saved `p.html` into the repository root** (see section 1).
- **The plan's stall defaults overload the system** (smoke: 1,445 of 1,648 offered msg/s confirmed), so percentiles from
  them would only measure a growing backlog. Not a bug in the arm; it is the barrier E2 would remove. Question Q5.
- **E5's `pgdefault` arm was not on PostgreSQL defaults** in the first round-2 version (only two of eight reloptions reset);
  found by review, fixed.
- **E10's first version did not verify the delay**; found by review, fixed.
- **The A-3 heal as first written could write messages twice** for a nested save; found by review, fixed.
- A transient compile error when the A-3 agent's test run picked up the Kafka agent's half-written test file; a retry
  compiled. Separate `--artifacts-path` per agent avoided output clashes, but agents still compile each other's source.

---

## 5. Assumptions made without asking

- A1. The two agents that found `8e043cd` missing in their worktree treated `8e043cd` as the intended base (the plan says so).
- A2. K7 dropped because it reverts a measured improvement; the plan listed it as "needs nothing", but it did not know about
  M17.
- A3. E5's verdict refusal now applies per arm; the plan's wording applied it to the whole run.
- A4. E10's delay tolerance is read as "within a factor of 1.5 of 2d", because "below 1.5 x 2d" would abort correct runs.
- A5. E5's `threshold` arm moves both vacuum triggers (dead tuples and inserts) to `--threshold`; otherwise it measured the
  same thing as `shipped`.
- A6. E10's answer is given per `ConcurrentBatches` value, because the owner wants users to choose by their own latency and
  batch count.
- A7. The E10 sweep uses 5 reps (the repository's rule for a gate) and delays 0, 0.5, 1, 2 and 5 ms one way; 0.25 was
  dropped to keep the run under about 3 h.
- A8. "Normal" messages in the stall arm are messages of batches with no stall, because the library records the age per
  batch.
- A9. Running N24 and the E10 sweep on this machine counts as the owner's go-ahead ("run benchmarks to evaluate", "run E10
  with more latency"). M3, M8 and the rest were not started.
- A10. Kafka option default `true`, because the owner said "keep it".

---

## 6. Open questions

Each question says which business operation it is about, which part of the system, in plain terms, with the options, the
reasons for each, the evidence and a recommendation. The running example is an **order service** that saves an order and its
`OrderPlaced` event in one database transaction; the outbox worker later sends the event to the broker.

### Q1. How to remove the end-of-drain wait (E2 or several workers)

- **Business operation:** orders saved while one batch of events is stuck on a slow broker confirmation.
- **Part:** the outbox worker (`OutboxBackgroundService` and `OutboxPipeline`).
- **Plain terms:** the worker sends 100 events per batch, up to 4 batches at once. A batch that finds fewer than 100 waiting
  events stops. The worker waits for all 4 to stop before it listens for "new events saved" again. So while one batch waits
  2 s on the broker, the other 3 stop and new orders' events wait too. Nothing in the events requires this; the library
  promises no ordering between batches (README, "No per-entity ordering").
- **What decides connections and locks:** the number of batches in flight, not the number of workers. Each batch holds one
  connection and its row locks until its events are confirmed. One worker with 4 batches and two workers with 2 batches
  each both need 4 connections. (The owner made this point; the research job checks how other libraries handle it.)
- **Options:**
  - **E2, a caught-up loop keeps listening:** resources unchanged (4 connections), one extra, usually empty, read at the
    end of each multi-batch round. More complex: five rules, each with a test (one listener only, the round still ends,
    outage and error, shutdown, sparse traffic unchanged).
  - **Several workers with a shared cap of `ConcurrentBatches` batches in flight:** simpler loop code, resources unchanged;
    a new round object per overlap (the allocation tests need adjusting), and the counters for loops and the outage log get
    new meanings. Needs a library change: `OutboxBackgroundService` is `internal` and `AddHostedService` registers a type
    only once. The pipeline already allows two rounds at once (`DrainAsync` takes or creates its own round object), and one
    "new events" signal wakes one waiting worker.
  - **Several workers without a cap:** the simplest, but 2 workers mean up to 8 open transactions and 8 connections, twice
    the retries during a broker outage and twice the empty polls when idle.
- **Evidence:** the test `ARowCommittedWhileOneLaneHangs_IsNotClaimedUntilTheHangEnds` pins today's wait and is the pass
  test for any fix; the stall arm (M8) measures the gain.
- **Research result** (`docs/performance/research-2026-11-22-background-concurrency.md`, every claim with a source):
  - `AddHostedService<T>()` uses `TryAddEnumerable`, so N calls register one service, the factory overload too. N instances
    work with `AddSingleton<IHostedService>(factory)` N times or one generic marker type per instance; keyed registrations
    are never started.
  - The established pattern is **one hosted service with a fixed cap of independent loops** (Hangfire `WorkerCount`,
    Quartz `SemaphoreSlim(MaxConcurrency)`, N readers on one Channel). No library examined runs several uncapped workers.
    So the shared-cap option belongs inside the one existing `OutboxBackgroundService`; no second registration is needed.
    The service must then handle a faulted loop itself and await every loop on shutdown.
  - The owner's point holds: with the transaction held during publish, N batches in flight need N connections however
    they are spread over services. Npgsql multiplexing binds one connector per transaction (and Npgsql 11 removed it);
    PgBouncer transaction mode pins one server connection per open transaction. Only a lease claim (E11: commit the claim,
    publish without a transaction, guarded completion) frees the connection during the publish; Wolverine, CAP,
    Brighter, Hangfire.PostgreSql and Quartz do that, MassTransit and Rebus hold the transaction like this library.
  - MassTransit has the same end-of-pass barrier (`RequestRateAlgorithm` ends each pass at `Task.WhenAll`), so copying it
    would not remove the wait.
  - Per instance the budget is `ConcurrentBatches` + 1 (retry lane) + 1 (LISTEN notifier) + cleanup.
  - E2 and the shared cap cost the same connections; choose on code complexity and the M8 result.

### Q2 (was Q5). Stall test settings

- **Business operation:** the same order service; events reach the broker late because one confirmation is slow.
- **Part:** the outbox worker; the broker is a fake that confirms at once except one event in N.
- **Settings:** batch 100 events, 4 batches at once, 512-byte events, one slow event waits 2 s (or 200 ms, see below).
- **Options:**
  - **A, 1 slow in 1,000:** about 1 batch in 10 waits. Overloads today's build (smoke: 1,445 of 1,648 orders/s confirmed),
    so it measures lost throughput (confirmed orders/s), not delay.
  - **B, 1 slow in 10,000:** about 1 batch in 100 waits; the worker keeps up, so the delay of normal orders (p99, p99.9)
    can be compared. This is the plan's rule for E2.
  - **Both** (recommended): about 20 minutes of runs (5 per build per setting).
  - **A realistic variant** the owner raised: a single slow event 10x slower than the rest is rare, but a batch waits for
    its slowest of 100, so 1 slow in 1,000 hits about 9.5% of batches and 1 in 10,000 about 1%. A lost packet costs at least
    200 ms (Linux retransmit timeout) against a normal 1 to 3 ms confirm. So **1 in 10,000 at 200 ms** is closer to a healthy
    system; 2 s models a queue leader election.
- **Also:** is "normal = an event in a batch with no slow event" acceptable? Per-event timing would need library code.

### Q3 (was Q6). Committing: **decided, B** (section 3.7)

- **Business operation:** none; the repository.
- **Options:** (A) one commit for round 1 and one for round 2; (B) one commit for everything after the Split suite passes
  (recommended; CLAUDE.md prefers one); (C) one commit per workstream (about 8).
- Pushing and a pull request are separate decisions.

### Q4 (was Q7). Which long measurements may run on this machine: **decided, later** (section 3.7)

| Id | Business operation | Part | Decides | Time |
|---|---|---|---|---|
| M3 | Old, sent events pile up until cleanup deletes them | the worker's "next 100" query and autovacuum | workstream F (bound the claim) or a naptime note only | about 3.5 h + 3.2 h + 1.8 h (three commands, section 3.4) |
| M8 | Orders behind one slow confirmation | outbox worker | E2 or the workers fix, and E3 | about 20 min |
| M2 | All sends | outbox worker | whether `8c20985` changed send speed at all | not estimated (e15 rerun) |
| M5 | Same, under server and workstation GC | whole process | whether byte savings (N24 and others) speed anything up in a server host | one row pair, twice |
| M6 | Events to Kafka | Confluent publisher `linger.ms` | workstream G (`linger.ms = 0` default) | not estimated |
| M7 | A producer saving with the COPY writer, two-table layout | producer write path | workstream H (one round trip fewer) | not estimated (e12 at 0.5 ms delay) |
| M4 | One order at 20 and 100 orders/s | producer, worker, broker | where the next performance work goes | long, needs profiling |
| M1 | Micro benchmarks N23, N24, N25 | CI server | C-1 timings, N23 cleanup, N25 | needs a commit and a push with `[benchmark-micro]` |

Recommendation: M8 and M3 first, then M2 and M5; M1 only if a push is allowed.

### Q5 (was Q8). E3: start the other batches earlier

- **Business operation:** a burst of orders after a quiet period (for example 1,000 orders at once).
- **Part:** outbox worker. Today it reads, sends and saves the first 100 before starting the other 3 batches; a slow first
  batch makes 900 events wait.
- **For:** the backlog goes out at once (measured by M8 `--stall first`).
- **Against:** the current rule was chosen from a measurement (Tuning stage); a burst of 100 to 200 events would open 4
  transactions where 1 or 2 were enough. E2 already fixes later arrivals.
- **Recommendation:** build it only if M8 shows the wait, then rerun the Tuning stage with it on and off.

### Q6 (was Q9). K2: ULID package or `Guid.CreateVersion7()` for event ids: **decided, keep ULID** (section 3.7)

- **Business operation:** every event the order service saves gets an id at creation; consumers deduplicate by it.
- **Part:** producer side, `Princz.Outbox.Abstractions` (its only dependency is the ULID package).
- **For switching:** Abstractions gets no dependency; both formats are already accepted, so stored ids and dedup do not
  change.
- **For keeping:** ULID generation was tuned (10.2 ns per id on 8 threads); `Guid.CreateVersion7()` has a benchmark arm
  (`GuidBenchmark.cs:31`) with no recorded result. At 10 events per order the id cost is about 100 ns next to a database
  round trip of 40 µs to 1 ms.
- **Recommendation:** run the existing GuidBenchmark arms (a few minutes), switch if within about 2x.

### Q7 (was Q10). K3: the RabbitMQ 0.9.1 publisher's lock: **decided, keep it; benchmark N26 built** (section 3.7)

- **Business operation:** sending to RabbitMQ; when a channel breaks, one event is re-sent alone while other sends wait.
- **Part:** `RabbitMqConfirmedChannel`, `RabbitMqOutboxPublisher` (DotNext `AsyncExclusiveLock`).
- **For switching to `SemaphoreSlim`:** one package fewer (and with the N25 port, DotNext leaves both RabbitMQ transports).
- **Against:** `SemaphoreSlim.WaitAsync` allocates under contention; DotNext's lock does not. Taken once per group of sends.
  Not measured.
- **Recommendation:** keep until N25 runs in CI.

### Q8 (was Q11). K6: library members kept only for benchmark N20

- **Business operation:** an order service committing its unit of work through EF Core.
- **Part:** `OutboxWriterLifetime.Operation` and `BeginDispose()`, about 8 lines; only N20's control arm and an old
  prototype call them. N20 was measured and applied: 80.2 ns to 22.6 ns, 128 B to 40 B per commit, 5 of 5 rounds.
- **Recommendation:** delete them and copy the old code into the benchmark.

### Q9 (was Q12). K5 rest: `CommunityToolkit.Diagnostics` in MemoryPack and Zstd

- **Business operation:** none at runtime; error paths only (configuration errors, corrupt compressed payloads).
- **Part:** MemoryPack serializer (1 throw), Zstd compressor (9 throws).
- **Recommendation:** replace with plain `throw new ...` (same types and messages) and drop the package from both, as
  `977238d` did for MessagePack.

### Q10 (was Q13). K8: the one-method `OutboxThrowHelper`

- **Business operation:** publisher shutdown only.
- **Part:** core; `ThrowAggregate`, two callers (both RabbitMQ publishers' dispose). `977238d` restored the file on purpose.
- **Recommendation:** keep it (slight preference); inlining saves 10 lines and changes no speed.

### Q11. Confirm the assumptions A4 to A8

- A4 (E10 tolerance), A5 (E5 threshold arm moves both triggers), A6 (E10 answer per `ConcurrentBatches`), A7 (delays and
  reps of the sweep), A8 (stall arm "normal" definition).

### Q12. A README sentence that may be out of date

- `README.md` around lines 204 and 205 says "The EF interceptor does not signal from `SavedChanges`". The interceptor's
  doc comment and README line 81 say it does signal after a save that EF commits itself. Found by the A-3 agent; not
  changed. Fix it?

### Q13. Gated items, each waiting on a measurement

| Item | Measurement | Rule |
|---|---|---|
| E2 / workers | M8 | adopt if confirmed orders/s or the normal p99 improves |
| E3 | M8 `--stall first`, then the Tuning stage | changes a measured rule |
| F, claim bound | M3 | F1 if buffers per claim grow materially between vacuums; else F0 (docs note) |
| G, `linger.ms = 0` | M6 | only if msg/s wins at sparse and saturated rates with no overlap |
| H, Split COPY state rows | M7 | drop if nothing shows at remote round-trip times |
| C-1 timings | N24 default job (done, a lead: section 3.6) and M1 | keep the default on unless a time regression shows |
| Lanes (K1) | E10 sweep (done: no delay helps, see Q14) | document "Lanes helps from d ms" per `ConcurrentBatches`; delete only if no delay helps |

### Q14. K1 after the sweep: delete `Lanes`?

- Business operation: how the background dispatcher gets its database connection for each batch of outbox messages.
- Result (E10 sweep, 2026-11-22, one workstation, 5 runs per arm and delay, 2 h 9 min): at database round trips of 0.3,
  1.4, 2.4, 4.4 and 10.5 ms and `ConcurrentBatches` 1 and 4, `Lanes` never read faster with ranges apart and drained at
  the same rate as `Pooled`. Nothing lost in the fault phases. Write-up: `experiments-2026-11-08.md` (E10, latency sweep);
  docs: `options.md` "Dispatch connections: Pooled or Lanes", README Lanes paragraph, release notes.
- The owner's K1 rule was "delete only if no delay helps". This sweep says no delay in 0.3 to 10.5 ms helps. Not measured:
  `ConcurrentBatches` above 4, round trips above 10.5 ms, jitter, a real remote server, a pooler.
- Options: (a) delete `Lanes` (`NpgsqlLaneOutboxStore`, `OutboxDispatchConnections.Lanes`, its tests and E10 arms; breaking
  change); (b) keep it opt-in with the measured "no gain" note (done now); (c) first measure cb 8 or 16 and a 20 to 50 ms
  round trip.

---

## 7. Next steps (history, 2026-11-22; section 0 has the current actions)

1. Split suite, N24 and the E10 sweep: done (section 3.6, Q14). E10 result written into `options.md`, README, release
   notes and `experiments-2026-11-08.md`.
2. Write the E10 result into `docs/performance/options.md` (a "Dispatch connections: Pooled or Lanes" section that tells
   users from which round trip Lanes helps, per `ConcurrentBatches`) and the README Lanes paragraph (lines about 275 to
   281). Mark it with the host and "single sweep".
3. N24 timings: written into `options.md` and the release notes as a lead (done; end to end still not measured).
4. Bring Q1 to the owner with the research result (done: section 6, Q1).
5. (Merged into step 7.)
6. After the E10 sweep: run the N26 dry job, write the E10 result into the docs, then make the one commit (Q3 = B).
7. Ask the still-open questions: Q1 (end-of-drain fix), Q2 (stall settings), Q5 (E3), Q8 (K6), Q9 (K5 rest), Q10 (K8),
   Q11 (assumptions), Q12 (README sentence), Q13 (gated items, informational). Long measurements (Q4) only when the
   owner says so.

---

## 8. Not run, not checked (history, 2026-11-22)

- The E10 sweep finished at 16:32 (exit 0, `outbox-e10-pg` removed); one host only. N26 status: see section 3.7.
- No M1 to M8 measurement ran. Only smoke runs of E5, E10 and the stall arm, each under about a minute (two E10 smokes
  went slightly over).
- The stall arm's own smoke ran against the library at `35493c2` in its worktree; it was built against `8e043cd` later
  but not run there in round 1. It was rebuilt with the round-2 code and not run.
- The E10 abort path for a broken delay was never triggered for real.
- The A-3 cases with `acceptAllChangesOnSuccess: false` and a swallowed throw-before-try nested save have no test.
- N25's dry run is noise (single invocation).

---

## 9. Files changed (history, 2026-11-22; committed in `3ace9ba`)

Library:
- `Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs` (A1, A2, A-3 heal, nested save)
- `Princz.Outbox.Transport.Wolverine/Outbox/BackgroundService/WolverineOutboxPublisher.cs` (B1)
- `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaDelivery.cs`, `KafkaOutboxPublisher.cs` (C-1 option)
- `Princz.Outbox/Utils/MessageTypeHelper.cs` (K4)
- `Princz.Outbox.Transport.RabbitMq/Princz.Outbox.Transport.RabbitMq.csproj` (K5, RabbitMQ line)

Tests:
- `Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs`, `OutboxDrainAndMetricsTests.cs`,
  `MessageTypeHelperTests.cs`; new `WolverineSendMetadataTests.cs`, `KafkaMessageScratchTests.cs`

Benchmarks and harnesses:
- `Princz.Outbox.Benchmark/Benchmarks/Micro/AllocationPassBenchmarks.cs`; new `Amqp10SendGateBenchmarks.cs`
- `benchmarks/Experiments/e5-autovacuum/Program.cs`, `README.md`
- `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs`, `README.md`; new `netem.Dockerfile`
- `benchmarks/Outbox.Gates/Program.cs`, `Outbox.Gates.csproj`, `README.md`; new `StallArm.cs`
- `benchmarks/Outbox.Micro/micro.py`

Documents:
- `docs/performance/release-notes.md`, `options.md`, `micro-optimization-audit.md`,
  `ideas-review-2026-11-22-second-pass.md`; `docs/handover-2026-11-22-allocation-review.md`; `README.md`; `CLAUDE.md`
- untracked: the plan `docs/superpowers/plans/2026-11-22-review-fixes-and-perf-backlog.md` and this file
