# Quiet session on Windows, 2026-12-06: interim findings

Written at 00:41 on 2026-12-07 while the run was still going. Numbers after the Dispatch phase are partial. Replace this note with the full analysis once `session-summary.txt` exists.

## The run

- Started by the owner at 22:29 local time from the main checkout, branch `docs/handover-2026-12-06` at `de93fc2`, with `pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1` and default settings.
- Results folder: `%LOCALAPPDATA%\OutboxExperiments\quiet-20261206T212946Z`. Arm results accumulate in `session-arms.csv`; `preflight.txt` is there; `session-summary.txt` is written only at the end. (`quiet-20261206T212846Z` beside it is the plan-only preview.)
- Host: Windows 11 (10.0.26200), 24 logical CPUs, 47.2 GiB, every service in Docker Desktop (server 29.9.3, kernel 6.18.33.1-microsoft-standard-WSL2), results and repository on NTFS. The new `.wslconfig` of 2026-12-06 is in effect (20 CPUs, 32 GB, no swap, NAT networking, no cache reclaim), so these numbers are not comparable with Docker Desktop runs before that day.
- All of this is a Windows screen (`executionEvidence` is `windows-screen`). No default is decided from it; that waits for the WSL2 run.
- This is the first real run of the session script. Tests, Preflight, Smoke, Ladder and Dispatch finished without a script error. Producer was running; Topology, Tuning, Kafka and the summary writer had not executed yet.
- Expected end: about 03:45 (about 250 arms at about 68 seconds each; 88 done at 00:39).

## Tests

Both layouts passed on the working tree of `de93fc2`: SingleTable 1,586 passed, 0 failed, 13 min 56 s; Split 1,586 passed, 0 failed, 13 min 55 s. This is the first full local suite on the code merged with pull requests #29 and #30. The F14 to F16 fixes are on another branch and were not part of it.

## Preflight

`pg_test_fsync -s 3` in the PostgreSQL container, one 8 kB write: `fdatasync` 1,569 per second (637 microseconds each), `fsync` 1,232, `open_datasync` 1,213. The disk is a consumer NVMe drive behind Docker Desktop's virtual machine.

## Ladder

RabbitMQ, direct Npgsql inbox, 4 dispatcher batches, inbox group cap 4, 5 events per producer transaction, five rounds per rate, about 60 seconds each.

| Offered per second | Rounds that held | Reached per second | p99 commit to handler |
|---:|---:|---:|---:|
| 1,500 | 4 of 5 | 1,499 (bad round 1,361) | 14 to 32 ms (bad round 80 ms) |
| 2,000 | 4 of 5 | 1,984 to 1,996 | 50 to 56 ms |
| 2,500 | 0 of 5 | 2,282 to 2,442 | 59 to 71 ms |
| 3,000 | 0 of 5 | 2,521 to 2,718 | 56 to 77 ms |
| 3,500 | 0 of 5 | 2,445 to 3,374 | 44 to 84 ms |

- The highest rate that held is 2,000 per second. The target (3,000 per second with p99 under 100 ms) did not hold: latency was inside the limit, the rate was not.
- In every round that did not hold, the producer rate equals the handler rate. The producers fell behind the offered rate; the dispatcher and inbox kept up with what was committed.
- Round 3 was the worst round at 1,500, 2,000, 3,000 and 3,500. The rates run one after another, so those rounds are about 5.6 minutes apart. Timed checkpoints are not the cause: `benchmarks/compose.yml` starts the database with `checkpoint_timeout` 30 minutes and `benchmarks/postgresql.conf` sets `max_wal_size` to 8 GB (an earlier version of this note pointed at PostgreSQL's 5-minute default, which this database does not use). The cause was not checked.

## Dispatch (complete)

Same settings, 1, 2 or 4 dispatcher batches (`ConcurrentBatches`), five rounds each.

| Dispatcher batches | 1,500 offered: held | p99 | 3,000 offered: held | Reached per second | p99 |
|---:|---:|---:|---:|---:|---:|
| 1 | 5 of 5 | 33 ms | 0 of 5 | 2,735 (2,363 to 2,810) | 53 ms |
| 2 | 3 of 5 | 43 ms | 0 of 5 | 2,758 (2,652 to 2,925) | 54 ms |
| 4 | 5 of 5 | 14 ms | 0 of 5 | 2,699 (2,632 to 2,828) | 58 ms |

- At 3,000 per second the three settings overlap fully. The producers are the limit there, so this phase cannot rank `ConcurrentBatches` at the target rate on this host.
- At 1,500 per second four batches give the lowest p99 (14 ms against 33 ms for one). Two batches came out worse than one, which has no explanation yet and may be noise.

## Producer (partial: 3 or 4 of 5 rounds, 3,000 offered)

| Arm | Reached per second (range) | p99 commit to handler | p99 offer to commit | Rounds that held |
|---|---:|---:|---:|---:|
| control | 2,675 (2,587 to 2,697) | 58 ms | 1.4 s | 0 of 4 |
| 1 event per transaction | 965 (862 to 1,074) | 20 ms | 0.4 s | 0 of 4 |
| 3 events per transaction | 2,074 (2,041 to 2,092) | 41 ms | 0.5 s | 0 of 4 |
| 8 producers | 2,852 (2,633 to 2,925) | 224 ms | 1.2 s | 0 of 3 |
| 16 producers | 2,899 (2,754 to 2,999) | 4.9 s | 0.3 s | 0 of 4 |
| 1 event, 16 producers | 2,203 (1,906 to 2,525) | 55 ms | 0.2 s | 0 of 4 |
| 3 events, 16 producers | 2,698 (2,601 to 2,867) | 9.2 s | 0.4 s | 0 of 4 |
| 8 producers, commit with insert | 2,482 (1,949 to 2,760) | 14 s | 1.6 s | 0 of 4 |
| queue 2048 | 2,774 (2,676 to 2,963) | 59 ms | 4.5 s | 1 of 4 |

- The limit moves and does not go away. With the default producers, the producers fall behind and the pipeline behind them stays fast (p99 under 60 ms). With 16 producers, the producers reach 3,000 per second (one round dropped nothing), and then the dispatcher and inbox fall behind and p99 grows to seconds.
- So the whole host tops out between about 2,700 and 3,000 per second, whichever side is given the load. This fits one commit budget shared by producers, dispatcher and inbox on this disk (637 microseconds per sync). It is a suspect, not a proven cause. The Tuning phase and a look at WAL sync counts are the checks.
- One event per transaction is capped near 1,000 transactions per second with the default producers.
- Commit with insert made things worse in this setup (2,482 per second, p99 14 s).
- The target held in one arm-round of this phase: queue 2048, once in four rounds.

## Disk counters during the run (passive sample, 00:48 to 00:49)

Every WSL2 distro and Docker Desktop share one Linux kernel, so `/proc/diskstats` and `/proc/pressure/io` read from the Ubuntu distro show Docker Desktop's data disk too (`sdd`; `sdc` is Ubuntu's own disk, idle here). Nine 10-second intervals were read while the last Producer rounds ran. Nothing was installed and nothing was sent to the benchmark's services. The script is `wsl-disk-sample.sh` in the session scratchpad; it is not in the repository yet.

| Measure on `sdd` | Range over the nine intervals |
|---|---|
| Flushes per second | 72 to 830 |
| Wait per flush | 0.55 to 7.0 ms (preflight measured 0.64 ms on an idle disk) |
| Flushes per second times wait: share of wall time with a flush in flight, an upper bound because the wait can include queueing behind the previous flush | 37% to 69% |
| Writes per second | 216 to 1,873 |
| Wait per write | 0.9 to 572 ms |
| Time the device had work in flight | 56% to 96% |
| I/O pressure, 10-second average, whole virtual machine | 7.5% to 39% |

- The disk is heavily loaded: about half of the wall time a flush is in flight, and the wait per flush is up to ten times the idle value.
- One interval (ending 00:48:41) was a stall: writes averaged 577 KiB each, the wait per write was 572 ms, and the flush rate fell to 72 per second. In the same interval the idle disk `sdc`, a different virtual disk on the same drive, saw 232 ms per write and 137 ms per flush. So the stall came from below the virtual disks: the Windows storage path or the drive itself. Large buffered writes choking the flush path would look like this. The broker's page-cache writes are a candidate, because every container of Docker Desktop writes to the same ext4 file system; a timed checkpoint is unlikely with a 30-minute interval.
- Round 5 of several Producer arms was much worse than rounds 1 to 4 (3 events per transaction: 1,024 per second against 2,041 to 2,092; 16 producers: p99 20.6 s). Those rows were already in the file before the first probe of this sample, so the probe did not cause them. The cause is not known; a drive that slows down after hours of writes is one candidate.
- This is strong support for the disk as the limit and not yet proof. The proof is an arm with the PostgreSQL data directory on memory (`tmpfs`): if the rate then holds 3,000 per second, the disk was the limit. PostgreSQL's own counters (`pg_stat_wal` with `track_wal_io_timing`, and wait events) say how the limit acts: syncs per second, time per sync, commits per sync.
- The methods, with pros, cons and sources for each, are in `disk-bottleneck-diagnosis-guide.md` beside this note.
- The WSL2 kernel (6.18.33.1) has pressure stall information, BPF with type information, kprobes and block tracing compiled in. None of `iostat`, `pidstat`, `bpftrace`, `fio`, `blktrace` is installed in the Ubuntu distro yet.

## What is not known yet

- Topology, Tuning and Kafka results, and whether those phases and the summary writer work.
- Whether the shared commit budget is the real limit.
- What causes the round-3 dips.
- Everything about Linux: the script's Linux paths have never run.

## State of the WSL2 setup (checked 23:45)

Ubuntu-24.04 is installed and `~/Outbox` is cloned on `docs/handover-2026-12-06` at `de93fc2`. `setup-wsl.sh --yes` changed `/etc/wsl.conf` and stopped there: Docker Engine, the .NET SDK and PowerShell are not installed in the distro, and the new `wsl.conf` is not in effect. The remaining steps, after the Windows run has ended:

1. Quit Docker Desktop, then `wsl --shutdown` in PowerShell, then `wsl --update` (the owner's decision of 2026-12-07). This also ends any Windows run that uses Docker Desktop.
2. In Ubuntu: `cd ~/Outbox && bash benchmarks/Outbox.EndToEnd/setup-wsl.sh --yes`, and follow what it prints.
3. Trial: `pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 -Phase Preflight,Smoke`, then read `preflight.txt` and the smoke result.
4. Full run: the same command without `-Phase`. Results go to `~/.local/share/OutboxExperiments/quiet-<stamp>/`.

## Other state from this session

- Pushed: `bench/leftovers-2026-12-06` at `839a310` (six commits: allocation comparison workflow, comparison tools and UUID probe, E10 warning, first-pass documents, README throughput section). No pull request yet. The four single branches it was built from (`ci/allocation-comparison-workflow`, `bench/comparison-tools-uuid-probe`, `docs/readme-throughput-chart`, `docs/first-pass-2026-12-03`) exist only locally, with worktrees under `Outbox-wt\leftover-*`.
- Pushed earlier: `fix/core-review-f14-f16` at `b72957c` (no pull request yet) and `docs/handover-2026-12-06` at `de93fc2` (pull request #31).
- The same leftover changes are still uncommitted in the main checkout. Leave them until the pull request has merged.
- `benchmarks/Outbox.Micro/counters.py` and `test_counters.py` were changed in the main checkout at 22:22 on 2026-12-06 (an `etw` report mode). The change did not come from this session and is in none of the branches above.
- Found and not fixed: `ci/comparison-report.sh` honours the `[benchmark-allocation-accepted]` marker only when `LATCHKEY_CI_EVENT_CLASS` is set, which GitHub Actions never does; `ci/counters-decide.sh` and `ci/counters-measure.sh` have no caller after `counters.yml` was removed.
