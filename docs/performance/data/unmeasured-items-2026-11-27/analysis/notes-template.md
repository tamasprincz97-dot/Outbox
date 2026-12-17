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

{{R4_ALLOC}}

### Rows that need the owner's attention most

Every arm with micro.py verdict **slower**, or advice **launch modes: owner decides**, **owner decides**, **measure
again** or **oversubscribed**. There is no "not measured" and no "oversubscribed" row. Columns as in the full table below.

{{R4_ATTN}}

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

{{U}}

U4 against the earlier lead: the round-2 handover (line 315; N24 default job, in process, one run on the workstation)
had Alternating control / Alternate / AlternateOff at 43.3 / 12.4 / 41.3 µs per 1,024 messages; R4 has 37.5 / 11.2 /
37.6 µs (medians of 10 rounds). The allocation is the same as then: Alternating 1,335,296 B to 0 B with the option on,
and AlternateOff equal to the control in every stream. Then Jitter and Rotating cost about 4% with the option on; in R4
Jitter Alternate is 0.985 (8 of 10 ahead) and Rotating Alternate 1.015 (ahead in 2 of 10): neither is shown on this host.

### Every item and arm

`Audit`: micro.py's per-arm decision (`applied`, `follow-up`, `new`, `left out`, `informational`; refinement arms of an
applied item count as `follow-up`; `A/A calibration` for `ControlAgain`). `micro.py modes`: C = Control, A = arm flagged by
micro.py's launch-mode rule. `Spread flag`: my looser flag (see Counts).

{{R4_ALL}}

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
{{SESSION_ROUNDS}}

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
{{R6_ARMS}}

Per-round ratio B-owner / A-copy (msg/s: above 1 = B better; cpu and bytes: below 1 = B better):

| Size B | Metric | Ratio median (min to max) | Rounds B better | Ties | Sign p (2-sided) | Ranges overlap | Label | Ratio when B ran first / A first |
|---:|---|---|---:|---:|---:|---|---|---|
{{R6_RATIOS}}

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
