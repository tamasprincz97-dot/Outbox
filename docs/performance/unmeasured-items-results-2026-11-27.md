# The "not measured" items, measured on a workstation (2026-11-27)

The runs of [unmeasured-items-benchmark-guide.md](unmeasured-items-benchmark-guide.md) (R1 to R9; copied to `main` from its branch on 2026-12-02), made on the owner's
Windows workstation on 2026-11-27, analysed on 2026-11-28. This file holds what each run measures, its numbers, how far
each number can be trusted, and the decisions taken from them. Every cell and every arm is in two appendices:
[appendix-lanes.md](data/unmeasured-items-2026-11-27/appendix-lanes.md) (comparison lanes, 418 cells) and
[appendix-micro.md](data/unmeasured-items-2026-11-27/appendix-micro.md) (micro rounds, 164 arms, and the experiments).

The guide asked for a quiet Linux host. This was a Windows 11 desktop with Docker Desktop, so the rule now in
[benchmark-rules.md](benchmark-rules.md) (then a separate rules file, deleted in `c685dd8`) applies: **allocation numbers are results, time and throughput numbers are leads.** No
gate is decided here on time alone. Where a decision below rests on time, it says which two independent measurements
agree.

`docs/performance/release-notes.md` and `options.md` carry these results since 2026-11-30 (corrected 2026-12-02: this
said 2026-11-28; the commit that added them, `fd66521`, is dated 2026-11-30): each entry this run measured says so and
points here, and each entry it did not reach still says "not measured".

> **Status (2026-12-02).** Several items this page lists as open or being applied are done in the code at `1f58651`:
> D9's guard compares the stalled share of time with 0.5 (`benchmarks/Outbox.Gates/StallArm.cs:172-178`); D11's
> "whether one slow publish may stop all four lanes" shipped as E2 (`9da333c`: one hung publish holds only its own lane);
> `micro.py` no longer prints "faster" when the A/A arm moves more than the candidate (`AA_WIDER`); `run-ci.sh` records a
> failed lane and runs the next (`run-ci.sh:24-34`), so failures a and b of section 5 no longer cost the later lanes; E17
> creates and deletes topics in a second process (`--admin`, `e17-kafka-clients/Program.cs:29`); and `[SkipLocalsInit]`
> is on `OutboxMessageIds.GetUnixMilliseconds` (`OutboxMessageIds.cs:53`). `micro-optimization-audit.md`, cited in
> section 4.4, was removed in `c685dd8`. The measurements below are unchanged.

## 1. Summary

10.5 hours of runs, 2,530 micro processes, 9,215 lane samples. Five failures (the five rows of section 5), none of them
a library defect that the data shows: the Kafka broker stopped answering three times (once in R3, row c, and in both
runs of R7, row d), two slow NATS acknowledgements, and one wrong command in the guide (corrected 2026-12-02: this said
"two Kafka broker stalls", but row d covers two runs).

![The runs in the order they ran](data/unmeasured-items-2026-11-27/charts/timeline.png)

| # | Item | Run | Status | Result in one line | Decision |
|---|---|---|---|---|---|
| U1 | Comparisons warm-up by time | R1 | measured (noise only) | Median cell moves 2% to 4% between two runs of one build, but one cell in ten moves by 29% to 174% depending on the lane; 121 warm-up caps | Keep the warm-up. Lanes cannot gate throughput on this host. Repeat R1 on Linux |
| U2 | Micro items applied in the library | R2, R4 | measured | 9 items faster in 10 of 10 rounds, 5 show no difference, none slower. End to end: the dispatcher's own work takes 0.556x the time, the process lane runs 1.52x and 2.19x, producer allocation falls by 641 B per unit of work | **Keep all** |
| U3 | Commit `8c20985` and its review | R2, R3, R4 | measured | N23 `NoToken` 0.275x and 192 B to 88 B; `WhenAny` 3.92x slower and 400 B; Kafka rows allocate 17 to 28 KB less per batch of 100 | **Keep.** `WhenAny` stays removed |
| U4 | Kafka `ReuseAlternatePayloadArray` fix | R4 | the option measured, the fix not | Alternating lengths: 1,335,296 B to 0 B per 1,024 messages, 0.297x the time. Skewed and burst streams: 58 KB less. No stream allocates more. No stream holds a message over 16 KiB, which is the case the fix is about | **Keep.** The fix has its test and no measurement |
| U5 | AMQP 1.0 publisher owns its connection | R3 | measured (allocation) | 12 cells, no difference shown; allocation moved by -1.3% to +3.0% | **Accept**: no cost shown |
| U6 | AMQP 1.0 shared header and annotations | R3, R5 | absolute numbers only | `Build` allocates 920 B (text id) or 792 B (uuid id) per message; no base build to compare | Accept. A before value needs a base run of R5 |
| U7 | `ZeroCopyBody` | R3, R6 | measured, gate not met here | Client level: 1.167x msg/s at 1 MiB, nothing at 512 B and 8 KiB; processor time per message is not lower at any size. Library rows up to 51,200 B: no difference shown | **Stays off by default.** Its gate (processor time) is not met on this host; E16 on the quiet host decides keep or delete |
| U8 | AMQP 1.0, Dekaf, Kafka, NATS rows | R2, R3 | measured (allocation) | All rows ran in head and base. Dekaf allocates 10% to 23% less than Confluent at 512 B (corrected 2026-12-02: was 13% to 23%; p16 512 B x 100 is -9.7% in section 4.3); throughput not separable | Accept the rows as measured for allocation |
| U9 | Dekaf batch-path flush | R7 | **failed** | The Kafka broker stopped answering within 20 s in both runs; no sample | Not measured. Fix E17's topic clean-up, rerun |
| U10 | Micro items N02 to N25 | R4 | measured | 26 of 30 arms faster in 10 of 10 rounds; N09 and N22 not resolvable; N21 at one message per unit 4.4% behind in 10 of 10 rounds, below 5%: no difference shown (119 ns per operation of 128 messages, about 0.93 ns per message; corrected 2026-12-02: was "costs 4.4% (120 ns) for a unit of one message") | **Keep.** N09 stays a lead. N25 was not in the library at the time of the run (corrected 2026-12-02, D5) |
| U11 | Interop wire formats I01 to I06 | R4 | measured | A format costs 1.17x to 1.45x of the plain path; the MassTransit envelope write 3.02x at 256 B | Accept as the price of an opt-in feature. I01 (largest ratio) and I06 (largest cost per message) are the ones worth a look (corrected 2026-12-02, D7) |
| U12 | Phase deadline reuse | R2 | **not covered** | Its commit (`f7613c2`, 2026-11-12) is older than the base `6c89de5` (2026-11-16), so base and head both have it | Needs its own base: `f7613c2~1` |
| U13 | AMQP `type` string per type id | R5 | measured | Type id 9102: 32 B to 0 B per message. Type id 1: 0 B both. Times are below 3 ns and not interpretable | **Keep** |
| U14 | Inbox processor and `InboxConsumer<T>` | R8, R2 | measured | 26,750 B per first delivery through the consumer, 2,260 B through the repository; base against head differs by at most 280 B (0.64%) | **Keep** |
| U15 | Stall arm changes | R9 | smoke passed, one defect | The arm runs and judges overload by lateness. Its guard admits a rate the build cannot sustain: the README's own command ends OVERLOADED | Fix the guard and the README's rate |
| U16 | E5 autovacuum | R10 | not run | Optional in the guide | Open |

No harness exists for `ChargeUnavailableAfter`, the 1 MiB slab fix, the Wolverine publisher's closure per send and
R-4 nested saves with EF's `retry_count`. Nothing here measures them.

## 2. How to read these numbers

### 2.1 The host

| | |
|---|---|
| Machine | Windows 11 Pro 10.0.26200 workstation, AMD Ryzen 9 9900X (12 cores, 24 threads, Zen 5) |
| Runtime | .NET 10.0.15, x64 RyuJIT (x86-64-v4), Concurrent Workstation GC, SDK 11.0.100, BenchmarkDotNet 0.15.8 |
| Services | Docker Desktop on WSL2: PostgreSQL 17.11, RabbitMQ 4.4, Kafka 4.4.0 (one KRaft node, 512 MB heap), NATS JetStream, from `benchmarks/compose.yml` |
| Tuning | None. Nothing pinned, no isolated cores, desktop session active. The session was unlocked at 17:11 during R2 |
| Head | `8d50e90` on `feat/masstransit-wolverine-interop` (worktree `Outbox-wt/review-round3`; `README.md` and one file under `docs/` had uncommitted edits, no code) |
| Bases | `6c89de5` (before the micro audit) for R2 and R4; `df3522e` = `aad4fe8~1` (before the AMQP 1.0 owned connection) for R3 |
| Host class | `shared`: a time difference below 5% is not trusted |

`host.sh check` is a Linux script and gave nothing here (`vmstat: command not found`), so steal and CPU pressure are
not recorded.

### 2.2 Five kinds of number

| Kind | Where | How far to trust it |
|---|---|---|
| **Exact allocation** | Micro rounds, the dispatcher session, R5 | Bytes per operation from BenchmarkDotNet. The same in every one of ten rounds for all but four arms (which vary by 1 to 94 B). One clean run is enough |
| **Near-exact allocation** | Comparison lanes, E16 | Process-wide `GC.GetTotalAllocatedBytes` over the timed loop, so it includes the broker client, the consumer and any runtime thread. Two runs of one build differ by 0% to 2% in most lanes, 6.6% in publishers and 17.5% in read (90th percentile). A change counts only when the sample ranges do not overlap |
| **Strong time lead** | Micro arms that are ahead in 10 of 10 rounds with a ratio range a few percent wide and an effect well beyond 5% | The direction is safe. The size holds for this CPU only |
| **Weak time lead** | Micro arms near 5%, arms with launch modes, every lane throughput | May be noise. Not a basis for a decision |
| **Not measured** | R7, U12, U16, the four items with no harness | |

### 2.3 The rules used

They follow Akinshin's *Pro .NET Benchmarking* and section 4 of the guide.

- **Performance is a distribution.** Every number is a median with its lowest and highest value. A mean alone is
  never used.
- **A/A before A/B.** R1 ran the same build twice. Its spread is the floor every head-against-base difference must
  clear.
- **Ratios per pairing.** A ratio is taken inside one round (micro) or one run pair (lanes), then the median of those
  ratios is reported. A ratio of two means hides the rounds that disagree.
- **A difference is "shown"** only when the candidate is ahead in every pairing (nine of ten rounds in the micro
  runs), the median change is above 5%, and it is above the A/A spread of its lane. Anything else is "no difference
  shown on this host". That sentence does not mean "no difference exists".
- **Small samples cannot carry a significance test.** With 3 samples against 3 the smallest possible Mann-Whitney
  p-value is 0.10, with 5 against 5 it is 0.0079. P-values are reported in the appendices and decide nothing.
- **Many comparisons.** Ten rounds give at best p = 0.002 (sign test, two-sided). Across 146 candidate arms,
  Holm-Bonferroni at 0.01 would need 0.00007, so **no arm passes a family-wide test**. The "nine of ten and 5%" rule is
  an effect-size rule. It is safe for an arm at 0.3x with a range of 0.29x to 0.35x and unsafe for an arm at 0.93x.
- **Launch modes.** On this host one process measures tightly (median CV 0.36%), but two processes of the same code
  can land 15% to 78% apart (memory alignment, core placement). The pairing by round does not cancel that, because the
  mode belongs to one process. Arms where this happened are marked and not judged.
- **Below 3 ns nothing is resolved.** Two rows of R5 are in that zone and their time ratios are not read.

![Why some micro items cannot be judged here](data/unmeasured-items-2026-11-27/charts/r4-speed-modes.png)

The left panel is what a decidable item looks like: two flat lines 25% apart. The middle and right panels are the
same kind of benchmark where single processes jump by 40% to 50%. In the right panel the green line is an A/A arm, the
same code as the orange control, and it moves as far as the candidate does.

## 3. Decisions

Taken on 2026-11-28 from the numbers of this file. "Keep" means the code stays as it is in `8d50e90`.

### D1. The micro items applied in the library stay (U2)

**Business effect.** The dispatcher spends less CPU time per batch between the read and the publish, and a producer
allocates less per unit of work.

**Evidence.**

- Micro rounds, candidate against control, ten rounds each: M01 0.664x, M02 0.081x, M04 0.933x, M05 0.837x, M08
  0.107x, M20 0.944x, M21 0.711x, N01 in batch order 0.040x, N24 alternating 0.297x. All ahead in 10 of 10 rounds.
- No difference shown: M06 (0.983x), M07 (0.980x), M09 (0.987x), M10 (0.871x, launch modes), M18 (0.996x). None is
  behind. Each is one line of code that changes no behaviour, so no reason to take it out.
  (corrected 2026-12-02: the run did not measure the library code for M18. The benchmark's `SkipInit` arm carries
  `[SkipLocalsInit]`, but `OutboxMessageIds.GetUnixMilliseconds` did not, and `Princz.Outbox.Abstractions` did not
  allow unsafe blocks, which the attribute needs, so the library method probably still zeroed its 16-byte buffer: M19's
  control, which is the library method, against M18's `SkipInit` arm is 1.003x. The attribute is being added to the
  library on 2026-12-02.)
- N01 shuffled (the fallback path) 0.982x: the guard costs nothing measurable when the order is not the batch order.
- End to end, two harnesses that share no code agree:
  - The dispatcher session (BenchmarkDotNet, in-memory store and publisher): one batch of 100 through
    `OutboxDispatcher` with a publisher that completes at once takes 3,483 ns instead of 6,310 ns, **0.556x**
    (0.526x to 0.600x), head ahead in 10 of 10 rounds.
  - The `process` lane of `Outbox.Comparisons`: `Princz` 512 B x 100 at **1.52x** (four pairings: 1.49x to 1.54x) and
    8,192 B x 100 at **2.19x** (2.15x to 2.25x), sample ranges apart.
- Allocation, in every pairing with ranges apart: producer `Princz` (batch writer) -641 to -644 B per unit of work
  (-27% to -28%); end to end `PrinczDispatcher-p4` at batch 1 -810 to -932 B (-20% to -26%).
- No cell of the repository's own rows is labelled as allocating more, except `Dekaf-confirmed-raw-batch-p16` 512 B x 1
  at +168 B with overlapping ranges. Cells that read higher in every pairing by less than their lane's noise are not
  labelled; the appendix lists them.

**Limits.** The base is `6c89de5`, so the end-to-end gain is the whole branch since 2026-11-16, not the audit alone.
With a publisher that awaits (the session's `AsynchronousPublish`) the gain is 4.4%, below the threshold: the
library's own work is a small part of a batch once anything waits. Two third-party rows of the process lane moved by
1.42x and 0.87x although their code is the same in both trees, so that lane's noise is larger than its A/A pair
suggests; the session is the stronger of the two witnesses.

### D2. N23 and N24 stay, `WhenAny` stays removed (U3, U4)

- N23 `NoToken` (the wait the Wolverine publisher skips when the token cannot cancel): 10.2 ns instead of 37.0 ns,
  0.275x, 192 B to 88 B. `WhenAny` (the design of `8c20985` that was removed): 145.5 ns, 3.92x, 400 B. The removal was
  right.
- N24 `ReuseAlternatePayloadArray` on, per 1,024 messages:

  | Stream of payload lengths | Control B | Option on B | Time on / control |
  |---|---:|---:|---|
  | Alternating (two lengths) | 1,335,296 | 0 | 0.297x (0.294 to 0.345), 10 of 10 |
  | Burst | 167,936 | 110,048 | 0.934x, 10 of 10 |
  | Skewed | 253,096 | 194,480 | 0.912x, 10 of 10 |
  | Fixed | 0 | 0 | 0.907x, 10 of 10 |
  | Jitter (900 to 1,100 B) | 1,050,016 | 1,044,888 | 0.985x, 8 of 10: no difference shown |
  | Rotating (three lengths) | 1,246,696 | 1,246,696 | 1.015x, 2 of 10: no difference shown |

  The earlier single-run lead said jitter and rotating streams cost about 4% with the option on. Ten rounds do not
  show that cost against the control. Against the option switched off (`AlternateOff`, the same publisher in the same
  round) they do: the rotating stream is 4.3% behind with the option on (1.043x, 1.011x to 1.064x, behind in 10 of 10
  rounds) and the jitter stream 1.9% (behind in 9 of 10), both below the 5% threshold (corrected 2026-12-02: this
  compared with the control only). With the option off the publisher allocates exactly what the control does in every
  stream.
- The fix of U4 itself is not measured. It is about a small alternate array that survives a message over 16 KiB, and
  the longest message of any N24 stream is 2,048 B. The guide mapped U4 to N24 and that mapping was too generous: N24
  measures the option, and `KafkaMessageScratchTests.A_small_alternate_survives_a_large_array_when_on` pins the fix.
- Publishers lane, head against `6c89de5`: Confluent Kafka rows at 512 B x 100 allocate 17,480 to 27,541 B less per
  batch (-8% to -12%), ranges apart.

### D3. The AMQP 1.0 publisher's owned connection is accepted (U5, U6)

Twelve cells (`RabbitMQ.AMQP.Client-confirmed-raw-p16` and `-p64`, three payloads, two batch sizes), base `df3522e`
against head, five samples per run, two runs per side. Throughput at batch 1: 1.00x to 1.07x. Allocation: -1.3% to
+3.0%; the largest in bytes is -9,890 B per batch of 100 at 8,192 B (-0.86%, ranges apart). No cell is labelled as a
difference. (Noted 2026-12-02: the -9,890 B cell meets the allocation rule of section 2.2, ranges apart, and by that
rule alone would count as a difference; the analysis does not label it because it also requires the publishers lane's
A/A spread of section 2.3. The decision does not change.) The breaking change bought ownership and link recovery at no
measurable cost.

U6 has no before value: `Amqp10MessageBenchmark` ran on head only (section 4.5).

### D4. `ZeroCopyBody` stays off by default; whether it stays at all is not decided (U7)

**Business effect.** The option removes one copy of each message body inside RabbitMQ.Client. It can only matter where
that copy is a real share of the publish.

**Evidence.**

- E16, the client alone, ten interleaved rounds: at 1,048,576 B the zero-copy publish reaches 197 msg/s against 169,
  **1.167x** (1.071x to 1.236x), ahead in 10 of 10 rounds, ranges apart. At 65,536 B 1.078x, ahead in 10 of 10, but
  the ranges overlap and CPU time per message is 8.3% higher. At 512 B and 8,192 B nothing (1.033x and 0.997x).
  (Noted 2026-12-02: as section 4.6 says, the 1.167x rests on a run of 1 min 42 s in all, its size depends on which arm
  ran first in the round, 1.108x against 1.215x, and the CPU time comes from a process clock that steps in 15.6 ms.)
- The library's `-zerocopy` rows against their controls in the same run (12 cells up to 51,200 B): no throughput
  difference shown in any cell; allocation within 4.3%, except `zerocopy-batch-p16` 8,192 B x 1 at +224 B (+19.8%).
  (Noted 2026-12-02: the analysis labels that cell "shown: first row higher" in `r3-publishers.csv`; it is higher in
  both head runs, +186 and +254 B, and in both base runs, although the pooled ranges overlap. The decision does not
  change.)

![E16 ratio per round](data/unmeasured-items-2026-11-27/charts/r6-e16-ratio.png)

**The gate.** `options.md` states it: the option stays only if E16 shows the owner arm ahead in processor time per
message at a payload size that matters, with ranges that do not overlap. On this host it is not ahead at any size:
29.30 against 21.48 µs at 512 B, 89.84 against 76.17 at 8,192 B, 373.05 against 333.98 at 65,536 B, 4,334 against
3,906 at 1,048,576 B, and every pair of ranges overlaps. The Windows process clock steps in 15.6 ms, so these figures
are coarse; they are enough to say "not lower", not enough to say "higher".

The allocation scare in `options.md` (one smoke cell where `-zerocopy-p16` allocated 4.3 MB per batch at 51,200 B x 100
against 76 KB) did not come back: 93,516 B against 94,810 B over two runs of five samples.

**Decision.** Off by default stays right: below 64 KiB the option does nothing measurable. By its own gate the option
would go, on a host that cannot decide a gate. So it stays until E16 has run on the quiet host, where processor time
is readable. If it is not ahead there either, the option and `IOutboxContentLease` go. A publishers row at 262,144 B
and 1,048,576 B would show what the library gains where the client gains 17% in throughput; the same row would be the
first measurement of the 1 MiB slab fix, which has no harness today.

### D5. The micro items N02 to N25 stay; N09 stays a lead (U10)

26 of 30 arms are ahead in 10 of 10 rounds, most by a wide margin (N13 0.021x, N19 0.013x, N21 at 128 messages
0.031x, N25 at 4 threads 0.093x, N14 0.229x with 272,384 B less per 1,024 sends). The full list is in section 4.4.

(Corrected 2026-12-02: not all of N02 to N25 were in the library. N25, the AMQP 1.0 send gate, was not applied at the
time of the run: the publisher still took a reader lock per send (`EnterReadLockAsync` in
`RabbitMqAmqp10OutboxPublisher`), so N25's numbers are of the benchmark's model only. It is being applied on 2026-12-02
in a separate change.)

- **N09** (JSON writer per thread): 0.964x (0.871x to 1.144x), ahead in 9 of 10 rounds, launch modes in both arms. The
  release notes call it a lead that showed on Zen 5 only. This host is Zen 5 and it does not clear 5% here either. It
  stays, as a lead: it was never behind on any host, and the cost it can have (a thread that alternates between
  serializer instances creates a writer at each switch) has no probe yet. That probe is the measurement to make
  before calling N09 a gain, because per-type serializers now make alternating instances a normal case.
- **N21** (one clock reading per unit of work): 0.031x at 128 messages per unit, and 1.044x (1.041x to 1.047x) at one
  message per unit, behind in 10 of 10 rounds. The range is tight, but 4.4% is below the 5% threshold, so by the rule
  of section 2.3 it is "no difference shown", as the table in section 4.4 labels it. If the cost is real, it is 119 ns
  per operation, and one operation is 128 units of one message, so about 0.93 ns per message (corrected 2026-12-02:
  this said "the cost is real: about 120 ns on a unit of one message"). Accepted: a unit of one message is dominated by
  its transaction (about 1.4 ms in the producer lane).
- **N22** (what a per-type serializer selector costs the Array writer): 0.980x (0.864x to 1.144x), launch modes. No
  cost shown.

### D6. Items that were not applied stay out

| Item | Result here | Stays |
|---|---|---|
| M12 `CappedAndTracked` | 1.257x (1.251x to 1.261x), behind in 10 of 10, the steadiest result of the run | out |
| M16 `ValuesWithWriteBack` | 1.700x, 816 B to 808 B | out |
| M13 `ValueSlots` | 1.031x (1.025x to 1.054x), behind in 10 of 10, below 5% | out |
| M03 (three arms) | 0.927x to 0.933x on this Zen 5 host, as on 2026-11-16 | reverted; two EPYC hosts were level or slower, and this run adds no new host |
| M19 `Forced`, M22, M24 | 1.000x, 1.026x and 1.138x, 0.999x | left out |
| M15 `ValueRows` without presizing | 0.862x but 8,064 B more per 1,024 rows | out; the library has the presized form (0.807x, 2,160 B less) |

### D7. The interop wire formats cost what a format costs (U11)

A candidate here is not a change to drop. It is the opt-in path against the plain path, so "slower" is the price of
the feature.

| Item | What is compared | Time, format / plain | Allocation |
|---|---|---|---|
| I01, 256 B | Writing a MassTransit envelope around the payload | 3.02x (8.1 to 24.5 µs per batch) | same |
| I01, 4,096 B | the same | 1.74x (25.0 to 43.5 µs) | same |
| I02 | Publish setup with the Wolverine native format | 1.17x | same |
| I03 | AMQP 1.0 message with the Wolverine format | 1.24x (launch modes in the control) | same |
| I04 | Confluent Kafka headers, MassTransit format | 1.31x | same |
| I05 | Dekaf headers, MassTransit format | 1.29x | same |
| I06 | NATS headers, Wolverine format | 1.45x | same |

Accepted. The numbers belong in `options.md` beside `WireFormats`. I01 has the largest ratio: the envelope triples the
serialisation work of a small message. Per message it is not the largest in absolute time: I01 adds 16.0 ns at 256 B
(18.0 ns at 4,096 B) and I06 adds 25.4 ns. An optimisation pass would look at I01 and I06 first (corrected 2026-12-02:
this called I01 the only one worth an optimisation pass).

### D8. U13 and U14 are measured and stay

- **U13.** `AmqpTypeNameBenchmark`, type id 9102: 32 B per message with a string per message, 0 B with the string
  cached per type id. Type id 1: 0 B both, as the release note says (the runtime keeps the strings of 0 to 299). The
  time rows are 0.4 to 2.7 ns and below what the method resolves.
- **U14.** Inbox, per delivery (section 4.8). Base `6c89de5` against head in the run-ci inbox lanes: -3 to +280 B (at
  most 0.64%), all ranges overlap. The transport-neutral `InboxProcessor` did not add allocation.

### D9. The stall arm's guard is wrong and the README's command is invalid (U15)

`--stall every --rate 5000 --every 10000` is the command of `benchmarks/Outbox.Gates/README.md`. On a build with a
closed-loop capacity of 12,839 msg/s it ends OVERLOADED: 4,310 msg/s confirmed of 5,000 offered, 15,036 messages late,
median age 4.0 s.

The guard assumes a stall holds one lane of four (`rate x stall seconds / every` at most `ConcurrentBatches / 2`).
The worker does not behave that way: it reads the notifier again only after the whole drain ends
(`options.md`, pinned by `ARowCommittedWhileOneLaneHangs_IsNotClaimedUntilTheHangEnds`), so each 2 s stall stops new
claims for close to 2 s. The rate a build can sustain is `every / (stall + every / D)`, where D is the rate at which
it drains a backlog. With D = 12,839 that is 3,600 msg/s; the 4,310 msg/s measured imply D of about 31,200 msg/s.

Decision: the guard compares the share of time the worker is stalled, `rate x stall seconds / every`, with 0.5
instead of with half of the lanes, and the README's example becomes `--rate 2500 --every 10000` (stalled half of the
time, which leaves 6,400 msg/s of this build's capacity for 2,500 msg/s of traffic). Until the guard is changed, use
that rate.

(Noted 2026-12-02: since the change of 2026-12-02, commit `9da333c`, one hung publish holds only its own
lane when `ConcurrentBatches` is above 1, so a stall no longer stops new claims for the whole worker, and the guard's
rationale above is out of date. See [session-handoff-2026-12-02.md](session-handoff-2026-12-02.md) section 4.)

### D10. The lanes' throughput is not usable on this host (U1)

The warm-up by time stays: it does no harm and it removes the cold cells. It does not make this host quiet. Two runs
of the same build:

![A/A noise per lane](data/unmeasured-items-2026-11-27/charts/r1-aa-noise.png)

The typical cell is fine (2% to 4%). The tail is not: one cell in ten moves by more than 174% in the producer lane, 66%
in complete, 37% in publishers, 29% in read. The worst cell, `PrinczArray` 8,192 B x 100, read 1,317 msg/s and then
9,905 msg/s on the same build. Head against base therefore shows nothing for throughput outside the process lane, and
R1 has to be repeated on the Linux host before U1 can be called measured.

### D11. Not decided here

- **U9, the Dekaf batch flush.** No data (section 4.7).
- **U12, the phase deadline.** Not covered by any run.
- **ProtoPromise, P01 to P06.** Not a U-item. This run does not change the evaluation: P06 (`AsyncLock`) is again
  about twice as fast as the DotNext lock (0.494x and 0.529x), as on the quiet EPYC run (0.47x to 0.49x); P02 and P05
  are slower (4.1x to 8.1x, 1.09x to 1.25x); P01 cannot be resolved on this host at all. `micro.py` prints "faster"
  for P01 although its A/A arm moves from 0.57x to 1.44x; that verdict is wrong and should not be quoted.
- **Whether one slow publish may stop all four lanes.** Section 4.9 shows what it costs. It is the plan's open item
  E2 (several workers), and this run adds a number to it, not a decision.

## 4. The runs

### 4.1 R1: the same build twice (U1)

**What it measures.** `benchmarks/Outbox.Comparisons/run-ci.sh` on head, twice, three samples per cell. A cell is one
row (a library or a publisher configuration) at one payload size (512, 8,192 or 51,200 B) and one batch size (1 or
100). The lanes:

| Lane | One operation | In the clock | Outside it |
|---|---|---|---|
| producer | serialize, open a transaction, the library's real storage call, commit | all of it | the connection pool |
| read, complete | read pending rows; mark them done or delete them | the storage call | writing the rows |
| process | the per-message work between read and publish, real `OutboxDispatcher` over an in-memory store | CPU work only, no I/O | everything else |
| publishers | the real dispatcher over an in-memory store, publishing stored bytes | dispatch until every broker confirmation and every consumer arrival | creating the input, identity checks |
| endtoend | saved rows to publish, completion and consumer arrival | from the read on | writing the rows |
| inbox-first, inbox-duplicate | a first delivery whose marker commits; a duplicate that is rejected | the delivery | |

**Numbers.** 289 cells are in both runs (run A crashed in the publishers lane, so endtoend and inbox have no A/A pair).

| Lane | Cells | Throughput: median cell | 90th percentile | Worst | Allocation: median cell | 90th percentile | Worst |
|---|---:|---:|---:|---:|---:|---:|---:|
| producer | 52 | 3.2% | 173.8% | 652% | 0.03% | 1.3% | 7.6% |
| read | 48 | 4.1% | 28.6% | 51% | 1.2% | 17.5% | 23.3% |
| complete | 48 | 3.1% | 65.7% | 478% | 0.0% | 1.6% | 10.7% |
| process | 10 | 1.9% | 4.3% | 9.7% | 0.0% | 0.0% | 0.0% |
| publishers | 131 | 4.0% | 36.7% | 185% | 0.1% | 6.6% | 17.7% |

A second estimate, the same build at two times of day inside R2, gives much lower figures for complete (5.5%) and read
(6.5% to 7.3%) and the same order for producer (67% to 141%) and publishers (35% to 45%).

The time-based warm-up reached its 10 s cap 121 times, only in head builds, mostly on batch-100 cells at 8,192 and
51,200 B where one operation takes 15 to 500 ms and the count per second cannot settle within 2%.

**Reliability.** One A/A pair is itself a noisy estimate of the noise. It is enough to say that this host cannot show
a throughput change below 30% in any I/O lane, and not enough to say what the Linux host's floor will be.

### 4.2 R2: head against the base before the audit (U2, U3, U8, U12)

**What it measures.** The same lanes, base `6c89de5`, head, base, head. 418 cells exist on both sides. The first head
run crashed in publishers, so endtoend and inbox have two pairings instead of four.

**A confound.** The base harness warms each cell up with 50 operations, head by time. In producer, publishers and
endtoend a throughput ratio therefore mixes the library with the harness. Process, read, complete and inbox are not
affected.

![R2 throughput ratio per cell](data/unmeasured-items-2026-11-27/charts/r2-throughput-ratio.png)

28 cells are labelled for throughput and 26 for allocation. The rule's own false-positive rate, measured on the 118
cells of other libraries whose code is identical in both trees: 3 throughput labels (2.5%) and 2 allocation labels
(1.7%). The repository's rows: 25 of 300 and 24 of 300. So most labels on the repository's rows are not chance, and a
few are.

**Throughput labels that hold up.** `process` `Princz` 512 B x 100: 4,482,370 to 6,793,220 msg/s, 1.52x. `process`
`Princz` 8,192 B x 100: 1,763,540 to 3,864,930 msg/s, 2.19x. `read` `Princz-readbuffer` 8,192 B x 100: 13,416 to
19,629 msg/s, 1.46x (four pairings 1.38x to 1.71x, ranges apart). The other 25 are Kafka, NATS and large-payload
cells whose pairings span 0.08x to 4.4x; they are in the appendix and they are noise or the warm-up confound until a
quiet host says otherwise.

**Allocation.**

![R2 allocation changes](data/unmeasured-items-2026-11-27/charts/r2-allocation-shown.png)

| Lane | Row | Payload x batch | Base B/op (range) | Head B/op (range) | Change | Lowest sample moved | Ranges |
|---|---|---|---|---|---:|---:|---|
| producer | `Princz` | 512 B x 100 | 2,278 (2,232 to 6,757) | 1,635 (1,616 to 1,644) | -643 B (-28.2%) | -616 B | apart |
| producer | `Princz` | 8,192 B x 1 | 2,296 (2,278 to 2,304) | 1,653 (1,625 to 1,662) | -644 B (-28.0%) | -653 B | apart |
| read | `Princz-readbuffer` | 8,192 B x 100 | 34,422 (31,598 to 41,270) | 24,910 (24,736 to 28,322) | -9,512 B (-27.6%) | -6,862 B | apart |
| producer | `Princz` | 512 B x 1 | 2,357 (2,278 to 3,577) | 1,717 (1,680 to 1,744) | -641 B (-27.2%) | -598 B | apart |
| endtoend | `PrinczDispatcher-p4` | 512 B x 1 | 3,606 (3,535 to 3,677) | 2,674 (2,638 to 2,732) | -932 B (-25.8%) | -898 B | apart |
| endtoend | `PrinczDispatcher-p4` | 8,192 B x 1 | 4,073 (3,930 to 4,172) | 3,263 (3,072 to 3,278) | -810 B (-19.9%) | -858 B | apart |
| producer | `PrinczArray` | 512 B x 100 | 2,212 (1,914 to 2,527) | 1,918 (1,904 to 2,017) | -294 B (-13.3%) | -10 B | overlap |
| publishers | `Confluent.Kafka-confirmed-raw-p64` | 512 B x 100 | 221,347 (221,102 to 225,796) | 193,806 (193,688 to 194,199) | -27,541 B (-12.4%) | -27,414 B | apart |
| publishers | `Dekaf-confirmed-raw-p16` | 512 B x 1 | 1,902 (1,775 to 2,281) | 1,674 (1,664 to 1,908) | -228 B (-12.0%) | -111 B | overlap |
| publishers | `Confluent.Kafka-confirmed-raw-p64` | 8,192 B x 100 | 1,088,650 (989,611 to 1,269,010) | 961,840 (961,826 to 961,941) | -126,812 B (-11.6%) | -27,786 B | apart |
| publishers | `RabbitMQ.Client-confirmed-raw-zerocopy-p16` | 512 B x 1 | 1,188 (1,090 to 1,518) | 1,067 (1,016 to 1,156) | -122 B (-10.2%) | -74 B | overlap |
| publishers | `Confluent.Kafka-confirmed-raw-p16` | 512 B x 100 | 215,510 (214,990 to 216,125) | 193,732 (193,688 to 193,928) | -21,778 B (-10.1%) | -21,302 B | apart |
| endtoend | `PrinczDispatcher-kafka-p16` | 512 B x 100 | 215,478 (214,869 to 216,386) | 194,760 (194,534 to 194,844) | -20,718 B (-9.6%) | -20,334 B | apart |
| publishers | `RabbitMQ.Client-confirmed-raw-batch-p16` | 512 B x 1 | 1,088 (1,076 to 1,135) | 985 (984 to 1,044) | -103 B (-9.5%) | -92 B | apart |
| publishers | `RabbitMQ.Client-confirmed-raw-p4` | 512 B x 1 | 1,087 (1,021 to 2,806) | 993 (984 to 1,044) | -94 B (-8.6%) | -37 B | overlap |
| publishers | `RabbitMQ.AMQP.Client-confirmed-raw-p64` | 512 B x 100 | 391,026 (384,820 to 400,034) | 357,402 (355,810 to 359,662) | -33,624 B (-8.6%) | -29,010 B | apart |
| publishers | `RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16` | 512 B x 1 | 1,195 (1,130 to 1,546) | 1,095 (1,018 to 1,136) | -100 B (-8.3%) | -113 B | overlap |
| publishers | `Confluent.Kafka-confirmed-raw-linger0-p16` | 512 B x 100 | 212,768 (212,579 to 213,301) | 195,288 (195,288 to 195,403) | -17,480 B (-8.2%) | -17,291 B | apart |
| endtoend | `PrinczDispatcher-kafka-linger0-p16` | 512 B x 100 | 213,601 (213,384 to 213,722) | 196,188 (195,929 to 196,378) | -17,413 B (-8.2%) | -17,455 B | apart |
| publishers | `RabbitMQ.AMQP.Client-confirmed-raw-p16` | 512 B x 100 | 382,986 (381,382 to 384,576) | 355,183 (354,233 to 356,026) | -27,803 B (-7.3%) | -27,150 B | apart |
| publishers | `RabbitMQ.AMQP.Client-confirmed-raw-p64` | 8,192 B x 100 | 1,220,790 (1,168,440 to 1,288,890) | 1,138,240 (1,133,810 to 1,143,840) | -82,554 B (-6.8%) | -34,634 B | apart |
| endtoend | `PrinczDispatcher-nats-p16` | 512 B x 100 | 498,582 (495,933 to 504,391) | 465,617 (465,058 to 465,783) | -32,965 B (-6.6%) | -30,874 B | apart |
| complete | `EricksonLopez` | 512 B x 100 | 3,697 (3,462 to 4,990) | 3,472 (3,426 to 5,837) | -226 B (-6.1%) | -37 B | overlap |
| endtoend | `PrinczDispatcher-p64-delete` | 8,192 B x 1 | 3,150 (2,976 to 3,494) | 2,962 (2,813 to 3,014) | -188 B (-6.0%) | -163 B | overlap |
| endtoend | `MassTransit` | 8,192 B x 1 | 294,990 (294,349 to 300,972) | 309,805 (299,979 to 314,501) | +14,814 B (+5.0%) | +5,630 B | overlap |
| publishers | `Dekaf-confirmed-raw-batch-p16` | 512 B x 1 | 1,682 (1,672 to 1,908) | 1,850 (1,784 to 2,120) | +168 B (+10.0%) | +112 B | overlap |

`PrinczArray` 512 B x 100 is labelled at -294 B on medians, but its lowest sample moved by -10 B: that label rests on
jitter of the base samples. The two rows of other libraries in the table are the false positives named above.

**U12.** `OutboxPhaseDeadline` entered with `f7613c2` on 2026-11-12. The base of R2 is four days newer and contains
it. R2 says nothing about U12.

**Reliability.** Allocation with ranges apart in all four pairings is the trustworthy part. Throughput outside the
process lane is not.

### 4.3 R3: the publishers lane, focused rows (U5 to U8)

**What it measures.** The publishers lane only, 23 rows, five samples of 20 iterations, base `df3522e`, head, base,
head. The first base run crashed after 74 of 138 cells when the Kafka broker went down. The base knew every row, so
nothing is missing on that side.

![Transports at batch 100](data/unmeasured-items-2026-11-27/charts/r3-transports.png)

The chart is head only and shows two things that are not U-items:

- **The AMQP 1.0 publisher allocates about one copy of the payload per message more than the AMQP 0.9.1 publisher**:
  3,566 B against 782 B per message at 512 B, 11,414 against 838 B at 8,192 B, 54,855 against 948 B at 51,200 B
  (`-p16` rows; corrected 2026-12-02: this gave 3.5, 11.1 and 53.6 KB, which are KiB as the chart draws them). The NATS
  rows allocate as much as the AMQP 1.0 row or more (4,492 to 4,803 B per message at 512 B). The Kafka rows allocate
  about half of it at 512 B (1,462 to 1,953 B, about 1.9 KB for Confluent against 3.6 KB) and about 2 KB less per
  message at the larger sizes (corrected 2026-12-02: this said the Kafka and NATS rows are in the same range as AMQP
  1.0). The counter is process-wide, so a row's bytes include its consumer. RabbitMQ.Client hands bodies out of pooled
  memory, which is why the 0.9.1 row carries almost nothing per payload byte. Both rows are read by the same
  RabbitMQ.Client consumer on the same queue (`benchmarks/Outbox.Comparisons/PublisherComparison.cs`), so the extra
  copy of the AMQP 1.0 row is made on the publish side, by the publisher or the AMQP 1.0 client (corrected 2026-12-02:
  this said it could also be made by the AMQP 1.0 client's consumer). It is a question to look into, not a defect
  yet. `options.md` already
  had it as a lead ("about 4 KB plus the payload size per message"); the five-sample rows confirm it: 4,347 B at
  512 B, 12,045 B at 8,192 B and 55,076 B at 51,200 B per message at batch 1, which is about 3.8 KB plus the payload.
- **Dekaf's median at 8,192 and 51,200 B is a third to a half of Confluent's**: 3,509 against 10,053 msg/s and 908
  against 1,684, the medians of all ten head samples, as in the U8 table below (corrected 2026-12-02: this gave 3,342
  against 6,857 and 868 against 1,870, the chart's figures, which are the median of the two head runs' medians in
  `lanes-cells.csv`, with two runs their mean). The two head runs disagree (1.14x and 0.25x at 8,192 B), so this is a
  lead about variance as much as about speed.

**U5 and U6**, `RabbitMQ.AMQP.Client-confirmed-raw-p16`, head against base:

| Payload x batch | Base msg/s (range) | Head msg/s (range) | Ratio | Base B/op | Head B/op | Change |
|---|---|---|---:|---:|---:|---:|
| 512 B x 1 | 2,258 (2,158 to 2,327) | 2,283 (2,166 to 2,465) | 1.011 | 4,315 | 4,347 | +31 B (+0.7%) |
| 512 B x 100 | 23,059 (20,324 to 24,422) | 23,959 (19,006 to 25,195) | 1.039 | 357,109 | 356,568 | -541 B (-0.2%) |
| 8,192 B x 1 | 2,096 (2,012 to 2,163) | 2,100 (2,036 to 2,251) | 1.002 | 12,113 | 12,045 | -68 B (-0.6%) |
| 8,192 B x 100 | 12,855 (12,460 to 14,374) | 11,906 (3,438 to 14,541) | 0.926 | 1,151,300 | 1,141,410 | -9,890 B (-0.9%) |
| 51,200 B x 1 | 1,486 (1,411 to 1,608) | 1,541 (1,452 to 1,607) | 1.037 | 55,160 | 55,076 | -84 B (-0.2%) |
| 51,200 B x 100 | 3,206 (2,110 to 3,435) | 2,510 (1,080 to 3,307) | 0.783 | 5,494,850 | 5,485,530 | -9,327 B (-0.2%) |

The `-p64` rows read the same (throughput 0.44x to 1.07x with every range overlapping; allocation -1.3% to +3.0%).
The batch-100 cells at 8,192 and 51,200 B swing between 0.25x and 1.13x from one pairing to the next: that is the
host, not the change.

**U7**, each `-zerocopy` row against its control in the same head run: throughput ratios 0.95x to 1.49x, every one
with overlapping ranges or with the two runs on opposite sides of 1. No difference shown.

**U8**, Dekaf against Confluent Kafka with linger 0 in the same head run:

| Row pair | Payload x batch | Dekaf msg/s | Confluent msg/s | Dekaf B/op | Confluent B/op | Change |
|---|---|---:|---:|---:|---:|---:|
| p16 | 512 B x 1 | 2,190 | 2,103 | 1,730 | 2,008 | -278 B (-13.8%) |
| p16 | 512 B x 100 | 15,724 | 18,388 | 176,306 | 195,327 | -19,020 B (-9.7%) |
| p16 | 8,192 B x 100 | 3,509 | 10,053 | 947,126 | 963,341 | -16,215 B (-1.7%) |
| p16 | 51,200 B x 100 | 908 | 1,684 | 5,250,350 | 5,264,280 | -13,929 B (-0.3%) |
| batch-p16 | 512 B x 1 | 2,215 | 2,198 | 1,761 | 2,024 | -263 B (-13.0%) |
| batch-p16 | 512 B x 100 | 15,143 | 16,532 | 149,786 | 193,744 | -43,958 B (-22.7%) |
| batch-p16 | 8,192 B x 100 | 9,543 | 9,518 | 917,801 | 961,754 | -43,953 B (-4.6%) |
| batch-p16 | 51,200 B x 100 | 2,579 | 2,899 | 5,219,270 | 5,262,680 | -43,405 B (-0.8%) |

Dekaf allocates less in every cell, clearly at 512 B. With a 5 ms linger the two clients are not comparable at batch 1:
Confluent publishes about 64 msg/s and Dekaf about 2,200, because librdkafka holds a single in-flight message for the
linger and Dekaf does not.

**Reliability.** Five samples and two runs per side make allocation changes above about 1% visible. Throughput at
batch 1 is steady (ranges of a few percent); at batch 100 with payloads of 8 KiB and more it is not.

### 4.4 R4: the micro rounds and the dispatcher session (U2, U3, U4, U10, U11)

**What it measures.** 61 classes in `Princz.Outbox.Benchmark/Benchmarks/Micro`, one per audit item. Each has a
`Control` (the code before the change, or today's library code for an idea not applied) and one or more candidates,
often a copy or a model of the library code, not the library itself. One operation is a batch or a loop over rows, so
the absolute time is per batch. Ten rounds; each arm of each round is its own process with 6 warm-up and 12 measured
iterations of 250 ms. No I/O, no database, no broker. 2,530 processes in 4 h 32 min, none failed.

**Counts.** 146 candidate arms: 66 faster, 30 slower, 50 no difference shown. An independent recomputation from the
raw measurements agrees with `micro.py`'s report in all 146 arms. 45 arms allocate a different number of bytes than
their control; all are listed in the appendix.

![Applied items](data/unmeasured-items-2026-11-27/charts/r4-micro-applied.png)

![New items](data/unmeasured-items-2026-11-27/charts/r4-micro-new.png)

![Follow-up and left-out items](data/unmeasured-items-2026-11-27/charts/r4-micro-followup-leftout.png)

![Interop formats](data/unmeasured-items-2026-11-27/charts/r4-micro-interop.png)

![ProtoPromise items](data/unmeasured-items-2026-11-27/charts/r4-micro-protopromise.png)

Every library item (M and N) with its numbers. "Audit" is the status in `micro-optimization-audit.md`, which is older
than the release notes: several "follow-up" and "new" items are in the library since 2026-11-16.

| Item | Arm | Case | Audit | Control ns | Arm ns | Ratio (lowest to highest round) | Ahead | Control B | Arm B | Label | Launch modes |
|---|---|---|---|---:|---:|---|---:|---:|---:|---|---|
| M01 | GetId |  | applied | 878.1 | 583.2 | 0.664x (0.623 to 0.668) | 10/10 | 0 | 0 | faster shown |  |
| M02 | DirectRead |  | follow-up | 3,994 | 333 | 0.083x (0.081 to 0.089) | 10/10 | 0 | 0 | faster shown |  |
| M02 | InlineArray |  | applied | 3,994 | 323 | 0.081x (0.078 to 0.110) | 10/10 | 0 | 0 | faster shown |  |
| M03 | ClearLiveOnly |  | follow-up | 1,792 | 1,665 | 0.927x (0.852 to 0.933) | 10/10 | 0 | 0 | faster shown |  |
| M03 | WindowMasked |  | follow-up | 1,792 | 1,668 | 0.930x (0.775 to 0.936) | 10/10 | 0 | 0 | faster shown |  |
| M03 | WindowSized |  | follow-up | 1,792 | 1,672 | 0.933x (0.784 to 0.936) | 10/10 | 0 | 0 | faster shown |  |
| M04 | Packed |  | applied | 1,236 | 1,153 | 0.933x (0.932 to 0.955) | 10/10 | 0 | 0 | faster shown |  |
| M05 | InlineHolders |  | applied | 629.7 | 527.3 | 0.837x (0.823 to 0.839) | 10/10 | 0 | 0 | faster shown |  |
| M06 | RefReadonly |  | applied | 460.0 | 452.3 | 0.984x (0.981 to 0.986) | 10/10 | 0 | 0 | no difference shown |  |
| M07 | Sequential |  | applied | 4,646 | 4,563 | 0.980x (0.897 to 1.033) | 7/10 | 0 | 0 | no difference shown | yes |
| M08 | CompareTo |  | applied | 7,066 | 760 | 0.107x (0.098 to 0.108) | 10/10 | 0 | 0 | faster shown |  |
| M09 | SkipInit |  | applied | 1,573 | 1,560 | 0.987x (0.945 to 1.022) | 7/10 | 0 | 0 | no difference shown |  |
| M10 | FetchOnce |  | applied | 10,277 | 8,674 | 0.872x (0.607 to 1.265) | 8/10 | 0 | 0 | no difference shown | yes |
| M11 | Embedded |  | follow-up | 323.8 | 209.8 | 0.649x (0.627 to 0.669) | 10/10 | 4,096 | 2,560 | faster shown |  |
| M12 | CappedAndTracked |  | follow-up | 18,377 | 23,109 | 1.258x (1.251 to 1.260) | 0/10 | 0 | 0 | slower shown |  |
| M13 | ValueSlots |  | follow-up | 548.0 | 565.1 | 1.031x (1.025 to 1.054) | 0/10 | 0 | 0 | no difference shown |  |
| M14 | ValueEntries |  | follow-up | 72.0 | 36.6 | 0.508x (0.496 to 0.523) | 10/10 | 896 | 0 | faster shown |  |
| M15 | Presized |  | follow-up | 7,460 | 6,032 | 0.807x (0.755 to 0.831) | 10/10 | 131,288 | 129,128 | faster shown |  |
| M15 | ValueRows |  | follow-up | 7,460 | 6,428 | 0.862x (0.833 to 0.902) | 10/10 | 131,288 | 139,352 | faster shown |  |
| M16 | ValuesWithWriteBack |  | follow-up | 157.1 | 267.0 | 1.700x (1.615 to 1.736) | 0/10 | 816 | 808 | slower shown |  |
| M17 | DirectUtf8 |  | follow-up | 601.1 | 358.7 | 0.596x (0.560 to 0.621) | 10/10 | 4,504 | 2,048 | faster shown |  |
| M18 | SkipInit |  | applied | 375.1 | 373.9 | 0.996x (0.847 to 1.000) | 10/10 | 0 | 0 | no difference shown | yes |
| M19 | Blocked |  | left out | 375.1 | 1,112.5 | 2.965x (2.362 to 2.977) | 0/10 | 0 | 0 | slower shown |  |
| M19 | Forced |  | left out | 375.1 | 375.2 | 1.000x (0.852 to 1.175) | 3/10 | 0 | 0 | no difference shown | yes |
| M20 | Packed |  | applied | 1,751 | 1,651 | 0.944x (0.918 to 0.963) | 10/10 | 0 | 0 | faster shown |  |
| M21 | CopyThenIndexOf |  | applied | 398.1 | 283.2 | 0.711x (0.706 to 0.725) | 10/10 | 0 | 0 | faster shown |  |
| M21 | SpanIndexOf |  | follow-up | 398.1 | 259.9 | 0.653x (0.646 to 0.665) | 10/10 | 0 | 0 | faster shown |  |
| M21 | Vector128Compare |  | follow-up | 398.1 | 341.4 | 0.858x (0.846 to 0.860) | 10/10 | 0 | 0 | faster shown |  |
| M22 | MonotonicIncrement |  | left out | 26,873 | 27,661 | 1.026x (0.992 to 1.064) | 5/10 | 0 | 0 | no difference shown |  |
| M22 | MonotonicRandom |  | left out | 26,873 | 30,582 | 1.138x (1.128 to 1.191) | 0/10 | 0 | 0 | slower shown |  |
| M23 | BulkIds |  | follow-up | 7,420 | 891 | 0.121x (0.057 to 0.132) | 10/10 | 0 | 0 | faster shown |  |
| M23 | IdPerRow |  | follow-up | 7,420 | 816 | 0.111x (0.052 to 0.132) | 10/10 | 0 | 0 | faster shown |  |
| M24 | OutValues |  | left out | 1,126 | 1,125 | 0.999x (0.995 to 1.132) | 6/10 | 0 | 0 | no difference shown | yes |
| N01 | GuardedMergeWalk | Order=InBatchOrder | applied | 1,714 | 68 | 0.040x (0.039 to 0.040) | 10/10 | 0 | 0 | faster shown |  |
| N01 | MergeWalk | Order=InBatchOrder | follow-up | 1,714 | 61 | 0.035x (0.035 to 0.036) | 10/10 | 0 | 0 | faster shown |  |
| N01 | GuardedMergeWalk | Order=Shuffled | applied | 1,869 | 1,845 | 0.983x (0.948 to 1.016) | 8/10 | 0 | 0 | no difference shown |  |
| N01 | MergeWalk | Order=Shuffled | follow-up | 1,869 | 1,906 | 1.020x (0.999 to 1.063) | 1/10 | 0 | 0 | no difference shown |  |
| N02 | BulkCopy |  | new | 42.7 | 18.0 | 0.420x (0.412 to 0.422) | 10/10 | 0 | 0 | faster shown |  |
| N03 | ClearUsed | Count=1 | new | 6.9 | 3.9 | 0.563x (0.557 to 0.604) | 10/10 | 0 | 0 | faster shown |  |
| N03 | ClearUsed | Count=100 | new | 70.7 | 62.7 | 0.887x (0.873 to 0.901) | 10/10 | 0 | 0 | faster shown |  |
| N04 | FetchWhenRead |  | new | 5,923 | 1,285 | 0.217x (0.131 to 0.237) | 10/10 | 0 | 0 | faster shown |  |
| N05 | ReserveOnce | PayloadBytes=512 | new | 1,574 | 1,010 | 0.639x (0.625 to 0.646) | 10/10 | 64 | 64 | faster shown |  |
| N05 | ReserveOnce | PayloadBytes=8192 | new | 24,363 | 10,724 | 0.442x (0.430 to 0.449) | 10/10 | 64 | 64 | faster shown |  |
| N06 | SwitchOnFormat |  | new | 5,414 | 1,290 | 0.238x (0.235 to 0.241) | 10/10 | 0 | 0 | faster shown |  |
| N07 | TickArithmetic | NowPerId=False | new | 738.5 | 421.0 | 0.570x (0.569 to 0.601) | 10/10 | 0 | 0 | faster shown |  |
| N07 | TickArithmetic | NowPerId=True | new | 2,483 | 1,475 | 0.593x (0.592 to 0.601) | 10/10 | 0 | 0 | faster shown |  |
| N08 | GenericStatic |  | new | 3,210 | 1,479 | 0.461x (0.444 to 0.486) | 10/10 | 0 | 0 | faster shown |  |
| N09 | ThreadSlot |  | new | 82.4 | 78.2 | 0.965x (0.871 to 1.144) | 9/10 | 0 | 0 | no difference shown | yes |
| N11 | Hoisted |  | new | 372.7 | 207.4 | 0.557x (0.554 to 0.561) | 10/10 | 0 | 0 | faster shown |  |
| N12 | SharedInstants |  | new | 9,444 | 6,691 | 0.709x (0.708 to 0.709) | 10/10 | 0 | 0 | faster shown |  |
| N13 | PendingFlag |  | new | 9,041 | 191 | 0.021x (0.021 to 0.021) | 10/10 | 0 | 0 | faster shown |  |
| N14 | WaiterIsThePublish |  | new | 65,873 | 15,105 | 0.229x (0.207 to 0.295) | 10/10 | 272,456 | 72 | faster shown |  |
| N15 | Merged |  | new | 125,196 | 69,432 | 0.554x (0.538 to 0.632) | 10/10 | 552,008 | 279,624 | faster shown |  |
| N16 | SlotList |  | new | 29,094 | 25,379 | 0.872x (0.871 to 0.874) | 10/10 | 0 | 0 | faster shown |  |
| N17 | CountThenCheck |  | new | 16,636 | 7,161 | 0.430x (0.430 to 0.431) | 10/10 | 0 | 0 | faster shown |  |
| N18 | SequenceRing |  | new | 4,245 | 1,675 | 0.395x (0.361 to 0.419) | 10/10 | 0 | 0 | faster shown |  |
| N19 | BoundOnly |  | new | 1,040 | 13 | 0.013x (0.013 to 0.015) | 10/10 | 0 | 0 | faster shown |  |
| N20 | CompareExchange |  | new | 51.2 | 13.8 | 0.270x (0.269 to 0.271) | 10/10 | 128 | 40 | faster shown |  |
| N21 | KeptUpperBound | Count=1 | new | 2,756 | 2,875 | 1.044x (1.041 to 1.047) | 0/10 | 0 | 0 | no difference shown |  |
| N21 | KeptUpperBound | Count=128 | new | 2,678 | 84 | 0.031x (0.031 to 0.032) | 10/10 | 0 | 0 | faster shown |  |
| N22 | Selector |  | new | 7,198 | 7,116 | 0.980x (0.864 to 1.144) | 7/10 | 0 | 0 | no difference shown | yes |
| N23 | NoToken |  | new | 37.0 | 10.2 | 0.275x (0.273 to 0.278) | 10/10 | 192 | 88 | faster shown |  |
| N23 | WhenAny |  | new | 37.0 | 145.5 | 3.919x (3.869 to 4.241) | 0/10 | 192 | 400 | slower shown |  |
| N24 | Alternate | Stream=Alternating | applied | 37,532 | 11,209 | 0.297x (0.294 to 0.345) | 10/10 | 1,335,296 | 0 | faster shown |  |
| N24 | AlternateOff | Stream=Alternating | applied | 37,532 | 37,583 | 0.996x (0.962 to 1.015) | 6/10 | 1,335,296 | 1,335,296 | no difference shown |  |
| N24 | Alternate | Stream=Burst | applied | 18,388 | 16,985 | 0.934x (0.912 to 0.983) | 10/10 | 167,936 | 110,048 | faster shown |  |
| N24 | AlternateOff | Stream=Burst | applied | 18,388 | 17,016 | 0.935x (0.916 to 0.986) | 10/10 | 167,936 | 167,936 | faster shown |  |
| N24 | Alternate | Stream=Fixed | applied | 11,624 | 10,506 | 0.907x (0.886 to 0.940) | 10/10 | 0 | 0 | faster shown |  |
| N24 | AlternateOff | Stream=Fixed | applied | 11,624 | 10,436 | 0.906x (0.884 to 0.933) | 10/10 | 0 | 0 | faster shown |  |
| N24 | Alternate | Stream=Jitter | applied | 36,152 | 35,673 | 0.985x (0.958 to 1.017) | 8/10 | 1,050,016 | 1,044,888 | no difference shown |  |
| N24 | AlternateOff | Stream=Jitter | applied | 36,152 | 34,857 | 0.966x (0.933 to 0.999) | 10/10 | 1,050,016 | 1,050,016 | no difference shown |  |
| N24 | Alternate | Stream=Rotating | applied | 36,086 | 36,933 | 1.015x (0.987 to 1.049) | 2/10 | 1,246,696 | 1,246,696 | no difference shown |  |
| N24 | AlternateOff | Stream=Rotating | applied | 36,086 | 35,414 | 0.979x (0.939 to 1.024) | 9/10 | 1,246,696 | 1,246,696 | no difference shown |  |
| N24 | Alternate | Stream=Skewed | applied | 17,418 | 16,008 | 0.912x (0.875 to 0.945) | 10/10 | 253,096 | 194,480 | faster shown |  |
| N24 | AlternateOff | Stream=Skewed | applied | 17,418 | 17,622 | 1.012x (0.959 to 1.088) | 4/10 | 253,096 | 253,096 | no difference shown | yes |
| N25 | CountThenCheck | Threads=1 | new | 28,032 | 7,341 | 0.262x (0.262 to 0.266) | 10/10 | 0 | 0 | faster shown |  |
| N25 | CountThenCheck | Threads=2 | new | 133,333 | 23,415 | 0.177x (0.153 to 0.193) | 10/10 | 0 | 0 | faster shown |  |
| N25 | CountThenCheck | Threads=4 | new | 496,556 | 46,282 | 0.093x (0.082 to 0.100) | 10/10 | 0 | 0 | faster shown |  |
| N25 | CountThenCheck | Threads=8 | new | 1,336,214 | 120,750 | 0.091x (0.084 to 0.095) | 10/10 | 0 | 0 | faster shown |  |
| N26 | Semaphore | Tasks=1, Hold=Sync | informational | 27,278 | 17,591 | 0.645x (0.638 to 0.647) | 10/10 | 0 | 0 | faster shown |  |
| N26 | Semaphore | Tasks=1, Hold=Yield | informational | 407,370 | 404,054 | 0.989x (0.952 to 1.013) | 7/10 | 200 | 192 | no difference shown |  |
| N26 | Semaphore | Tasks=4, Hold=Sync | informational | 27,742 | 17,590 | 0.634x (0.583 to 0.645) | 10/10 | 72 | 72 | faster shown |  |
| N26 | Semaphore | Tasks=4, Hold=Yield | informational | 1,101,929 | 1,164,300 | 1.056x (1.031 to 1.130) | 0/10 | 680 | 385,153 | slower shown |  |
| N26 | Semaphore | Tasks=8, Hold=Sync | informational | 27,650 | 17,648 | 0.638x (0.636 to 0.646) | 10/10 | 72 | 72 | faster shown |  |
| N26 | Semaphore | Tasks=8, Hold=Yield | informational | 1,119,049 | 1,181,145 | 1.044x (1.014 to 1.093) | 0/10 | 1,224 | 385,756 | no difference shown |  |

**The dispatcher session.** `Outbox.Gates.DispatchBenchmarks` builds the benchmark twice, against the base's library
and against head's, and runs them in ten paired rounds. One operation is one batch of 100 messages of 512 B through
`OutboxDispatcher` with an in-memory store and publisher.

![Dispatcher session](data/unmeasured-items-2026-11-27/charts/r4-session-dispatch.png)

| Method | Base ns (range) | Head ns (range) | Ratio (range) | Head ahead | Base B/op | Head B/op |
|---|---|---|---|---|---:|---:|
| `SynchronousPublish` | 6,310 (5,803 to 6,672) | 3,483 (3,438 to 3,540) | 0.556x (0.526 to 0.600) | 10 of 10 | 88 | 88 |
| `AsynchronousPublish` | 52,657 (51,875 to 53,577) | 50,317 (48,723 to 51,926) | 0.956x (0.931 to 0.972) | 10 of 10 | 15,448 | 15,454 to 15,493 |

The synchronous case is the dispatcher's own cost and it nearly halved. The base has two speed modes (about 5,810 ns
and 6,300 to 6,670 ns) and head is faster than both. In the asynchronous case head is ahead in all ten rounds by
4.4%, under the threshold, and allocates 5 to 49 B more per batch of about 15.4 KB.

**Reliability.** Strong for arms with a large, tight ratio. Weak for arms between 0.90x and 1.10x: M04 (0.933x), M20
(0.944x), N03 at 100 (0.887x), N16 (0.872x) and the N24 fixed and burst streams (0.91x to 0.93x) are ahead in 10 of 10
rounds with tight ranges, which is as good as this host gives, and they were ahead on the other hosts of 2026-11-16
too. The arms marked with launch modes (M07, M10, M18, N09, N22, M19 `Forced`, M24, N24 skewed off, I03, and nearly
all of P01) are not judged.

### 4.5 R5: two BenchmarkDotNet classes (U6, U13)

**What it measures.** `Amqp10MessageBenchmark`: building the AMQP 1.0 message object for one stored message (`Build`)
and building plus encoding it to bytes (`BuildAndEncode`), for a text or a uuid message id. `AmqpTypeNameBenchmark`:
getting the AMQP `type` string for a type id, formatted per message against cached per type id. Three process
launches each.

| Method | Payload | Id format | Median | Allocated |
|---|---:|---|---:|---:|
| `Build` | 512 B | text | 56.07 ns | 920 B |
| `BuildAndEncode` | 512 B | text | 338.60 ns | 2,296 B |
| `Build` | 512 B | uuid | 49.06 ns | 792 B |
| `BuildAndEncode` | 512 B | uuid | 323.28 ns | 2,248 B |
| `Build` | 65,536 B | text | 54.23 ns | 920 B |
| `BuildAndEncode` | 65,536 B | text | 1,464.20 ns | 67,320 B |
| `Build` | 65,536 B | uuid | 51.23 ns | 792 B |
| `BuildAndEncode` | 65,536 B | uuid | 1,350.85 ns | 67,272 B |

| Method | Type id | Median | Allocated |
|---|---:|---:|---:|
| `StringPerMessage` | 1 | 0.39 ns | 0 B |
| `CachedPerTypeId` | 1 | 1.86 ns | 0 B |
| `StringPerMessage` | 9102 | 2.69 ns | 32 B |
| `CachedPerTypeId` | 9102 | 1.23 ns | 0 B |

**Reliability.** The allocation columns are exact. `Build` does not depend on the payload size (it does not copy the
body); encoding allocates the body once more plus about 1.5 KB. The two 65,536 B `BuildAndEncode` rows have a standard
deviation near 160 ns because one launch of three ran in another mode (text: launch 2 at 1,706 ns against about
1,397 ns; uuid: launch 3 jumped from about 1,345 to about 1,720 ns after six iterations). The four type-name rows are
below 3 ns: their order (0.39 against 1.86 ns for id 1) is not a result. R5 has no base build, so U6 has absolute
numbers and no before value.

### 4.6 R6: E16, the body owner (U7)

**What it measures.** RabbitMQ.Client 7.3 alone, no library code: 4,000 confirmed publishes with 16 in flight, with
the client's own pooled copy of the body (`A-copy`) and with `bodyOwner` (`B-owner`), ten interleaved rounds per
payload size.

| Payload | Arm | msg/s median (range) | CPU µs per message | B per message | B / A | B ahead |
|---:|---|---|---:|---:|---|---|
| 512 B | A-copy | 13,643 (12,209 to 14,290) | 21.48 | 812 | | |
| 512 B | B-owner | 14,057 (12,922 to 14,414) | 29.30 | 812 | 1.033x | no difference shown |
| 8,192 B | A-copy | 9,222 (8,683 to 9,559) | 76.17 | 851 | | |
| 8,192 B | B-owner | 9,236 (8,876 to 9,657) | 89.84 | 863 | 0.997x | no difference shown |
| 65,536 B | A-copy | 2,259 (2,149 to 2,330) | 333.98 | 890 | | |
| 65,536 B | B-owner | 2,402 (2,263 to 2,472) | 373.05 | 909 | 1.078x | 10 of 10, ranges overlap |
| 1,048,576 B | A-copy | 169 (165 to 174) | 3,906 | 1,025 | | |
| 1,048,576 B | B-owner | 197 (187 to 206) | 4,334 | 941 | 1.167x (1.071 to 1.236) | 10 of 10, ranges apart |

**Reliability.** The run took 1 min 42 s, not the 30 to 45 minutes the guide estimated, so each round is short. The
1 MiB result is clear in direction; its size depends on which arm ran first in the round (1.108x against 1.215x).
CPU time per message comes from the Windows process clock, which steps in 15.6 ms, so on a round of a few hundred
milliseconds it is coarse; the 512 B figures (3.91 to 117.19 µs across rounds) show that. Read the CPU column as "not
lower with the owner", nothing finer.

### 4.7 R7: E17, the Kafka clients (U9): failed

**What it would measure.** The Confluent and the Dekaf publisher on the batch path and the window path, with 1 and 4
lanes, with and without a slow neighbour topic, to see whether a Dekaf batch waits for other lanes' sends.

**What happened.** Neither run produced a sample.

- Run 1 finished the 512 B and 8,192 B sizes and failed in a measured round of the Dekaf arm at 65,536 B on the batch
  path: `Delivery timeout exceeded while awaiting response`.
- Run 2 (`--slow-neighbour`) failed in the first Confluent warm-up: `Local_MsgTimedOut`.

Both clients run with the library's 20 s delivery limit, so both errors say the same thing: the broker did not answer
a produce request within 20 s. No size limit is involved; 64 KiB is far below the 1 MB limits. The rdkafka warning
before run 1 ("Coordinator load in progress") is a retried start-up message and not the cause.

**Probable cause, not verified.** E17 creates its topics per run and deletes them only at the end. Run 1 had written
an estimated 28 GB before the 64 KiB size, on a broker with a 512 MB heap and no volume. Twenty minutes later the
same broker dropped a produce request in R3 and went down for at least 25 s ("1/1 brokers are down"). The broker's
log could not be read afterwards (Docker Desktop was stopped), so this is inferred from the harness and the timing.

The earlier lead (34,600 against 47,500 msg/s without the neighbour, 11,200 against 21,800 with it) stands as it was:
neither confirmed nor contradicted.

### 4.8 R8: the inbox lane (U14)

**What it measures.** One delivery of a 468 B message, five samples of 40 deliveries. `Princz-repository` calls the
Npgsql inbox repository directly; `Princz-consumer-inmemory` goes through `InboxProcessor` inside MassTransit's
`InboxConsumer<T>` on MassTransit's in-memory transport; `MassTransit-consumer-inmemory` is MassTransit's own inbox
consumer. A first delivery commits its marker with the handler's transaction; a duplicate is rejected by
`INSERT ... ON CONFLICT DO NOTHING`.

![Inbox allocation](data/unmeasured-items-2026-11-27/charts/r8-inbox.png)

| Delivery | Row | msg/s median (range) | ms per delivery | B per delivery (range) |
|---|---|---|---:|---|
| first | `Princz-repository` | 659 (645 to 689) | 1.518 | 2,260 (2,243 to 2,276) |
| first | `Princz-consumer-inmemory` | 585 (568 to 617) | 1.710 | 26,750 (26,712 to 26,885) |
| first | `MassTransit-consumer-inmemory` | 60 (58 to 62) | 16.776 | 328,912 (325,157 to 329,041) |
| duplicate | `Princz-repository` | 1,915 (1,749 to 2,020) | 0.522 | 2,150 (2,137 to 2,159) |
| duplicate | `Princz-consumer-inmemory` | 1,506 (1,441 to 1,552) | 0.664 | 26,610 (26,560 to 26,631) |
| duplicate | `MassTransit-consumer-inmemory` | 245 (240 to 256) | 4.077 | 141,264 (140,430 to 141,298) |

The consumer row allocates about 24.5 KB more than the repository row. That difference is MassTransit's in-memory
transport and consume pipeline plus the processor's pooled attempt, not the repository. Against MassTransit's own
inbox the consumer allocates 12 times less on a first delivery and 5 times less on a duplicate, and handles about ten
times as many first deliveries per second (throughput is a lead).

**Reliability.** Allocation is within 1.5% inside each cell. There is no base run in this format; the base value comes
from the run-ci inbox lanes of R2 (three samples of 20), which agree with R8's head values within 1.1%.

### 4.9 R9: the stall arm (U15)

**What it measures.** A real worker (`ConcurrentBatches` 4, batch 100, 512 B) against the benchmark database, with a
publisher that can be told to hang for 2,000 ms.

- **Capacity**: 64 producers in a closed loop, nothing stalled: **12,839 msg/s** confirmed.
- **`--stall every`**: an open-loop producer at 5,000 msg/s for 30 s; every 10,000th publish hangs for 2 s.

  | Batches | n | p50 ms | p99 ms | p99.9 ms | max ms |
  |---|---:|---:|---:|---:|---:|
  | without a stall | 148,498 | 4,019 | 7,181 | 7,412 | 7,439 |
  | with a stall | 1,500 | 5,025 | 7,452 | 7,455 | 7,455 |

  Offered 5,000 msg/s, confirmed 4,310 msg/s, 15,036 messages confirmed later than the window's end plus one stall
  plus 1 s: OVERLOADED, exit code 2. 43.1 reads per second of 100 rows each is the 4,310 msg/s, so practically every
  read returned a full batch: the worker never caught up. 17 publishes stalled, none failed, the run drained.
- **`--stall first`**: the worker is idle, ten batches are committed at once, and the batch claimed first hangs. The
  first message of any *other* batch is confirmed **2,008.6 ms** after the wake (2,008.0 to 2,010.7 ms over five
  reps), the stalled batch after about 2,004 ms, everything after about 2,016 ms.

**What it means.** Both numbers come from the same design property. A drain dispatches one batch alone before it
starts further lanes, and the worker reads the notifier again only when the whole drain has ended. So one publish
that hangs for 2 s delays every row committed in those 2 s by up to 2 s, on all four lanes. Row locks are not the
cause: the claim skips locked rows. At 5,000 msg/s with a 2 s hang every 2 s of traffic, the worker spends most of its
time behind, and the median message is 4 s old when it is confirmed.

This is documented behaviour, bounded by `PublishBatchTimeout`. It is also the number behind the plan's open item E2
(several workers): today one slow route sets the latency of all routes.

(Noted 2026-12-02: since the change of 2026-12-02, commit `9da333c`, one hung publish holds only its own
lane when `ConcurrentBatches` is above 1, so a stall no longer stops new claims for the whole worker; this section
describes the build it measured. See [session-handoff-2026-12-02.md](session-handoff-2026-12-02.md) section 4.)

**Reliability.** A smoke check on a workstation: one run of each arm. The 2,008 ms is steady to 3 ms over five reps
because it is set by the stall length, not by the host. The capacity and the confirmed rate are leads.

## 5. Failures and what they say about the harnesses

| # | Where | What | Cause | Library defect? |
|---|---|---|---|---|
| a | R1 run A, publishers, `NATS.JetStream-confirmed-raw-p4` 51,200 B x 100, in warm-up | 96 of 100 confirmed, 4 retried | A PubAck slower than the 5 s request timeout; the harness sets no `AckTimeout` and treats any unconfirmed message as fatal. The same cell passed in 7 other runs | No: the dispatcher retried, as its contract says |
| b | R2 first head run, same row, 51,200 B x 1, in warm-up | 1 released, publisher unavailable | The same | No |
| c | R3 first base run, `Confluent.Kafka-confirmed-raw-fsync-batch-p16` | Produce request timed out after 20.9 s, broker down | The Kafka broker stalled or restarted. `KafkaEndpoint.DisposeAsync` then threw while deleting the topic and replaced the real error | No |
| d | R7, both runs | No sample | The broker did not answer within 20 s (section 4.7) | Not shown |
| e | R1 and R2 reports | `compare_results.py: error: unrecognized arguments` | The guide passed three positional arguments; the script takes `--baseline <dir> <current> <output>` | No. The reports in `data/.../reports/` were made afterwards with the right arguments; the guide is corrected |

Because `run-ci.sh` stops at the first failing lane, failures a and b each cost the endtoend and inbox lanes of their
run. That is why R1 has no A/A pair for those lanes.

Two more things the analysis found:

- The second head run of R2 took 110 minutes. Its endtoend lane took 87.2 minutes against 12.2 for the same build an
  hour earlier, with the same rows and about the same timed work (81 s against 95 s). About 75 minutes passed outside
  the clock. The Windows log shows no sleep; the session was unlocked at 17:11 in the middle of it. What took the time
  is not known.
- Head's publishers `environment.json` still says "50 warm-up operations per cell".

## 6. What is still not measured

- **U9** (Dekaf batch flush): E17 has to run to its end first.
- **U12** (phase deadline): needs the process lane and the dispatcher session against `f7613c2~1`.
- **U16** (E5 autovacuum).
- **U4's fix** (the alternate array after a message over 16 KiB): N24 has no stream with such a message.
- **U1 on a quiet host**, and with it every lane throughput in this file.
- **U6 before the change**: `Amqp10MessageBenchmark` on `df3522e`, if the class exists there.
- **`ZeroCopyBody` above 51,200 B** in the library, and the 1 MiB slab fix with it.
- **N09 with alternating serializer instances.**
- The four items with no harness: `ChargeUnavailableAfter`, the 1 MiB slab fix, the Wolverine publisher's closure,
  R-4 nested saves with EF's `retry_count`.
- Nothing here ran on Linux, with server GC, or with pinned cores.

## 7. Files

Everything is under `docs/performance/data/unmeasured-items-2026-11-27/`.

| File | Content |
|---|---|
| `raw-results.tgz` | The results folder as the runs wrote it (all `samples.json` and `environment.json`, R5, R6, R9), without the console log |
| `reports/` | The console log without build warnings, `micro.py`'s report, the two `compare_results.py` reports, the R5 tables, the R9 JSON |
| `micro/`, `session/`, `e16-samples/` | BenchmarkDotNet's CSV per micro class, the dispatcher session, E16's samples per round |
| `lanes-samples.csv`, `lanes-cells.csv` | Every lane sample (9,215) and every run x cell (2,743) |
| `r1-aa.csv`, `r2-head-vs-base.csv`, `r3-publishers.csv`, `r8-inbox.csv` | The comparisons of sections 4.1 to 4.3 and 4.8, one line per cell |
| `micro-rounds.csv`, `micro-items.csv`, `micro-u-items.csv`, `session-dispatch.csv` | Every micro process, every arm with its ratios, the arms per U-item, the session per round |
| `r5-bdn.csv`, `r6-e16.csv`, `r9-stall.csv` | Sections 4.5, 4.6 and 4.9 |
| `appendix-lanes.md`, `appendix-micro.md` | Every table, as the analysis wrote them |
| `analysis/` | The scripts that produced the CSV files and the appendices |
| `charts/` | The charts of this file and the two scripts that draw them (`make_micro_charts.py`, `make_lane_charts.py`; they need matplotlib and pandas) |

The micro rounds' full JSON reports (38 MB) are not on `main`: they are under `results/` at the tag
`record/unmeasured-items-2026-11-27`. The logs (28 MB) are only on the workstation, in
`Outbox-wt/review-round3/results/`. The scripts in `analysis/` read that folder by its local path, so set the paths before
running them elsewhere.
