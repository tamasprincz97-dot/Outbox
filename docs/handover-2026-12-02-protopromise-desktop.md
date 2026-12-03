# Handover 2026-12-02: ProtoPromise runs on the Windows desktop, results and decisions

Start here to resume the ProtoPromise work. Everything done, found, decided and left open on 2026-12-02 is below;
the measurements themselves are in
[performance/protopromise-results-2026-12-02.md](performance/protopromise-results-2026-12-02.md) (the full results and
decisions D1 to D9) and its chart page (`performance/protopromise-results-2026-12-02.html`).

**Correction, 2026-12-02 (later the same day).** The review of 2026-12-02
([performance/results-review-2026-12-02.md](performance/results-review-2026-12-02.md), rows 1, 2 and 8) found a unit
error in P06's figures, which section 4 below repeated. P06's operation with 15 waiters is a queue of 16 acquires
(`OperationsPerInvoke = Repeats`, each repeat acquires `Waiters + 1` times), so its times and bytes are per queue, not
per send: `Control` 1,061 ns is 66 ns per acquire, `SemaphoreSlim` 512 ns is 32 ns, about 34 ns saved per send (not
about 550 ns), and `SemaphoreSlim`'s 1,321 B is about 83 B per acquire (not per send). N26 with an await inside the lock
(`Hold=Yield`, desktop, 2026-11-27) has `SemaphoreSlim` at 1.056 of DotNext's time at 4 tasks (slower shown) and 1.044 at 8 (no difference shown) and about 376 B per acquire,
so it is not faster when contended. The Linux uncontended 0.69 is from vm3 (three rounds), not the ten-round VM. The two
lines of section 4 are corrected in place; the rest of this handover is as written. D1 was since done (owner said go):
the lock is `SemaphoreSlim(1, 1)`; the results page has the corrected D1 and the rewritten D3 to D8.

## 1. State of the branch

- Branch `bench/protopromise-guide`, checked out in the main folder `C:\Users\tamas\source\repos\Outbox`, pushed to
  origin. It is **PR #26**, opened against PR #25's branch (lane drain review fixes), base commit `b1b93e4`. If PR
  #25's branch is squashed or rewritten again, PR #26 needs a rebase.
- Commits of 2026-12-02, on top of `8c195a3` (the guide, written earlier on a Linux cloud VM):
  - `83fd97a` bench: desktop runs 1 and 2, and `benchmarks/protopromise-desktop.sh`.
  - `0f52003` docs: run 3, the failed run 4, the results page and its chart page, the Ultra fix in the script and the
    guide.
  - The commit after it holds the owner's answer to D6 and this handover.
- Commit identity passed per command:
  `git -c user.name="Tamas Princz" -c user.email="tamas.princz3@gmail.com" commit`.
- Untracked in the main folder, not part of this work, left alone: `auto-vasarlas/`, `pp-run.time`,
  `results-host-pp.csv`. Untracked and added on 2026-12-02: `benchmarks/desktop-host.ps1` (see section 2).

## 2. Changes to the machine

- **Three nested worktrees removed** from inside the checkout (with the owner's yes), because a worktree inside the
  checkout gives BenchmarkDotNet two projects with one name: `protopromise-evaluation-e95d3e`
  (branch `perf/protopromise-evaluation`), `quarterhorse-top-speed-348ede` and `vps-benchmark-guide-773a20` (each on a
  branch whose name ends in its folder name). All three branches still exist; the handover of
  2026-11-30 that lived in the last one is committed there (`ae7b48a`).
- The only uncommitted file in those worktrees, `benchmarks/desktop-host.ps1` (4,613 B, 2026-11-30), was copied
  byte-identical to `benchmarks/desktop-host.ps1` in the main folder. Still untracked; the owner decides whether to
  commit it.
- **Ultra 4.4.1** installed as a dotnet global tool (`~/.dotnet/tools/ultra`).
- The old `./results` of 2026-11-22 was moved to
  `C:\Users\tamas\results\protopromise-desktop-20261202-1054\results-found-before`.

## 3. The runs of 2026-12-02

All from `benchmarks/protopromise-desktop.sh`, started by the owner from an administrator PowerShell with
`& "$env:ProgramFiles\Git\bin\bash.exe" protopromise-desktop.sh` in `benchmarks\`, Docker Desktop quit and
`wsl --shutdown` run. Output: `C:\Users\tamas\results\protopromise-desktop-20261202-1054\`.

| Run | Start to end | What | Committed under `docs/performance/data/protopromise/desktop-2026-12-02/` |
| --- | --- | --- | --- |
| 1 | 10:54 to 11:12 | Interleaved pass, time only, 3 launches | `1-interleaved/` (all) |
| 2 | 11:12 to 12:14 | BDN 3 rounds with ETW counters `InstructionRetired+TotalCycles+BranchMispredictions`, mask 81920 | `2-etw/` (reports, full JSON, `micro.log`); the 14 GB of `.etl` traces stay in `2-etw/micro/` on disk |
| (gap) | 12:14 to 13:09 | Nothing scheduled; most likely a click froze the console (QuickEdit) | |
| 3 | 13:09 to 14:51 | BDN 10 rounds via `remaining-runs.sh protopromise` | `3-rounds/` (report, full JSON, CSV); console log left out |
| 4 | 14:51, 1 s each | Ultra profiles of P01, P03, P05 | `4-ultra-failed/` (the error) |

Run 4's errors: Ultra on Windows needs the program as a path ending in `.exe` ("Executable path dotnet must end with
.exe"), and the script redirected the runner's stderr to `<name>.log`, which is Ultra's own log name. Fixed in the
script (`cygpath -w` of `dotnet`, `.runner.log`) and noted in the guide; **the fix has not run**. `ULTRA_ONLY=1` runs
only run 4.

Lessons for the next run on this desktop:

- In PowerShell, `bash` is WSL's (`C:\WINDOWS\system32\bash.exe`) and fails with `execvpe(/bin/bash)`. Use
  `& "$env:ProgramFiles\Git\bin\bash.exe" <script>`.
- The script refuses to start without an administrator shell, with Docker running, with a nested worktree, or without
  the three PMC sources in `wpr -pmcsources`.
- Times measured with the ETW session on (run 2) are higher than run 3's and uneven across cases. Use run 2 for
  instructions only.
- Run 3 took 1 h 42 min, not the 2.5 hours the guide says.
- No host-load record (`windows-host.ps1 record`) was taken.

## 4. What the results say

Full tables in the results page, sections 3 and 4. In short:

- **P06 (RabbitMQ send lock):** ProtoPromise `AsyncLock` 0.47 to 0.53 of DotNext's time on every host; `SemaphoreSlim`
  0.64 to 0.66 uncontended (desktop; 0.69 on vm3, three rounds), 0.48 (desktop) to 0.67 (Linux) with 15 waiters, and
  1,321 B per queue of 16 acquires when 15 wait, about 83 B per acquire (corrected 2026-12-02: this said per send). In
  N26 with an await inside the lock `SemaphoreSlim` is about 6% slower than DotNext at 4 tasks; no difference is shown at 8.
- **P02 (deadlines):** 3.1 to 4.2 times slower, 7.8 to 8.9 times with the token conversion, every host.
- **P01, P03, P04:** the promise arms retire 8 to 33% fewer instructions on both hosts. On Linux time falls further
  than the instructions (P01 16 pending: 0.58 time for 0.70 instructions); on the desktop less (0.90 for 0.68), and at
  1 in flight the desktop is 5% slower for 23% less work. The desktop's two ten-round runs (11-27 and 12-02) agree
  within 4% on every arm, so the earlier "P01 unresolvable" is resolved: it is a property of the host.
- **PromiseAsValueTask (public API use):** 14 to 39% slower on the desktop whenever a call waits; 7 to 32% faster on
  Linux at 16 and 64.
- **P05 (inbox):** 10 to 28% slower on the desktop; on Linux faster at 16 deliveries, no difference at 1 (1.06).
- **Interleaved runner (run 1):** reads `Control` of P03, P04 at 16 and P05 1.7 to 3.3 times slower than BDN, so its
  big promise wins there are an artifact. Not inflated: P01, P02, P04 at 1, P06. Cause not checked; allocation is the
  common factor except that P01 at 16 pending allocates 133 B and is not inflated.
- **End to end:** a RabbitMQ 0.9.1 publish with 16 in flight is about 92 µs of wall time (E3, 10,897 messages per
  second) and 1,064 to 1,431 B. A faster lock saves 10 to 13 ns per send uncontended and about 34 ns per send with 15
  waiters in P06 (1,061 to 512 ns per queue of 16 acquires; corrected 2026-12-02: this said about 550 ns); a promise
  saves 133 to 147 B per message.

## 5. Decisions

| # | Decision | Status |
| --- | --- | --- |
| D1 | Replace `AsyncExclusiveLock` in `RabbitMqConfirmedChannel.cs:35` with `SemaphoreSlim(1, 1)` and drop DotNext.Threading from the transport (its only use). Measure option C (own lock) beside it on Linux, since Linux shows a wider gap to `AsyncLock` | Recommended; owner has not said go. Measuring it is the owner's run (N26, publishers lane row `RabbitMQ.Client-confirmed-raw-p16`) |
| D2 | Drop P02 (ProtoPromise deadlines) | Recommended |
| D3 | Keep `Task`/`ValueTask` on the public API | Recommended |
| D4 | Internal `async Promise` with the flowing switch | **Reopened** by the owner's answer: needs an end-to-end Linux run before any adoption |
| D5 | Drop P05 (inbox) | Recommended |
| D6 | Production OS | **Owner answered 2026-12-02: mostly Linux.** The Linux host decides time |
| D7 | Interleaved runner inflates allocating `Control` arms | Fix or rule out before the next Linux counter run |
| D8 | Ultra profiles | Run on Linux with D4's end-to-end run; desktop rerun optional |
| D9 | Merge PR #26 after PR #25; remove the ProtoPromise package once D1 and D4 are settled | Housekeeping |

## 6. Next steps, in order

1. Owner: go or no-go on D1. If go: change the lock, run `dotnet build Princz.Outbox.sln -c Release`, the whole test
   suite (Docker for the Testcontainers), add a release-notes entry, describe it as not measured, and give the owner
   N26 and the publishers lane row to run.
2. D4's end-to-end Linux run needs a promise-based RabbitMQ publisher arm in the publishers lane (not written) and a
   quiet Linux host (the reserved-cores recipe of the evaluation page, or a dedicated host). Answer first whether the
   flowing switch is acceptable at all for a library (evaluation, points 1 and 2), or plan the vendored-source option.
3. D7: find why the interleaved runner inflates P03, P04 at 16 and P05 (try a full collection between blocks; compare
   gen0 counts per arm).
4. Open checks from the evaluation that still stand: whether awaiting `AsyncLock` from an ordinary `async` method
   needs the switch; the spin-locked pool under more threads than P04's two.

## 7. Where things are

| What | Where |
| --- | --- |
| Results and decisions | `docs/performance/protopromise-results-2026-12-02.md`, `.html` beside it |
| Raw data of 2026-12-02 | `docs/performance/data/protopromise/desktop-2026-12-02/` (README lists each folder) |
| Every earlier run | `docs/performance/data/protopromise/protopromise-all-runs.csv` (runs `smoke`, `oop1`, `vm3`, `ws5`, `epyc10`, `ws10`) |
| Evaluation, hazards | `docs/performance/protopromise-evaluation-2026-11-22.md` |
| Run guide | `docs/performance/protopromise-benchmarks-guide.md` ("The short path on the Windows desktop") |
| One-start script | `benchmarks/protopromise-desktop.sh` (`SKIP_ROUNDS`, `SKIP_ULTRA`, `ULTRA_ONLY`, `OUT`) |
| Benchmarks | `Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs`; interleaved runner `CounterRunner.cs`; report `benchmarks/Outbox.Micro/micro.py`, `counters.py` |
| Raw outputs on disk | `C:\Users\tamas\results\protopromise-desktop-20261202-1054\` (with the `.etl` traces) |
| The lock to change (D1) | `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqConfirmedChannel.cs:35`; N26 is `RabbitMqSendLockBenchmarks.cs` |
| Earlier context | `docs/handover-2026-11-22-protopromise-runs.md`, `docs/handover-2026-11-22-protopromise-quiet-run.md` (on `protopromise-quiet-run`) |

## 8. What was not run or checked on 2026-12-02

- The Ultra fix in the script, and `ULTRA_ONLY`.
- No library code changed, so no build of the solution and no test run beyond the benchmark project's build.
- No end-to-end run with ProtoPromise.
- The cause of the desktop's lower instructions per cycle for promise code, and of the interleaved runner's inflation.
