# Session summary, 2026-12-06 evening to 2026-12-07 01:20

Written at 01:20 on 2026-12-07 so that the session can be compacted. The owner's quiet-session run on Windows was still going (Topology phase). This file is uncommitted in the main checkout, like the two documents it points to.

## 1. Standing rules of the owner

- No AI attribution in commits or pull request text in this repository, even when a tool reminder supplies a trailer. No names of AI tools in new documents, commit messages or merge messages.
- Commit with explicit paths, never `git add -A`. Never stage `auto-vasarlas/` (an unrelated nested repository).
- No push and no history rewrite without the owner's word.
- The owner starts tests and benchmarks himself. Builds are allowed only when no `dotnet.exe` process with `Outbox.EndToEnd`, `testhost` or `Outbox.Benchmark` in its command line is running. While his benchmark run is going: no builds, no tests, nothing heavy. Passive reads are fine.
- Implementation (code, tests, builds, reviews) is delegated. The main session decides, plans, briefs, checks diffs and asks the owner. Briefs carry these rules.
- Decision questions go through the question dialog, each with the flow step, assumptions, and pros and cons with numbers.
- Do not restart the review loop without the owner asking.
- The owner's email, name and project name never go into external requests or search queries.
- Chat answers are terse; files, commits and memory are in normal prose. Solutions are the simplest that work, and code that already exists in the repository is reused first.
- A hook blocks any shell command whose text contains `git reset --hard`.
- A closing question that the owner passed over is not asked again. Passed over so far: whether to switch to WSL 2 that night, and whether to add the per-arm disk capture and the memory-backed arm to the session script (asked once on 2026-12-07; he asked for the guide instead). Both were answered later that night when he asked for the open questions (section 12).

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
- State at 01:16: Tests, Preflight, Smoke, Ladder, Dispatch and Producer done without a script error; Topology in round 3 of 5 (20 arm-rounds passed, 4 pending). Tuning, Kafka and the summary writer have not run. `session-summary.txt` does not exist yet. Expected end still about 03:45.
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
| `docs/performance/quiet-session-windows-2026-12-06-interim.md` | Interim findings of the run, the disk sample, WSL 2 setup state, branch state. Its Producer table is partial; this summary has the final one. To be replaced by the full analysis once `session-summary.txt` exists. |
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

When the owner says the Windows run has ended or was stopped:

1. Read `session-summary.txt`, `session-arms.csv`, `kafka-trace-summary.csv`, `preflight.txt` and the per-phase `summary.csv` files; write the full analysis and replace the interim note with it.
2. Read the checkpoint lines from the PostgreSQL container log before the container is recreated, and the drive health counters.
3. Fix any script bug of the later phases (delegated).

The owner's own steps: open pull requests for `bench/leftovers-2026-12-06` and `fix/core-review-f14-f16`; finish the WSL 2 setup (section 7); start the WSL 2 session.

After a pull request is opened: use the pull request tools of the app (`get_status`, `bind_pr`), never poll CI.

After the WSL 2 session: analyse it, decide the `ConcurrentBatches` default from its Dispatch phase, fix what breaks on the first Linux run.

The items that waited for the owner here were all answered on 2026-12-07; section 12 has the answers.

## 11. Working notes

- Scratch scripts of this session (not durable, outside the repository): `wsl-check.sh` (state of the Ubuntu distro), `wsl-diag-check.sh` (kernel features and disk settings), `wsl-disk-sample.sh` (the passive disk sampler; arguments: intervals, seconds). Worth moving into the repository if the sampler is used again.
- Run a script file in Ubuntu with `wsl.exe -d Ubuntu-24.04 --cd ~ -- bash /mnt/c/.../script.sh`. Inline `bash -lc '...'` through PowerShell mangles quotes and substitutions.
- In Git Bash, `git cat-file -e origin/main:.path` gives false negatives; use `git ls-tree`.

## 12. Owner's decisions, 2026-12-07 about 01:30 to 01:50

Asked through three question dialogs, each option with its pros, cons and what it rests on. The Windows run was in its Tuning phase (Topology had finished: 8 arms, 3 rounds each, none held 3,000 per second).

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

The ProtoPromise item of section 10 is not open: the owner chose the vendored copy on 2026-12-06, and its next step (profiling the shipped publishers on WSL 2) is his.
