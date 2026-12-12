# .NET 11 runtime async: analysis and recommendations (2026-12-09)

Second pass over the session in WSL `~/net11-runs/2026-12-09/` (summary:
[net11-runtime-async-results-2026-12-09.md](net11-runtime-async-results-2026-12-09.md), tables:
[net11-runtime-async-results-2026-12-09-tables.md](net11-runtime-async-results-2026-12-09-tables.md)). Four independent
analyses were run: library code, harness, raw-data audit, and assumptions with new ideas. Each finding was then checked
against `runs.jsonl`, the lane reports and the code by a separate verifier. Only claims that survived verification are
listed below, in their corrected form.

**How the "clean" lane B figures were computed.** Reproduce every number with
`python -B benchmarks/net11-runtime-async/reanalyze.py docs/performance/data/net11-runtime-async-2026-12-09 --clean <rule>`.
The rule matters, and this document mixes two:

- The lane B allocation and CPU figures called "clean" (C2/C3/C4 AMQP 1.0 -121/-28/+990, C5 +574/+529/+398,
  ra-all minus ra-keep-pubra +444/+271/+244, the NATS CPU 814-831 vs 898-907; corrected 2026-12-09, review B9:
  812-831 vs 893-907 were screen-rule values) are **differences of per-arm medians
  over runs with p99 <= 25 ms** (`--clean p99`, section 3), not paired medians.
- The Q2 AMQP 1.0 latency figure (2 of 7 pairs dropped, remaining 5 at median +23%) drops pairs with
  **msPerWalSync > 1.0 ms** (`--clean wal`).
- Dropping only screen-failed pairs (`--clean screen`, the default when this note was written) gives different values: C3 AMQP 1.0 +91 (n=4),
  C2 -327 (n=4), C4 +1,224 (n=4), C5 +397/+546/+416 paired; no C5 AMQP 1.0 pair fails the screen (+6.2 ms, 7/7).
- Paired medians under `--clean p99`: C3 +10 (n=3), C2 -145 (n=3), C4 +990 (n=3), C5 +510/+546/+416,
  ra-all minus ra-keep-pubra +298/+272/+208.
- **(Added 2026-12-09, review B9.)** The values above are paired medians and per-arm-median differences from the
  scripts as of ab913e8. Today's `reanalyze.py` defaults to `--clean s2c` (producer-commit p99 > 20 ms or dropped
  offers, applied to rounds and A/A runs alike), prints Hodges-Lehmann estimates with exact intervals instead of
  paired medians and bootstrap intervals, and adds an arm-effects model over undisturbed final-rate rounds (its
  section 2b). Corrected lane B figures below quote that model with its 95% t interval and the runs per arm.

The conclusions do not depend on the rule: C2/C3 AMQP 1.0 lane B allocation shrinks to small or inconclusive under
every rule, C4 and C5 stay positive. The exact values do, so quote the rule with any lane B "clean" number. Lane A
numbers are unfiltered and identical under every rule.

## 1. What holds

- **The decisions hold under every statistic tried.** Lane A allocation effects are deterministic: same sign in every
  round, exact [min, max] intervals (98.4% for the median at n=7) under 60 B wide, no order effect (per-position
  residuals 0.0%). (Corrected 2026-12-09, review B9: the earlier intervals were 87.5% bootstrap intervals.)
  - C1 (shared pool vs BCL on net11): -262 [-265.3, -259.6], -201 [-213.3, -185.7], -114 [-147.1, -107.7] B/msg.
  - C5 (runtime async on the publishers vs shared pool): +535 [+523.9, +541.0], +517 [+507.3, +517.7], +410 [+385.5, +443.4] B/msg.
  - C4 (runtime async everywhere): +539 [+534.3, +545.2], +557 [+549.0, +557.9], +406 [+397.4, +435.7] B/msg.
- **Lane B confirms the C5 cost end to end** on stall-free runs, whole process: about +530 to +550 (AMQP 1.0), +542
  (Dekaf) and +415 (NATS) B/msg, close to lane A. Arm-effects model under `--clean s2c`: +530 [+370, +691] (4 against
  7 runs), +542 [+515, +568] (6 against 5), +415 [+367, +464] (7 against 6); adjusted for commits per message, +549 to
  +550, +547 to +548 and +415. Lane B runs 20,000 messages, so the cost is per message. (Corrected 2026-12-09, review
  B9: +574 / +529 / +398 were differences of per-arm medians under p99 <= 25 ms, and the AMQP 1.0 one rested on 4
  ra-keep-pubra runs.)
- **The opt-out works and is free on the publisher path (lane A).** The arm checks show all pooled methods and the 3 publishers lowered as state
  machines in n10-*, n11-* and ra-keep; ra-keep matches n11-shared in lane A (-1.4, +0.0, +4.3 B/msg). End to end on NATS it does not:
  lane B ra-keep minus n11-shared is +90 [+40, +140] B/msg (model, `--clean s2c`, 6 against 6 runs; 5 of 5 undisturbed
  pairs positive), cause not attributed; AMQP 1.0 +75 [-101, +252] and Dekaf -7 [-37, +22] show nothing (corrected
  2026-12-09, review B9). No CS0436 clash from the internal polyfill on SDK 11 for either TFM. (Wolverine's method is
  not in either harness, so 77-78 of the 79 pooled methods of the session are verified directly; there are 78 at HEAD
  since 155fb1f removed the builder from `OutboxNotifier.WaitAsync`.)
- **Runtime async on the publishers costs 2.0x (AMQP 1.0), 2.6x (Dekaf) and 3.6x (NATS) what the BCL builder costs**
  relative to the shared pool, **in lane A only** (corrected 2026-12-09, review B9). In lane B (model, `--clean s2c`)
  C5 against C1 is 1.36x on Dekaf (+542 against -397) and 1.55x on NATS (+415 against -269); AMQP 1.0's n11-shared
  group has 3 runs.
- **The non-publisher pools matter end to end:** on a runtime-async build, ra-all against ra-keep-pubra adds +444
  [+279, +609] (AMQP 1.0, 6 against 4 runs), +268 [+232, +304] (Dekaf, 2 against 6) and +229 [+180, +277] (NATS, 6
  against 7) B/msg whole process (model, `--clean s2c`; the review's AMQP 1.0 +412 [+251, +574] keeps run 0116, which
  s2c drops). The Dekaf figure rests on 2 undisturbed ra-all runs. Lane B
  loads 74 non-publisher pooled methods, not 76 (Outbox.EndToEnd references neither MassTransit nor Wolverine). In
  lane A at batch 100 they are worth +6 / +41 / +6 B/msg, but at batch 1 +493 / +380 / +462 B per dispatch: the
  batch-100 figure is small mainly because a per-batch cost is divided by 100, not only because the store is in
  memory. The data says nothing about pools against unpooled classic builders on net10. Do not prune them as a set.
  (Corrected 2026-12-09, review B9: was 76 pools, about +440 / +270 / +240 B/msg.)

## 2. Corrections to the summary

| Summary said | Corrected |
| --- | --- |
| "Runtime alone moves little; the rest within noise" | **NATS uses about 10% more CPU per message on .NET 11**: lane A +7.4 (BCL pair) and +10.5 µs/msg (shared pair), 14 of 14 pairs positive, exact 95.3% Hodges-Lehmann intervals [+5.0, +10.7] and [+4.8, +35.9] (the earlier [7.5, 13.2] was an 87.5% bootstrap interval); lane B clean runs 814-831 vs 898-907 µs/msg. One outlier run (n11-shared round 3, 138 µs) inflated the half-range noise to 25.9 and hid it. Dekaf CPU is about 4% lower (14/14), but Dekaf's net11 arms also load a different client build (its net11.0 asset is runtime async). **Scope (corrected 2026-12-09, review B9):** lane A measures about 0.5 s of a fresh process, a start-up window, and the four elevated NATS runs (0263, 0267, 0280, 0291) are the four 5-second runs, all net11. At batch 1 the NATS round trip is +16.1% / +19.5% and CPU per dispatch +14.9% / +20.9% (shared / BCL pair). AMQP 1.0 shows the same sign: batch-1 CPU +12.1% (n11-bcl minus n10-bcl, 7/7) and lane B +36 [-4, +76] / +47 [+7, +87] µs/msg (model, shared / BCL pair; about +5% / +6%; the net11 arms' undisturbed medians, 746.6-790.5 µs/msg, are +1 to +8% above the n10 arms' 733.4-737.6, under `--clean s2c`). On .NET 11 the harness consumer makes about 14% more commits per message on NATS (1.10 against 1.26); adjusting lane B's +61 [+41, +80] µs/msg (shared pair, model) for it leaves -34 or +14 depending on the slope. So the rise is shown for the first seconds of process life on this host; it is not shown to be NATS publish work. |
| "Dekaf throughput 7% lower (REGRESSES)" | Inconclusive. BCL vs BCL is -0.7%; the -7% comes from n10-shared running high and n11-shared running low, with an A/A spread of 2,684 msg/s. Lane A throughput is closed-loop at 15-23k msg/s and is not a gate. |
| "WSL2 stalls" | Most screen failures coincide with **WAL fsync excursions**: 0.78 ms per WAL sync median on passing runs against 2.4-11.7 ms on most failed runs; producer schedule lag stays flat, so the process was not starved of CPU. The data cannot tell a slow fsync from a VM I/O stall. 18 failures span six arms, not five. |
| Lane B ran at 2,500 (AMQP 1.0) and 1,000 (Dekaf) | Those are not capacity limits. At AMQP 3,000 the warm-up and all 8 A/A runs passed (p99 12.4-13.6 ms); one reference run (0068, second-half backlog growth) triggered the one-strike step-down. Dekaf started at its Stage 1 rate of 1,500 by design and stepped down after 0196. |
| C3 AMQP 1.0 "B alloc REGRESSES +1216" and C2 "improves -1115" | Artefacts: n11-shared stalled in rounds 2, 3, 4 and 6. Clean runs give -28 and -121. C4 AMQP 1.0 (+2,010) is inflated about twofold but real (+990 clean). |
| Q2 AMQP 1.0 "B p99 +83.9%" | **Not established (corrected 2026-12-09, review B9).** Three of 7 pairs are disturbed by producer-commit p99 (0088, 0109, 0126). Run 0126 (producer-commit p99 37.5 ms, second-half p99 38.0 ms, 0.93 ms/sync) is the pair this row first called "+24.8 ms with normal fsync". The 4 clean pairs give +0.3 to +6.2 ms (Hodges-Lehmann +1.5); clean NATS pairs give -0.6 ms (1 of 6 positive) and Dekaf +0.0. Run order is unbalanced: ra-keep-pubra ran after ra-keep in 6 of 7 lane B AMQP 1.0 rounds. Any effect on AMQP 1.0 is small, about +1 to +1.5 ms on these 4 pairs, and none is shown on NATS or Dekaf. Do not filter a latency comparison on p99 itself. Q2 stays "worse" on allocation alone. (First version: 2 of 7 pairs stalled, the other 5 all positive at median +23%, effect unresolved.) |
| "Before runtime async becomes the default, add the opt-outs, or the pools silently stop working" | Lowering is fixed when the library is compiled. A net10.0 package keeps its pools inside a .NET 11 or 12 app. The trigger is **`runtime-async=on` in the library's own compilation** (the feature flag, `Directory.Build.targets:19` at ab913e8), not the net11.0 TFM bump: n11-shared and n11-bcl keep every pooled method as a state machine on net11.0. Third-party assets do follow the application's TFM: a net11.0 app on today's net10.0 package already loads Dekaf's runtime-async net11.0 build. Landing the opt-outs early is cheap but not urgent. (Corrected 2026-12-09, review B9: this row first named the TFM bump as the trigger.) |
| Micro: runtime-async callers into pooled methods are slow (145 vs 83 ns) | Wrong baseline: 83 ns loses the pool. Against n11-shared the bridge costs +10 to +38 ns on normal paths (within lane C launch noise for the shared pool, +44 ns for BCL) and about +1 µs (+47%) when the pooled method throws. Invisible end to end (C3). |
| Nine allocation-budget tests fail under ra-all | Observed in-session, but no test log was saved in the session directory. Re-run before quoting. |

## 3. Disproven or weakened assumptions

1. **"`[AsyncMethodBuilder]` keeps a method classic on .NET 11."** False under runtime-async=on; only
   `[RuntimeAsyncMethodGeneration(false)]` does.
2. **"Runtime async makes pooling obsolete."** False on this hot path: +410-557 B/msg against the shared pool,
   7/7 in every transport. The proposed cause (the dispatcher window stores the publish `ValueTask` and observes it with
   `UnsafeOnCompleted` at `OutboxDispatcher.cs:580-597`, so no await fusion, with a large frame live across the await)
   is plausible but **not measured**; lane C M4 (stored `ValueTask`s, 260 B) explains about half.
3. **"Micro-level runtime-async wins carry over end to end."** False. 50-220 ns per await is 0.06-0.25% of 59-93 µs of
   publisher CPU per message, below anything the harness can see. The publishers suspend once per message.
4. **"The .NET 11 runtime is free."** Weakened: NATS CPU +10% in lane A's start-up window (scope in section 2); clean lane B p99 +0.5 to +1 ms on Dekaf and NATS.
   The experiment changed TFM and runtime together (and, for Dekaf, the client build), so it cannot say whether a net10 build on the .NET 11 runtime avoids
   the NATS cost.
5. **"Lane B screen failures are random environment noise."** Weakened: they track WAL sync latency, and the
   randomized order spread them unevenly, which biased several lane B verdicts.
6. **"A hybrid (runtime async for cold or throwing paths) would help."** Disproven for mixed chains: the exception
   path gets about 47% slower when classic and runtime-async frames mix; it is faster only when the whole chain is
   runtime async.

## 4. Recommendations: library code

| # | Change | Priority |
| --- | --- | --- |
| L1 | **Production PR with an opt-out on every pooled method as literal `[RuntimeAsyncMethodGeneration(false)]`** (79 at the session, 78 at HEAD; corrected 2026-12-09, review B9: was "the 79 opt-outs"). Keep `RuntimeAsyncMethodGenerationAttribute.cs` (compiled into `Princz.Outbox`, linked into `Princz.Outbox.Abstractions`, which has `IOutboxReadBatch.SaveAndReadNextAsync`). Drop the experiment scaffolding: `OutboxAsyncLowering.cs`, `OutboxPublisherBuilder`/`OutboxRuntimeAsync`, the OUTBOX_* defines, the check target, the AssemblyMetadata items and the `#if OUTBOX_PUBLISHER_BCL` blocks (Nats:192-196, KafkaDekaf:233-237, Amqp10:358-362). A switchable constant is a hazard: `true` forces runtime async even with the feature off. Keep `OutboxTargetFramework` if L2's CI leg needs it. | high |
| L2 | **Lowering guard test**: walk the `Princz.Outbox.*` assemblies and assert every method with `AsyncMethodBuilderAttribute` has `AsyncStateMachineAttribute` (not `MethodImpl` 0x2000). Reuse `ArmCheck.Lowering` (`ArmCheck.cs:51-54`). It passes trivially on net10; make it bite with one net11 CI leg built with `-p:Features=runtime-async=on` that also runs the allocation-budget tests. Skip a Roslyn analyzer unless the attribute keeps getting forgotten. | medium |
| L3 | **No method moves to runtime async**, including deep chains and throwing paths. Keep every pool (corrected 2026-12-09, review B9: was "all 79"). Revisit per method only with lane B evidence. | done (no change) |
| L4 | **AMQP 1.0 `pending.WaitAsync(ct)`** (`RabbitMqAmqp10OutboxPublisher.cs:425`) runs on every message. The same call measured 104 B per send in Wolverine (release notes N23), where a pooled alternative lost (312 B, 3.8x slower). Apply Wolverine's skip (send already complete, or token cannot be canceled). Under 1% of lane A allocation; do it only alongside other AMQP 1.0 work. **Corrected 2026-12-09 (review B9):** the skip never fires here. The dispatcher's deadline token comes from a `CancellationTokenSource` (`OutboxPhaseDeadline.Start`), so `ct.CanBeCanceled` is always true, and L4 as written saves 0 B; the review replaces it with a pooled deadline wait (backlog B12). | low |
| L5 | **Do not add `net11.0` to the library now.** No allocation gain (C2) and an unexplained NATS CPU rise. Add it with the TFM bump checklist: opt-outs present, L2 green on the runtime-async leg. (Corrected 2026-12-09, review B9: "no allocation gain" holds in lane A only; lane B n11-shared minus n10-shared is -67 [-96, -39] B/msg on Dekaf and -159 [-207, -110] on NATS. The checklist should name the feature flag rather than the TFM, and Dekaf's runtime-async net11.0 asset.) | medium |
| L6 | Document for .NET 12 users: a throw through a pooled library method costs about 1 µs more under a runtime-async caller. | low |

## 5. Recommendations: benchmark harness

| # | Change | Where | Priority |
| --- | --- | --- | --- |
| H1 | **Filter stalled runs.** Drop any lane B pair where either run failed the screen, drop failed A/A runs from the noise term, and print the surviving n (inconclusive when n < 6). Re-running `analyze.py` on the existing data needs no new runs. | `analyze.py` `compare()` 69-89, `value()` 39-42 | high |
| H2 | **Replace the half-range noise with a paired statistic**: sign test (7/7 is p = 0.016) plus a minimum effect per metric, or Hodges-Lehmann with an exact Walsh interval (corrected 2026-12-09, review B9: a percentile bootstrap covers 87.5% at n=7); keep the A/A difference as a floor. This alone surfaces the NATS CPU regression. | `analyze.py:79-81` | high |
| H3 | **Stall detection**: copy `postgresDisk.msPerWalSync` and the half-window p99s into the run summary. Run-level > 1.0 ms flags 18/18 failures and 0/146 clean runs, but sits on a knife edge (0068 at 1.01 ms), so add **per-second `pg_stat_wal` sampling** in Outbox.EndToEnd and flag the worst second. Mark flagged runs `disturbed` and retry them (up to 3). | `matrix.py` `summarize_b` 163-171 and 211-213; `Outbox.EndToEnd` | high |
| H4 | **Step-down rule**: step down only when the reference fails on an unflagged run in 2 of its last 3 attempts; record the reason in `session.json`. | `matrix.py:244-246`, `323-328` | high |
| H5 | **Latency rule for Q2-type decisions**: absolute margins on stall-free pairs (for example p99 <= +2 ms, p50 <= +0.5 ms), reporting p50/p95/p99; no relative p99 at an 8 ms floor. | `analyze.py:86`, `132-134` | medium |
| H6 | **Guard-rail resolution**: 6.7-20 s windows give about 200 p99 samples and 35-48 gen0 per run (one GC is a 2-3% step). Use median of per-second p99 and GC pause per second instead of gen0. All runs used workstation GC; production runs server GC (`changes-status-2026-12-02.md:126`), so add the server-GC variant (corrected 2026-12-09, review B9: was "confirm production matches"). | `Outbox.EndToEnd` report | medium |
| H7 | **Provenance**: write `dotnet --version`, the Roslyn version (AssemblyMetadata from `$(NETCoreSdkVersion)`) and a hash of the dirty tree into `session.json` and the arm-check files; fail `verify_arm` on mismatch; stop reusing a DLL without provenance (`matrix.py:125`). Pin the SDK with a per-arm `global.json`. Optional bridge arm (n10-shared on SDK 10.0.404, lane A only) if Stage 1 gate numbers are reused. | `matrix.py:82-107`, `ArmCheck.cs` | medium |
| H8 | **Lane C**: 3 interleaved launches per arm (seeded permutations), report median and range. Identical code differs by 15-25% between single launches (P04 InFlight=1: 283 vs 326 ns). Try BenchmarkDotNet's out-of-process toolchain with a custom `NetCoreAppSettings("net11.0")` (unverified) to get `--launchCount`. | `matrix.py:274` | medium |
| H9 | **Lane C M7 case** matching production: a classic/window caller that stores and observes a `ValueTask` from a runtime-async callee holding an `OutboxStoredMessage` copy plus four references across one `IValueTaskSource` suspension. Expected about 400-550 B/op under runtime async, 0 B pooled; it would confirm the cause in §3.2. | `RuntimeAsyncBenchmarks.cs` | low |
| H10 | **Info counters**: `ThreadPool.CompletedWorkItemCount`, `ThreadPool.ThreadCount`, `Monitor.LockContentionCount` deltas per message in `RunSnapshot` and around the lane A window; read `GC.GetGCMemoryInfo()` only outside the measured allocation window (it allocates). These measure dispatch volume, not runtime-async cost specifically. | `BenchmarkReport.cs:18-23`, `PublisherComparison.cs:258-269` | low |
| H11 | Lane A hygiene: drop the misleading rate from lane A keys (lane A never paces; it runs closed-loop at parallelism 16), and add an A/A pair for every arm. | `matrix.py:34-37`, `182` | low |

## 6. New ideas and next experiments

| # | Idea | Cheap first step | Expected signal |
| --- | --- | --- | --- |
| N1 | **Find the NATS .NET 11 CPU cost.** | `dotnet-trace` CPU sampling, lane A NATS, n10-shared vs n11-shared, 30 s each; add an arm with a net10 build on the .NET 11 runtime to split TFM from runtime. | A few frames (NATS.Client socket or Pipelines, or runtime) covering about 9 µs/msg. |
| N2 | **The 3,000 events/s question is about the commit path, not async.** Passing runs spend a median 74% of wall time in WAL sync; claimWithSave and commitWithInsert were off in every run. | Re-run the reference alone at AMQP 1.0 3,000 and Dekaf 1,500 in a quiet window with H3 in place, then with claim-with-save / commit-with-insert, then `commit_delay`/`commit_siblings`. | Fewer WAL syncs per admitted message; the screen passes at 3,000. |
| N3 | **Check the host disk.** WSL2 shows WAL sync excursions of 2.4-11.7 ms against a 0.78 ms median. | `pg_test_fsync` (or a 60 s lane B NATS 3,000 run) on WSL2 ext4 and on one Linux host with the production disk class. | If the Linux host stays at or below 1 ms without excursions, the step-downs were host artefacts. |
| N4 | **Profile the other 97% of allocation.** The builder work is 1-3% of whole-process allocation (29-35 KB/msg). | EventPipe allocation sampling (`gc-verbose`) on lane B n10-shared NATS at 3,000. | A ranked list of allocation sites (Npgsql, payload copies are the guess). |
| N5 | **Batching or linger as a lever.** Stalled runs allocated 0.3-1 KB/msg less (gen0 unchanged), consistent with batch amortization, but the reduced rate confounds it. | Controlled run at fixed offered rate with a larger relay or inbox batch, or a short linger. | Lower CPU and allocation per message at equal p99. |
| N6 | **Watch runtime-async continuation cost in later SDKs.** | On each .NET 11 servicing or .NET 12 preview, run lane C M2/M3/M4 (plus M7) on ra-all and n11-shared, about 20 minutes. | If runtime-async B/op falls toward 0, rerun lane A C5; lane C alone decides nothing. |

Not worth building now: a hybrid lowering (mixed chains make exceptions about 47% slower), a hand-rolled
`IValueTaskSource` publisher completion (the pool already rents 20,000 with 0 misses; the opt-out gives the same
protection), and any further async-builder variant for throughput.

## 7. Bottom line

The builder and runtime-async track is closed: the best option (Stage 1 shared pool, no runtime async) is in place and
merged, and the remaining moves are worth 1% or less end to end. Land L1 and L2. Fix the harness's stall handling and
noise rule (H1 to H4) before the next lane B session. Then spend the next effort on the NATS .NET 11 CPU trace (N1) and
the commit path and host disk (N2, N3), which decide the 3,000 events/s goal.
