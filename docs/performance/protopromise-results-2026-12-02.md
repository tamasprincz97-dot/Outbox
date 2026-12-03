# ProtoPromise: every result so far and the decisions they call for (2026-12-02)

This page gathers every measurement of items P01 to P06 (ProtoPromise against `Task`, `ValueTask` and the library's
current code), adds the Windows desktop runs of 2026-12-02, and turns them into decisions for the owner. The evaluation
itself, with the hazards and the earlier leads in full, is
[protopromise-evaluation-2026-11-22.md](protopromise-evaluation-2026-11-22.md). How to run the items is in
[protopromise-benchmarks-guide.md](protopromise-benchmarks-guide.md). The raw files of 2026-12-02 are in
[data/protopromise/desktop-2026-12-02](data/protopromise/desktop-2026-12-02/README.md); every earlier row is in
[data/protopromise/protopromise-all-runs.csv](data/protopromise/protopromise-all-runs.csv).

Everything here is a micro benchmark. Nothing was changed in the library and no end-to-end run used ProtoPromise, so
every gain below is a gain of nanoseconds per message inside one method, not a throughput figure.

**Corrected 2026-12-02** after the review of that day
([results-review-2026-12-02.md](results-review-2026-12-02.md), rows 1, 2, 7 and 8):

- P06's times and bytes with 15 waiters are per queue of 16 acquires, not per send. One P06 operation makes
  `Waiters + 1` acquires (`OperationsPerInvoke = Repeats`, and each repeat acquires `Waiters + 1` times;
  `P06_SendLock` in `ProtoPromiseBenchmarks.cs`). Desktop run 3: `Control` 1,061 ns per queue is 66 ns per acquire,
  `SemaphoreSlim` 512 ns is 32 ns, so about 34 ns saved per send, not about 550 ns. `SemaphoreSlim`'s 1,321 B per queue
  is about 83 B per acquire (88 B per waiting acquire). Sections 3, 4.3 and 5 (D1) are restated.
- D1 now quotes N26 `Hold=Yield` beside P06: with an await inside the lock, `SemaphoreSlim` was about 6% slower than
  DotNext's lock at 4 tasks, with no difference shown at 8, and allocated about 376 B per acquire. It is no longer called
  faster when contended.
- The Linux uncontended `SemaphoreSlim` figure 0.69 is from vm3 (three rounds, a host that cannot decide time), not
  from the reserved-cores VM (epyc10), which has no uncontended `SemaphoreSlim` figure.
- Section 5 (D3, D4, D6, D7, D8) is rewritten to match the owner's answer to D6 in section 0.

## 0. Owner's answer to D6 (2026-12-02)

**Production runs mostly on Linux.** So the Linux VM is the host that decides questions of time, and the desktop is
a second opinion. What that changes below:

- **D4 reopens** as a measured candidate: on Linux the arm the library needs (`PromiseFlowingContext`) is 13 to 38%
  faster in P01 and 23% faster in P03, with 0 B per message. It is not adopted yet: the next step is an end-to-end run
  on a quiet Linux host, and the process-wide switch (evaluation, points 1 and 2) still stands against it.
- **D1** still recommends `SemaphoreSlim`, but on Linux the gap to ProtoPromise's `AsyncLock` is wider: on epyc10
  with 15 waiters 0.667 against 0.485 (the desktop: 0.48 against 0.49). The uncontended Linux figure 0.69 is from vm3
  (three rounds, cannot decide time, corrected 2026-12-02); epyc10 has no uncontended `SemaphoreSlim` figure. So option
  C (a lock of the library's own) is worth measuring beside it on Linux, with N26.
- **D7 and D8** matter again: the interleaved runner and Ultra are the tools that explain a Linux result (both run on
  Linux with hardware counters, where Ultra samples through perf).
- D2, D3 and D5 do not change: P02 is slower on Linux too; the public API keeps `Task` and `ValueTask` for the
  dependency reason; the inbox's usual case (one delivery at a time) shows no gain on Linux (1.06).

## 1. The decisions in short

| # | What it concerns | Result | Recommended decision |
| --- | --- | --- | --- |
| D1 | RabbitMQ 0.9.1 publisher: the lock each send takes on its channel (DotNext `AsyncExclusiveLock`) | P06 on every host: ProtoPromise `AsyncLock` 0.47 to 0.53 of the time; `SemaphoreSlim` 0.64 to 0.66 uncontended (desktop) and 0.48 to 0.67 with 15 waiters. N26 with an await inside the lock (`Hold=Yield`, desktop): `SemaphoreSlim` about 6% slower at 4 tasks (1.056x); no difference shown at 8 (1.044x); about 376 B per acquire | **Adopt a replacement: `SemaphoreSlim(1, 1)`**, and drop the DotNext.Threading package. Not ProtoPromise. **Done 2026-12-02** (owner said go): the lock is `SemaphoreSlim(1, 1)`, the transport no longer depends on DotNext.Threading, not measured end to end; option C is N26's `Own` arm for the owner's Linux run |
| D2 | Phase deadlines (read, publish, save) as ProtoPromise `CancelationSource` | 3.1 to 4.2 times slower, 7.8 to 8.9 times with the token conversion, on every host | **Drop.** Keep `OutboxPhaseDeadline`. Done 2026-12-02: P02 removed from the benchmarks |
| D3 | `Promise` on the public API (`AsValueTask()` for callers) | 14 to 39% slower on the desktop whenever a call waits; faster on the Linux VM | **Keep `Task` and `ValueTask` on the public API** |
| D4 | `async Promise` inside the library on the per-message paths (dispatcher, publisher layers) | Fewer instructions on every host (0.67 to 0.92). Time: 28 to 47% faster on Linux; on the desktop at most 10% faster, and 13 to 28% slower in the arm the library would need | **Reopened (production is Linux): run end to end on Linux before deciding.** Not adopted yet |
| D5 | Inbox: a handler's begin and commit as promises | 10 to 28% slower on the desktop in every arm; on Linux faster at 16 deliveries, not at 1 | **Drop.** Done 2026-12-02: P05 removed from the benchmarks |
| D6 | Which host decides questions of time | The Linux VM and the desktop disagree in direction on P01, P03, P05; each agrees with itself | **Answered: mostly Linux.** The Linux host decides time |
| D7 | The interleaved runner (`counters` mode) | Read the allocating arms measured after P02 1.7 to 3.3 times slower than BenchmarkDotNet does: P02 left 85 to 190 MB of promoted garbage that made every later gen0 collection 35 to 60 times as long | **Fixed on the Linux VM 2026-12-02 (reproduced there with gen0 held at 16 MB; the desktop is not verified):** the runner collects fully before every block and writes the collections per block (section 4.2). Run 1's times stay unusable for allocating arms after P01 |
| D8 | Ultra profiles of P01, P03, P05 | Failed on a script bug (fixed, not rerun) | **D4 reopened: profile on Linux** with the end-to-end run; the desktop rerun (`ULTRA_ONLY=1`) is optional. Since D5 the script profiles P01 and P03 only |
| D9 | Housekeeping | The evaluation and guide are not on `main`; the micro README and `ci/micro-measure.sh` link to the guide | **Merge PR #26 after PR #25**; remove the ProtoPromise package once D1 and D4 are settled |

Sections 5 and 6 give each decision with its business operation, its options, the reasons for each and the
measurement behind each reason.

## 2. What was measured, where

### 2.1 The six items

Each item is a BenchmarkDotNet class with a `Control` arm (the library's code today) and candidate arms. `ControlAgain`
is identical to `Control` and shows the noise (the A/A arm). Ratios below are candidate time over `Control` time, so
**below 1 is faster** and above 1 is slower.

| Item | The business operation it stands for | Arms |
| --- | --- | --- |
| P01 | The outbox worker publishes one claimed row: it awaits the broker's confirm for that message, classifies the result and stores the outcome. `InFlight` is how many messages of one batch wait for confirms at once (16 is the default `PublishParallelism`); `Pending=True` means the confirm has not arrived when the method awaits it, which is the normal case with a real broker | `AsyncPromise` (internal promise), `PromiseFlowingContext` (the same with the execution-context switch the library would need), `PromiseAsValueTask` (promise handed out as `ValueTask`, the public-API use), `DefaultValueTask`, `PlainTask` |
| P02 | Each batch phase (read rows, publish, save outcomes) runs under a deadline. Today one reused `CancellationTokenSource` is reset per phase | `ProtoTokenOnly`, `CancelationSourceToBcl` (with the conversion every client call needs) |
| P03 | The RabbitMQ 0.9.1 publisher sends one message through two async layers (publisher, then confirmed channel). `LockPending` means another send holds the channel lock | `PromiseLayers` (both layers as promises), `PromiseInnerLayer`, `PromiseFlowingContext` |
| P04 | As P01, but the confirm completes on another thread, as the broker client's reader thread does | as P01 |
| P05 | The inbox: a consumer handler begins its deduplication transaction and commits it, per delivery | `PromiseAsValueTask`, `PromiseFlowingContext` |
| P06 | The lock a RabbitMQ 0.9.1 send takes on its channel, with 0 or 15 other sends waiting | `ProtoPromiseAsyncLock`, `Semaphore` (`SemaphoreSlim(1, 1)`) |

### 2.2 The hosts and runs

| Run | Host | Rounds | What it gives |
| --- | --- | --- | --- |
| `epyc10` (2026-11-22) | Linux 6.8 cloud VM, AMD EPYC, 4 vCPU, two reserved cores, PMU exposed | BDN 10 rounds; interleaved counters, 3 launches | Time and user-mode instructions |
| `ws10` (2026-11-27) | Windows 11 desktop, Ryzen 9 9900X, measured processes on logical 14 and 16 | BDN 10 rounds | Time |
| Desktop run 1 (2026-12-02) | Same desktop | Interleaved, time only, 3 launches of 40 blocks | Time with every arm in one process |
| Desktop run 2 (2026-12-02) | Same desktop, administrator shell | BDN 3 rounds with ETW counters | Instructions, cycles, branch misses (times carry the ETW cost) |
| Desktop run 3 (2026-12-02) | Same desktop | BDN 10 rounds | Time; the run that decides time on this host |
| Desktop run 4 (2026-12-02) | Same desktop | Ultra profiles | **Failed** (section 7) |

Earlier leads (smoke, one out-of-process round, three rounds on a first VM, five rounds on the workstation) are in the
evaluation page and in the CSV. They are not used for decisions here.

Runtime on the desktop: .NET 10.0.15, Concurrent Workstation GC, no `DOTNET_` variables. On the Linux VM: .NET 10.0.14.
Docker Desktop was quit and WSL shut down for every desktop run. No host-load record was taken on 2026-12-02.

### 2.3 How a verdict is reached

- **Time.** `micro.py` pairs each candidate with `Control` per round and takes the median of the per-round ratios (not
  the ratio of medians; the two differ when the distributions are skewed). An arm is faster or slower when it is ahead
  or behind in at least 9 of 10 rounds by at least the host class's threshold (5% on a shared host). An arm whose
  `ControlAgain` moves further than the candidate is "not judged", and arms whose rounds fall into separate speed modes
  are flagged "launch modes" (multimodality across processes).
- **Instructions.** Retired instructions barely move with host noise: the A/A arm reads 0.98 to 1.03 in every desktop
  round and 1.000 ± 0.005 on the Linux VM. They say how much work an arm does, not how long it takes.
- **Agreement across hosts.** A result counts as settled when the hosts agree in direction. Where they disagree, the
  instruction counts say whether the difference is in the work or in how fast the machine does it.

## 3. Results by item

The table compares the three ten-round runs. Desktop figures of 2026-12-02 are run 3; instruction counts are desktop
run 2 and the Linux VM's interleaved counters.

| Item, case | Arm | Linux VM | Desktop 11-27 | Desktop 12-02 | Instructions, desktop | Instructions, Linux | Bytes per op |
| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |
| P06, 0 waiters | `ProtoPromiseAsyncLock` | 0.47 | 0.53 | 0.53 | 0.45 | 0.36 | 1 |
| P06, 0 waiters | `Semaphore` | 0.69 (vm3, 3 rounds; no epyc10 figure) | 0.66 | 0.64 | 1.16 | | 1 |
| P06, 15 waiters | `ProtoPromiseAsyncLock` | 0.49 | 0.49 | 0.49 | 0.50 | 0.60 | 1 |
| P06, 15 waiters | `Semaphore` | 0.67 | 0.49 | 0.48 | 0.52 | 0.49 | 1 to 1,321 |
| P02 | `ProtoTokenOnly` | 3.1 | 4.1 | 4.2 | 2.55 | 2.65 to 2.69 | 0 |
| P02 | `CancelationSourceToBcl` | 8.9 | 8.1 | 7.8 | 5.26 | 4.8 to 6.4 | 0 to 86 |
| P01, 16 pending | `AsyncPromise` | 0.58 | 0.89 | 0.90 | 0.68 | 0.70 | 133 to 0 |
| P01, 64 pending | `AsyncPromise` | 0.53 | 0.88 | 0.92 | 0.68 | 0.67 | 147 to 0 |
| P01, 1 pending | `AsyncPromise` | 0.72 | 1.03 | 1.05 | 0.77 | 0.76 | 0 |
| P01, 16 pending | `PromiseFlowingContext` | 0.62 | 0.92 | 0.94 | 0.82 | 0.82 | 133 to 0 |
| P01, 1 pending | `PromiseFlowingContext` | 0.87 | 1.13 | 1.16 | 0.92 | 0.87 to 0.88 | 0 |
| P01, 16 pending | `PromiseAsValueTask` | 0.68 | 1.15 | 1.14 | 0.90 | 0.93 | 133 to 0 |
| P01, 1 pending | `PromiseAsValueTask` | 0.93 | 1.37 | 1.39 | 1.02 | 1.00 | 0 |
| P01, 1 pending | `DefaultValueTask`, `PlainTask` | 1.20, 1.23 | 1.15, 1.17 | 1.16, 1.20 | 1.01 | 1.02 to 1.2 | 0 to 152 |
| P03, lock free | `PromiseLayers` | 0.64 | 1.09 | 1.13 | 0.77 | GC-affected | 280 to 0 |
| P03, lock held | `PromiseLayers` | 0.64 | 1.05 | 1.00 | 0.75 | GC-affected | 280 to 0 |
| P03, lock free | `PromiseFlowingContext` | 0.77 | 1.17 | 1.19 | 0.92 | 0.89 to 0.90 | 280 to 0 |
| P04, 16 in flight | `AsyncPromise` | 0.71 (8/10) | 0.96 | 0.95 (below 5%) | 0.80 | 0.77 to 0.82 | 133 to 0 |
| P04, 16 in flight | `PromiseAsValueTask` | | 1.11 | 1.11 | 0.91 | | 133 to 0 |
| P05, 16 deliveries | `PromiseAsValueTask` | 0.79 | 1.09 | 1.10 | 0.92 | 0.90 to 0.97 | 410 to 144 |
| P05, 16 deliveries | `PromiseFlowingContext` | 0.84 | 1.18 | 1.19 | 1.02 | 1.01 | 410 to 144 |
| P05, 1 delivery | `PromiseFlowingContext` | 1.06 | 1.25 | 1.28 | 1.09 | 1.06 | 144 |

The Linux VM column is epyc10 (ten rounds) except P06 `Semaphore` at 0 waiters, which only vm3 measured. P06's bytes
per op with 15 waiters are per queue of 16 acquires: `Semaphore`'s 1,321 B is about 83 B per acquire (88 B per waiting
acquire).

Absolute times on the desktop (run 3, `Control`): P01 at 16 pending 54.3 ns per message, P03 lock free 94.2 ns, P04 at
16 87.2 ns, P05 at 16 156.0 ns, P06 uncontended 27.9 ns per acquire and with 15 waiters 1,061 ns per queue of 16
acquires (66 ns per acquire).

### P06, the send lock: settled uncontended, not when the holder awaits

Every host agrees, and the instruction counts agree with the time. ProtoPromise's `AsyncLock` takes half the time of
DotNext's `AsyncExclusiveLock` with and without waiters. `SemaphoreSlim` is a third faster uncontended and as fast as
`AsyncLock` with 15 waiters on the desktop (two thirds of DotNext's time on epyc10). Its cost: with 15 waiters it
allocates 1,321 B per operation, a queue of 16 acquires, so about 83 B per acquire, where the others allocate 1 B per
queue. Uncontended it retires 16% more instructions than DotNext and is still faster.

P06 queues every waiter before the first release and holds the lock for no time. N26 (`RabbitMqSendLockBenchmarks`,
desktop, 2026-11-27, ten rounds) holds it across an await (`Hold=Yield`), as a send does when the sequence number or the
socket write completes later, and passes a cancelable token as the publisher does. There `SemaphoreSlim` took 1.056 of
DotNext's time at 4 tasks (faster in 0 of 10 rounds) and 1.044 at 8, and allocated 385,153 B per operation of 1,024
acquires against DotNext's 680 B, about 376 B per acquire. Uncontended (`Hold=Sync`) it took 0.634 to 0.645.
So `SemaphoreSlim` is faster uncontended; contended, the two benchmarks disagree, and it is not called faster.

### P02, the phase deadline: settled

ProtoPromise's cancellation is 3 to 4 times slower than the reused source without the conversion and 8 to 9 times
slower with it, on every host and in every round, with 2.5 and 5.3 times the instructions. Every client the library
calls takes a BCL `CancellationToken`, so the conversion is not optional.

### P01, P03, P04: less work everywhere, faster only on Linux

The promise arms retire fewer instructions on both hosts, by nearly the same factor (P01 `AsyncPromise` at 16 pending:
0.68 on the desktop, 0.70 on Linux). Time follows the instructions on Linux and does not on the desktop:

- On Linux, time drops more than the instructions (0.58 time for 0.70 instructions).
- On the desktop, time drops less than the instructions (0.90 time for 0.68 instructions). At 1 in flight the promise
  does 23% less work and takes 5% longer.

The two desktop runs, eleven days apart, agree with each other within 4% on every arm of these items. The result of
2026-11-27 that looked unresolvable for P01 is now reproduced, so the desktop result is a property of the host, not
noise. What makes the promise code run at a lower rate of instructions per cycle on the desktop is not known (section 7).

The arm the library would actually need is `PromiseFlowingContext`: the dispatcher keeps its batch span in
`Activity.Current` and logger scopes are `AsyncLocal`, so the execution context must flow. On the desktop that arm is
6% faster at best (P01 at 16 pending, 8 of 10 rounds, so not a verdict) and 16 to 19% slower in P01 at 1 in flight and
in P03.

### P05, the inbox: slower on the desktop, mixed on Linux

On the desktop both arms are slower in every round of both runs, by 10 to 28%. On Linux they are faster at 16
deliveries and not at 1. A consumer usually handles one delivery at a time, which is the case that is slower on both
hosts for the flowing-context arm (1.06 Linux, 1.25 to 1.28 desktop).

## 4. What the desktop runs add about method

### 4.1 Run 2's times are not run 3's times

With the ETW counters on, `Control` of P01 at 1 pending reads 67.8 ns in run 2 and 45.1 ns in run 3; P03 lock free
152 ns against 94 ns. The ETW session costs time, unevenly across cases. Run 2 is used for instructions only.

### 4.2 The interleaved runner inflates some `Control` arms

| Case | `Control`, interleaved (run 1) | `Control`, BenchmarkDotNet (run 3) | Factor | `Control` allocates |
| --- | ---: | ---: | ---: | --- |
| P01, 1 pending | 44.5 ns | 45.1 ns | 0.99 | 0 B |
| P01, 16 pending | 50.5 ns | 54.3 ns | 0.93 | 133 B |
| P04, 1 in flight | 300.4 ns | 305.9 ns | 0.98 | 0 B |
| P04, 16 in flight | 204.7 ns | 87.2 ns | 2.35 | 133 B |
| P05, 1 delivery | 253.1 ns | 147.1 ns | 1.72 | 144 B |
| P05, 16 deliveries | 495.3 ns | 156.0 ns | 3.18 | 410 B |
| P03, lock free | 309.4 ns | 94.2 ns | 3.28 | 280 B |
| P06, 15 waiters | 1,137 ns | 1,061 ns | 1.07 | 1 B |

So run 1's large gains for non-allocating promise arms in P03 (0.30 to 0.36), P04 at 16 (0.37 to 0.44) and P05 at 16
(0.55 to 0.65) come from `Control` being slow in that process, not from the promise arms being fast. Allocation is
the common factor in P03, P04 and P05, but P01 at 16 pending allocates 133 B and is not inflated, so allocation alone
does not explain it.

**Cause, found on 2026-12-02 (D7).** The runner ran every class of the filter in one process, in name order. P02's
`CancelationSourceToBcl` arm allocates 86 B per operation, and enough of it survives its first collections that 85 to
190 MB of heap were left behind, promoted out of gen0; no full collection came afterwards to free them (a full collection
after P02 leaves 0.2 MB). From then on every gen0 collection took 7 to 12 ms instead of 0.2 ms, and only the arms
that allocate pay for collections. P01 ran before P02, which is why it is clean; the
non-allocating arms of every class are clean. The allocating candidates are hit as well: P06's `Semaphore` with 15
waiters (1,321 B per operation) read 848 to 1,025 ns in run 1 against 512 ns in run 3. Measured on the Linux VM with the
P02 of commit `1315831` put back for the test and gen0 held to 16 MB (`DOTNET_GCgen0size=0x1000000`, the desktop's
BenchmarkDotNet gen0 runs about 17 MB per collection), two launches of each:

| P01 to P06 in one process | GC pause per 40 ms block, before | after | `Control` ns/op, before | after | Candidate / `Control`, before | after |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| P03 lock free, `PromiseLayers` | 9.5 / 17.9 ms | 0.44 / 0.52 ms | 354 / 425 | 285 / 302 | 0.63 / 0.53 | 0.84 / 0.83 |
| P03 lock pending, `PromiseLayers` | 13.2 / 11.9 ms | 0.43 / 0.33 ms | 470 / 492 | 319 / 362 | 0.59 / 0.59 | 0.82 / 0.84 |
| P04 at 16, `AsyncPromise` | 9.4 / 6.2 ms | 0.40 / 0.40 ms | 363 / 351 | 329 / 306 | 0.63 / 0.65 | 0.73 / 0.79 |
| P06 at 15 waiters, `Semaphore` (its own pause) | 26.0 / 8.7 ms | 0.32 / 0.58 ms | 2,700 / 2,615 | 2,240 / 2,644 | 0.86 / 0.85 | 0.58 / 0.58 |
| P01 at 16 pending (before P02), `AsyncPromise` | 0.46 / 0.43 ms | 0.44 / 0.46 ms | 130 / 119 | 147 / 151 | 0.78 / 0.80 | 0.75 / 0.72 |

"Before" is the old runner (`--no-collect`), "after" the fix: a full collection (`GC.Collect`, finalizers,
`GC.Collect`) before every block, outside the measured window, as BenchmarkDotNet does before each iteration. The GC
pause per block returns to P01's level, and the ratios move toward what BenchmarkDotNet reads on the same VM with the
same gen0 (short job: P03 lock free 0.89 with `Control` at 270 ns, lock pending 0.87 at 318 ns, P04 at 16 0.81 at
291 ns). Agreement with BenchmarkDotNet is within this VM's noise, not proven: the same configuration with the
collection reads P03 lock free 0.83 to 0.84 in this sequence and 0.95 to 0.96 on the current tree. The P03 shift is
larger than that spread; the P04 at 16 shift is only marginally larger. Single-launch `Control` times swing about ±20%
for reasons not tied to GC pause (P01 at 16, measured before P02, moved from 130 / 119 to 147 / 151 ns with the same
pause), so the pause columns carry the evidence, not the ns columns.
Longer blocks do not help: with 200 ms blocks and no collection, P03 lock free read 0.40 with 177 ms of GC pause per
block. The arms that allocate nothing (28 arm and case pairs) move by a median of 0.01 to 0.04 (at most 0.08 to 0.22,
in P02, P06 and P01) between a launch without and one with the collection, as much as two launches of the same mode move
(medians 0.02 and 0.04; single arms move by up to 0.15 between two launches of one mode, and the A/A arm reads 0.88 to
0.91 in one launch), so no distortion is detectable above about 0.1 to 0.15 on this VM. Without P02 (the tree since `cd6bb0b`) the effect is gone
even without the collection: P03 and P04 at 16 read 0.3 to 0.5 ms of GC pause per block with gen0 at 16 MB. The
ratios still shift with the collection (P03 `PromiseLayers` 0.86 to 0.95 lock free and 0.86 to 0.96 lock pending, P04
at 16 `AsyncPromise` 0.81 to 0.87), two to three times the median launch spread.
One consequence of the collection: with this VM's default gen0 budget, a 40 ms block of even the most allocating arm
(P03 `Control` at 280 B per operation, about 39 MB per block; P06 `Semaphore` at 1,321 B) never fills gen0, so it
reads no collection and no GC pause at all. Allocation's GC cost is then not charged in the time on Linux (about
0.2 ms per collection, amortised); read it from the bytes per operation, or from BenchmarkDotNet, whose iterations
are long enough to contain collections. The instruction counts (PMU mode) of P03 include gen0 work on the benchmark
thread, and how the collection changes them has not been measured. With this VM's own gen0 budget (about 150 MB per collection: it reports a 260 MB L3)
the same P02 effect costs 1.1 to 2.2 ms per block instead of 9 to 18 ms, which is why a Linux run hardly shows it.

Run 1 therefore stays valid only for arms that allocate nothing, and for every arm of P01; its P03, P04 at 16, P05 and
P06 `Semaphore` times are not usable. The runner now writes `gen0`, `gen1`, `gen2` and `gc_pause_us` per block, and
`counters.py` shows gen0 per block, so a repeat of this would show in the report.

### 4.3 What a gain here is worth end to end

A RabbitMQ 0.9.1 publish with 16 in flight ran at 10,897 messages per second in experiment E3 (about 92 µs of wall time
per message) and allocated 1,064 to 1,431 B per message in the publishers lane of 2026-11-27. Against that:

- D1's lock saves about 10 to 13 ns per send uncontended (27.9 to 14.7 or 17.9 ns) and, in P06's shape, about 34 ns per
  send when 15 sends wait: 0.01% and 0.04% of 92 µs (desktop, run 3). P06's operation with 15 waiters is a queue of 16
  acquires, so 1,061 to 512 ns per queue is 66 to 32 ns per acquire (corrected 2026-12-02; this said about 550 ns and
  0.6%). In N26's shape, with an await inside the lock, `SemaphoreSlim` saves nothing (section 3, P06).
- D4's promise saves 133 to 147 B per message where the BCL pool misses (about 10% of a 0.9.1 publish's allocation) and
  5 ns of time on the desktop.

Neither moves throughput measurably by itself. D1 is still worth doing for the dependency it removes; its contended
case is not a reason (34 ns per send in P06; in N26 `Hold=Yield` about 6% slower at 4 tasks, no difference shown at 8).
D4's case rests on allocation and on the Linux time gain, against the process-wide switch; the Linux end-to-end run
decides it (D4).

## 5. Decisions recommended

### D1. Replace the RabbitMQ send lock: adopt `SemaphoreSlim(1, 1)`

**Where:** the RabbitMQ 0.9.1 publisher. A send takes the channel's send lock before `BasicPublishAsync`
(`RabbitMqConfirmedChannel`, `AsyncExclusiveLock`; `SemaphoreSlim` since D1 was done on 2026-12-02). `TrySend` tries
the lock without waiting, and a batch's send run (`RabbitMqOutboxPublisher.SendRunAsync`) takes it once for the whole
run. At the defaults (4 channels, `PublishParallelism` 16) about four sends share a channel, so at most about 3 wait,
not 15 (corrected 2026-12-02; this said the 15-waiter case is the normal one under load).

| Option | For | Against | Evidence |
| --- | --- | --- | --- |
| **A. `SemaphoreSlim(1, 1)` (recommended)** | 0.64 to 0.66 of the time uncontended (desktop; 0.69 on vm3, three rounds; N26 `Hold=Sync` 0.634 to 0.645); part of the BCL; removes the transport's only DotNext use, so the package drops DotNext.Threading | Contended, not faster: 0.48 (desktop) to 0.67 (epyc10) in P06, but in N26 `Hold=Yield` (desktop) about 6% slower at 4 tasks (1.056x, faster in 0 of 10 rounds); no difference shown at 8 (1.044x). Allocates in the contended case: about 83 B per acquire in P06's shape (1,321 B per queue of 16), about 376 B per acquire in N26 `Hold=Yield` with a cancelable token (385,153 B per 1,024 acquires, DotNext 680 B) | P06 on three ten-round runs; N26 (`RabbitMqSendLockBenchmarks`, desktop, 2026-11-27, ten rounds) |
| B. ProtoPromise `AsyncLock` | Fastest everywhere (0.47 to 0.53), 1 B | Adds ProtoPromise to the RabbitMQ package; whether awaiting it from an ordinary `async` method needs the process-wide switch is not checked | P06 |
| C. A lock of the library's own (as the AMQP 1.0 send gate) | No dependency, no allocation with waiters | Written only as N26's `Own` arm (`OwnSendLock`, benchmark project); not measured; the library's copy would need its own tests | none yet |
| D. Keep DotNext | No change; in N26 `Hold=Yield` `SemaphoreSlim` is about 6% slower at 4 tasks (1.056x); no difference shown at 8 (1.044x) | Twice the time of every alternative in P06; keeps the DotNext.Threading dependency | P06; N26 |

What would decide between A and C: run N26 (its `Own` arm is option C) and the `RabbitMQ.Client-confirmed-raw-p16`
row of the publishers lane with each, on the Linux host. The figure to watch is bytes per contended acquire: N26
`Hold=Yield` puts option A at about 376 B per acquire with a cancelable token (every acquire of the operation counted,
so a waiting acquire costs more); C is built to allocate nothing with waiters (pooled waiters, not yet measured). If the
lane's bytes per message with A exceed those with C by more than the host's A/A spread, take C; if they do not, A
stands. Time decides only if N26 on Linux shows C ahead of A in `Hold=Yield` beyond that spread (N26 has no
`ControlAgain` arm; P06's gives the host's spread).

### D2. Drop ProtoPromise cancellation for the phase deadlines

**Where:** each batch's read, publish and save phases. Nothing to change: `OutboxPhaseDeadline` stays. P02 is slower by
3 to 9 times on every host with no option that is faster. Close P02.

### D3. Keep `Task` and `ValueTask` on the public API

**Where:** `IOutboxPublisher`, `IOutboxStore`, the inbox repository and every other contract in
`Princz.Outbox.Abstractions`, which third parties implement.

- For keeping, the reason that does not depend on the host: a `Promise` type would put ProtoPromise into the
  Abstractions package, which references only the ULID package, and into every third-party implementation.
- For changing: on Linux, the host that decides time since D6, `PromiseAsValueTask` is faster where calls wait: 0.68
  at 16 pending and 0.93 at 1 in P01 (epyc10). On the desktop the same arm is 14 to 39% slower whenever the call waits
  (P01 at 1, 16, 64; P04 at 16; P05), on both dates.
- Decision: keep, on the dependency (rewritten 2026-12-02: this rested on desktop time before the owner's answer to
  D6). No measurement planned.

### D4. `async Promise` inside the library: reopened, pending the Linux end-to-end run

**Where:** the per-message methods of the dispatch worker (the lone publish, parallelism 1 and the alone retry) and of
the publishers (RabbitMQ's two layers, Kafka, NATS and AMQP 1.0's one or two).

Production runs mostly on Linux (D6, owner, 2026-12-02), so D4 is reopened. Nothing is adopted until the run below.
Until then the library stays as it is (option A); option B is the candidate the run decides on. Option D is not tried.

| Option | For | Against | Evidence |
| --- | --- | --- | --- |
| A. Do not adopt (the state until the run) | No process-wide switch, no new dependency, no regression on the desktop | Leaves 133 to 147 B per message where the BCL pool misses, and the Linux time gain | Desktop: flowing arm 16 to 19% slower in P01 at 1 and in P03, on both dates |
| B. Adopt with the flowing switch (the candidate) | 0 B per message; on Linux 13 to 38% faster in P01 and 23% in P03 | The switch is process-wide and cannot be turned off: the library would set it for its host and every other ProtoPromise user. On the desktop it is slower in most cases. Pools never shrink | P01, P03 on both hosts; evaluation, points 1, 2 and 6 |
| C. Adopt without the switch | Fastest promise arm | Breaks `Activity.Current` and logger scopes after an await | evaluation, point 1 |
| D. Vendor ProtoPromise as internal source | The switch and pools become the library's own, not the host's | 239 files to keep in step; not tried | evaluation, last section |

What decides it: the publishers lane rows `RabbitMQ.Client-confirmed-promise-p16` against
`RabbitMQ.Client-confirmed-layers-p16` (`benchmarks/Outbox.Comparisons/README.md`, "The ProtoPromise pair") on a
quiet Linux host. Adopt option B only if the promise row beats the layers row in messages per second or bytes per
message beyond the A/A spread measured on the same host. The host is the owner's to name.

### D5. Drop promises in the inbox

**Where:** a consumer handler that receives a message, begins the deduplication transaction
(`INSERT ... ON CONFLICT DO NOTHING`) and commits it. Slower on the desktop by 10 to 28% in every arm on both dates,
and slower or equal on Linux at one delivery at a time. Close P05.

### D6. Which host decides time: answered, mostly Linux

**Answered 2026-12-02 by the owner: production runs mostly on Linux.** The Linux host decides questions of time; the
desktop is a second opinion (section 0).

The two ten-round hosts agree on P02 and P06 and on allocation, and disagree in direction on P01, P03 and P05. Each
reproduces itself. Instruction counts agree, so the hosts do the same work and run it at different speeds.

Neither VM nor desktop is a production host: the VM has 4 vCPUs and a PMU under KVM; the desktop boosts its clocks and
shares the machine. The Linux decisions (D1 option C, D4, D8, and a check of the D7 fix) wait on a quiet Linux host, bare metal or reserved
cores, which the owner has yet to name.

### D7. The interleaved runner: fixed (a full collection before every block)

The cause and the measurements are in section 4.2: one class (P02) left 85 to 190 MB of promoted garbage in the shared
process, every later gen0 collection took 35 to 60 times as long, and only allocating arms paid. Since 2026-12-02 the
runner collects fully before every block, outside the measured window, and writes the gen0, gen1 and gen2 collections
and the GC pause of each block; `--no-collect` keeps the old behaviour for comparison. On the Linux VM (gen0 held at 16 MB to
imitate the desktop) this brings the GC pause per block back to 0.3 to 0.6 ms and the ratios toward BenchmarkDotNet's,
within this VM's noise; the desktop itself is not verified. At the VM's default gen0 a block contains no collection,
so the time leaves out allocation's GC cost (section 4.2). The next Linux counter run can use the
allocating arms. Run 1 of 2026-12-02 is still unusable for them (except P01).

### D8. Profile with Ultra on Linux, with D4's run

With D4 reopened, the profiles show where the promise arms save or lose cycles. Run them on the Linux host with D4's
end-to-end run, where Ultra samples through perf. Since D5 the script profiles P01 and P03 only. The desktop rerun is
optional: the script now handles Ultra on Windows, and `ULTRA_ONLY=1 bash benchmarks/protopromise-desktop.sh` from an
administrator Git Bash runs only those profiles (about 30 minutes; not run).

### D9. Housekeeping

- Merge PR #26 (the guide, the script and these results) after PR #25, so `ci/micro-measure.sh` and
  `benchmarks/Outbox.Micro/README.md` link to a guide that exists on `main`.
- Once D1 is settled between option A and C and D4 is decided, remove the ProtoPromise package from the benchmark project
  and keep P06's DotNext and `SemaphoreSlim` arms as N26 already does. The results stay in this page and the CSV.

## 6. What was not run, not checked

- No end-to-end run with ProtoPromise in a real publisher or the inbox.
- Run 4 (Ultra) failed in one second per profile: on Windows Ultra 4.4.1 wants the program as a path ending in `.exe`
  ("Executable path dotnet must end with .exe"), and the runner's log name collided with Ultra's own log. Both are
  fixed in `benchmarks/protopromise-desktop.sh`; the fix is not run.
- Why the promise code runs fewer instructions per cycle on the desktop: not investigated (branch misses are mixed, so
  they do not explain it; cache and front-end counters were not collected).
- The interleaved runner's inflation (D7): the cause was reproduced and fixed on the Linux VM only, with gen0 held to
  16 MB to imitate the desktop. The fixed runner has not run on the desktop, and why each gen0 collection grew 35 to
  60 times (rather than the promoted garbage just costing one full collection) was not traced.
- Whether awaiting ProtoPromise's `AsyncLock` from an ordinary `async` method needs the flowing switch: not checked.
- No host-load record on 2026-12-02. There was a 55-minute gap between runs 2 and 3 with nothing scheduled, most likely
  the console paused by a click (QuickEdit); it does not touch any measurement. My file reads overlapped the first two
  minutes of run 3, which ran P01 first.
- Run 3 took 1 h 42 min, not the 2.5 hours estimated.
- The desktop's figures come from logical processors 14 and 16 with boost on; nothing was run on other cores or with
  boost off.
