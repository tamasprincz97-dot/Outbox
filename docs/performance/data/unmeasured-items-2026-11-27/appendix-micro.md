> Appendix to [unmeasured-items-results-2026-11-27.md](../../unmeasured-items-results-2026-11-27.md): every arm of the micro rounds, the dispatcher session, R5, R6, R7 and R9. Written by an analysis subagent; it labels, it does not decide. "Scratchpad" in the text means the `analysis/` folder beside this file.

# Analysis of R4 (micro, dispatcher session), R5, R6, R7 and R9, runs of 2026-11-27

Analysis only. No keep/reject decision is made here. Host: Windows 11 workstation, AMD Ryzen 9 9900X (12 cores, 24
threads), .NET 10.0.15, Concurrent Workstation GC, BenchmarkDotNet 0.15.8, SDK 11.0.100, Docker Desktop, nothing pinned,
other desktop software running. Host class used: `shared` (5%). Every time number below is a lead; allocation is exact.
Measured tree ("head"): `Outbox-wt/review-round3` at `8d50e90`; micro base `6c89de5`.

Scripts (scratchpad): `r4.py`, `session.py`, `r5.py`, `r6.py`, `micro_tables.py`, `fill.py` (template `notes-template.md`). CSVs: `docs/performance/data/unmeasured-items-2026-11-27/`
(`micro-rounds.csv`, `micro-items.csv`, `micro-u-items.csv`, `session-dispatch.csv`, `r5-bdn.csv`, `r6-e16.csv`, `r9-stall.csv`).

Labels used here (mechanical, guide section 4): **faster shown** / **slower shown** = the arm is ahead (behind) of its
control in at least 9 of 10 rounds AND the median of the per-round ratios is beyond 5%; otherwise **no difference shown on
this host**. Ratios are arm / control per round (below 1 = arm faster), then the median of those ratios; never a ratio of
means.

---

## R4. Micro rounds

### What is measured

61 A/B classes in `Princz.Outbox.Benchmark/Benchmarks/Micro`, one per audit item (M01-M24, N01-N26 without N10, I01-I06,
P01-P06), 89 parameter cases, 164 arms (146 candidates and 18 `ControlAgain` A/A arms). One operation is one batch or one
loop over rows as each class's summary says, so absolute times are per batch, not per message. `Control` is the code before
the change (or the library's current code for `new` and `left out` items); every other method is a candidate;
`ControlAgain` runs the same code as `Control`. Each case runs one process per `Round` (10 rounds), WarmupCount 6,
IterationCount 12, IterationTime 250 ms, overhead evaluation off (`--noOverheadEvaluation`), so BenchmarkDotNet's call
cost (below 1 ns) is inside every number. The round's arms run next to each other, so each round gives one ratio. Excluded:
I/O, the database, brokers; JIT and tiering are inside the warm-up. 2,530 benchmark processes ran in 4 h 32 min, none
failed (`micro.log` holds no failure; its "Failed" hits are the class name `M10_FailedRowFetch`). `environment.txt` is
empty: no `DOTNET_` or `COMPlus_` variable was set.

### Cross-check against micro.py's report

My per-round medians, recomputed from the `Measurements` (Workload/Result) of every `*-report-full.json`, equal
BenchmarkDotNet's `Statistics.Median` exactly (largest relative difference 0). For all 146 candidate arms, my median gain
(1 - median ratio) agrees with the report to its printed 0.1%, and my "ahead in k of 10" agrees with the report in every
arm. **No disagreement** between my numbers and `r4-micro-report.md`. The 18 A/A arms are not in the report's arm table
(they are in its calibration table, and agree with it: worst A/A median gain 3.4% at P05 Deliveries=1, so the report's
suggested threshold 6.7%).

### Counts

- 146 candidate arms: 66 **faster shown**, 30 **slower shown**, 50 **no difference shown on this host**. micro.py's
  verdicts give the same split (faster 66, slower 30, no difference shown 50); no arm is "not measured" and none is
  "oversubscribed: not judged" (N25's largest thread count is below the 11-core cut).
- 67 arms ahead in 10 of 10 rounds, 9 ahead in 9; 30 behind in 10 of 10, 4 behind in 9.
- Speed modes: micro.py flags 46 arms (control or candidate) as launch modes in its rule (CV < 2% in every round, round
  medians > 15% apart or a round further than 5% from the median, and only when the gains straddle the threshold). A
  looser mechanical flag of mine (`speed_modes_*` in `micro-items.csv`: every round CV < 2%, round medians more than 5%
  apart and more than 5x the median within-round CV) marks 93 rows; 52 of the 96 "shown" arms carry it on the control or
  the arm. Within-round noise is small: the median within-round CV over all 2,530 processes is 0.36%, 10% of processes are
  above 2%. **The between-process spread is the dominant noise on this host, not the within-process noise.**

### Statistics across about 100 arms

Exact sign test with 10 rounds (p = 0.5 under "no difference"): 10 of 10 gives p = 0.00098 one-sided, 0.00195 two-sided;
9 of 10 gives 0.0107 / 0.0215; 8 of 10 gives 0.0547 / 0.109. With m = 146 candidate arms, Holm-Bonferroni at alpha 0.01
needs the smallest p to be at most 0.01 / 146 = 6.8e-5. Ten rounds cannot produce a p below 0.00098, so **0 arms survive
Holm-Bonferroni at 0.01** (also 0 at 0.05, which needs 3.4e-4), one-sided or two-sided. A sign test on 10 rounds survives
Holm at 0.01 only for families of at most 5 arms (two-sided) or 10 (one-sided). The 9-of-10 rule plus a 5% effect
threshold is therefore an effect-size rule, not a significance test that controls the family-wise error. The pairing by
round also does not cancel speed modes: the mode belongs to one process (one arm in one round), so it moves that round's
ratio, and ten rounds hold only ten process draws per arm.

### Allocation (exact): every arm whose B/op differs from its control

Allocated bytes per operation are the lowest round of each arm, as micro.py takes them. "Varies" is max - min over the 10
rounds: only M12 (1 B both arms), N24 Burst Alternate (1 B) and N26 Tasks=4 and 8 with Hold=Yield (94 B and 52 B on
about 385 KB) vary; every other arm allocates the same bytes in every round. Fractional values in P01 (133, 147 B) are
averages over operations of a per-batch allocation.

| Item | Case | Arm | Control B/op | Arm B/op | Delta B/op | Varies across rounds (C / A, B) |
|---|---|---|---:|---:|---:|---|
| M11 | one case | Embedded | 4,096 | 2,560 | -1,536 | 0 / 0 |
| M14 | one case | ValueEntries | 896 | 0 | -896 | 0 / 0 |
| M15 | one case | Presized | 131,288 | 129,128 | -2,160 | 0 / 0 |
| M15 | one case | ValueRows | 131,288 | 139,352 | +8,064 | 0 / 0 |
| M16 | one case | ValuesWithWriteBack | 816 | 808 | -8 | 0 / 0 |
| M17 | one case | DirectUtf8 | 4,504 | 2,048 | -2,456 | 0 / 0 |
| N14 | one case | WaiterIsThePublish | 272,456 | 72 | -272,384 | 0 / 0 |
| N15 | one case | Merged | 552,008 | 279,624 | -272,384 | 0 / 0 |
| N20 | one case | CompareExchange | 128 | 40 | -88 | 0 / 0 |
| N23 | one case | NoToken | 192 | 88 | -104 | 0 / 0 |
| N23 | one case | WhenAny | 192 | 400 | +208 | 0 / 0 |
| N24 | Stream=Alternating | Alternate | 1,335,296 | 0 | -1,335,296 | 0 / 0 |
| N24 | Stream=Burst | Alternate | 167,936 | 110,048 | -57,888 | 0 / 1 |
| N24 | Stream=Jitter | Alternate | 1,050,016 | 1,044,888 | -5,128 | 0 / 0 |
| N24 | Stream=Skewed | Alternate | 253,096 | 194,480 | -58,616 | 0 / 0 |
| N26 | Tasks=1, Hold=Yield | Semaphore | 200 | 192 | -8 | 0 / 0 |
| N26 | Tasks=4, Hold=Yield | Semaphore | 680 | 385,153 | +384,473 | 0 / 94 |
| N26 | Tasks=8, Hold=Yield | Semaphore | 1,224 | 385,756 | +384,532 | 0 / 52 |
| P01 | InFlight=1, Pending=True | DefaultValueTask | 0 | 152 | +152 | 0 / 0 |
| P01 | InFlight=1, Pending=True | PlainTask | 0 | 152 | +152 | 0 / 0 |
| P01 | InFlight=16, Pending=True | AsyncPromise | 133 | 0 | -133 | 0 / 0 |
| P01 | InFlight=16, Pending=True | DefaultValueTask | 133 | 152 | +19 | 0 / 0 |
| P01 | InFlight=16, Pending=True | PlainTask | 133 | 152 | +19 | 0 / 0 |
| P01 | InFlight=16, Pending=True | PromiseAsValueTask | 133 | 0 | -133 | 0 / 0 |
| P01 | InFlight=16, Pending=True | PromiseFlowingContext | 133 | 0 | -133 | 0 / 0 |
| P01 | InFlight=64, Pending=True | AsyncPromise | 147 | 0 | -147 | 0 / 0 |
| P01 | InFlight=64, Pending=True | DefaultValueTask | 147 | 152 | +5 | 0 / 0 |
| P01 | InFlight=64, Pending=True | PlainTask | 147 | 152 | +5 | 0 / 0 |
| P01 | InFlight=64, Pending=True | PromiseAsValueTask | 147 | 0 | -147 | 0 / 0 |
| P01 | InFlight=64, Pending=True | PromiseFlowingContext | 147 | 0 | -147 | 0 / 0 |
| P02 | one case | CancelationSourceToBcl | 0 | 86 | +86 | 0 / 0 |
| P03 | LockPending=False | PromiseFlowingContext | 280 | 0 | -280 | 0 / 0 |
| P03 | LockPending=False | PromiseInnerLayer | 280 | 210 | -70 | 0 / 0 |
| P03 | LockPending=False | PromiseLayers | 280 | 0 | -280 | 0 / 0 |
| P03 | LockPending=True | PromiseFlowingContext | 280 | 0 | -280 | 0 / 0 |
| P03 | LockPending=True | PromiseInnerLayer | 280 | 210 | -70 | 0 / 0 |
| P03 | LockPending=True | PromiseLayers | 280 | 0 | -280 | 0 / 0 |
| P04 | InFlight=1 | PlainTask | 0 | 152 | +152 | 0 / 0 |
| P04 | InFlight=16 | AsyncPromise | 133 | 0 | -133 | 0 / 0 |
| P04 | InFlight=16 | PlainTask | 133 | 152 | +19 | 0 / 0 |
| P04 | InFlight=16 | PromiseAsValueTask | 133 | 0 | -133 | 0 / 0 |
| P04 | InFlight=16 | PromiseFlowingContext | 133 | 0 | -133 | 0 / 0 |
| P05 | Deliveries=16 | PromiseAsValueTask | 410 | 144 | -266 | 0 / 0 |
| P05 | Deliveries=16 | PromiseFlowingContext | 410 | 144 | -266 | 0 / 0 |
| P06 | Waiters=15 | Semaphore | 1 | 1,321 | +1,320 | 0 / 0 |

### Rows that need the owner's attention most

Every arm with micro.py verdict **slower**, or advice **launch modes: owner decides**, **owner decides**, **measure
again** or **oversubscribed**. There is no "not measured" and no "oversubscribed" row. Columns as in the full table below.

| Item | Case | Arm | Audit | Control ns | Arm ns | Ratio (median) | Ratio range | Ahead /10 | Sign p (2-sided) | Label (9/10 and 5%) | micro.py | micro.py advice | B/op control -> arm | CV max C / A | Round spread C / A | micro.py modes | Spread flag |
|---|---|---|---|---:|---:|---:|---|---:|---:|---|---|---|---|---|---|---|---|
| I01 | Bytes=256 | Envelope | new | 8,093 | 24,468 | 3.023 | 2.102-3.059 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.7% / 0.4% | 1.464 / 1.012 | - | C |
| I01 | Bytes=4096 | Envelope | new | 25,033 | 43,484 | 1.736 | 1.351-1.787 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.4% / 0.4% | 1.324 / 1.017 | - | C |
| I02 | one case | WolverineNative | new | 20,197 | 23,760 | 1.173 | 1.151-1.230 | 0 | 0.0020 | slower shown | slower | drop | 98,304 | 1.3% / 0.8% | 1.068 / 1.031 | - | C |
| I03 | one case | WolverineNative | new | 56.2 | 69.3 | 1.236 | 0.988-1.392 | 1 | 0.0215 | slower shown | slower | launch modes: owner decides | 920 | 1.8% / 4.7% | 1.221 / 1.164 | C | C |
| I04 | one case | MassTransit | new | 13.7 | 17.8 | 1.310 | 1.149-1.414 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.8% / 0.8% | 1.139 / 1.091 | - | CA |
| I05 | one case | MassTransit | new | 29.9 | 38.5 | 1.290 | 1.260-1.362 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.5% / 0.6% | 1.051 / 1.060 | - | CA |
| I06 | one case | WolverineNative | new | 56.8 | 82.2 | 1.454 | 1.397-1.591 | 0 | 0.0020 | slower shown | slower | drop | 328 | 1.2% / 5.1% | 1.055 / 1.116 | - | C |
| M07 | one case | Sequential | applied | 4,646 | 4,563 | 0.980 | 0.897-1.033 | 7 | 0.3438 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.3% / 0.3% | 1.090 / 1.105 | A | CA |
| M10 | one case | FetchOnce | applied | 10,277 | 8,674 | 0.871 | 0.607-1.265 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.3% / 0.2% | 1.478 / 1.436 | CA | CA |
| M12 | one case | CappedAndTracked | follow-up | 18,377 | 23,109 | 1.257 | 1.251-1.261 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.3% / 0.3% | 1.002 / 1.007 | - | - |
| M15 | one case | ValueRows | follow-up | 7,460 | 6,428 | 0.862 | 0.833-0.902 | 10 | 0.0020 | faster shown | faster | owner decides | 131,288 -> 139,352 (+8,064) | 4.0% / 2.9% | 1.026 / 1.060 | - | - |
| M16 | one case | ValuesWithWriteBack | follow-up | 157.1 | 267.0 | 1.700 | 1.615-1.736 | 0 | 0.0020 | slower shown | slower | owner decides | 816 -> 808 (-8) | 1.0% / 1.3% | 1.054 / 1.037 | - | C |
| M18 | one case | SkipInit | applied | 375.1 | 373.9 | 0.996 | 0.847-1.000 | 10 | 0.0020 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.3% / 0.3% | 1.177 / 1.004 | C | C |
| M19 | one case | Blocked | left out | 375.1 | 1,113 | 2.965 | 2.362-2.977 | 0 | 0.0020 | slower shown | slower | stays left out | 0 | 0.3% / 5.4% | 1.176 / 1.074 | - | C |
| M19 | one case | Forced | left out | 375.1 | 375.2 | 1.000 | 0.852-1.175 | 3 | 0.3438 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.3% / 0.3% | 1.176 / 1.176 | CA | CA |
| M22 | one case | MonotonicRandom | left out | 26,873 | 30,582 | 1.138 | 1.128-1.191 | 0 | 0.0020 | slower shown | slower | stays left out | 0 | 0.9% / 0.1% | 1.009 / 1.049 | - | - |
| M24 | one case | OutValues | left out | 1,126 | 1,125 | 0.999 | 0.994-1.132 | 6 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.9% / 0.6% | 1.007 / 1.138 | A | A |
| N09 | one case | ThreadSlot | new | 82.4 | 78.2 | 0.964 | 0.871-1.144 | 9 | 0.0215 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.5% / 0.5% | 1.133 / 1.213 | CA | CA |
| N22 | one case | Selector | new | 7,198 | 7,116 | 0.980 | 0.864-1.144 | 7 | 0.3438 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.9% / 3.7% | 1.157 / 1.186 | C | C |
| N23 | one case | WhenAny | new | 37.0 | 145.5 | 3.919 | 3.869-4.241 | 0 | 0.0020 | slower shown | slower | drop | 192 -> 400 (+208) | 1.3% / 1.5% | 1.021 / 1.102 | - | A |
| N24 | Stream=Skewed | AlternateOff | applied | 17,418 | 17,622 | 1.012 | 0.959-1.088 | 4 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 253,096 | 2.0% / 2.4% | 1.080 / 1.114 | C | C |
| N26 | Tasks=4, Hold=Yield | Semaphore | informational | 1,101,929 | 1,164,300 | 1.056 | 1.031-1.130 | 0 | 0.0020 | slower shown | slower | informational: the owner's decision stands | 680 -> 385,153 (+384,473) | 7.9% / 6.8% | 1.094 / 1.041 | - | - |
| P01 | InFlight=1, Pending=False | AsyncPromise | new | 19.2 | 21.6 | 1.123 | 0.627-1.528 | 5 | 1.0000 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 1.1% | 1.546 / 1.603 | CA | CA |
| P01 | InFlight=1, Pending=False | DefaultValueTask | new | 19.2 | 19.1 | 0.987 | 0.647-1.165 | 6 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.2% | 1.546 / 1.203 | CA | CA |
| P01 | InFlight=1, Pending=False | PlainTask | new | 19.2 | 15.9 | 0.816 | 0.534-1.398 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.7% | 1.546 / 1.806 | CA | CA |
| P01 | InFlight=1, Pending=False | PromiseAsValueTask | new | 19.2 | 17.6 | 0.911 | 0.628-0.965 | 10 | 0.0020 | faster shown | faster | launch modes: owner decides | 0 | 0.4% / 0.8% | 1.546 / 1.073 | C | CA |
| P01 | InFlight=1, Pending=False | PromiseFlowingContext | new | 19.2 | 18.9 | 0.982 | 0.644-1.003 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.2% | 1.546 / 1.024 | C | C |
| P01 | InFlight=1, Pending=True | AsyncPromise | new | 44.4 | 44.8 | 1.025 | 0.965-1.101 | 3 | 0.3438 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.5% | 1.066 / 1.104 | A | CA |
| P01 | InFlight=1, Pending=True | DefaultValueTask | new | 44.4 | 51.0 | 1.148 | 1.093-1.259 | 0 | 0.0020 | slower shown | slower | drop | 0 -> 152 (+152) | 0.4% / 0.8% | 1.066 / 1.110 | - | CA |
| P01 | InFlight=1, Pending=True | PlainTask | new | 44.4 | 51.9 | 1.168 | 1.122-1.353 | 0 | 0.0020 | slower shown | slower | drop | 0 -> 152 (+152) | 0.4% / 1.2% | 1.066 / 1.158 | - | CA |
| P01 | InFlight=1, Pending=True | PromiseAsValueTask | new | 44.4 | 61.4 | 1.369 | 1.326-1.624 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.4% / 0.3% | 1.066 / 1.174 | - | CA |
| P01 | InFlight=1, Pending=True | PromiseFlowingContext | new | 44.4 | 51.0 | 1.131 | 1.105-1.421 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.4% / 0.4% | 1.066 / 1.269 | - | CA |
| P01 | InFlight=16, Pending=False | AsyncPromise | new | 15.0 | 13.5 | 0.926 | 0.595-1.667 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.2% | 1.628 / 1.855 | CA | CA |
| P01 | InFlight=16, Pending=False | DefaultValueTask | new | 15.0 | 14.1 | 0.963 | 0.615-1.404 | 7 | 0.3438 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.3% | 1.628 / 1.527 | CA | CA |
| P01 | InFlight=16, Pending=False | PlainTask | new | 15.0 | 15.7 | 1.058 | 0.671-1.126 | 4 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.4% | 1.628 / 1.115 | CA | CA |
| P01 | InFlight=16, Pending=False | PromiseAsValueTask | new | 15.0 | 13.5 | 0.950 | 0.596-1.434 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.3% | 1.628 / 1.578 | CA | CA |
| P01 | InFlight=16, Pending=False | PromiseFlowingContext | new | 15.0 | 13.7 | 0.933 | 0.594-1.006 | 9 | 0.0215 | faster shown | faster | launch modes: owner decides | 0 | 0.4% / 0.3% | 1.628 / 1.083 | CA | CA |
| P01 | InFlight=16, Pending=True | AsyncPromise | new | 53.3 | 47.1 | 0.888 | 0.814-1.115 | 9 | 0.0215 | faster shown | faster | launch modes: owner decides | 133 -> 0 (-133) | 0.9% / 0.2% | 1.124 / 1.240 | CA | CA |
| P01 | InFlight=16, Pending=True | DefaultValueTask | new | 53.3 | 52.4 | 0.986 | 0.915-1.070 | 9 | 0.0215 | no difference shown on this host | no difference shown | launch modes: owner decides | 133 -> 152 (+19) | 0.9% / 1.3% | 1.124 / 1.069 | C | CA |
| P01 | InFlight=16, Pending=True | PlainTask | new | 53.3 | 52.7 | 1.003 | 0.896-1.097 | 4 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 133 -> 152 (+19) | 0.9% / 2.5% | 1.124 / 1.111 | C | C |
| P01 | InFlight=16, Pending=True | PromiseAsValueTask | new | 53.3 | 60.2 | 1.146 | 1.039-1.385 | 0 | 0.0020 | slower shown | slower | launch modes: owner decides | 133 -> 0 (-133) | 0.9% / 0.3% | 1.124 / 1.218 | CA | CA |
| P01 | InFlight=16, Pending=True | PromiseFlowingContext | new | 53.3 | 48.9 | 0.916 | 0.846-1.072 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 133 -> 0 (-133) | 0.9% / 0.4% | 1.124 / 1.168 | CA | CA |
| P01 | InFlight=64, Pending=False | AsyncPromise | new | 14.2 | 13.7 | 0.962 | 0.542-1.500 | 9 | 0.0215 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.2% / 0.2% | 1.776 / 1.562 | CA | CA |
| P01 | InFlight=64, Pending=False | DefaultValueTask | new | 14.2 | 14.7 | 1.006 | 0.569-1.112 | 4 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.2% / 0.4% | 1.776 / 1.119 | CA | CA |
| P01 | InFlight=64, Pending=False | PlainTask | new | 14.2 | 16.4 | 1.154 | 0.612-1.540 | 1 | 0.0215 | slower shown | slower | launch modes: owner decides | 0 | 0.2% / 0.3% | 1.776 / 1.559 | CA | CA |
| P01 | InFlight=64, Pending=False | PromiseAsValueTask | new | 14.2 | 13.7 | 0.969 | 0.562-1.209 | 9 | 0.0215 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.2% / 0.3% | 1.776 / 1.361 | CA | CA |
| P01 | InFlight=64, Pending=False | PromiseFlowingContext | new | 14.2 | 13.8 | 0.978 | 0.925-1.030 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.2% / 0.2% | 1.776 / 1.864 | CA | CA |
| P01 | InFlight=64, Pending=True | DefaultValueTask | new | 53.0 | 52.2 | 0.985 | 0.867-1.005 | 9 | 0.0215 | no difference shown on this host | no difference shown | launch modes: owner decides | 147 -> 152 (+5) | 1.1% / 0.9% | 1.164 / 1.035 | C | C |
| P01 | InFlight=64, Pending=True | PlainTask | new | 53.0 | 52.3 | 0.989 | 0.826-1.139 | 6 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 147 -> 152 (+5) | 1.1% / 1.5% | 1.164 / 1.199 | CA | CA |
| P01 | InFlight=64, Pending=True | PromiseAsValueTask | new | 53.0 | 60.7 | 1.137 | 0.976-1.382 | 1 | 0.0215 | slower shown | slower | launch modes: owner decides | 147 -> 0 (-147) | 1.1% / 0.3% | 1.164 / 1.219 | CA | CA |
| P02 | one case | CancelationSourceToBcl | new | 36.8 | 299.2 | 8.146 | 7.871-8.304 | 0 | 0.0020 | slower shown | slower | drop | 0 -> 86 (+86) | 0.5% / 2.0% | 1.042 / 1.031 | - | - |
| P02 | one case | ProtoTokenOnly | new | 36.8 | 150.1 | 4.082 | 3.966-4.173 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.5% / 0.3% | 1.042 / 1.026 | - | - |
| P03 | LockPending=False | PromiseFlowingContext | new | 94.1 | 110.4 | 1.175 | 1.067-1.283 | 0 | 0.0020 | slower shown | slower | owner decides | 280 -> 0 (-280) | 0.8% / 2.9% | 1.147 / 1.096 | - | C |
| P03 | LockPending=False | PromiseInnerLayer | new | 94.1 | 99.1 | 1.034 | 0.951-1.110 | 2 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 280 -> 210 (-70) | 0.8% / 0.8% | 1.147 / 1.101 | CA | CA |
| P03 | LockPending=False | PromiseLayers | new | 94.1 | 101.9 | 1.089 | 1.008-1.136 | 0 | 0.0020 | slower shown | slower | launch modes: owner decides | 280 -> 0 (-280) | 0.8% / 0.3% | 1.147 / 1.142 | CA | CA |
| P03 | LockPending=True | PromiseFlowingContext | new | 114.3 | 129.5 | 1.125 | 1.086-1.240 | 0 | 0.0020 | slower shown | slower | owner decides | 280 -> 0 (-280) | 1.3% / 0.5% | 1.063 / 1.127 | - | CA |
| P03 | LockPending=True | PromiseLayers | new | 114.3 | 119.6 | 1.049 | 0.986-1.191 | 2 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 280 -> 0 (-280) | 1.3% / 0.4% | 1.063 / 1.159 | A | CA |
| P04 | InFlight=16 | PlainTask | new | 83.9 | 81.8 | 0.973 | 0.875-1.097 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 133 -> 152 (+19) | 4.3% / 0.5% | 1.147 / 1.136 | A | A |
| P04 | InFlight=16 | PromiseAsValueTask | new | 83.9 | 91.9 | 1.106 | 1.043-1.225 | 0 | 0.0020 | slower shown | slower | launch modes: owner decides | 133 -> 0 (-133) | 4.3% / 1.1% | 1.147 / 1.112 | A | A |
| P05 | Deliveries=1 | PromiseAsValueTask | new | 149.3 | 171.5 | 1.170 | 1.111-1.211 | 0 | 0.0020 | slower shown | slower | drop | 144 | 1.2% / 0.8% | 1.065 / 1.092 | - | CA |
| P05 | Deliveries=1 | PromiseFlowingContext | new | 149.3 | 184.7 | 1.253 | 1.192-1.311 | 0 | 0.0020 | slower shown | slower | drop | 144 | 1.2% / 1.7% | 1.065 / 1.090 | - | CA |
| P05 | Deliveries=16 | PromiseAsValueTask | new | 152.1 | 165.7 | 1.094 | 1.062-1.204 | 0 | 0.0020 | slower shown | slower | owner decides | 410 -> 144 (-266) | 1.0% / 5.2% | 1.034 / 1.127 | - | - |
| P05 | Deliveries=16 | PromiseFlowingContext | new | 152.1 | 178.9 | 1.183 | 1.143-1.213 | 0 | 0.0020 | slower shown | slower | owner decides | 410 -> 144 (-266) | 1.0% / 1.6% | 1.034 / 1.067 | - | A |
| P06 | Waiters=15 | Semaphore | new | 1,018 | 497.4 | 0.488 | 0.484-0.494 | 10 | 0.0020 | faster shown | faster | owner decides | 1 -> 1,321 (+1,320) | 0.4% / 2.5% | 1.018 / 1.015 | - | - |

Notes on these rows (numbers from the table):
- **M12 CappedAndTracked**: 18.4 µs to 23.1 µs, ratio 1.257 (1.251 to 1.261), behind in 10 of 10, both arms very steady
  (CV max 0.3%, spread 1.002 / 1.007). Allocation 0 B both. The cleanest "slower" in the run.
- **M16 ValuesWithWriteBack**: 157 ns to 267 ns, ratio 1.700 (1.615 to 1.736), behind 10 of 10; allocation 816 -> 808 B
  (-8 B). micro.py advises "owner decides" (time against memory).
- **M15 ValueRows**: faster (ratio 0.862, 10 of 10) but allocates 131,288 -> 139,352 B (+8,064 B); micro.py "owner decides".
- **M19 Blocked** (2.97x, the inlining blocked on purpose) and **M22 MonotonicRandom** (1.138): slower, both "stays left out".
- **N23 WhenAny**: 37.0 ns to 145.5 ns (3.92x), 192 -> 400 B. **N26 Semaphore** Tasks=8 Hold=Yield is the one N26 slower case
  (informational item); N26 Tasks=4 and 8 with Hold=Yield allocate about +384.5 KB per operation against the DotNext lock.
- **I01 to I06**: all slower (interop wire formats against plain; these are costs of a feature, not candidate changes).
  I01 Envelope 3.02x at 256 B and 1.74x at 4096 B. I03's control has a speed mode (round 5 at 67.9 ns against about 56 ns).
- **P01, P02, P03, P04, P05**: slower arms and launch-mode arms; see "P01 is not resolvable on this host" below.
- **Launch modes, no verdict possible**: M07 Sequential (ratio 0.980, 0.897 to 1.033, 7 of 10), M10 FetchOnce (0.871,
  0.607 to 1.265, 8 of 10; Control rounds 9,755 to 14,418 ns, FetchOnce 8,603 to 12,352 ns), M18 SkipInit (0.996,
  10 of 10 but below 5%; Control rounds sit at 375 or 440 ns), M19 Forced (1.000, 0.852 to 1.175), M24 OutValues (0.999,
  one round at 1,279 ns), N09 ThreadSlot (0.964, 0.871 to 1.144, 9 of 10), N22 Selector (0.980, 0.864 to 1.144),
  N24 Skewed AlternateOff (1.012, 0.959 to 1.088), I03 (above).

**P01 is not resolvable on this host.** Its per-operation times are 14 to 29 ns and every arm, including the A/A arm,
sits in one of two modes per process (for example InFlight=1, Pending=False: Control rounds 19 or 23 to 29 ns, ControlAgain
19 ns except round 10 at 28 ns). The A/A ratios of P01 range from 0.569 to 1.442; the round spread of P01's controls is
1.07 to 1.78 with CV below 1% inside each process. micro.py's item verdict for P01 is "faster" (from arms such as
PromiseAsValueTask InFlight=1 Pending=False, 0.911, 10 of 10, or PromiseFlowingContext InFlight=16 Pending=False, 0.933,
9 of 10), but the A/A arm of the same cases moves by more than that. Its allocation differences are exact (see the table).

### Nanobenchmark zone

No micro arm has a median below 3 ns. The smallest are N03 Count=1 (control 6.9 ns, ClearUsed 3.9 ns), N02 BulkCopy
(18.0 ns), N19 BoundOnly (13.2 ns), N20 CompareExchange (13.8 ns), N23 NoToken (10.2 ns) and P01 (14 to 29 ns). These sit
above the method's floor but N03 Count=1 at 3.9 ns is close to it (the overhead evaluation was off, so BenchmarkDotNet's own
call cost, under 1 ns, is inside the 3.9 ns).

### U-items (one line per item; the full arm list is in the headline column)

| U | Item | Audit | micro.py item verdict | Arms | Faster shown | Slower shown | Alloc changed | Headline |
|---|---|---|---|---:|---:|---:|---:|---|
| U2 | M01 | applied | faster | 1 | 1 | 0 | 0 | GetId: x0.664 (0.623-0.668), ahead 10/10, 0 B, faster shown; micro.py faster / keep |
| U2 | M02 | applied | faster | 2 | 2 | 0 | 0 | DirectRead: x0.083 (0.081-0.089), ahead 10/10, 0 B, faster shown; micro.py faster / apply | InlineArray: x0.081 (0.078-0.110), ahead 10/10, 0 B, faster shown; micro.py faster / keep |
| U2 | M04 | applied | faster | 1 | 1 | 0 | 0 | Packed: x0.933 (0.932-0.955), ahead 10/10, 0 B, faster shown; micro.py faster / keep |
| U2 | M05 | applied | faster | 1 | 1 | 0 | 0 | InlineHolders: x0.837 (0.823-0.839), ahead 10/10, 0 B, faster shown; micro.py faster / keep |
| U2 | M06 | applied | no difference shown | 1 | 0 | 0 | 0 | RefReadonly: x0.983 (0.981-0.986), ahead 10/10, 0 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better |
| U2 | M07 | applied | no difference shown | 1 | 0 | 0 | 0 | Sequential: x0.980 (0.897-1.033), ahead 7/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides |
| U2 | M08 | applied | faster | 1 | 1 | 0 | 0 | CompareTo: x0.107 (0.098-0.108), ahead 10/10, 0 B, faster shown; micro.py faster / keep |
| U2 | M09 | applied | no difference shown | 1 | 0 | 0 | 0 | SkipInit: x0.987 (0.945-1.022), ahead 7/10, 0 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better |
| U2 | M10 | applied | no difference shown | 1 | 0 | 0 | 0 | FetchOnce: x0.871 (0.607-1.265), ahead 8/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides |
| U2 | M18 | applied | no difference shown | 1 | 0 | 0 | 0 | SkipInit: x0.996 (0.847-1.000), ahead 10/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides |
| U2 | M20 | applied | faster | 1 | 1 | 0 | 0 | Packed: x0.944 (0.918-0.962), ahead 10/10, 0 B, faster shown; micro.py faster / keep |
| U2 | M21 | applied | faster | 3 | 3 | 0 | 0 | CopyThenIndexOf: x0.711 (0.706-0.725), ahead 10/10, 0 B, faster shown; micro.py faster / keep | SpanIndexOf: x0.653 (0.646-0.665), ahead 10/10, 0 B, faster shown; micro.py faster / apply | Vector128Compare: x0.858 (0.845-0.860), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U2 | N01 | applied | faster | 4 | 2 | 0 | 0 | GuardedMergeWalk [Order=InBatchOrder]: x0.040 (0.039-0.040), ahead 10/10, 0 B, faster shown; micro.py faster / keep | MergeWalk [Order=InBatchOrder]: x0.036 (0.035-0.036), ahead 10/10, 0 B, faster shown; micro.py faster / apply | GuardedMergeWalk [Order=Shuffled]: x0.982 (0.948-1.017), ahead 8/10, 0 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better | MergeWalk [Order=Shuffled]: x1.019 (0.999-1.063), ahead 1/10, 0 B, no difference shown on this host; micro.py no difference shown / drop, or measure on a quieter host |
| U2 | N24 | applied | faster | 12 | 6 | 0 | 4 | Alternate [Stream=Alternating]: x0.297 (0.294-0.345), ahead 10/10, 1,335,296 -> 0 B, faster shown; micro.py faster / keep | AlternateOff [Stream=Alternating]: x0.996 (0.962-1.015), ahead 6/10, 1,335,296 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better | Alternate [Stream=Burst]: x0.934 (0.912-0.983), ahead 10/10, 167,936 -> 110,048 B, faster shown; micro.py faster / keep | AlternateOff [Stream=Burst]: x0.935 (0.916-0.986), ahead 10/10, 167,936 B, faster shown; micro.py faster / keep | Alternate [Stream=Fixed]: x0.907 (0.886-0.940), ahead 10/10, 0 B, faster shown; micro.py faster / keep | AlternateOff [Stream=Fixed]: x0.906 (0.884-0.933), ahead 10/10, 0 B, faster shown; micro.py faster / keep | Alternate [Stream=Jitter]: x0.985 (0.958-1.017), ahead 8/10, 1,050,016 -> 1,044,888 B, no difference shown on this host; micro.py no difference shown / keep | AlternateOff [Stream=Jitter]: x0.966 (0.933-0.999), ahead 10/10, 1,050,016 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better | Alternate [Stream=Rotating]: x1.015 (0.987-1.049), ahead 2/10, 1,246,696 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better | AlternateOff [Stream=Rotating]: x0.979 (0.939-1.024), ahead 9/10, 1,246,696 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better | Alternate [Stream=Skewed]: x0.912 (0.875-0.945), ahead 10/10, 253,096 -> 194,480 B, faster shown; micro.py faster / keep | AlternateOff [Stream=Skewed]: x1.012 (0.959-1.088), ahead 4/10, 253,096 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides |
| U3 | N23 | new | faster | 2 | 1 | 1 | 2 | NoToken: x0.275 (0.273-0.278), ahead 10/10, 192 -> 88 B, faster shown; micro.py faster / apply | WhenAny: x3.919 (3.869-4.241), ahead 0/10, 192 -> 400 B, slower shown; micro.py slower / drop |
| U3 | N24 | applied | faster | 12 | 6 | 0 | 4 | Alternate [Stream=Alternating]: x0.297 (0.294-0.345), ahead 10/10, 1,335,296 -> 0 B, faster shown; micro.py faster / keep | AlternateOff [Stream=Alternating]: x0.996 (0.962-1.015), ahead 6/10, 1,335,296 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better | Alternate [Stream=Burst]: x0.934 (0.912-0.983), ahead 10/10, 167,936 -> 110,048 B, faster shown; micro.py faster / keep | AlternateOff [Stream=Burst]: x0.935 (0.916-0.986), ahead 10/10, 167,936 B, faster shown; micro.py faster / keep | Alternate [Stream=Fixed]: x0.907 (0.886-0.940), ahead 10/10, 0 B, faster shown; micro.py faster / keep | AlternateOff [Stream=Fixed]: x0.906 (0.884-0.933), ahead 10/10, 0 B, faster shown; micro.py faster / keep | Alternate [Stream=Jitter]: x0.985 (0.958-1.017), ahead 8/10, 1,050,016 -> 1,044,888 B, no difference shown on this host; micro.py no difference shown / keep | AlternateOff [Stream=Jitter]: x0.966 (0.933-0.999), ahead 10/10, 1,050,016 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better | Alternate [Stream=Rotating]: x1.015 (0.987-1.049), ahead 2/10, 1,246,696 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better | AlternateOff [Stream=Rotating]: x0.979 (0.939-1.024), ahead 9/10, 1,246,696 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better | Alternate [Stream=Skewed]: x0.912 (0.875-0.945), ahead 10/10, 253,096 -> 194,480 B, faster shown; micro.py faster / keep | AlternateOff [Stream=Skewed]: x1.012 (0.959-1.088), ahead 4/10, 253,096 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides |
| U10 | N02 | new | faster | 1 | 1 | 0 | 0 | BulkCopy: x0.420 (0.412-0.422), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N03 | new | faster | 2 | 2 | 0 | 0 | ClearUsed [Count=1]: x0.563 (0.557-0.604), ahead 10/10, 0 B, faster shown; micro.py faster / apply | ClearUsed [Count=100]: x0.887 (0.873-0.901), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N04 | new | faster | 1 | 1 | 0 | 0 | FetchWhenRead: x0.217 (0.131-0.237), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N05 | new | faster | 2 | 2 | 0 | 0 | ReserveOnce [PayloadBytes=512]: x0.639 (0.625-0.646), ahead 10/10, 64 B, faster shown; micro.py faster / apply | ReserveOnce [PayloadBytes=8192]: x0.442 (0.430-0.449), ahead 10/10, 64 B, faster shown; micro.py faster / apply |
| U10 | N06 | new | faster | 1 | 1 | 0 | 0 | SwitchOnFormat: x0.238 (0.235-0.241), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N07 | new | faster | 2 | 2 | 0 | 0 | TickArithmetic [NowPerId=False]: x0.570 (0.569-0.601), ahead 10/10, 0 B, faster shown; micro.py faster / apply | TickArithmetic [NowPerId=True]: x0.593 (0.592-0.601), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N08 | new | faster | 1 | 1 | 0 | 0 | GenericStatic: x0.461 (0.444-0.487), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N09 | new | no difference shown | 1 | 0 | 0 | 0 | ThreadSlot: x0.964 (0.871-1.144), ahead 9/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides |
| U10 | N11 | new | faster | 1 | 1 | 0 | 0 | Hoisted: x0.557 (0.554-0.561), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N12 | new | faster | 1 | 1 | 0 | 0 | SharedInstants: x0.709 (0.708-0.709), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N13 | new | faster | 1 | 1 | 0 | 0 | PendingFlag: x0.021 (0.021-0.021), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N14 | new | faster | 1 | 1 | 0 | 1 | WaiterIsThePublish: x0.229 (0.207-0.296), ahead 10/10, 272,456 -> 72 B, faster shown; micro.py faster / apply |
| U10 | N15 | new | faster | 1 | 1 | 0 | 1 | Merged: x0.555 (0.538-0.632), ahead 10/10, 552,008 -> 279,624 B, faster shown; micro.py faster / apply |
| U10 | N16 | new | faster | 1 | 1 | 0 | 0 | SlotList: x0.872 (0.871-0.874), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N17 | new | faster | 1 | 1 | 0 | 0 | CountThenCheck: x0.430 (0.430-0.431), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N18 | new | faster | 1 | 1 | 0 | 0 | SequenceRing: x0.395 (0.361-0.419), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N19 | new | faster | 1 | 1 | 0 | 0 | BoundOnly: x0.013 (0.013-0.015), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N20 | new | faster | 1 | 1 | 0 | 1 | CompareExchange: x0.270 (0.269-0.271), ahead 10/10, 128 -> 40 B, faster shown; micro.py faster / apply |
| U10 | N21 | new | faster | 2 | 1 | 0 | 0 | KeptUpperBound [Count=1]: x1.044 (1.041-1.047), ahead 0/10, 0 B, no difference shown on this host; micro.py no difference shown / drop, or measure on a quieter host | KeptUpperBound [Count=128]: x0.031 (0.031-0.032), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N22 | new | no difference shown | 1 | 0 | 0 | 0 | Selector: x0.980 (0.864-1.144), ahead 7/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides |
| U10 | N23 | new | faster | 2 | 1 | 1 | 2 | NoToken: x0.275 (0.273-0.278), ahead 10/10, 192 -> 88 B, faster shown; micro.py faster / apply | WhenAny: x3.919 (3.869-4.241), ahead 0/10, 192 -> 400 B, slower shown; micro.py slower / drop |
| U10 | N25 | new | faster | 4 | 4 | 0 | 0 | CountThenCheck [Threads=1]: x0.262 (0.262-0.266), ahead 10/10, 0 B, faster shown; micro.py faster / uncontended cost only | CountThenCheck [Threads=2]: x0.177 (0.153-0.193), ahead 10/10, 0 B, faster shown; micro.py faster / apply | CountThenCheck [Threads=4]: x0.093 (0.082-0.100), ahead 10/10, 0 B, faster shown; micro.py faster / apply | CountThenCheck [Threads=8]: x0.091 (0.084-0.095), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| U10 | N26 | informational | faster | 6 | 3 | 1 | 3 | Semaphore [Tasks=1, Hold=Sync]: x0.645 (0.638-0.647), ahead 10/10, 0 B, faster shown; micro.py faster / informational: the owner's decision stands | Semaphore [Tasks=1, Hold=Yield]: x0.988 (0.952-1.013), ahead 7/10, 200 -> 192 B, no difference shown on this host; micro.py no difference shown / informational: the owner's decision stands | Semaphore [Tasks=4, Hold=Sync]: x0.634 (0.583-0.645), ahead 10/10, 72 B, faster shown; micro.py faster / informational: the owner's decision stands | Semaphore [Tasks=4, Hold=Yield]: x1.056 (1.031-1.130), ahead 0/10, 680 -> 385,153 B, slower shown; micro.py slower / informational: the owner's decision stands | Semaphore [Tasks=8, Hold=Sync]: x0.638 (0.636-0.646), ahead 10/10, 72 B, faster shown; micro.py faster / informational: the owner's decision stands | Semaphore [Tasks=8, Hold=Yield]: x1.044 (1.014-1.093), ahead 0/10, 1,224 -> 385,756 B, no difference shown on this host; micro.py no difference shown / informational: the owner's decision stands |
| U11 | I01 | new | slower | 2 | 0 | 2 | 0 | Envelope [Bytes=256]: x3.023 (2.102-3.059), ahead 0/10, 0 B, slower shown; micro.py slower / drop | Envelope [Bytes=4096]: x1.736 (1.351-1.787), ahead 0/10, 0 B, slower shown; micro.py slower / drop |
| U11 | I02 | new | slower | 1 | 0 | 1 | 0 | WolverineNative: x1.173 (1.151-1.230), ahead 0/10, 98,304 B, slower shown; micro.py slower / drop |
| U11 | I03 | new | slower | 1 | 0 | 1 | 0 | WolverineNative: x1.236 (0.988-1.392), ahead 1/10, 920 B, slower shown; micro.py slower / launch modes: owner decides |
| U11 | I04 | new | slower | 1 | 0 | 1 | 0 | MassTransit: x1.310 (1.149-1.414), ahead 0/10, 0 B, slower shown; micro.py slower / drop |
| U11 | I05 | new | slower | 1 | 0 | 1 | 0 | MassTransit: x1.290 (1.260-1.362), ahead 0/10, 0 B, slower shown; micro.py slower / drop |
| U11 | I06 | new | slower | 1 | 0 | 1 | 0 | WolverineNative: x1.454 (1.397-1.591), ahead 0/10, 328 B, slower shown; micro.py slower / drop |
| P (ProtoPromise, no U-item) | P01 | new | faster | 30 | 5 | 7 | 12 | AsyncPromise [InFlight=1, Pending=False]: x1.123 (0.627-1.528), ahead 5/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | DefaultValueTask [InFlight=1, Pending=False]: x0.987 (0.647-1.165), ahead 6/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | PlainTask [InFlight=1, Pending=False]: x0.816 (0.534-1.398), ahead 8/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | PromiseAsValueTask [InFlight=1, Pending=False]: x0.911 (0.628-0.965), ahead 10/10, 0 B, faster shown; micro.py faster / launch modes: owner decides | PromiseFlowingContext [InFlight=1, Pending=False]: x0.982 (0.644-1.003), ahead 8/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | AsyncPromise [InFlight=1, Pending=True]: x1.025 (0.965-1.101), ahead 3/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | DefaultValueTask [InFlight=1, Pending=True]: x1.148 (1.093-1.259), ahead 0/10, 0 -> 152 B, slower shown; micro.py slower / drop | PlainTask [InFlight=1, Pending=True]: x1.168 (1.122-1.353), ahead 0/10, 0 -> 152 B, slower shown; micro.py slower / drop | PromiseAsValueTask [InFlight=1, Pending=True]: x1.369 (1.326-1.624), ahead 0/10, 0 B, slower shown; micro.py slower / drop | PromiseFlowingContext [InFlight=1, Pending=True]: x1.131 (1.105-1.421), ahead 0/10, 0 B, slower shown; micro.py slower / drop | AsyncPromise [InFlight=16, Pending=False]: x0.926 (0.595-1.667), ahead 8/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | DefaultValueTask [InFlight=16, Pending=False]: x0.963 (0.615-1.404), ahead 7/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | PlainTask [InFlight=16, Pending=False]: x1.058 (0.671-1.126), ahead 4/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | PromiseAsValueTask [InFlight=16, Pending=False]: x0.950 (0.596-1.434), ahead 8/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | PromiseFlowingContext [InFlight=16, Pending=False]: x0.933 (0.594-1.006), ahead 9/10, 0 B, faster shown; micro.py faster / launch modes: owner decides | AsyncPromise [InFlight=16, Pending=True]: x0.888 (0.814-1.115), ahead 9/10, 133 -> 0 B, faster shown; micro.py faster / launch modes: owner decides | DefaultValueTask [InFlight=16, Pending=True]: x0.986 (0.915-1.070), ahead 9/10, 133 -> 152 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | PlainTask [InFlight=16, Pending=True]: x1.003 (0.896-1.097), ahead 4/10, 133 -> 152 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | PromiseAsValueTask [InFlight=16, Pending=True]: x1.146 (1.039-1.385), ahead 0/10, 133 -> 0 B, slower shown; micro.py slower / launch modes: owner decides | PromiseFlowingContext [InFlight=16, Pending=True]: x0.916 (0.846-1.072), ahead 8/10, 133 -> 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | AsyncPromise [InFlight=64, Pending=False]: x0.962 (0.542-1.500), ahead 9/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | DefaultValueTask [InFlight=64, Pending=False]: x1.006 (0.569-1.112), ahead 4/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | PlainTask [InFlight=64, Pending=False]: x1.154 (0.612-1.540), ahead 1/10, 0 B, slower shown; micro.py slower / launch modes: owner decides | PromiseAsValueTask [InFlight=64, Pending=False]: x0.969 (0.562-1.209), ahead 9/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | PromiseFlowingContext [InFlight=64, Pending=False]: x0.978 (0.925-1.030), ahead 8/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | AsyncPromise [InFlight=64, Pending=True]: x0.881 (0.771-0.897), ahead 10/10, 147 -> 0 B, faster shown; micro.py faster / apply | DefaultValueTask [InFlight=64, Pending=True]: x0.985 (0.867-1.005), ahead 9/10, 147 -> 152 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | PlainTask [InFlight=64, Pending=True]: x0.989 (0.826-1.139), ahead 6/10, 147 -> 152 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | PromiseAsValueTask [InFlight=64, Pending=True]: x1.137 (0.976-1.382), ahead 1/10, 147 -> 0 B, slower shown; micro.py slower / launch modes: owner decides | PromiseFlowingContext [InFlight=64, Pending=True]: x0.915 (0.801-0.928), ahead 10/10, 147 -> 0 B, faster shown; micro.py faster / apply |
| P (ProtoPromise, no U-item) | P02 | new | slower | 2 | 0 | 2 | 1 | CancelationSourceToBcl: x8.146 (7.871-8.304), ahead 0/10, 0 -> 86 B, slower shown; micro.py slower / drop | ProtoTokenOnly: x4.082 (3.966-4.173), ahead 0/10, 0 B, slower shown; micro.py slower / drop |
| P (ProtoPromise, no U-item) | P03 | new | no difference shown | 6 | 0 | 3 | 6 | PromiseFlowingContext [LockPending=False]: x1.175 (1.067-1.283), ahead 0/10, 280 -> 0 B, slower shown; micro.py slower / owner decides | PromiseInnerLayer [LockPending=False]: x1.034 (0.951-1.110), ahead 2/10, 280 -> 210 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | PromiseLayers [LockPending=False]: x1.089 (1.008-1.136), ahead 0/10, 280 -> 0 B, slower shown; micro.py slower / launch modes: owner decides | PromiseFlowingContext [LockPending=True]: x1.125 (1.086-1.240), ahead 0/10, 280 -> 0 B, slower shown; micro.py slower / owner decides | PromiseInnerLayer [LockPending=True]: x0.956 (0.924-1.007), ahead 8/10, 280 -> 210 B, no difference shown on this host; micro.py no difference shown / apply | PromiseLayers [LockPending=True]: x1.049 (0.986-1.191), ahead 2/10, 280 -> 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides |
| P (ProtoPromise, no U-item) | P04 | new | no difference shown | 8 | 0 | 1 | 5 | AsyncPromise [InFlight=1]: x1.019 (0.936-1.213), ahead 2/10, 0 B, no difference shown on this host; micro.py no difference shown / drop, or measure on a quieter host | PlainTask [InFlight=1]: x1.087 (0.901-1.321), ahead 3/10, 0 -> 152 B, no difference shown on this host; micro.py no difference shown / drop | PromiseAsValueTask [InFlight=1]: x1.006 (0.965-1.183), ahead 3/10, 0 B, no difference shown on this host; micro.py no difference shown / drop, or measure on a quieter host | PromiseFlowingContext [InFlight=1]: x1.065 (0.898-1.102), ahead 2/10, 0 B, no difference shown on this host; micro.py no difference shown / drop, or measure on a quieter host | AsyncPromise [InFlight=16]: x0.960 (0.845-1.113), ahead 9/10, 133 -> 0 B, no difference shown on this host; micro.py no difference shown / apply | PlainTask [InFlight=16]: x0.973 (0.875-1.097), ahead 8/10, 133 -> 152 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides | PromiseAsValueTask [InFlight=16]: x1.106 (1.043-1.225), ahead 0/10, 133 -> 0 B, slower shown; micro.py slower / launch modes: owner decides | PromiseFlowingContext [InFlight=16]: x1.015 (0.989-1.159), ahead 2/10, 133 -> 0 B, no difference shown on this host; micro.py no difference shown / apply |
| P (ProtoPromise, no U-item) | P05 | new | slower | 4 | 0 | 4 | 2 | PromiseAsValueTask [Deliveries=1]: x1.170 (1.111-1.211), ahead 0/10, 144 B, slower shown; micro.py slower / drop | PromiseFlowingContext [Deliveries=1]: x1.253 (1.192-1.311), ahead 0/10, 144 B, slower shown; micro.py slower / drop | PromiseAsValueTask [Deliveries=16]: x1.094 (1.062-1.204), ahead 0/10, 410 -> 144 B, slower shown; micro.py slower / owner decides | PromiseFlowingContext [Deliveries=16]: x1.183 (1.143-1.213), ahead 0/10, 410 -> 144 B, slower shown; micro.py slower / owner decides |
| P (ProtoPromise, no U-item) | P06 | new | faster | 4 | 4 | 0 | 1 | ProtoPromiseAsyncLock [Waiters=0]: x0.529 (0.523-0.532), ahead 10/10, 1 B, faster shown; micro.py faster / apply | Semaphore [Waiters=0]: x0.665 (0.635-0.680), ahead 10/10, 1 B, faster shown; micro.py faster / apply | ProtoPromiseAsyncLock [Waiters=15]: x0.494 (0.490-0.498), ahead 10/10, 1 B, faster shown; micro.py faster / apply | Semaphore [Waiters=15]: x0.488 (0.484-0.494), ahead 10/10, 1 -> 1,321 B, faster shown; micro.py faster / owner decides |
| none (follow-up or left out M items) | M03 | follow-up | faster | 3 | 3 | 0 | 0 | ClearLiveOnly: x0.927 (0.852-0.933), ahead 10/10, 0 B, faster shown; micro.py faster / apply | WindowMasked: x0.930 (0.775-0.936), ahead 10/10, 0 B, faster shown; micro.py faster / apply | WindowSized: x0.933 (0.784-0.936), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| none (follow-up or left out M items) | M11 | follow-up | faster | 1 | 1 | 0 | 1 | Embedded: x0.649 (0.627-0.670), ahead 10/10, 4,096 -> 2,560 B, faster shown; micro.py faster / apply |
| none (follow-up or left out M items) | M12 | follow-up | slower | 1 | 0 | 1 | 0 | CappedAndTracked: x1.257 (1.251-1.261), ahead 0/10, 0 B, slower shown; micro.py slower / drop |
| none (follow-up or left out M items) | M13 | follow-up | no difference shown | 1 | 0 | 0 | 0 | ValueSlots: x1.031 (1.025-1.054), ahead 0/10, 0 B, no difference shown on this host; micro.py no difference shown / drop, or measure on a quieter host |
| none (follow-up or left out M items) | M14 | follow-up | faster | 1 | 1 | 0 | 1 | ValueEntries: x0.509 (0.496-0.523), ahead 10/10, 896 -> 0 B, faster shown; micro.py faster / apply |
| none (follow-up or left out M items) | M15 | follow-up | faster | 2 | 2 | 0 | 2 | Presized: x0.807 (0.755-0.831), ahead 10/10, 131,288 -> 129,128 B, faster shown; micro.py faster / apply | ValueRows: x0.862 (0.833-0.902), ahead 10/10, 131,288 -> 139,352 B, faster shown; micro.py faster / owner decides |
| none (follow-up or left out M items) | M16 | follow-up | slower | 1 | 0 | 1 | 1 | ValuesWithWriteBack: x1.700 (1.615-1.736), ahead 0/10, 816 -> 808 B, slower shown; micro.py slower / owner decides |
| none (follow-up or left out M items) | M17 | follow-up | faster | 1 | 1 | 0 | 1 | DirectUtf8: x0.596 (0.560-0.621), ahead 10/10, 4,504 -> 2,048 B, faster shown; micro.py faster / apply |
| none (follow-up or left out M items) | M19 | left out | no difference shown | 2 | 0 | 1 | 0 | Blocked: x2.965 (2.362-2.977), ahead 0/10, 0 B, slower shown; micro.py slower / stays left out | Forced: x1.000 (0.852-1.175), ahead 3/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides |
| none (follow-up or left out M items) | M22 | left out | no difference shown | 2 | 0 | 1 | 0 | MonotonicIncrement: x1.026 (0.992-1.064), ahead 5/10, 0 B, no difference shown on this host; micro.py no difference shown / stays left out | MonotonicRandom: x1.138 (1.128-1.191), ahead 0/10, 0 B, slower shown; micro.py slower / stays left out |
| none (follow-up or left out M items) | M23 | follow-up | faster | 2 | 2 | 0 | 0 | BulkIds: x0.121 (0.057-0.132), ahead 10/10, 0 B, faster shown; micro.py faster / apply | IdPerRow: x0.110 (0.053-0.132), ahead 10/10, 0 B, faster shown; micro.py faster / apply |
| none (follow-up or left out M items) | M24 | left out | no difference shown | 1 | 0 | 0 | 0 | OutValues: x0.999 (0.994-1.132), ahead 6/10, 0 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides |
| U4 | N24 | applied | faster | 2 | 1 | 0 | 1 | Alternate [Stream=Alternating]: x0.297 (0.294-0.345), ahead 10/10, 1,335,296 -> 0 B, faster shown; micro.py faster / keep | AlternateOff [Stream=Alternating]: x0.996 (0.962-1.015), ahead 6/10, 1,335,296 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better |
| U4 | N24 | applied | faster | 2 | 2 | 0 | 1 | Alternate [Stream=Burst]: x0.934 (0.912-0.983), ahead 10/10, 167,936 -> 110,048 B, faster shown; micro.py faster / keep | AlternateOff [Stream=Burst]: x0.935 (0.916-0.986), ahead 10/10, 167,936 B, faster shown; micro.py faster / keep |
| U4 | N24 | applied | faster | 2 | 2 | 0 | 0 | Alternate [Stream=Fixed]: x0.907 (0.886-0.940), ahead 10/10, 0 B, faster shown; micro.py faster / keep | AlternateOff [Stream=Fixed]: x0.906 (0.884-0.933), ahead 10/10, 0 B, faster shown; micro.py faster / keep |
| U4 | N24 | applied | faster | 2 | 0 | 0 | 1 | Alternate [Stream=Jitter]: x0.985 (0.958-1.017), ahead 8/10, 1,050,016 -> 1,044,888 B, no difference shown on this host; micro.py no difference shown / keep | AlternateOff [Stream=Jitter]: x0.966 (0.933-0.999), ahead 10/10, 1,050,016 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better |
| U4 | N24 | applied | faster | 2 | 0 | 0 | 0 | Alternate [Stream=Rotating]: x1.015 (0.987-1.049), ahead 2/10, 1,246,696 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better | AlternateOff [Stream=Rotating]: x0.979 (0.939-1.024), ahead 9/10, 1,246,696 B, no difference shown on this host; micro.py no difference shown / keep unless the old code reads better |
| U4 | N24 | applied | faster | 2 | 1 | 0 | 1 | Alternate [Stream=Skewed]: x0.912 (0.875-0.945), ahead 10/10, 253,096 -> 194,480 B, faster shown; micro.py faster / keep | AlternateOff [Stream=Skewed]: x1.012 (0.959-1.088), ahead 4/10, 253,096 B, no difference shown on this host; micro.py no difference shown / launch modes: owner decides |

U4 against the earlier lead: the round-2 handover (line 315; N24 default job, in process, one run on the workstation)
had Alternating control / Alternate / AlternateOff at 43.3 / 12.4 / 41.3 µs per 1,024 messages; R4 has 37.5 / 11.2 /
37.6 µs (medians of 10 rounds). The allocation is the same as then: Alternating 1,335,296 B to 0 B with the option on,
and AlternateOff equal to the control in every stream. Then Jitter and Rotating cost about 4% with the option on; in R4
Jitter Alternate is 0.985 (8 of 10 ahead) and Rotating Alternate 1.015 (ahead in 2 of 10): neither is shown on this host.

### Every item and arm

`Audit`: micro.py's per-arm decision (`applied`, `follow-up`, `new`, `left out`, `informational`; refinement arms of an
applied item count as `follow-up`; `A/A calibration` for `ControlAgain`). `micro.py modes`: C = Control, A = arm flagged by
micro.py's launch-mode rule. `Spread flag`: my looser flag (see Counts).

| Item | Case | Arm | Audit | Control ns | Arm ns | Ratio (median) | Ratio range | Ahead /10 | Sign p (2-sided) | Label (9/10 and 5%) | micro.py | micro.py advice | B/op control -> arm | CV max C / A | Round spread C / A | micro.py modes | Spread flag |
|---|---|---|---|---:|---:|---:|---|---:|---:|---|---|---|---|---|---|---|---|
| I01 | Bytes=256 | Envelope | new | 8,093 | 24,468 | 3.023 | 2.102-3.059 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.7% / 0.4% | 1.464 / 1.012 | - | C |
| I01 | Bytes=4096 | Envelope | new | 25,033 | 43,484 | 1.736 | 1.351-1.787 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.4% / 0.4% | 1.324 / 1.017 | - | C |
| I02 | one case | WolverineNative | new | 20,197 | 23,760 | 1.173 | 1.151-1.230 | 0 | 0.0020 | slower shown | slower | drop | 98,304 | 1.3% / 0.8% | 1.068 / 1.031 | - | C |
| I03 | one case | WolverineNative | new | 56.2 | 69.3 | 1.236 | 0.988-1.392 | 1 | 0.0215 | slower shown | slower | launch modes: owner decides | 920 | 1.8% / 4.7% | 1.221 / 1.164 | C | C |
| I04 | one case | MassTransit | new | 13.7 | 17.8 | 1.310 | 1.149-1.414 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.8% / 0.8% | 1.139 / 1.091 | - | CA |
| I05 | one case | MassTransit | new | 29.9 | 38.5 | 1.290 | 1.260-1.362 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.5% / 0.6% | 1.051 / 1.060 | - | CA |
| I06 | one case | WolverineNative | new | 56.8 | 82.2 | 1.454 | 1.397-1.591 | 0 | 0.0020 | slower shown | slower | drop | 328 | 1.2% / 5.1% | 1.055 / 1.116 | - | C |
| M01 | one case | GetId | applied | 878.1 | 583.2 | 0.664 | 0.623-0.668 | 10 | 0.0020 | faster shown | faster | keep | 0 | 0.5% / 0.7% | 1.067 / 1.007 | - | C |
| M02 | one case | DirectRead | follow-up | 3,994 | 332.6 | 0.083 | 0.081-0.089 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.3% / 1.2% | 1.002 / 1.092 | - | A |
| M02 | one case | InlineArray | applied | 3,994 | 323.2 | 0.081 | 0.078-0.110 | 10 | 0.0020 | faster shown | faster | keep | 0 | 0.3% / 0.4% | 1.002 / 1.415 | - | A |
| M03 | one case | ClearLiveOnly | follow-up | 1,792 | 1,665 | 0.927 | 0.852-0.933 | 10 | 0.0020 | faster shown | faster | apply | 0 | 1.0% / 0.5% | 1.096 / 1.005 | - | C |
| M03 | one case | WindowMasked | follow-up | 1,792 | 1,668 | 0.930 | 0.775-0.936 | 10 | 0.0020 | faster shown | faster | apply | 0 | 1.0% / 3.5% | 1.096 / 1.106 | - | C |
| M03 | one case | WindowSized | follow-up | 1,792 | 1,672 | 0.933 | 0.784-0.936 | 10 | 0.0020 | faster shown | faster | apply | 0 | 1.0% / 1.8% | 1.096 / 1.102 | - | CA |
| M04 | one case | Packed | applied | 1,236 | 1,153 | 0.933 | 0.932-0.955 | 10 | 0.0020 | faster shown | faster | keep | 0 | 0.3% / 0.4% | 1.004 / 1.027 | - | - |
| M05 | one case | InlineHolders | applied | 629.7 | 527.3 | 0.837 | 0.823-0.839 | 10 | 0.0020 | faster shown | faster | keep | 0 | 0.8% / 0.5% | 1.028 / 1.013 | - | - |
| M06 | one case | ControlAgain | A/A calibration | 460.0 | 458.4 | 0.996 | 0.995-1.003 | 9 | 0.0215 | no difference shown on this host | (A/A) |  | 0 | 0.4% / 0.4% | 1.002 / 1.007 | - | - |
| M06 | one case | RefReadonly | applied | 460.0 | 452.3 | 0.983 | 0.981-0.986 | 10 | 0.0020 | no difference shown on this host | no difference shown | keep unless the old code reads better | 0 | 0.4% / 0.8% | 1.002 / 1.004 | - | - |
| M07 | one case | Sequential | applied | 4,646 | 4,563 | 0.980 | 0.897-1.033 | 7 | 0.3438 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.3% / 0.3% | 1.090 / 1.105 | A | CA |
| M08 | one case | CompareTo | applied | 7,066 | 759.9 | 0.107 | 0.098-0.108 | 10 | 0.0020 | faster shown | faster | keep | 0 | 0.3% / 1.4% | 1.007 / 1.104 | - | A |
| M09 | one case | ControlAgain | A/A calibration | 1,573 | 1,566 | 0.992 | 0.958-1.061 | 7 | 0.3438 | no difference shown on this host | (A/A) |  | 0 | 4.3% / 3.9% | 1.056 / 1.059 | - | - |
| M09 | one case | SkipInit | applied | 1,573 | 1,560 | 0.987 | 0.945-1.022 | 7 | 0.3438 | no difference shown on this host | no difference shown | keep unless the old code reads better | 0 | 4.3% / 5.7% | 1.056 / 1.029 | - | - |
| M10 | one case | FetchOnce | applied | 10,277 | 8,674 | 0.871 | 0.607-1.265 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.3% / 0.2% | 1.478 / 1.436 | CA | CA |
| M11 | one case | Embedded | follow-up | 323.8 | 209.8 | 0.649 | 0.627-0.670 | 10 | 0.0020 | faster shown | faster | apply | 4,096 -> 2,560 (-1,536) | 5.1% / 4.4% | 1.046 / 1.037 | - | - |
| M12 | one case | CappedAndTracked | follow-up | 18,377 | 23,109 | 1.257 | 1.251-1.261 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.3% / 0.3% | 1.002 / 1.007 | - | - |
| M13 | one case | ValueSlots | follow-up | 548.0 | 565.1 | 1.031 | 1.025-1.054 | 0 | 0.0020 | no difference shown on this host | no difference shown | drop, or measure on a quieter host | 0 | 1.0% / 2.8% | 1.011 / 1.024 | - | - |
| M14 | one case | ValueEntries | follow-up | 72.0 | 36.6 | 0.509 | 0.496-0.523 | 10 | 0.0020 | faster shown | faster | apply | 896 -> 0 (-896) | 2.4% / 0.6% | 1.036 / 1.036 | - | - |
| M15 | one case | Presized | follow-up | 7,460 | 6,032 | 0.807 | 0.755-0.831 | 10 | 0.0020 | faster shown | faster | apply | 131,288 -> 129,128 (-2,160) | 4.0% / 2.8% | 1.026 / 1.087 | - | - |
| M15 | one case | ValueRows | follow-up | 7,460 | 6,428 | 0.862 | 0.833-0.902 | 10 | 0.0020 | faster shown | faster | owner decides | 131,288 -> 139,352 (+8,064) | 4.0% / 2.9% | 1.026 / 1.060 | - | - |
| M16 | one case | ValuesWithWriteBack | follow-up | 157.1 | 267.0 | 1.700 | 1.615-1.736 | 0 | 0.0020 | slower shown | slower | owner decides | 816 -> 808 (-8) | 1.0% / 1.3% | 1.054 / 1.037 | - | C |
| M17 | one case | DirectUtf8 | follow-up | 601.1 | 358.7 | 0.596 | 0.560-0.621 | 10 | 0.0020 | faster shown | faster | apply | 4,504 -> 2,048 (-2,456) | 0.9% / 1.2% | 1.066 / 1.047 | - | C |
| M18 | one case | SkipInit | applied | 375.1 | 373.9 | 0.996 | 0.847-1.000 | 10 | 0.0020 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.3% / 0.3% | 1.177 / 1.004 | C | C |
| M19 | one case | Blocked | left out | 375.1 | 1,113 | 2.965 | 2.362-2.977 | 0 | 0.0020 | slower shown | slower | stays left out | 0 | 0.3% / 5.4% | 1.176 / 1.074 | - | C |
| M19 | one case | Forced | left out | 375.1 | 375.2 | 1.000 | 0.852-1.175 | 3 | 0.3438 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.3% / 0.3% | 1.176 / 1.176 | CA | CA |
| M20 | one case | ControlAgain | A/A calibration | 1,751 | 1,741 | 0.996 | 0.990-1.038 | 7 | 0.3438 | no difference shown on this host | (A/A) |  | 0 | 0.4% / 0.4% | 1.012 / 1.049 | - | - |
| M20 | one case | Packed | applied | 1,751 | 1,651 | 0.944 | 0.918-0.962 | 10 | 0.0020 | faster shown | faster | keep | 0 | 0.4% / 0.7% | 1.012 / 1.055 | - | A |
| M21 | one case | CopyThenIndexOf | applied | 398.1 | 283.2 | 0.711 | 0.706-0.725 | 10 | 0.0020 | faster shown | faster | keep | 0 | 0.5% / 1.8% | 1.004 / 1.027 | - | - |
| M21 | one case | SpanIndexOf | follow-up | 398.1 | 259.9 | 0.653 | 0.646-0.665 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.5% / 1.5% | 1.004 / 1.030 | - | - |
| M21 | one case | Vector128Compare | follow-up | 398.1 | 341.4 | 0.858 | 0.845-0.860 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.5% / 1.0% | 1.004 / 1.014 | - | - |
| M22 | one case | MonotonicIncrement | left out | 26,873 | 27,661 | 1.026 | 0.992-1.064 | 5 | 1.0000 | no difference shown on this host | no difference shown | stays left out | 0 | 0.9% / 0.3% | 1.009 / 1.069 | - | A |
| M22 | one case | MonotonicRandom | left out | 26,873 | 30,582 | 1.138 | 1.128-1.191 | 0 | 0.0020 | slower shown | slower | stays left out | 0 | 0.9% / 0.1% | 1.009 / 1.049 | - | - |
| M23 | one case | BulkIds | follow-up | 7,420 | 891.5 | 0.121 | 0.057-0.132 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.4% / 0.9% | 2.293 / 1.011 | - | C |
| M23 | one case | IdPerRow | follow-up | 7,420 | 815.7 | 0.110 | 0.053-0.132 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.4% / 0.3% | 2.293 / 1.136 | - | CA |
| M24 | one case | OutValues | left out | 1,126 | 1,125 | 0.999 | 0.994-1.132 | 6 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.9% / 0.6% | 1.007 / 1.138 | A | A |
| N01 | Order=InBatchOrder | GuardedMergeWalk | applied | 1,714 | 68.3 | 0.040 | 0.039-0.040 | 10 | 0.0020 | faster shown | faster | keep | 0 | 4.3% / 3.4% | 1.048 / 1.016 | - | - |
| N01 | Order=InBatchOrder | MergeWalk | follow-up | 1,714 | 61.2 | 0.036 | 0.035-0.036 | 10 | 0.0020 | faster shown | faster | apply | 0 | 4.3% / 0.6% | 1.048 / 1.012 | - | - |
| N01 | Order=Shuffled | GuardedMergeWalk | applied | 1,869 | 1,845 | 0.982 | 0.948-1.017 | 8 | 0.1094 | no difference shown on this host | no difference shown | keep unless the old code reads better | 0 | 3.8% / 3.1% | 1.047 / 1.037 | - | - |
| N01 | Order=Shuffled | MergeWalk | follow-up | 1,869 | 1,906 | 1.019 | 0.999-1.063 | 1 | 0.0215 | no difference shown on this host | no difference shown | drop, or measure on a quieter host | 0 | 3.8% / 3.4% | 1.047 / 1.038 | - | - |
| N02 | one case | BulkCopy | new | 42.7 | 18.0 | 0.420 | 0.412-0.422 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.3% / 0.5% | 1.023 / 1.003 | - | - |
| N03 | Count=1 | ClearUsed | new | 6.9 | 3.9 | 0.563 | 0.557-0.604 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.4% / 0.6% | 1.025 / 1.103 | - | A |
| N03 | Count=100 | ClearUsed | new | 70.7 | 62.7 | 0.887 | 0.873-0.901 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.5% / 0.4% | 1.003 / 1.032 | - | - |
| N04 | one case | FetchWhenRead | new | 5,923 | 1,285 | 0.217 | 0.131-0.237 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.4% / 5.3% | 1.711 / 1.073 | - | C |
| N05 | PayloadBytes=512 | ReserveOnce | new | 1,574 | 1,010 | 0.639 | 0.625-0.646 | 10 | 0.0020 | faster shown | faster | apply | 64 | 0.3% / 0.4% | 1.017 / 1.024 | - | - |
| N05 | PayloadBytes=8192 | ReserveOnce | new | 24,363 | 10,724 | 0.442 | 0.430-0.449 | 10 | 0.0020 | faster shown | faster | apply | 64 | 0.4% / 0.8% | 1.020 / 1.029 | - | - |
| N06 | one case | SwitchOnFormat | new | 5,414 | 1,290 | 0.238 | 0.235-0.241 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.5% / 4.5% | 1.016 / 1.012 | - | - |
| N07 | NowPerId=False | TickArithmetic | new | 738.5 | 421.0 | 0.570 | 0.569-0.601 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.5% / 0.4% | 1.002 / 1.057 | - | A |
| N07 | NowPerId=True | TickArithmetic | new | 2,483 | 1,475 | 0.593 | 0.592-0.601 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.4% / 0.9% | 1.003 / 1.014 | - | - |
| N08 | one case | GenericStatic | new | 3,210 | 1,479 | 0.461 | 0.444-0.487 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.5% / 8.0% | 1.040 / 1.057 | - | - |
| N09 | one case | ThreadSlot | new | 82.4 | 78.2 | 0.964 | 0.871-1.144 | 9 | 0.0215 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.5% / 0.5% | 1.133 / 1.213 | CA | CA |
| N11 | one case | Hoisted | new | 372.7 | 207.4 | 0.557 | 0.554-0.561 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.4% / 0.7% | 1.002 / 1.013 | - | - |
| N12 | one case | SharedInstants | new | 9,444 | 6,691 | 0.709 | 0.708-0.709 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.1% / 0.2% | 1.002 / 1.002 | - | - |
| N13 | one case | PendingFlag | new | 9,041 | 190.8 | 0.021 | 0.021-0.021 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.2% / 1.0% | 1.008 / 1.008 | - | - |
| N14 | one case | WaiterIsThePublish | new | 65,873 | 15,105 | 0.229 | 0.207-0.296 | 10 | 0.0020 | faster shown | faster | apply | 272,456 -> 72 (-272,384) | 0.8% / 0.3% | 1.176 / 1.265 | - | CA |
| N15 | one case | Merged | new | 125,196 | 69,432 | 0.555 | 0.538-0.632 | 10 | 0.0020 | faster shown | faster | apply | 552,008 -> 279,624 (-272,384) | 1.3% / 1.0% | 1.057 / 1.143 | - | CA |
| N16 | one case | SlotList | new | 29,094 | 25,379 | 0.872 | 0.871-0.874 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.4% / 0.2% | 1.003 / 1.005 | - | - |
| N17 | one case | CountThenCheck | new | 16,636 | 7,161 | 0.430 | 0.430-0.431 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.3% / 0.3% | 1.002 / 1.002 | - | - |
| N18 | one case | SequenceRing | new | 4,245 | 1,675 | 0.395 | 0.361-0.419 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.6% / 2.7% | 1.014 / 1.158 | - | - |
| N19 | one case | BoundOnly | new | 1,040 | 13.2 | 0.013 | 0.013-0.015 | 10 | 0.0020 | faster shown | faster | apply | 0 | 1.3% / 0.7% | 1.123 / 1.079 | - | CA |
| N20 | one case | CompareExchange | new | 51.2 | 13.8 | 0.270 | 0.269-0.271 | 10 | 0.0020 | faster shown | faster | apply | 128 -> 40 (-88) | 0.8% / 0.6% | 1.010 / 1.006 | - | - |
| N21 | Count=1 | KeptUpperBound | new | 2,756 | 2,875 | 1.044 | 1.041-1.047 | 0 | 0.0020 | no difference shown on this host | no difference shown | drop, or measure on a quieter host | 0 | 0.5% / 0.2% | 1.005 / 1.003 | - | - |
| N21 | Count=128 | KeptUpperBound | new | 2,678 | 84.1 | 0.031 | 0.031-0.032 | 10 | 0.0020 | faster shown | faster | apply | 0 | 0.2% / 0.5% | 1.002 / 1.004 | - | - |
| N22 | one case | Selector | new | 7,198 | 7,116 | 0.980 | 0.864-1.144 | 7 | 0.3438 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.9% / 3.7% | 1.157 / 1.186 | C | C |
| N23 | one case | NoToken | new | 37.0 | 10.2 | 0.275 | 0.273-0.278 | 10 | 0.0020 | faster shown | faster | apply | 192 -> 88 (-104) | 1.3% / 1.0% | 1.021 / 1.007 | - | - |
| N23 | one case | WhenAny | new | 37.0 | 145.5 | 3.919 | 3.869-4.241 | 0 | 0.0020 | slower shown | slower | drop | 192 -> 400 (+208) | 1.3% / 1.5% | 1.021 / 1.102 | - | A |
| N24 | Stream=Alternating | Alternate | applied | 37,532 | 11,209 | 0.297 | 0.294-0.345 | 10 | 0.0020 | faster shown | faster | keep | 1,335,296 -> 0 (-1,335,296) | 3.5% / 0.7% | 1.034 / 1.182 | - | A |
| N24 | Stream=Alternating | AlternateOff | applied | 37,532 | 37,583 | 0.996 | 0.962-1.015 | 6 | 0.7539 | no difference shown on this host | no difference shown | keep unless the old code reads better | 1,335,296 | 3.5% / 3.0% | 1.034 / 1.043 | - | - |
| N24 | Stream=Burst | Alternate | applied | 18,388 | 16,985 | 0.934 | 0.912-0.983 | 10 | 0.0020 | faster shown | faster | keep | 167,936 -> 110,048 (-57,888) | 2.1% / 1.2% | 1.075 / 1.030 | - | - |
| N24 | Stream=Burst | AlternateOff | applied | 18,388 | 17,016 | 0.935 | 0.916-0.986 | 10 | 0.0020 | faster shown | faster | keep | 167,936 | 2.1% / 2.5% | 1.075 / 1.032 | - | - |
| N24 | Stream=Fixed | Alternate | applied | 11,624 | 10,506 | 0.907 | 0.886-0.940 | 10 | 0.0020 | faster shown | faster | keep | 0 | 0.7% / 0.5% | 1.025 / 1.085 | - | A |
| N24 | Stream=Fixed | AlternateOff | applied | 11,624 | 10,436 | 0.906 | 0.884-0.933 | 10 | 0.0020 | faster shown | faster | keep | 0 | 0.7% / 0.8% | 1.025 / 1.053 | - | A |
| N24 | Stream=Jitter | Alternate | applied | 36,152 | 35,673 | 0.985 | 0.958-1.017 | 8 | 0.1094 | no difference shown on this host | no difference shown | keep | 1,050,016 -> 1,044,888 (-5,128) | 2.6% / 2.6% | 1.047 / 1.039 | - | - |
| N24 | Stream=Jitter | AlternateOff | applied | 36,152 | 34,857 | 0.966 | 0.933-0.999 | 10 | 0.0020 | no difference shown on this host | no difference shown | keep unless the old code reads better | 1,050,016 | 2.6% / 3.3% | 1.047 / 1.044 | - | - |
| N24 | Stream=Rotating | Alternate | applied | 36,086 | 36,933 | 1.015 | 0.987-1.049 | 2 | 0.1094 | no difference shown on this host | no difference shown | keep unless the old code reads better | 1,246,696 | 2.2% / 3.2% | 1.061 / 1.028 | - | - |
| N24 | Stream=Rotating | AlternateOff | applied | 36,086 | 35,414 | 0.979 | 0.939-1.024 | 9 | 0.0215 | no difference shown on this host | no difference shown | keep unless the old code reads better | 1,246,696 | 2.2% / 3.1% | 1.061 / 1.029 | - | - |
| N24 | Stream=Skewed | Alternate | applied | 17,418 | 16,008 | 0.912 | 0.875-0.945 | 10 | 0.0020 | faster shown | faster | keep | 253,096 -> 194,480 (-58,616) | 2.0% / 1.8% | 1.080 / 1.037 | - | C |
| N24 | Stream=Skewed | AlternateOff | applied | 17,418 | 17,622 | 1.012 | 0.959-1.088 | 4 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 253,096 | 2.0% / 2.4% | 1.080 / 1.114 | C | C |
| N25 | Threads=1 | CountThenCheck | new | 28,032 | 7,341 | 0.262 | 0.262-0.266 | 10 | 0.0020 | faster shown | faster | uncontended cost only | 0 | 0.4% / 0.3% | 1.019 / 1.003 | - | - |
| N25 | Threads=2 | CountThenCheck | new | 133,333 | 23,415 | 0.177 | 0.153-0.193 | 10 | 0.0020 | faster shown | faster | apply | 0 | 7.5% / 1.1% | 1.263 / 1.017 | - | - |
| N25 | Threads=4 | CountThenCheck | new | 496,556 | 46,282 | 0.093 | 0.082-0.100 | 10 | 0.0020 | faster shown | faster | apply | 0 | 8.9% / 1.1% | 1.205 / 1.012 | - | - |
| N25 | Threads=8 | CountThenCheck | new | 1,336,214 | 120,750 | 0.091 | 0.084-0.095 | 10 | 0.0020 | faster shown | faster | apply | 0 | 4.3% / 3.0% | 1.126 / 1.039 | - | - |
| N26 | Tasks=1, Hold=Sync | Semaphore | informational | 27,278 | 17,591 | 0.645 | 0.638-0.647 | 10 | 0.0020 | faster shown | faster | informational: the owner's decision stands | 0 | 0.4% / 0.9% | 1.018 / 1.005 | - | - |
| N26 | Tasks=1, Hold=Yield | Semaphore | informational | 407,370 | 404,054 | 0.988 | 0.952-1.013 | 7 | 0.3438 | no difference shown on this host | no difference shown | informational: the owner's decision stands | 200 -> 192 (-8) | 2.1% / 1.8% | 1.039 / 1.047 | - | - |
| N26 | Tasks=4, Hold=Sync | Semaphore | informational | 27,742 | 17,590 | 0.634 | 0.583-0.645 | 10 | 0.0020 | faster shown | faster | informational: the owner's decision stands | 72 | 0.3% / 0.3% | 1.104 / 1.004 | - | C |
| N26 | Tasks=4, Hold=Yield | Semaphore | informational | 1,101,929 | 1,164,300 | 1.056 | 1.031-1.130 | 0 | 0.0020 | slower shown | slower | informational: the owner's decision stands | 680 -> 385,153 (+384,473) | 7.9% / 6.8% | 1.094 / 1.041 | - | - |
| N26 | Tasks=8, Hold=Sync | Semaphore | informational | 27,650 | 17,648 | 0.638 | 0.636-0.646 | 10 | 0.0020 | faster shown | faster | informational: the owner's decision stands | 72 | 0.5% / 0.4% | 1.017 / 1.003 | - | - |
| N26 | Tasks=8, Hold=Yield | Semaphore | informational | 1,119,049 | 1,181,145 | 1.044 | 1.014-1.093 | 0 | 0.0020 | no difference shown on this host | no difference shown | informational: the owner's decision stands | 1,224 -> 385,756 (+384,532) | 9.1% / 6.5% | 1.094 / 1.063 | - | - |
| P01 | InFlight=1, Pending=False | AsyncPromise | new | 19.2 | 21.6 | 1.123 | 0.627-1.528 | 5 | 1.0000 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 1.1% | 1.546 / 1.603 | CA | CA |
| P01 | InFlight=1, Pending=False | ControlAgain | A/A calibration | 19.2 | 19.1 | 0.996 | 0.649-1.442 | 6 | 0.7539 | no difference shown on this host | (A/A) |  | 0 | 0.4% / 0.3% | 1.546 / 1.473 | CA | CA |
| P01 | InFlight=1, Pending=False | DefaultValueTask | new | 19.2 | 19.1 | 0.987 | 0.647-1.165 | 6 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.2% | 1.546 / 1.203 | CA | CA |
| P01 | InFlight=1, Pending=False | PlainTask | new | 19.2 | 15.9 | 0.816 | 0.534-1.398 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.7% | 1.546 / 1.806 | CA | CA |
| P01 | InFlight=1, Pending=False | PromiseAsValueTask | new | 19.2 | 17.6 | 0.911 | 0.628-0.965 | 10 | 0.0020 | faster shown | faster | launch modes: owner decides | 0 | 0.4% / 0.8% | 1.546 / 1.073 | C | CA |
| P01 | InFlight=1, Pending=False | PromiseFlowingContext | new | 19.2 | 18.9 | 0.982 | 0.644-1.003 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.2% | 1.546 / 1.024 | C | C |
| P01 | InFlight=1, Pending=True | AsyncPromise | new | 44.4 | 44.8 | 1.025 | 0.965-1.101 | 3 | 0.3438 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.5% | 1.066 / 1.104 | A | CA |
| P01 | InFlight=1, Pending=True | ControlAgain | A/A calibration | 44.4 | 44.5 | 0.993 | 0.959-1.245 | 5 | 1.0000 | no difference shown on this host | (A/A) |  | 0 | 0.4% / 0.5% | 1.066 / 1.250 | A | CA |
| P01 | InFlight=1, Pending=True | DefaultValueTask | new | 44.4 | 51.0 | 1.148 | 1.093-1.259 | 0 | 0.0020 | slower shown | slower | drop | 0 -> 152 (+152) | 0.4% / 0.8% | 1.066 / 1.110 | - | CA |
| P01 | InFlight=1, Pending=True | PlainTask | new | 44.4 | 51.9 | 1.168 | 1.122-1.353 | 0 | 0.0020 | slower shown | slower | drop | 0 -> 152 (+152) | 0.4% / 1.2% | 1.066 / 1.158 | - | CA |
| P01 | InFlight=1, Pending=True | PromiseAsValueTask | new | 44.4 | 61.4 | 1.369 | 1.326-1.624 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.4% / 0.3% | 1.066 / 1.174 | - | CA |
| P01 | InFlight=1, Pending=True | PromiseFlowingContext | new | 44.4 | 51.0 | 1.131 | 1.105-1.421 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.4% / 0.4% | 1.066 / 1.269 | - | CA |
| P01 | InFlight=16, Pending=False | AsyncPromise | new | 15.0 | 13.5 | 0.926 | 0.595-1.667 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.2% | 1.628 / 1.855 | CA | CA |
| P01 | InFlight=16, Pending=False | ControlAgain | A/A calibration | 15.0 | 14.6 | 0.990 | 0.673-1.101 | 6 | 0.7539 | no difference shown on this host | (A/A) |  | 0 | 0.4% / 0.4% | 1.628 / 1.108 | CA | CA |
| P01 | InFlight=16, Pending=False | DefaultValueTask | new | 15.0 | 14.1 | 0.963 | 0.615-1.404 | 7 | 0.3438 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.3% | 1.628 / 1.527 | CA | CA |
| P01 | InFlight=16, Pending=False | PlainTask | new | 15.0 | 15.7 | 1.058 | 0.671-1.126 | 4 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.4% | 1.628 / 1.115 | CA | CA |
| P01 | InFlight=16, Pending=False | PromiseAsValueTask | new | 15.0 | 13.5 | 0.950 | 0.596-1.434 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.4% / 0.3% | 1.628 / 1.578 | CA | CA |
| P01 | InFlight=16, Pending=False | PromiseFlowingContext | new | 15.0 | 13.7 | 0.933 | 0.594-1.006 | 9 | 0.0215 | faster shown | faster | launch modes: owner decides | 0 | 0.4% / 0.3% | 1.628 / 1.083 | CA | CA |
| P01 | InFlight=16, Pending=True | AsyncPromise | new | 53.3 | 47.1 | 0.888 | 0.814-1.115 | 9 | 0.0215 | faster shown | faster | launch modes: owner decides | 133 -> 0 (-133) | 0.9% / 0.2% | 1.124 / 1.240 | CA | CA |
| P01 | InFlight=16, Pending=True | ControlAgain | A/A calibration | 53.3 | 52.8 | 1.007 | 0.956-1.329 | 3 | 0.3438 | no difference shown on this host | (A/A) |  | 133 | 0.9% / 1.1% | 1.124 / 1.343 | CA | CA |
| P01 | InFlight=16, Pending=True | DefaultValueTask | new | 53.3 | 52.4 | 0.986 | 0.915-1.070 | 9 | 0.0215 | no difference shown on this host | no difference shown | launch modes: owner decides | 133 -> 152 (+19) | 0.9% / 1.3% | 1.124 / 1.069 | C | CA |
| P01 | InFlight=16, Pending=True | PlainTask | new | 53.3 | 52.7 | 1.003 | 0.896-1.097 | 4 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 133 -> 152 (+19) | 0.9% / 2.5% | 1.124 / 1.111 | C | C |
| P01 | InFlight=16, Pending=True | PromiseAsValueTask | new | 53.3 | 60.2 | 1.146 | 1.039-1.385 | 0 | 0.0020 | slower shown | slower | launch modes: owner decides | 133 -> 0 (-133) | 0.9% / 0.3% | 1.124 / 1.218 | CA | CA |
| P01 | InFlight=16, Pending=True | PromiseFlowingContext | new | 53.3 | 48.9 | 0.916 | 0.846-1.072 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 133 -> 0 (-133) | 0.9% / 0.4% | 1.124 / 1.168 | CA | CA |
| P01 | InFlight=64, Pending=False | AsyncPromise | new | 14.2 | 13.7 | 0.962 | 0.542-1.500 | 9 | 0.0215 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.2% / 0.2% | 1.776 / 1.562 | CA | CA |
| P01 | InFlight=64, Pending=False | ControlAgain | A/A calibration | 14.2 | 14.2 | 1.011 | 0.569-1.399 | 3 | 0.3438 | no difference shown on this host | (A/A) |  | 0 | 0.2% / 0.3% | 1.776 / 1.419 | CA | CA |
| P01 | InFlight=64, Pending=False | DefaultValueTask | new | 14.2 | 14.7 | 1.006 | 0.569-1.112 | 4 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.2% / 0.4% | 1.776 / 1.119 | CA | CA |
| P01 | InFlight=64, Pending=False | PlainTask | new | 14.2 | 16.4 | 1.154 | 0.612-1.540 | 1 | 0.0215 | slower shown | slower | launch modes: owner decides | 0 | 0.2% / 0.3% | 1.776 / 1.559 | CA | CA |
| P01 | InFlight=64, Pending=False | PromiseAsValueTask | new | 14.2 | 13.7 | 0.969 | 0.562-1.209 | 9 | 0.0215 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.2% / 0.3% | 1.776 / 1.361 | CA | CA |
| P01 | InFlight=64, Pending=False | PromiseFlowingContext | new | 14.2 | 13.8 | 0.978 | 0.925-1.030 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 0 | 0.2% / 0.2% | 1.776 / 1.864 | CA | CA |
| P01 | InFlight=64, Pending=True | AsyncPromise | new | 53.0 | 47.0 | 0.881 | 0.771-0.897 | 10 | 0.0020 | faster shown | faster | apply | 147 -> 0 (-147) | 1.1% / 0.2% | 1.164 / 1.017 | - | C |
| P01 | InFlight=64, Pending=True | ControlAgain | A/A calibration | 53.0 | 53.0 | 1.005 | 0.862-1.131 | 4 | 0.7539 | no difference shown on this host | (A/A) |  | 147 | 1.1% / 0.8% | 1.164 / 1.148 | CA | CA |
| P01 | InFlight=64, Pending=True | DefaultValueTask | new | 53.0 | 52.2 | 0.985 | 0.867-1.005 | 9 | 0.0215 | no difference shown on this host | no difference shown | launch modes: owner decides | 147 -> 152 (+5) | 1.1% / 0.9% | 1.164 / 1.035 | C | C |
| P01 | InFlight=64, Pending=True | PlainTask | new | 53.0 | 52.3 | 0.989 | 0.826-1.139 | 6 | 0.7539 | no difference shown on this host | no difference shown | launch modes: owner decides | 147 -> 152 (+5) | 1.1% / 1.5% | 1.164 / 1.199 | CA | CA |
| P01 | InFlight=64, Pending=True | PromiseAsValueTask | new | 53.0 | 60.7 | 1.137 | 0.976-1.382 | 1 | 0.0215 | slower shown | slower | launch modes: owner decides | 147 -> 0 (-147) | 1.1% / 0.3% | 1.164 / 1.219 | CA | CA |
| P01 | InFlight=64, Pending=True | PromiseFlowingContext | new | 53.0 | 48.7 | 0.915 | 0.801-0.928 | 10 | 0.0020 | faster shown | faster | apply | 147 -> 0 (-147) | 1.1% / 0.2% | 1.164 / 1.021 | - | C |
| P02 | one case | CancelationSourceToBcl | new | 36.8 | 299.2 | 8.146 | 7.871-8.304 | 0 | 0.0020 | slower shown | slower | drop | 0 -> 86 (+86) | 0.5% / 2.0% | 1.042 / 1.031 | - | - |
| P02 | one case | ControlAgain | A/A calibration | 36.8 | 36.8 | 1.002 | 0.948-1.021 | 4 | 0.7539 | no difference shown on this host | (A/A) |  | 0 | 0.5% / 0.4% | 1.042 / 1.040 | - | - |
| P02 | one case | ProtoTokenOnly | new | 36.8 | 150.1 | 4.082 | 3.966-4.173 | 0 | 0.0020 | slower shown | slower | drop | 0 | 0.5% / 0.3% | 1.042 / 1.026 | - | - |
| P03 | LockPending=False | ControlAgain | A/A calibration | 94.1 | 92.0 | 0.974 | 0.875-1.037 | 7 | 0.3438 | no difference shown on this host | (A/A) |  | 280 | 0.8% / 0.8% | 1.147 / 1.067 | CA | CA |
| P03 | LockPending=False | PromiseFlowingContext | new | 94.1 | 110.4 | 1.175 | 1.067-1.283 | 0 | 0.0020 | slower shown | slower | owner decides | 280 -> 0 (-280) | 0.8% / 2.9% | 1.147 / 1.096 | - | C |
| P03 | LockPending=False | PromiseInnerLayer | new | 94.1 | 99.1 | 1.034 | 0.951-1.110 | 2 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 280 -> 210 (-70) | 0.8% / 0.8% | 1.147 / 1.101 | CA | CA |
| P03 | LockPending=False | PromiseLayers | new | 94.1 | 101.9 | 1.089 | 1.008-1.136 | 0 | 0.0020 | slower shown | slower | launch modes: owner decides | 280 -> 0 (-280) | 0.8% / 0.3% | 1.147 / 1.142 | CA | CA |
| P03 | LockPending=True | ControlAgain | A/A calibration | 114.3 | 114.6 | 1.002 | 0.965-1.037 | 4 | 0.7539 | no difference shown on this host | (A/A) |  | 280 | 1.3% / 1.1% | 1.063 / 1.070 | - | CA |
| P03 | LockPending=True | PromiseFlowingContext | new | 114.3 | 129.5 | 1.125 | 1.086-1.240 | 0 | 0.0020 | slower shown | slower | owner decides | 280 -> 0 (-280) | 1.3% / 0.5% | 1.063 / 1.127 | - | CA |
| P03 | LockPending=True | PromiseInnerLayer | new | 114.3 | 110.6 | 0.956 | 0.924-1.007 | 8 | 0.1094 | no difference shown on this host | no difference shown | apply | 280 -> 210 (-70) | 1.3% / 0.9% | 1.063 / 1.044 | - | C |
| P03 | LockPending=True | PromiseLayers | new | 114.3 | 119.6 | 1.049 | 0.986-1.191 | 2 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 280 -> 0 (-280) | 1.3% / 0.4% | 1.063 / 1.159 | A | CA |
| P04 | InFlight=1 | AsyncPromise | new | 303.7 | 307.5 | 1.019 | 0.936-1.213 | 2 | 0.1094 | no difference shown on this host | no difference shown | drop, or measure on a quieter host | 0 | 6.4% / 3.9% | 1.205 / 1.091 | - | - |
| P04 | InFlight=1 | ControlAgain | A/A calibration | 303.7 | 303.3 | 1.006 | 0.950-1.173 | 4 | 0.7539 | no difference shown on this host | (A/A) |  | 0 | 6.4% / 2.4% | 1.205 / 1.066 | - | - |
| P04 | InFlight=1 | PlainTask | new | 303.7 | 333.0 | 1.087 | 0.901-1.321 | 3 | 0.3438 | no difference shown on this host | no difference shown | drop | 0 -> 152 (+152) | 6.4% / 12.0% | 1.205 / 1.340 | - | - |
| P04 | InFlight=1 | PromiseAsValueTask | new | 303.7 | 304.9 | 1.006 | 0.965-1.183 | 3 | 0.3438 | no difference shown on this host | no difference shown | drop, or measure on a quieter host | 0 | 6.4% / 7.8% | 1.205 / 1.125 | - | - |
| P04 | InFlight=1 | PromiseFlowingContext | new | 303.7 | 318.6 | 1.065 | 0.898-1.102 | 2 | 0.1094 | no difference shown on this host | no difference shown | drop, or measure on a quieter host | 0 | 6.4% / 4.8% | 1.205 / 1.199 | - | - |
| P04 | InFlight=16 | AsyncPromise | new | 83.9 | 80.1 | 0.960 | 0.845-1.113 | 9 | 0.0215 | no difference shown on this host | no difference shown | apply | 133 -> 0 (-133) | 4.3% / 4.2% | 1.147 / 1.176 | - | - |
| P04 | InFlight=16 | ControlAgain | A/A calibration | 83.9 | 83.8 | 1.000 | 0.981-1.125 | 5 | 1.0000 | no difference shown on this host | (A/A) |  | 133 | 4.3% / 0.6% | 1.147 / 1.050 | - | - |
| P04 | InFlight=16 | PlainTask | new | 83.9 | 81.8 | 0.973 | 0.875-1.097 | 8 | 0.1094 | no difference shown on this host | no difference shown | launch modes: owner decides | 133 -> 152 (+19) | 4.3% / 0.5% | 1.147 / 1.136 | A | A |
| P04 | InFlight=16 | PromiseAsValueTask | new | 83.9 | 91.9 | 1.106 | 1.043-1.225 | 0 | 0.0020 | slower shown | slower | launch modes: owner decides | 133 -> 0 (-133) | 4.3% / 1.1% | 1.147 / 1.112 | A | A |
| P04 | InFlight=16 | PromiseFlowingContext | new | 83.9 | 85.6 | 1.015 | 0.989-1.159 | 2 | 0.1094 | no difference shown on this host | no difference shown | apply | 133 -> 0 (-133) | 4.3% / 2.6% | 1.147 / 1.046 | - | - |
| P05 | Deliveries=1 | ControlAgain | A/A calibration | 149.3 | 144.0 | 0.966 | 0.936-1.003 | 9 | 0.0215 | no difference shown on this host | (A/A) |  | 144 | 1.2% / 2.0% | 1.065 / 1.063 | - | CA |
| P05 | Deliveries=1 | PromiseAsValueTask | new | 149.3 | 171.5 | 1.170 | 1.111-1.211 | 0 | 0.0020 | slower shown | slower | drop | 144 | 1.2% / 0.8% | 1.065 / 1.092 | - | CA |
| P05 | Deliveries=1 | PromiseFlowingContext | new | 149.3 | 184.7 | 1.253 | 1.192-1.311 | 0 | 0.0020 | slower shown | slower | drop | 144 | 1.2% / 1.7% | 1.065 / 1.090 | - | CA |
| P05 | Deliveries=16 | ControlAgain | A/A calibration | 152.1 | 153.4 | 1.009 | 0.975-1.051 | 3 | 0.3438 | no difference shown on this host | (A/A) |  | 410 | 1.0% / 0.8% | 1.034 / 1.081 | A | A |
| P05 | Deliveries=16 | PromiseAsValueTask | new | 152.1 | 165.7 | 1.094 | 1.062-1.204 | 0 | 0.0020 | slower shown | slower | owner decides | 410 -> 144 (-266) | 1.0% / 5.2% | 1.034 / 1.127 | - | - |
| P05 | Deliveries=16 | PromiseFlowingContext | new | 152.1 | 178.9 | 1.183 | 1.143-1.213 | 0 | 0.0020 | slower shown | slower | owner decides | 410 -> 144 (-266) | 1.0% / 1.6% | 1.034 / 1.067 | - | A |
| P06 | Waiters=0 | ControlAgain | A/A calibration | 26.7 | 26.7 | 0.996 | 0.989-1.019 | 7 | 0.3438 | no difference shown on this host | (A/A) |  | 1 | 0.8% / 0.5% | 1.020 / 1.031 | - | - |
| P06 | Waiters=0 | ProtoPromiseAsyncLock | new | 26.7 | 14.2 | 0.529 | 0.523-0.532 | 10 | 0.0020 | faster shown | faster | apply | 1 | 0.8% / 0.3% | 1.020 / 1.006 | - | - |
| P06 | Waiters=0 | Semaphore | new | 26.7 | 17.8 | 0.665 | 0.635-0.680 | 10 | 0.0020 | faster shown | faster | apply | 1 | 0.8% / 1.0% | 1.020 / 1.059 | - | A |
| P06 | Waiters=15 | ControlAgain | A/A calibration | 1,018 | 1,022 | 1.004 | 0.992-1.008 | 4 | 0.7539 | no difference shown on this host | (A/A) |  | 1 | 0.4% / 0.3% | 1.018 / 1.013 | - | - |
| P06 | Waiters=15 | ProtoPromiseAsyncLock | new | 1,018 | 503.5 | 0.494 | 0.490-0.498 | 10 | 0.0020 | faster shown | faster | apply | 1 | 0.4% / 0.4% | 1.018 / 1.008 | - | - |
| P06 | Waiters=15 | Semaphore | new | 1,018 | 497.4 | 0.488 | 0.484-0.494 | 10 | 0.0020 | faster shown | faster | owner decides | 1 -> 1,321 (+1,320) | 0.4% / 2.5% | 1.018 / 1.015 | - | - |

### Reliability (R4)

Ten rounds, one process per arm per round, on a desktop with other software running and no pinning. Within a process the
numbers are tight (median CV 0.36%), so the noise that matters is between processes: speed modes that move a whole round
of one arm by 5% to 80% (P01, M10, M18, M19, M23's control at 15,530 ns in round 2 against about 6,900 to 7,970 ns).
Pairing by round cancels slow minutes of the host, not these modes. Large effects that clear every round by far (M02, M08,
M23, N01 InBatchOrder, N13, N19, N21 Count=128 and the like, ratios 0.01 to 0.2) are robust to that noise in direction;
effects between about 0.9 and 1.1 are not, and the A/A arms show the host can move one code path by up to 3.4% in median
and by 0.57x to 1.44x in single rounds (P01). With about 146 arms and 10 rounds no arm passes a multiple-comparison
correction. Allocation numbers are exact and do not depend on the host.

---

## Session: dispatcher, base `6c89de5` against head `8d50e90`

### What is measured

`benchmarks/Outbox.Gates/DispatchBenchmarks`: one batch of 100 messages (512 B) through the real `OutboxDispatcher` with a
memory store (copies the messages into a pooled batch per read, saves without I/O) and a publisher that does no I/O.
`SynchronousPublish`: every publish completes before it returns. `AsynchronousPublish`: every publish completes later on
the thread pool, so the in-flight limit and its bookkeeping are timed. The base job builds the same source with
`/p:OutboxLibraryRoot=C:\Users\tamas\outbox-micro-base\` (the worktree at `6c89de5`); the head job builds against the
measured tree; the benchmark uses only members both commits have. `OUTBOX_GATES_ROUNDS=10`, one launch per job and
round; the order inside a round alternates (round 1 base first, round 2 head first, and so on). No database, no broker.

### Results

Per round (ns per batch; ratio head / base):

| Method | Round | First | Base ns | Head ns | Ratio | Base B/op | Head B/op | CV base / head |
|---|---:|---|---:|---:|---:|---:|---:|---|
| AsynchronousPublish | 1 | base | 52,864 | 50,810 | 0.961 | 15448.0 | 15459.0 | 1.92% / 0.65% |
| AsynchronousPublish | 2 | head | 53,065 | 50,274 | 0.947 | 15448.0 | 15461.0 | 0.72% / 1.09% |
| AsynchronousPublish | 3 | base | 53,577 | 51,926 | 0.969 | 15444.0 | 15493.0 | 0.53% / 0.62% |
| AsynchronousPublish | 4 | head | 51,875 | 49,595 | 0.956 | 15443.0 | 15457.0 | 0.73% / 0.55% |
| AsynchronousPublish | 5 | base | 51,967 | 50,115 | 0.964 | 15446.0 | 15457.0 | 0.72% / 0.75% |
| AsynchronousPublish | 6 | head | 52,132 | 50,663 | 0.972 | 15447.0 | 15463.0 | 1.01% / 0.86% |
| AsynchronousPublish | 7 | base | 52,322 | 48,723 | 0.931 | 15449.0 | 15454.0 | 1.63% / 0.46% |
| AsynchronousPublish | 8 | head | 52,653 | 50,360 | 0.957 | 15450.0 | 15458.0 | 0.61% / 0.48% |
| AsynchronousPublish | 9 | base | 52,660 | 49,572 | 0.941 | 15445.0 | 15461.0 | 1.16% / 1.13% |
| AsynchronousPublish | 10 | head | 52,924 | 50,385 | 0.952 | 15450.0 | 15465.0 | 1.00% / 0.87% |
| SynchronousPublish | 1 | base | 6,577 | 3,459 | 0.526 | 88.0 | 88.0 | 0.15% / 0.14% |
| SynchronousPublish | 2 | head | 6,376 | 3,540 | 0.555 | 88.0 | 88.0 | 0.19% / 0.23% |
| SynchronousPublish | 3 | base | 5,822 | 3,438 | 0.591 | 88.0 | 88.0 | 0.15% / 0.15% |
| SynchronousPublish | 4 | head | 5,803 | 3,473 | 0.599 | 88.0 | 88.0 | 0.10% / 0.11% |
| SynchronousPublish | 5 | base | 5,821 | 3,492 | 0.600 | 88.0 | 88.0 | 0.13% / 0.15% |
| SynchronousPublish | 6 | head | 5,807 | 3,462 | 0.596 | 88.0 | 88.0 | 0.08% / 0.20% |
| SynchronousPublish | 7 | base | 6,597 | 3,509 | 0.532 | 88.0 | 88.0 | 0.12% / 0.12% |
| SynchronousPublish | 8 | head | 6,315 | 3,463 | 0.548 | 88.0 | 88.0 | 0.11% / 0.13% |
| SynchronousPublish | 9 | base | 6,304 | 3,516 | 0.558 | 88.0 | 88.0 | 0.10% / 0.16% |
| SynchronousPublish | 10 | head | 6,672 | 3,519 | 0.527 | 88.0 | 88.0 | 0.13% / 0.13% |

Summary:

| Method | Base median ns (range) | Head median ns (range) | Ratio median (range) | Head ahead | Sign p (2-sided) | Base spread | Head spread | B/op base | B/op head | Label |
|---|---|---|---|---:|---:|---:|---:|---|---|---|
| SynchronousPublish | 6,310 (5,803 to 6,672) | 3,483 (3,438 to 3,540) | 0.556 (0.526 to 0.600) | 10/10 | 0.0020 | 1.150 | 1.030 | 88 | 88 | faster shown |
| AsynchronousPublish | 52,657 (51,875 to 53,577) | 50,317 (48,723 to 51,926) | 0.956 (0.931 to 0.972) | 10/10 | 0.0020 | 1.033 | 1.066 | 15,443 to 15,450 | 15,454 to 15,493 | no difference shown on this host (4.4% < 5%) |

- SynchronousPublish base has two speed modes: rounds 3 to 6 at 5,803 to 5,824 ns and rounds 1, 2, 7 to 10 at 6,304 to
  6,672 ns, each with CV 0.08% to 0.19% inside the process. Head has one mode (3,438 to 3,540 ns). The head-is-faster
  direction holds in both base modes (ratio 0.526 to 0.600).
- AsynchronousPublish: head ahead in every round by 2.8% to 6.9% (median 4.4%), below the 5% line.
- Allocation: SynchronousPublish 88 B per batch in both. AsynchronousPublish head allocates 5 to 49 B per batch more than
  base in the same round (lowest head round 15,454 B against highest base round 15,450 B, so the ranges do not touch);
  about +0.1% of 15.4 KB. The async path's allocation is not identical between rounds in either build (thread-pool
  completions), so the +11 B (lowest against lowest) is a small, real but noisy difference. Gen0 counts per round: base 7
  or 15, head 7 or 15 (async); sync head 1 Gen0 per round, base 0.
- Order effect: SynchronousPublish ratio 0.558 when base ran first, 0.555 when head ran first; AsynchronousPublish 0.961
  and 0.956. No visible order effect.

### Reliability (Session)

Ten paired rounds; within-process CV below 0.25% (sync) and 2% (async). The sync base's two modes (15% apart) show the
process-level noise again; the 44% gain is far beyond it. The 4.4% async gain is inside what this host's A/A arms and
modes can produce. This session does not include a database or a broker, so it measures the dispatcher's CPU path only.
micro.py's report does not contain a session section, so there is no micro.py verdict to compare with.

---

## R5. Amqp10MessageBenchmark and AmqpTypeNameBenchmark (LaunchCount 3)

### What is measured

`Amqp10MessageBenchmark`: one AMQP 1.0 message from one stored row (payload a slice of a larger slab, a traceparent, a
correlation id, type id 9102). `Build` (baseline) is the library's part: `Amqp10Messages.Create` (the message object with
header, annotations and content-type). `BuildAndEncode` adds the client's `Message.Encode()` (public overload, starts at
128 bytes and grows, so it overstates the client's real encode by its growth steps). Parameters: payload 512 or 65,536 B,
id format Text or Uuid. There is no before/after pair in this class: it measures the head build only, so it gives the
current cost for U6, not a change. `AmqpTypeNameBenchmark`: the AMQP `type` property: `StringPerMessage` (baseline,
`TypeId.ToString()` per message) against `CachedPerTypeId` (`OutboxWireText.TypeName`). Type ids 1 (the runtime caches the
strings of 0 to 299) and 9102. Default job, 3 launches, `--memory`; overhead evaluation on (the default).

### Results (from the BenchmarkDotNet log, WorkloadResult per launch; ns per operation)

| Benchmark | Case | Launch 1 | Launch 2 | Launch 3 | Pooled median | Pooled mean | Pooled StdDev | Launch spread | B/op |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Build | 512, Text | 55.9 | 58.9 | 55.4 | 56.07 | 56.70 | 1.69 | 1.062 | 920 |
| Build | 512, Uuid | 48.7 | 49.3 | 49.0 | 49.06 | 49.19 | 0.64 | 1.011 | 792 |
| Build | 65536, Text | 53.6 | 56.5 | 54.2 | 54.23 | 54.79 | 1.26 | 1.054 | 920 |
| Build | 65536, Uuid | 51.2 | 56.8 (100 iterations, CV 24%, 49 to 90) | 50.4 | 51.23 | 62.52 | 15.44 | 1.125 | 792 |
| BuildAndEncode | 512, Text | 333.9 | 338.2 | 349.4 | 338.60 | 341.32 | 7.61 | 1.046 | 2,296 |
| BuildAndEncode | 512, Uuid | 323.1 | 319.2 | 328.4 | 323.28 | 323.88 | 4.59 | 1.029 | 2,248 |
| BuildAndEncode | 65536, Text | 1,399.8 | **1,706.5** | 1,394.6 | 1,464.20 | 1,543.24 | 163.29 | 1.224 | 67,320 |
| BuildAndEncode | 65536, Uuid | 1,347.0 | 1,354.7 | 1,358.4 (100 iterations, CV 11%; 1,328 to 1,743) | 1,350.85 | 1,453.31 | 156.59 | 1.008 | 67,272 |
| StringPerMessage | TypeId=1 | 0.0 | 1.30 | 0.0 | 0.39 | 0.79 | 0.69 | n/a | 0 |
| CachedPerTypeId | TypeId=1 | 2.31 | 1.94 | 1.22 | 1.86 | 1.85 | 0.99 | 1.89 | 0 |
| StringPerMessage | TypeId=9102 | 2.684 | 2.689 | 2.690 | 2.687 | 2.695 | 0.035 | 1.002 | 32 |
| CachedPerTypeId | TypeId=9102 | 1.225 | 1.229 | 1.222 | 1.225 | 1.225 | 0.008 | 1.006 | 0 |

Per-launch ratio BuildAndEncode / Build: 512 Text 5.98 (5.74 to 6.30), 512 Uuid 6.63 (6.48 to 6.71), 65536 Text 26.1
(25.7 to 30.2), 65536 Uuid 26.3 (23.9 to 26.9). AmqpTypeName 9102: Cached / String 0.456 (0.454 to 0.457).

**Allocation first (exact):** Build 920 B (Text id) and 792 B (Uuid id), the same at 512 and 65,536 B (the build does not
copy the payload). BuildAndEncode 2,296 / 2,248 B at 512 B and 67,320 / 67,272 B at 65,536 B (the encode buffer holds the
payload plus about 1.8 KB). AmqpTypeName: TypeId 9102 `StringPerMessage` 32 B per message, `CachedPerTypeId` 0 B; TypeId
1 both 0 B (the 6e-8 B/op of one launch is one allocation spread over 16.8 M operations). GC: BuildAndEncode 65,536 runs
2,105 Gen0 per launch and no Gen2.

**BuildAndEncode 65,536 (StdDev 160 ns on about 1,450 ns, mean above median):** the per-launch numbers show the split.
Text: launches 1 and 3 at 1,400 and 1,395 ns (CV 3.1%), launch 2 at 1,706 ns (CV 4.2%, 22% slower as a whole). Uuid:
launches 1 and 2 at 1,347 and 1,355 ns (CV 0.5 to 0.6%), launch 3 started at 1,339 to 1,555 ns for its first six
iterations and then stayed at about 1,640 to 1,744 ns, so BenchmarkDotNet ran it to 100 iterations; that one launch
makes the StdDev. It is a process-level (Text) and a mid-process (Uuid) shift, not noise spread evenly over launches.
BenchmarkDotNet itself warned "bimodal" (mValue 3.46) and "several modes" (3.14, 2.8) for this class, and "bimodal" for
both AmqpTypeName methods (3.7, 3.47). Build 65,536 Uuid launch 2 has the same kind of drift (49 to 90 ns, CV 24%).

**Nanobenchmark zone:** all four AmqpTypeName rows are below 3 ns. TypeId=1 (0.39 ns against 1.86 ns, StdDev near the
mean, two launches of StringPerMessage at 0.0 ns after the overhead subtraction, BenchmarkDotNet's ZeroMeasurement warning)
is below what the method resolves: its ratio is not interpreted. TypeId=9102 (2.69 ns against 1.23 ns) is steady across
launches (spread 1.002 and 1.006) but also in the zone; its time ratio is shown and not interpreted. The allocation
(32 B to 0 B) is the result for U13.

### Reliability (R5)

Three launches per case, not interleaved: BenchmarkDotNet ran all launches of one method before the next, so slow minutes
are not cancelled between Build and BuildAndEncode. Launch-level shifts of 5% to 22% appear in 4 of 8 Amqp10 cases.
Allocation is exact. No base build was measured in R5, so neither class gives a before/after for U6.

---

## R6. E16 body owner

### What is measured

`benchmarks/Experiments/e16-body-owner`: RabbitMQ.Client 7.3.0-beta.0 alone, no library code. Arm A (`A-copy`, control)
publishes with the overload that copies the body into a pooled buffer; arm B (`B-owner`) passes a `bodyOwner`, so the
client skips its pooled copy and copies the caller's memory once into its socket pipe. One connection, one confirmed
channel with tracking on, one durable queue (purged before each arm), persistent mandatory publishes, 16 in flight per
wave (each wave waits for all its confirms). Messages per arm: 4,000 for 512, 8,192 and 65,536 B; 256 for 1,048,576 B
(`--arm-bytes` 256 MiB). One discarded warm-up arm of each kind per size; 10 rounds, the arm order swaps every round.
msg/s is wall time; cpu us/msg is the process's `TotalProcessorTime` (Windows resolution 15.625 ms, so the steps are
3.9 us/msg at 4,000 messages and 61 us/msg at 256 messages); B/msg is `GC.GetTotalAllocatedBytes(precise)`. The run took
from 13:12:43 to 13:14:25 local (the sample folder is `e16-20261127-121425`), 1 min 42 s, not the guide's 30 to 45 min.

### Results

| Size B | Arm | msg/s median (min to max) | cpu us/msg median (min to max) | B/msg median (min to max) | msg/s spread |
|---:|---|---|---|---|---:|
| 512 | A-copy | 13,643 (12,209 to 14,290) | 21.5 (3.9 to 117.2) | 811.6 (811.2 to 812.8) | 1.170 |
| 512 | B-owner | 14,057 (12,922 to 14,414) | 29.3 (15.6 to 58.6) | 811.7 (811.5 to 812.0) | 1.115 |
| 8,192 | A-copy | 9,222 (8,683 to 9,559) | 76.2 (54.7 to 113.3) | 851.2 (845.2 to 880.6) | 1.101 |
| 8,192 | B-owner | 9,236 (8,876 to 9,657) | 89.8 (35.2 to 109.4) | 863.2 (858.3 to 877.7) | 1.088 |
| 65,536 | A-copy | 2,259 (2,149 to 2,330) | 334.0 (304.7 to 371.1) | 890.0 (887.2 to 956.6) | 1.085 |
| 65,536 | B-owner | 2,402 (2,263 to 2,472) | 373.0 (332.0 to 429.7) | 908.7 (900.7 to 920.1) | 1.092 |
| 1,048,576 | A-copy | 169 (165 to 174) | 3,906.2 (3,234.9 to 4,455.6) | 1,024.8 (1,003.3 to 9,202.8) | 1.056 |
| 1,048,576 | B-owner | 197 (187 to 206) | 4,333.5 (3,967.3 to 4,943.9) | 940.9 (927.6 to 945.4) | 1.104 |

Per-round ratio B-owner / A-copy (msg/s: above 1 = B better; cpu and bytes: below 1 = B better):

| Size B | Metric | Ratio median (min to max) | Rounds B better | Ties | Sign p (2-sided) | Ranges overlap | Label | Ratio when B ran first / A first |
|---:|---|---|---:|---:|---:|---|---|---|
| 512 | msgps | 1.033 (0.929 to 1.086) | 6 | 0 | 0.7539 | True | no difference shown on this host | 0.991 / 1.050 |
| 512 | cpu_us | 1.163 (0.200 to 4.995) | 3 | 1 | 0.7539 | True | no difference shown on this host | 1.250 / 1.125 |
| 512 | bytes | 1.000 (0.999 to 1.001) | 3 | 2 | 1.0000 | True | no difference shown on this host | 1.000 / 1.000 |
| 8,192 | msgps | 0.997 (0.957 to 1.112) | 4 | 0 | 0.7539 | True | no difference shown on this host | 1.000 / 0.995 |
| 8,192 | cpu_us | 1.131 (0.563 to 1.733) | 4 | 0 | 0.7539 | True | no difference shown on this host | 0.926 / 1.143 |
| 8,192 | bytes | 1.016 (0.997 to 1.026) | 1 | 0 | 0.0215 | True | no difference shown on this host | 1.019 / 1.015 |
| 65,536 | msgps | 1.078 (1.004 to 1.108) | 10 | 0 | 0.0020 | True | B better shown | 1.076 / 1.081 |
| 65,536 | cpu_us | 1.083 (1.000 to 1.410) | 0 | 1 | 0.0215 | True | B worse shown | 1.035 / 1.101 |
| 65,536 | bytes | 1.019 (0.945 to 1.032) | 2 | 0 | 0.1094 | True | no difference shown on this host | 1.016 / 1.024 |
| 1,048,576 | msgps | 1.167 (1.071 to 1.236) | 10 | 0 | 0.0020 | False | B better shown | 1.108 / 1.214 |
| 1,048,576 | cpu_us | 1.103 (0.915 to 1.396) | 3 | 0 | 0.3438 | True | no difference shown on this host | 1.281 / 1.060 |
| 1,048,576 | bytes | 0.918 (0.102 to 0.929) | 10 | 0 | 0.0020 | False | B better shown | 0.913 / 0.920 |

- 65,536 B: B ahead in msg/s in 10 of 10 rounds, median +7.8% (+0.4% to +10.8%), but the arms' ranges overlap (A 2,149 to
  2,331, B 2,263 to 2,472). Processor time per message is higher for B in 9 rounds (one tie), median +8.3%.
- 1,048,576 B: B ahead in msg/s in 10 of 10 rounds, +16.7% (+7.1% to +23.6%), ranges apart (A 165 to 174, B 187 to 206).
  B allocates less in every round: 1,025 -> 941 B/msg median (-84 B/msg, -8.2%); A's 9,203 B/msg in one round is a single
  outlier. The order matters at this size: ratio 1.108 when B ran first, 1.215 when A ran first.
- 512 and 8,192 B: no difference shown (6 and 4 rounds of 10 ahead); allocation 812 B/msg both at 512 B; 851 -> 863 B/msg
  (+12 B, B higher in 9 rounds) at 8,192 B.
- cpu us/msg at 512 B ranges from 3.9 to 117 us/msg because of the 15.6 ms clock step: not interpretable at that size.

### Reliability (R6)

Ten interleaved rounds against a local RabbitMQ in Docker Desktop on a busy desktop. msg/s spreads of 1.06 to 1.17 within
one arm. Only the 1 MiB rows have ranges that do not overlap; the 1 MiB arm sends only 256 messages (about 1.3 to 1.5 s
per sample) and shows an order effect. The confirmed-channel tracking that both arms pay makes the ratio smaller than the
library would see (Program.cs header). This measures the client, not the library's `ZeroCopyBody` (R3's `-zerocopy` rows
do that).

---

## R7. E17 Kafka clients: failure

### What the harness was doing

Command (guide R7): `--paths batch,window --lanes 1,4 --rounds 10`, defaults: sizes 512, 8,192, 65,536; in-flight 16 and
64; messages 20,000; batch 100; linger 0; `--arm-bytes` 256 MiB. Per size it creates one-partition topics (one per client),
warms each client up with 500 messages on the `single` path (16 callers), then for each path (batch, then window), each
in-flight (16, 64) and each lane count (1, 4): one discarded run per arm, then 10 rounds of both arms, the order swapping
every round. The samples file and the console table are written only at the end, so a crash leaves nothing (`r7-plain.txt`
holds only build warnings, `r7-slow.txt` is empty). Topics are deleted in a `finally`. Both publishers use the library's
default 20 s delivery limit: `KafkaOutboxPublisher` sets `message.timeout.ms` 20000 when the caller sets neither it nor
`delivery.timeout.ms` (KafkaOutboxPublisher.cs:131, 200); `KafkaDekafOutboxPublisher` sets `WithDeliveryTimeout(20 s)`
(KafkaDekafOutboxPublisher.cs:93, 180). Both run acks=all with idempotence.

- **Run 1 (plain):** `Unhandled exception ... A publish ended as Unavailable: Dekaf.Errors.KafkaTimeoutException:
  Delivery timeout exceeded while awaiting response for TopicPartition { Topic = outbox-e17-267b4b5d-dekaf-65536 }`. The
  stack is `Check(results[lane][i])` at Program.cs:298 (the **batch** path, after `PublishBatchAsync`), inside
  `MeasureAsync` (line 243) called from line 164: a **measured** round of arm **B-dekaf**, size **65,536 B**, batch path.
  So the 512 B and 8,192 B sizes (both paths, all four in-flight x lanes cells, 10 rounds each) had finished. Which of the
  four batch cells (16 or 64 in flight, 1 or 4 lanes) and which round failed is not in the output.
- **Run 2 (`--slow-neighbour`):** `Kafka error Local_MsgTimedOut: Local: Message timed out` (librdkafka, so the Confluent
  arm) from Program.cs:277 (the `single` path), called from line 145: the per-size client **warm-up** (500 messages, 16
  callers) before any cell, most likely of the first size (512 B), since nothing else ran in front of it. A
  Local_MsgTimedOut means librdkafka held the message for its 20 s `message.timeout.ms` without an acknowledgement.
- The one rdkafka line before run 1's exception: `%4|1795781671.522|GETPID| ... Failed to acquire idempotence PID from
  broker 127.0.0.1:39092/1: Broker: Coordinator load in progress: retrying` at 12:14:31.5 UTC = 13:14:31 local, 6 s after
  R7 began. COORDINATOR_LOAD_IN_PROGRESS on InitProducerId is the transaction coordinator still loading
  `__transaction_state` (after a broker start or the first idempotent producer that creates that topic); librdkafka
  retries it. R5, R8 and R6, which ran before R7, do not use Kafka, so this was likely the broker's first idempotent
  producer of the session. Run 1 then ran on through two full sizes, so this warning is not the failure.
- Timing: R7 took 13 min 11 s for both runs (13:14:25 to 13:27:36). Run 2 failed in its first warm-up, after at least
  20 s and probably within about a minute of start (build time included), so run 1 ran for roughly 11 to 12 minutes.

### Was the broker overloaded? (Not verified: the broker log is not available)

`docker logs` could not be read: the Docker daemon is not running now (`failed to connect to the docker API at
npipe:////./pipe/dockerDesktopLinuxEngine`). Docker Desktop keeps container logs inside its VM, so they cannot be read
without starting it, and starting it is outside this task. Everything below is inferred from the harness and the compose
file, not from the broker.

- The broker: `apache/kafka:4.4.0`, one KRaft node (broker and controller), heap `-Xms512m -Xmx512m`, **no `mem_limit`**
  (only the pg service has one, 2,560 MB), **no volume**: the log directory is in the container's writable layer inside the
  Docker Desktop VM's disk. Default retention (7 days, no size limit), so nothing is deleted while the run lasts.
- Bytes the run wrote before it failed (payload only, per size: 8 cells x (2 discarded runs of 500 + 20 measured runs) x
  messages): 512 B: 8 x 401,000 x 512 B = 1.64 GB; 8,192 B: 8 x 401,000 x 8,192 B = 26.3 GB; 65,536 B: up to
  4 x (1,000 + 20 x 4,096) x 65,536 B = 21.7 GB if it failed in the last batch cell. So **about 28 GB before the 65,536 B
  size and up to about 50 GB at the failure**, all kept on the broker's disk until the topics are deleted at the end, at
  roughly 40 to 70 MB/s sustained into one partition per client. That is the most likely load that made the broker stop
  answering produce requests within 20 s (page-cache writeback in the VM, or the VM disk filling up), but it is an
  inference.
- Limits: a 65,536 B record is far below Kafka 4.x's `message.max.bytes` default (1,048,588 B) and librdkafka's
  (1,000,000 B); 64 in flight x 4 lanes x 64 KiB is 16 MiB, below the broker's `socket.request.max.bytes` (100 MiB) and
  librdkafka's queue (1 GiB). A limit breach returns an error at once (MSG_SIZE_TOO_LARGE, RecordTooLarge), not a 20 s
  timeout. **No documented size limit is exceeded**; both errors are "no answer within 20 s".
- R3's failure: `%5|1795782932.807|REQTMOUT| ... Timed out ProduceRequest in flight (after 20931ms)` and `%3|1795782937.734
  |ERROR| ... 1/1 brokers are down`, then `KafkaException: Failed while waiting for controller: Local: Timed out` from
  `KafkaEndpoint.DisposeAsync` in the base worktree `outbox-base-item5`, during `Confluent.Kafka-confirmed-raw-fsync-batch-p16`
  512 B batch=100 after sample 2. The timestamps are 12:35:32.8 and 12:35:37.7 UTC = **13:35:32 local**, eight minutes into
  R3 and eight minutes after R7 ended (not 13:5x). "1/1 brokers are down" means the client lost the TCP connection to the
  only broker, which fits a broker that stopped or restarted. With R7's topics (tens of GB) deleted at about 13:27
  (Kafka deletes segments asynchronously, after `file.delete.delay.ms` 60 s) and an fsync-per-message topic in R3, one
  broker in distress would explain all three timeouts; whether it was disk space, memory or a restart cannot be checked
  without its log.

### What to look at (facts only)

`docker logs --since 2026-11-27T12:10:00Z --until 2026-11-27T12:40:00Z outbox-comparisons-kafka` once Docker Desktop runs
again (if the container was not recreated), `docker inspect outbox-comparisons-kafka` for `RestartCount` and `OOMKilled`,
and the VM's free disk. The guide's earlier lead (shared VM, 2 to 4 rounds: 34,600 against 47,500 msg/s without the
neighbour, 11,200 against 21,800 with it) is neither confirmed nor contradicted: R7 produced no sample.

---

## R9. Gates stall arm (smoke)

### What is measured

`benchmarks/Outbox.Gates/StallArm.cs`: the real `OutboxBackgroundService`, `OutboxPipeline` and Npgsql store
(`ConcurrentBatches` 4, batch 100, 512 B text payloads, ClaimWithSave off) against the compose PostgreSQL, with a stub
publisher that completes at once except the publishes it stalls (a `Task.Delay` of `--stall-ms`, default 2,000 ms). The
age is the library's own `outbox.message_age_at_publish`, recorded per batch when its save returns (so a stalled message's
batch mates carry its delay); batches with a stall are told apart through a mark on the batch span. Each message id
carries its scheduled time, so the age counts from the schedule (no coordinated omission).

- **capacity** (`--stall every`, no `--rate`): 64 closed-loop producers, one message per transaction, nothing stalled,
  for 10 s; capacity = confirmations / 10 s. **12,838.7 msg/s**; suggested rate (0.5 load) 6,419 msg/s.
- **every** (`--rate 5000 --every 10000`): open-loop producer at 5,000 msg/s for a 5 s warm-up plus a 30 s window; every
  10,000th publish waits 2,000 ms. Fields: offered 5,000 msg/s (scheduled in the window / 30 s); confirmed 4,310 msg/s
  (confirmations that happened during the window / 30 s, shown only); `confirmedInWindow` 149,998 (messages scheduled in
  the window, all confirmed by the end: `drained` true, failures 0); `stalledPublishes` 17 (over warm-up plus window:
  35 s x 5,000 = 175,000 publishes / 10,000 = 17.5); `stalledBatches.n` 1,500 = 15 batches of 100 with a stall in the
  window (150,000 / 10,000 = 15); `notStalledBatches` n 148,498, p50 4,019 ms, p99 7,181, p99.9 7,412, max 7,439 ms (age
  from schedule to the batch's save); `stalledBatches` p50 5,025, p99 7,452, max 7,455 ms; `lateInWindow` 15,036 =
  window messages confirmed later than window end + one stall (2 s) + slack (1 s), so `overloaded` true and `valid` false
  (exit code 2); `stalledLanes` 1.0 = rate x stall seconds / every = 5,000 x 2 / 10,000 (the guard refuses above 2 =
  half the lanes); `freshReadsPerSecond` 43.1; `schedulerMaxLagMs` 85.3 (the pacer fell behind its schedule by at most
  85 ms, so the offered rate held).
- **first** (`--stall first`): after the worker is idle plus 1 s, one transaction commits 10 batches (1,000 rows); the
  batch claimed first (lowest id) stalls. 5 counted reps after one warm-up rep, all 5 valid. Wake (the commit's notifier
  signal) to the first confirmed message of any other batch: 2,008.0 / 2,008.6 / 2,010.7 ms (min / median / max; values
  2,008.0, 2,009.1, 2,010.7, 2,008.6, 2,008.1); to the stalled batch: 2,003.8 to 2,005.0 ms; to all 1,000 rows:
  2,014.4 to 2,016.7 ms.

### Why 5,000 msg/s overloads a build with a closed-loop capacity of 12,839 msg/s

The stall guard assumes a stall takes one lane of four (5,000 x 2 / 10,000 = 1.0 lane), which would leave three lanes and
plenty of capacity. The code does not work that way:

1. `OutboxPipeline.Drain.RunAsync` (OutboxPipeline.cs:123-160) waits for **all** lanes before it returns, and each lane
   (`RunLaneAsync`) stops as soon as a batch comes back partial (`MayHaveMore`, line 94). `OutboxBackgroundService`
   (lines 37-49) runs one drain at a time and reads the notifier again only after the drain ends. So while one lane is in
   its 2 s stall, the other three lanes drain what is there, come back partial, and stop; rows committed after that wait
   until the stalled batch has published and saved. options.md (line 41) states this: "a row committed after the other
   lanes went idle waits until the slow batch has published and saved", pinned by
   `OutboxDrainAndMetricsTests.ARowCommittedWhileOneLaneHangs_IsNotClaimedUntilTheHangEnds` (the E2 barrier).
2. So each stall stops new claims for close to 2 s. A stall comes every 10,000 publishes, which at 5,000 msg/s is every
   2 s of offered load. Per 10,000 messages the worker needs about 2 s blocked plus 10,000 / D seconds of dispatch
   (D = its backlog drain rate), which is more than the 2 s in which they arrive, for any D. The largest rate it can
   sustain is 10,000 / (2 + 10,000 / D). With D = the closed-loop capacity 12,839 msg/s that is 10,000 / 2.78 =
   3,598 msg/s; the measured 4,310 msg/s implies D of about 10,000 / (10,000 / 4,310 - 2) = 31,200 msg/s, plausible because
   draining a backlog in full batches of 100 is cheaper than the closed-loop capacity, whose 64 one-message producers are
   likely the limit (not verified).
3. The other numbers fit a backlog that grows for the whole window: confirmed 4,310 of 5,000 msg/s, so about
   (5,000 - 4,310) x 30 = 20,700 messages fall behind, about 4.8 s at 4,310 msg/s; the healthy batches' ages run to a p50
   of 4.0 s and a max of 7.4 s (with lanes working independently they would be milliseconds); 43.1 fresh reads per second
   x 100 = 4,310 messages per second, so practically **every read returned a full batch**: the worker never caught up.
   The stalled batches' ages (p50 5,025 ms) are the healthy ones plus about the stall.
4. Under the same model, a load that fits needs, per stall cycle of `every` messages, an arrival time `every / rate`
   longer than `stall + every / D`; at `--every 10000` and D of about 31,000 that is a rate
   below about 4,300 msg/s; with D = 12,839 below about 3,600 msg/s. (Arithmetic only; not run.)

### Is "first other batch confirmed about 2,008 ms after the wake" what the design implies?

Yes. `Drain.RunAsync` dispatches **one batch first, alone** (OutboxPipeline.cs:127-129, comment "One read first: a partial
batch without releases needs no follow-up reads"), and starts the `ConcurrentBatches` lanes only after that batch returns
full. In `--stall first` that first batch is the one holding the lowest id, which is the stalled one, so no other batch is
even claimed until it ends: stalled batch at about 2,004 ms (2,000 ms stall plus read and save), first other batch about
4 ms later (the lanes' first read and save), all 1,000 rows by about 2,016 ms (the 9 remaining batches over 4 lanes in about
12 ms). It is not the row locks: the claim uses `FOR NO KEY UPDATE SKIP LOCKED`, so another lane could claim the other
rows while the first transaction holds its 100; nothing runs that claim. The README guarantees (one batch = one
transaction that holds its claim while it publishes; at-least-once) say nothing that requires other lanes to wait; the
wait comes from the drain's control flow, and options.md describes it ("Lanes start after a full batch and stop on a
partial one"). The round-2 handover (Q5, E3) describes the same thing: "Today it reads, sends and saves the first 100
before starting the other 3 batches; a slow first batch makes 900 events wait."

### Earlier stall numbers

- Round-2 handover (`docs/handover-2026-11-22-review-fixes-round2.md`, lines 145 and 370), the first smoke of the
  arm at the plan's defaults (`--every 1000`, 2,000 ms, 0.5 load): capacity about 3,297 msg/s, offered about 1,648,
  confirmed about 1,445 msg/s, "the plan's defaults overload the system", attributed to "the barrier E2 would remove".
  Host: that handover's runs are on the owner's Windows workstation (its line 17); the smoke line names no host. The arm's
  capacity phase and overload rule changed after it (round 3), so its numbers are not comparable with 12,839 / 4,310.
- Round-3 handover (`docs/handover-2026-11-22-review-round3.md`, line 89): stall-arm smokes in container
  `outbox-stall-smoke2`: `--stall first` "wake to other batch about 308 ms at a 300 ms stall" (host not named there).
  Same shape as today: stall plus about 8 ms then, plus about 8 ms now (2,008 at 2,000).
- Same file, lines 157-166: an every-mode smoke at `--rate 1000 --every 2000 --stall-ms 300` once confirmed 0 msg/s with
  ages of about 5 s; not reproduced by the review (1,000 msg/s confirmed, p99 about 290 ms on a fresh PostgreSQL 17).

### Reliability (R9)

One run of each mode, a smoke check (the guide says it decides nothing). The `first` reps are tight (2,008.0 to 2,010.7 ms,
spread 0.13%) because the 2,000 ms stall dominates. The `every` run's result is OVERLOADED, which the guide counts as a
valid result to report; its percentiles describe a growing backlog, not steady-state dispatch. The capacity number comes
from a closed loop of single-message producers and is not the dispatcher's batch capacity.

---

## Data quality

- R4: all 2,530 processes produced results; my recomputation equals micro.py's report in every arm; environment file empty
  (no runtime knobs). The run ran on a desktop with other software, unpinned: between-process speed modes are frequent
  (46 arms flagged by micro.py, 93 rows by my looser flag), worst in P01 (A/A 0.57x to 1.44x). No arm survives a
  multiple-comparison correction with 10 rounds.
- Session: complete, 10 paired rounds; not reported by micro.py's report file.
- R5: no full JSON in `r5\results` (only the github/csv/html reports), so per-launch numbers come from parsing the 5,499-line
  log; launches are not interleaved; no base build, so no before/after for U6.
- R6: complete (80 samples); CPU is quantized at 15.6 ms; it ran in 1 min 42 s.
- R7: no data. Cause not verified (broker log unreachable: Docker daemon not running at analysis time).
- R9: smoke only; the `every` run is overloaded by design of the drain (see above).
- Not verified: the Kafka broker's state (restart, OOM, disk); the base worktree `C:\Users\tamas\outbox-micro-base` was not
  inspected (the session's job argument names it); hardware counters were not collected; the micro classes' sources were
  read only for the classes cited, not for all 61; R1, R2, R3 and R8 are not analysed here.
