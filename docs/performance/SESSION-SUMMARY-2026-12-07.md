# Session summary, 2026-12-06 evening to 2026-12-07 01:20

Written at 01:20 on 2026-12-07 as a handover note, and extended at 03:25. Sections 1 to 11 are the state of 01:20, with corrections marked; section 12 has the owner's decisions of 01:30 to 01:50; **section 13 is the current state and the place to start**. At about 03:40 the owner asked for all of this session's work on one branch and one pull request; section 13.8 says where that stands.

## 1. Standing rules of the owner

- Commit with explicit paths, never `git add -A`. Never stage `auto-vasarlas/` (an unrelated nested repository).
- No push and no history rewrite without the owner's word.
- The owner starts tests and benchmarks himself. Builds are allowed only when no `dotnet.exe` process with `Outbox.EndToEnd`, `testhost` or `Outbox.Benchmark` in its command line is running. While his benchmark run is going: no builds, no tests, nothing heavy. Passive reads are fine.
- Decision questions come with the flow step, assumptions, and pros and cons with numbers.
- Do not restart the review loop without the owner asking.
- The owner's email, name and project name never go into external requests or search queries.

## 2. What happened, in order

1. The four leftover groups of uncommitted changes became four local branches, then one combined branch on the owner's question "can we merge to one?". He had the combined branch pushed.
2. He asked how to start the benchmark, hit a "script not found" error because the shell was in `C:\WINDOWS\system32`, and started the run from the repository at 22:29.
3. He asked several times for the state of the run. Ladder, Dispatch and part of Producer were read and written to the interim note.
4. He said WSL 2 was set up. A check showed it half done (section 7).
5. He asked how to find out whether the disk is the bottleneck. A passive sample of the kernel's disk counters during his run gave the first evidence (section 4).
6. He asked for a detailed guide with pros, cons, sources and assumptions. The sources were checked in two research passes; the guide was written.
7. He asked for a look at the repository's benchmarks and their use of PostgreSQL extensions. Most of what the guide proposed already exists in `benchmarks/Experiments/Shared/PgDiagnostics.cs`; the guide was corrected (section 5).
8. He asked for this summary.

## 3. The Windows quiet session

- Folder: `%LOCALAPPDATA%\OutboxExperiments\quiet-20261206T212946Z` (`quiet-20261206T212846Z` beside it is the plan-only preview). Started 22:29 on 2026-12-06 from `docs/handover-2026-12-06` at `de93fc2`, default settings. The script works from its own snapshot, so edits in the checkout do not reach the run.
- Host: Windows 11 (10.0.26200), 24 logical CPUs, 47.2 GiB, services in Docker Desktop (server 29.9.3, kernel 6.18.33.1-microsoft-standard-WSL2), WSL 2.7.8.0, repository and results on NTFS. `.wslconfig` of 2026-12-06 in effect: 20 processors, 32 GB, no swap, NAT networking.
- Everything is a Windows screen (`executionEvidence` is `windows-screen`). No default is decided from it.
- State at 01:16: Tests, Preflight, Smoke, Ladder, Dispatch and Producer done without a script error; Topology in round 3 of 5 (20 arm-rounds passed, 4 pending). Tuning, Kafka and the summary writer have not run. `session-summary.txt` does not exist yet. Expected end still about 03:45. (It ended at 02:42 with no failure; the final numbers are in `quiet-session-windows-2026-12-06.md`.)
- `session-arms.csv` has 100 rows (ladder 25, dispatch 30, producer 45). The matrix phases add their rows when the phase ends; while one runs, its numbers are in `results\<phase>\<stamp>\summary.csv`.

Tests: SingleTable 1,586 passed, 0 failed, 13 min 56 s; Split 1,586 passed, 0 failed, 13 min 55 s. First full local suite on the code of pull requests #29 and #30.

Preflight: `pg_test_fsync`, one 8 kB write: `fdatasync` 1,569 per second (637 microseconds), `fsync` 1,232, `open_datasync` 1,213.

Ladder (RabbitMQ, direct Npgsql inbox, 4 dispatcher batches, group cap 4, 5 events per transaction, 5 rounds):

| Offered per second | Held | Reached per second | p99 |
|---:|---:|---:|---:|
| 1,500 | 4 of 5 | 1,499 (bad round 1,361) | 14 to 32 ms (bad round 80 ms) |
| 2,000 | 4 of 5 | 1,984 to 1,996 | 50 to 56 ms |
| 2,500 | 0 of 5 | 2,282 to 2,442 | 59 to 71 ms |
| 3,000 | 0 of 5 | 2,521 to 2,718 | 56 to 77 ms |
| 3,500 | 0 of 5 | 2,445 to 3,374 | 44 to 84 ms |

Dispatch (complete): at 1,500 per second, 1 batch held 5 of 5 (p99 33 ms), 2 batches 3 of 5 (43 ms), 4 batches 5 of 5 (14 ms). At 3,000 per second none held: 2,735, 2,758 and 2,699 per second, p99 53 to 58 ms, ranges overlap fully.

Producer (complete, 3,000 offered, 5 rounds; the interim note has the partial table):

| Arm | Held | Reached per second (range) | p99 commit to handler, median | p99 offer to commit, median | Round 5 |
|---|---:|---:|---:|---:|---:|
| control | 0 of 5 | 2,548 (2,106 to 2,697) | 60 ms | 1.8 s | 2,106 |
| 1 event per transaction | 0 of 5 | 883 (550 to 1,074) | 30 ms | 0.5 s | 550 |
| 3 events per transaction | 0 of 5 | 1,861 (1,025 to 2,092) | 45 ms | 0.5 s | 1,025 |
| 8 producers | 0 of 5 | 2,659 (2,240 to 2,925) | 6.8 s | 1.8 s | 2,240 |
| 16 producers | 0 of 5 | 2,766 (2,281 to 2,999) | 6.1 s | 0.4 s | 2,281 |
| 1 event, 16 producers | 0 of 5 | 2,033 (1,325 to 2,525) | 59 ms | 0.3 s | 1,325 |
| 3 events, 16 producers | 0 of 5 | 2,646 (2,367 to 2,867) | 9.3 s | 0.6 s | 2,367 |
| 8 producers, commit with insert | 0 of 5 | 2,323 (1,943 to 2,760) | 15.2 s | 2.0 s | 1,943 |
| queue 2048 | 1 of 5 | 2,734 (2,483 to 2,963) | 60 ms | 5.3 s | 2,483 |

Round 5 was the lowest or near-lowest round of every arm. Those rounds ran from about 00:42 to 00:52, so the whole host was slower in that window. The disk stall of section 4 (00:48:41) falls inside it.

Topology (partial at 01:16, 2 or 3 of 5 rounds, 3,000 offered, none held):

| Workers | Group cap | Dispatcher batches | Reached per second (range) | p99, median |
|---:|---:|---:|---:|---:|
| 8 | 4 | 2 | 2,524 (2,466 to 2,582) | 58 ms |
| 8 | 4 | 4 | 2,147 (1,713 to 2,582) | 60 ms |
| 8 | 16 | 2 | 2,195 (1,828 to 2,562) | 63 ms |
| 8 | 16 | 4 | 2,536 (2,382 to 2,639) | 61 ms |
| 16 | 4 | 2 | 2,544 (2,503 to 2,619) | 55 ms |
| 16 | 4 | 4 | 2,285 (2,102 to 2,467) | 55 ms |
| 16 | 16 | 2 | 1,923 (1,421 to 2,460) | 80 ms |
| 16 | 16 | 4 | 1,923 (1,887 to 1,959) | 70 ms |

In every Topology row the producer rate equals the handler rate: again the producers fall behind and the rest keeps up.

Reading so far:

- The highest rate that held is 2,000 per second. The 3,000 target did not hold; latency is fine when the producers are the limit, the rate is short.
- The limit moves and stays: with default producers the producers fall behind; with 16 producers they nearly reach 3,000 and the dispatcher and inbox fall behind, with p99 in seconds. The host tops out between about 2,700 and 3,000 per second.
- `ConcurrentBatches` cannot be ranked at 3,000 per second on this host. At 1,500 per second four batches give the lowest p99 (14 ms against 33 ms).
- Commit with insert was worse here. One event per transaction is capped near 1,000 per second with default producers.
- The earlier lead "round-3 dips are 5-minute checkpoints" was wrong: the benchmark database runs with `checkpoint_timeout` 30 minutes and `max_wal_size` 8 GB. The cause of the dips is unknown.

## 4. Disk findings

Correction, 03:30: the sample below was taken inside a window in which a second .NET workload from the Ubuntu distro used the same PostgreSQL server (`quiet-session-windows-2026-12-06.md`, section 3). `sdc` was not idle, and the stall has that workload, its forced checkpoints and its crash dumps as likely causes. "Strong support for the disk as the limit" is withdrawn to "not shown either way".

Passive sample, 00:48 to 00:49, nine 10-second intervals of `/proc/diskstats` and I/O pressure read from the Ubuntu distro. All WSL 2 distros and Docker Desktop share one kernel, so Ubuntu sees Docker Desktop's data disk (`sdd`; `sdc` is Ubuntu's own disk).

| Measure on `sdd` | Range |
|---|---|
| Flushes per second | 72 to 830 |
| Wait per flush | 0.55 to 7.0 ms (idle 0.64 ms) |
| Flushes per second times wait | 37% to 69% of wall time (upper bound) |
| Wait per write | 0.9 to 572 ms |
| Device had work in flight | 56% to 96% |
| I/O pressure, 10-second average | 7.5% to 39% |

- The disk is heavily loaded and the flush time under load is up to ten times the idle value.
- One interval was a stall (577 KiB writes, 572 ms per write, 72 flushes per second), and the idle disk `sdc` stalled in the same interval (137 ms per flush). The cause is below the virtual disks: the Windows storage path or the drive.
- Strong support for the disk as the limit, not proof. Proof is one arm with the PostgreSQL data directory on `tmpfs`.
- Candidates for the stall, none checked: bulk page-cache writes of the broker on the shared file system; a WSL issue fixed on 2026-10-27 (pull request 42057 of the WSL repository: guest sync times jumping from about 1 ms to about 93 ms after Windows-side reads of the VHDX file; whether WSL 2.7.8.0 has the fix is unknown); a consumer drive slowing down when warm or when its fast cache area is full.
- Kernel 6.18.33.1 has pressure stall information, BPF with type information, kprobes and block tracing compiled in. `iostat`, `pidstat`, `bpftrace`, `fio`, `blktrace` are not installed in Ubuntu.
- Hypothesis from the extension review: `benchmarks/postgresql.conf` is sized for a 4 GB host with 2 processors (`shared_buffers` 1 GB, container limit 2,560 MB). At about 24 MB per second of payload the buffer pool turns over in about 40 seconds, and backends that evict and write pages add disk load. `pg_stat_io` would show it.

## 5. Documents written this session (all uncommitted, main checkout)

| File | Content |
|---|---|
| `docs/performance/quiet-session-windows-2026-12-06.md` | The full analysis of the run, written at 03:30 after it ended at 02:42. It replaced the interim note. It shows that the run was disturbed from 00:43, which changes the reading of sections 3 and 4 of this summary. |
| `docs/performance/disk-bottleneck-diagnosis-guide.md` | The guide: three meanings of "disk is the bottleneck", the layers under a commit, 27 options in 7 groups with pros, cons, assumptions and sources, comparison table, evidence table, per-arm capture proposal, worked example, 12 unverified items, 45 sources. |
| `docs/performance/SESSION-SUMMARY-2026-12-07.md` | This file. |

The guide's recommendation, not accepted by the owner yet:

1. After the run ends: read the checkpoint lines in the PostgreSQL container log and the drive health counters (`Get-PhysicalDisk | Get-StorageReliabilityCounter`). Both are free.
2. Before the WSL 2 session: capture per arm `pg_stat_wal` with `track_wal_io_timing` (syncs per second, time per sync, sync share, commits per sync).
3. In the WSL 2 session: one arm at 3,000 per second with the PostgreSQL data directory on `tmpfs`, beside its ordinary twin. Diagnostic only, never a result.
4. If the disk is confirmed: one 10-minute `fio` run with a sync after every write, the host settings checklist, then choose between accepting the host limit and one run on a drive with power-loss protection.

Corrections the source check brought, all in the guide: the loss window of asynchronous commit is three times `wal_writer_delay`; version 17 `pg_stat_io` has no WAL rows and version 18 moves the WAL sync counters there; `syncsnoop` traces only `sync()`; the bcc tools need kernel headers that Ubuntu does not package for the WSL kernel, so they may not run and bpftrace is the fallback (neither tried); `%util` is not saturation for flash; the flush wait in the disk counters can be twice the real service time; no Microsoft statement says a guest flush reaches the drive as a flush under WSL 2.

Cons of the `tmpfs` arm to remember: it removes all disk work of PostgreSQL and not only the sync; it counts against the container memory limit (2,560 MB today) while `wal_keep_size` is 8 GB, so the override must raise the limit and lower the WAL settings (the sizes in the guide are guesses); the session script starts services with `--no-recreate`, so a database started with the override beforehand should stay (read from the script, not tried).

## 6. PostgreSQL extensions in the benchmarks

- The library needs no extension.
- Timed database (`benchmarks/compose.yml`, `postgres-init.sql`, `postgresql.conf`): `pg_stat_statements` preloaded; created and free until called: `pg_walinspect`, `pgstattuple`, `pg_buffercache`, `pg_visibility`, `pageinspect`, `pg_freespacemap`, `pgrowlocks`, `amcheck`, `pg_prewarm`. Rule in the init script: nothing that hooks every statement goes into a timed database.
- Diagnostics image (`benchmarks/Experiments/Shared/pg-diagnostics/Dockerfile`): adds `pg_stat_monitor`, HypoPG and `pg_hint_plan` built from source, with `track_io_timing` on. For soak and diagnosis, not for timed comparisons.
- Shared helper `benchmarks/Experiments/Shared/PgDiagnostics.cs`: statement counters, bloat (`pgstattuple`), WAL records by type (`pg_walinspect`), before-and-after snapshot of `pg_stat_io`, `pg_stat_wal`, `pg_stat_checkpointer`, buffer cache per relation, and an activity sampler at 5 ms. Experiments E1 to E10 use the statement and bloat parts; E12 uses all of it.
- The end-to-end harness uses none of it. Only `sweep.sh` reads `pg_stat_statements` and `pg_stat_wal`.
- For the disk question the gaps are small: the snapshot reads `wal_sync` and not `wal_sync_time` or `wal_write_time`; the sampler counts `LockManager`, `relation` and "other", so `IO:WalSync` and `LWLock:WALWrite` are not counted apart; the `Transaction/COMMIT` row of `pg_walinspect` gives the exact commit count. `pg_wait_sampling` is nowhere; the diagnostics Dockerfile would be its place.

Found in passing, not fixed:

- Six created extensions are called by no code (`pg_visibility`, `pageinspect`, `pg_freespacemap`, `pgrowlocks`, `amcheck`, `pg_prewarm`); HypoPG and `pg_hint_plan` likewise. Harmless.
- The diagnostics image builds from the floating tag `postgres:17-alpine`; the timed image is pinned to `17.11-alpine`.
- On PostgreSQL 18 `SnapshotIoAsync` loses all its counters silently (one query, one catch, and `wal_sync` no longer exists), and `sweep.sh` breaks.
- The init script runs once for the database `outbox_compare`; per-arm databases get the extensions only through the helper's `CREATE EXTENSION IF NOT EXISTS`.

## 7. WSL 2 setup (checked 23:45 on 2026-12-06, not rechecked)

Ubuntu-24.04 is installed with the owner's user, `~/Outbox` cloned on `docs/handover-2026-12-06` at `de93fc2`. `setup-wsl.sh --yes` changed `/etc/wsl.conf` (`systemd=true`, `appendWindowsPath=false`) and stopped: Docker Engine, the .NET SDK and PowerShell are not installed, the user is not in the docker group, and the new `wsl.conf` is not in effect. Remaining steps, after the Windows run has ended:

1. Quit Docker Desktop, then `wsl --shutdown` in PowerShell, then `wsl --update` (the owner's decision of section 12). This ends any Windows run that uses Docker Desktop.
2. In Ubuntu: `cd ~/Outbox && bash benchmarks/Outbox.EndToEnd/setup-wsl.sh --yes`, and follow its output.
3. Trial: `pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 -Phase Preflight,Smoke`.
4. Full run: the same command without `-Phase`. Results go to `~/.local/share/OutboxExperiments/quiet-<stamp>/`.
5. Optional tools for the disk question: `sudo apt install -y sysstat bpftrace bpfcc-tools fio iotop`.

## 8. Branches, worktrees, pushes

The tips below are those of 01:20. Section 13 has the current table.

| Branch | Tip | State |
|---|---|---|
| `docs/handover-2026-12-06` | `de93fc2` | Pushed, pull request #31. Main checkout is on it. |
| `bench/leftovers-2026-12-06` | `839a310` | Pushed on the owner's word, no pull request yet. Six commits: allocation comparison workflow, comparison tools and UUID probe, E10 warning, first-pass documents, README throughput section. Worktree `Outbox-wt\leftover-combined`. Not rebuilt after combining. URL: https://github.com/tamasprincz97-dot/Outbox/pull/new/bench/leftovers-2026-12-06 |
| `fix/core-review-f14-f16` | `b72957c` | Pushed, no pull request yet. Tests written, not run. Its worktree sits inside the main checkout's tool folder. URL: https://github.com/tamasprincz97-dot/Outbox/pull/new/fix/core-review-f14-f16 |
| `ci/allocation-comparison-workflow` | `3cb20d4` | Local only, worktree `Outbox-wt\leftover-alloc-ci`. Contained in the combined branch. |
| `bench/comparison-tools-uuid-probe` | `b27be44` | Local only, worktree `Outbox-wt\leftover-bench-tools`. Contained in the combined branch. |
| `docs/readme-throughput-chart` | `482d0f9` | Local only, worktree `Outbox-wt\leftover-readme-chart`. Contained in the combined branch. |
| `docs/first-pass-2026-12-03` | `476a928` | Local only, worktree `Outbox-wt\leftover-first-pass`. Contained in the combined branch. |

- Local `main` is stale; branches are cut from `origin/main` (`563aae0`).
- The leftover changes are still uncommitted in the main checkout as well. Leave them until the combined pull request has merged; discard only on the owner's word.
- `benchmarks/Outbox.Micro/counters.py` and `test_counters.py` were changed in the main checkout at 22:22 on 2026-12-06 (an `etw` report mode). Not from this session, in no branch.
- Nothing was committed or pushed after the combined branch.

## 9. Found and not fixed (outside the extension review)

- `ci/comparison-report.sh` honours the `[benchmark-allocation-accepted]` marker only when `LATCHKEY_CI_EVENT_CLASS` is `pr_update`, which GitHub Actions never sets. Under the new workflow every allocation regression fails the job.
- `ci/counters-decide.sh` and `ci/counters-measure.sh` have no caller after `counters.yml` was removed.

## 10. Next steps

Superseded by section 13; kept as the plan of 01:20.

When the owner says the Windows run has ended or was stopped:

1. Read `session-summary.txt`, `session-arms.csv`, `kafka-trace-summary.csv`, `preflight.txt` and the per-phase `summary.csv` files; write the full analysis and replace the interim note with it.
2. Read the checkpoint lines from the PostgreSQL container log before the container is recreated, and the drive health counters.
3. Fix any script bug of the later phases.

The owner's own steps: open pull requests for `bench/leftovers-2026-12-06` and `fix/core-review-f14-f16`; finish the WSL 2 setup (section 7); start the WSL 2 session.


After the WSL 2 session: analyse it, decide the `ConcurrentBatches` default from its Dispatch phase, fix what breaks on the first Linux run.

The items that waited for the owner here were all answered on 2026-12-07; section 12 has the answers.

## 11. Working notes

- Scratch scripts of this session (not durable, outside the repository): `wsl-check.sh` (state of the Ubuntu distro), `wsl-diag-check.sh` (kernel features and disk settings), `wsl-disk-sample.sh` (the passive disk sampler; arguments: intervals, seconds). Worth moving into the repository if the sampler is used again.
- Run a script file in Ubuntu with `wsl.exe -d Ubuntu-24.04 --cd ~ -- bash /mnt/c/.../script.sh`. Inline `bash -lc '...'` through PowerShell mangles quotes and substitutions.
- In Git Bash, `git cat-file -e origin/main:.path` gives false negatives; use `git ls-tree`.

## 12. Owner's decisions, 2026-12-07 about 01:30 to 01:50

Asked in three rounds of questions, each option with its pros, cons and what it rests on. The Windows run was in its Tuning phase (Topology had finished: 8 arms, 3 rounds each, none held 3,000 per second).

| Question | Answer | What follows |
|---|---|---|
| Let the Windows run finish, or stop it for WSL 2 | Let it finish | Analysis after `session-summary.txt` exists (section 10). |
| What the end-to-end harness records per arm | PostgreSQL counters plus sync timing (`track_wal_io_timing` on) in every arm | Link `PgDiagnostics` into the harness; add the WAL write and sync time columns. He chose this over the recommended "counters only", knowing the timing overhead is unmeasured here. `pg_test_timing` goes into the preflight so the clock cost is on record. |
| Disk proof experiment in the WSL 2 session | Both: one arm with the data directory on `tmpfs`, one arm with asynchronous commit for producer, dispatcher and inbox | New diagnostic arms beside a control twin at 3,000 per second. Never a published result. |
| Database sizing | Add a large-buffer arm (`shared_buffers` 8 GB, container limit 12 GB) beside the control | Same diagnostic phase. |
| WSL version | Update to the latest release regardless (not only if the fix of pull request 42057 is missing) | His step, after the Windows run: `wsl --update`, before the setup of section 7. The version goes into `preflight.txt`. |
| The three documents of section 5 | All three to pull request #31 | Committed on `docs/handover-2026-12-06`. |
| The four single local branches | Delete after the combined pull request has merged | Keep until then. |
| The allocation marker that GitHub never honours | Fix before the pull request | One more commit on `bench/leftovers-2026-12-06`, with the two orphan scripts removed. |
| Core review F8 and F9 (late hold, double dispose) | Both guards behind one option, off by default | New commit on the core-review fix branch. |
| Core review F16 (JSON half) and F17 to F19, whose text is lost | Fresh review of those areas | Findings go to the owner before any change. |
| Diagnostics image tag, version 18 guard, unused extensions | Leave all three | Nothing. |

State at 03:30: the three documents are on pull request #31 (`bcc7885`); the marker fix is pushed (`e91e5e3` on `bench/leftovers-2026-12-06`); the harness work is on the local branch `bench/e2e-disk-capture` (`5b8be9d`, `e28fc5b`; builds, never run); the strict lease option is local on `fix/core-review-f14-f16` (`b93b104`, `0c6d9b0`; builds, tests not run); the fresh review returned three correctness findings, three on JSON options and two on redundancy, waiting for the owner's choice. The Windows run ended at 02:42 without a failure and is analysed in `quiet-session-windows-2026-12-06.md`.

The ProtoPromise item of section 10 is not open: the owner chose the vendored copy on 2026-12-06, and its next step (profiling the shipped publishers on WSL 2) is his.

## 13. Current state, 2026-12-07 03:25 (start here)

### 13.1 What happened after 01:50

1. The owner asked for the open questions "in detail", each option with pros, cons and what it rests on (documentation, benchmark, article). Three rounds, eleven answers (section 12). From now on every option in a decision question also names its basis.
2. The three documents were cleaned of local paths and went to pull request #31 (`bcc7885`).
3. Four pieces of work ran in parallel: the allocation marker fix, the harness work, the strict lease option, and the fresh review.
4. The Windows run ended at 02:42, earlier than expected and without a failure. It was read in full; the analysis replaced the interim note (`5252328`).
5. The analysis found that the run was disturbed from 00:43 (13.2). An earlier claim of this session was withdrawn because of it.
6. A fourth round, three answers (13.3). Three pushes followed.
7. Two tasks were still open at 03:25 (13.5); both are finished (13.8).

### 13.2 The Windows run: result and the disturbance

Full text: `docs/performance/quiet-session-windows-2026-12-06.md`. The points to carry:

- All phases ran: 251 arm-runs, no failure, phases Ladder 22:59, Dispatch 23:28, Producer 00:03, Topology 00:52, Tuning 01:20, Kafka 02:17 to 02:42.
- From 00:43 a second .NET workload, started inside the Ubuntu WSL distro, used the same PostgreSQL server. Evidence: until 00:42 every forced checkpoint (one per run, from `DROP DATABASE`) wrote about 50 buffers; from 00:43:44 they wrote up to 128,209 (1 GB) and took up to 15.2 s, with extra ones in the middle of runs about every two minutes, one together with a terminated connection; five crash dumps of `~/.dotnet/dotnet` in `%TEMP%\wsl-crashes` at 00:45:35, 00:47:44, 00:49:54, 00:51:32, 00:53:39 (288 to 408 MB), each seconds after such a checkpoint; the Ubuntu clone had moved to `33a3c27` (ProtoPromise plan branch) and has SDK 10.0.404 under `~/.dotnet`. After 00:58 large checkpoints came in groups about every 15 minutes until 02:04; their source is not identified. Who started the workload is not known. The link is by timing, not by a log line that names the client.
- Disturbed: Producer round 5, all of Topology, parts of Tuning. Clean: Ladder, Dispatch, Producer rounds 1 to 4, Kafka.
- Withdrawn: the disk sample of 00:48 lay inside the window, `sdc` was not idle, and "strong support for the disk as the limit" is now "not shown either way". The guide's worked example and section 4 of this file carry the correction. The round-5 slowdown and the Tuning control spread (1,946 to 2,805 per second for one configuration) are explained by the disturbance, not by the drive.
- Clean results: 2,000 events per second holds (4 of 5), 2,500 and above do not; at 3,000 offered the host delivers 2,650 to 2,900; more producers move the shortfall to the dispatcher and inbox; four dispatcher batches give the lowest p99 at 1,500 per second (14 ms against 33 ms).
- PostgreSQL counters for the whole night (including the foreign load): 282.7 GB of WAL, 7.57 million syncs (37 kB per sync), 0 timed checkpoints, the 1 GB buffer pool replaced about every 55 seconds, client backends did 63% of all page writes (5.66 million), the background writer hit its limit 13,706 times. The buffer pool is too small for this workload here; cost in events per second unknown.
- Kafka: Confluent about 4,700 per second in burst arms; Dekaf 2,350 with defaults and 4,790 at publish parallelism 64; in the trace a Dekaf call takes 2.5 ms and the message waits 4.5 s before the publisher is called; linger makes Dekaf much worse. Paced at 1,500: Confluent held 1 of 3, Dekaf 0 of 3 (p99 174 to 303 ms).
- Tuning leads only (candidate better in 3 of 3 rounds on one measure): claim with save, async dispatch commit, publish parallelism, publisher connection. Commit with insert had the worse p99 in every round.
- Not read: drive health counters (need an administrator shell). Round-3 dips of the Ladder are still unexplained.

### 13.3 Owner's decisions, fourth round (about 03:20)

| Question | Answer |
|---|---|
| Which local work to push | All three: the analysis to #31, the harness branch, the lease commits. Done. |
| Which review findings to fix | All four groups: A1 to A3, B1 and B2, B3 (breaking), C1 and C2. I had recommended leaving B3 and the redundancy items. |
| Guard against a disturbed run | Mark disturbed runs and list them apart; the session continues. |

The fresh review's findings, as decided: A1 the retry lane charges `Unavailable` outcomes while README, three option docs, the MassTransit publisher doc and a log message promise it does not (fix the texts); A2 `messages_retried` also counts dead-lettered rows; A3 `AddOutboxSerializers` rejects a keyed serializer registration; B1 the plain JSON serializer copies some options at construction and reads the rest live (copy and freeze); B2 a per-type JSON override can read older rows as empty objects (document); B3 a second serializer registration is silently ignored (make it throw; breaking); C1 remove an internal `DispatchAsync` overload; C2 share the backoff bookkeeping of the two workers. The review did not cover the RabbitMQ and AMQP 1.0 publishers, the Zstd serializer body, the Npgsql store and partitioning, or the inbox repositories.

### 13.4 Branches now

| Branch | Local and remote tip | State |
|---|---|---|
| `docs/handover-2026-12-06` | `5252328`, pushed | Pull request #31. Holds the guide, the analysis and this summary (without section 13). Main checkout is on it. |
| `bench/leftovers-2026-12-06` | `e91e5e3`, pushed | No pull request yet. Marker fix added: under GitHub Actions (`GITHUB_ACTIONS=true`; the workflow is manual only) the marker is searched in the commits after the base the workflow measured at `$HOME/outbox-base`; the old variable's path is unchanged; the two orphan scripts are deleted; `ci/test-comparison-report-marker.sh` passed 6 cases. Not run on GitHub. URL: https://github.com/tamasprincz97-dot/Outbox/pull/new/bench/leftovers-2026-12-06 |
| `bench/e2e-disk-capture` | `e28fc5b`, pushed; uncommitted work in its worktree | New, on top of `bcc7885`. `5b8be9d`: `PgDiagnostics` linked into the harness, per-run `postgresDisk` values (WAL syncs, sync and write time, bytes, commits, derived rates, `trackWalIoTiming`), `--async-commit 0|1`. `e28fc5b`: `PG_TRACK_WAL_IO_TIMING` in `compose.yml` (session sets it on and recreates the server once if needed), `pg_test_timing` in the preflight, `compose.tmpfs.yml`, `compose.bigbuffers.yml`, the `DiskProof` phase (control, async-commit, tmpfs, big-buffers; interleaved rounds; diagnostics in their own summary section). Release build clean; never run; docker behaviour unverified. Worktree `Outbox-wt\e2e-disk-capture`. |
| `fix/core-review-f14-f16` | `0c6d9b0`, pushed; uncommitted work in its worktree | No pull request yet. `b72957c` F14 to F16; `b93b104` opt-in `OutboxOptions.StrictContentLeases` (per-batch lease object, per-hold owner, `TryRetain`; built-in PostgreSQL stores only); `0c6d9b0` two analyzer warnings. Test project builds; no test of this branch has ever been run. URL: https://github.com/tamasprincz97-dot/Outbox/pull/new/fix/core-review-f14-f16 |
| Four single leftover branches | unchanged, local only | Delete after the combined pull request has merged (owner's decision). |

The leftover changes are still uncommitted in the main checkout; discard only after the pull request merged and on the owner's word.

### 13.5 Open at 03:25

Two tasks were open; both are finished and merged since (13.8).

- **Disturbed-run marking**, in `Outbox-wt\e2e-disk-capture` (uncommitted edits in `Program.cs` at 03:23). Scope: from the two snapshots around the measured window compute `checkpointsInWindow` (delta of timed plus requested checkpoints; own create is before, own drop after), `otherClients` (client backends that are not the run's own, larger of two counts), `otherDatabaseWrites` (tuples written in other databases), `disturbed` and `disturbedReason`; pass them to `summary.csv` and `session-arms.csv`; main summary tables from undisturbed runs only, with a count of disturbed runs and a section listing them; README lines; build in Release, parser check, plan-only. New commit on top, no push.
- **Review fixes**, in the core-review worktree (uncommitted edits in six files at 03:23). Scope: four commits in order (correctness A1 to A3; JSON B1 and B2; B3 with release note and fixes to the repository's own call sequences; redundancy C1 and C2, dropping C2 if it changes timing or log order), a test per behaviour change, release notes, build the test project after each, no test run, no push.

### 13.6 Next steps

The owner's steps:

1. Open pull requests for `bench/leftovers-2026-12-06` and `fix/core-review-f14-f16`; run the test suite on the core-review branch (nothing there has been tested).
2. WSL 2: quit Docker Desktop, `wsl --shutdown`, `wsl --update`; in Ubuntu `cd ~/Outbox`, fetch and check out `bench/e2e-disk-capture` (the clone is on another branch now), `bash benchmarks/Outbox.EndToEnd/setup-wsl.sh --yes`; trial `pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 -Phase Preflight,Smoke`, then `-Phase Preflight,DiskProof -Rounds 1`; then the full run. Nothing else may use the services during the session.
3. Optional, administrator shell: `Get-PhysicalDisk | Get-StorageReliabilityCounter`.

Mine, when asked or when the pieces arrive:

- Check the two in-flight diffs; ask about pushing them.
- After the WSL 2 session: analyse it (first check the PostgreSQL log and the new `disturbed` column), decide the `ConcurrentBatches` default from its Dispatch phase, read the `DiskProof` arms, fix what breaks on the first Linux run.
- Dekaf investigation: the open question is why a Dekaf call occupies its slot about 6.8 ms under concurrency.

Not asked and not open: ProtoPromise D4 (decided 2026-12-06). Left as they are by decision: diagnostics image tag, PostgreSQL 18 guard, unused extensions.

### 13.7 Working notes added tonight

- `docker logs outbox-comparisons-pg` without a tail stops at lines of 2026-12-04, and `--tail` values of 1,500 and more return old or no lines; `--tail 700` returned tonight's lines. Read checkpoint history in slices, or from `pg_stat_checkpointer`.
- A forced checkpoint at `DROP DATABASE` writes almost nothing in a quiet session, because the dropped database's pages are discarded first. Many buffers written there means another database is being written.
- Builds are allowed again while no benchmark runs (check the process list first). Tests and benchmarks stay the owner's to start.

### 13.8 One branch, one pull request (owner, about 03:40)

The owner asked: "Merge all work done by this session to one branch and one PR". The branch of pull request #31, `docs/handover-2026-12-06`, becomes that branch: `bench/leftovers-2026-12-06`, `bench/e2e-disk-capture` (with the disturbed-run commit `24cd552`) and `fix/core-review-f14-f16` (with the four review-fix commits `dcc237e`, `4370e72`, `27d8999`, `43140a4`) are merged into it with merge commits, in a separate worktree (`Outbox-wt\combined-2026-12-06`, local branch `combined/2026-12-06`), because the main checkout still holds the leftover changes uncommitted and cannot take the merge. After the push the main checkout's local branch is behind the remote until those uncommitted changes are discarded (owner's word). The pull request then also carries code that no test has run against, including one breaking change (a second serializer registration throws).

State at 04:00: all three merges are done without a conflict and pushed (`f3c51d9`, then one documentation commit). On his word ("Push when the review fixes are merged") the push did not wait for the build check, which came after it: the solution (16 projects), the end-to-end harness, three comparison tools, experiments E10 and E12 and the five sample projects build in Release with 0 errors; both session scripts pass the PowerShell parser. No test has run. The other experiments and benchmark tools were not built.

The review fixes as merged: A1 texts corrected; A2 `messages_retried` leaves out dead-lettered rows; A3 a keyed serializer no longer blocks `AddOutboxSerializers`; B1 the JSON serializer takes a read-only copy of its options; B2 a paragraph in the guide; B3 every serializer registration throws when an unkeyed serializer is already registered, so calling the same helper twice also throws (each call builds a new instance), except `AddMemoryPackSerializer`, whose repeat is a no-op; C1 the internal overload is removed; C2 only the outage counting and logging are shared, the error backoff stays in each loop. No code in the repository registers two serializers on one collection. The README compression example and the MessagePack package README were corrected for B3; dated records under `docs/performance` that still say "first registration wins" are left as written. One indirect path remains for users: `AddOutboxWriter(o => o.Serializer = x)` followed by a serializer helper now throws.

The uncommitted leftover changes in the main checkout are not identical to the merged branch (five files and the workflow differ; `counters.py` has 77 lines the branch lacks), so compare before discarding them.

Checked in `24cd552` before merging: the counter names match what `PgDiagnostics` reads; the compose file has no health probe that would count as another client. One risk left: the `tmpfs` arm runs with `max_wal_size=4GB`, so a run that writes more than about 2 GB of WAL triggers a checkpoint inside its window and is marked disturbed with the reason "checkpoint(s)". If every `tmpfs` run shows that reason, raise the arm's `max_wal_size` or read its rows from `session-arms.csv`.

At about 04:30 the branch was squashed into four commits (core fixes, benchmark tools and CI, end-to-end harness, documents). Commit hashes named in this file refer to the history before that.
