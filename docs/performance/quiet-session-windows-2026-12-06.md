# Quiet session on Windows, 2026-12-06: analysis

The first full run of `benchmarks/Outbox.EndToEnd/run-quiet-session.ps1`. It replaces the interim note written while the run was going. Times are local (UTC+1) unless marked.

## 1. Summary

- The script works end to end: every phase ran, 251 arm-runs, no failure recorded, `session-summary.txt` written at 02:42.
- The run was not quiet from 00:43 on. Other .NET processes ran inside the Ubuntu WSL 2 distro and used the same PostgreSQL server. Producer round 5, all of Topology and parts of Tuning are disturbed (section 3). Ladder, Dispatch, Producer rounds 1 to 4 and the Kafka phases are not.
- Clean result: the highest rate that held is 2,000 events per second (4 of 5 rounds). The target of 3,000 per second with p99 under 100 ms did not hold in any clean arm except one round of `queue2048`. Latency is inside the limit when the producers are the limiting side; the rate is short.
- Clean result: the limit moves and stays. With the default producers the producers fall behind; with 16 producers they reach 2,750 to 3,000 per second and the dispatcher and inbox fall behind (p99 in seconds).
- Kafka: Confluent publishes about 4,700 events per second in the burst arms, Dekaf about 2,350 with default settings and 4,790 with publish parallelism 64. The trace puts Dekaf's time before the publisher call, not in the call (section 9).
- The disk sample of 00:48 was taken inside the disturbed window. What it showed about the disk under load does not describe a clean run (section 10).
- Everything here is a Windows screen (`executionEvidence` is `windows-screen`). No default is decided from it; that waits for the WSL 2 run.

## 2. The run

- Started by the owner at 22:29 from the main checkout, branch `docs/handover-2026-12-06` at `de93fc2`, default settings. Results: `%LOCALAPPDATA%\OutboxExperiments\quiet-20261206T212946Z`.
- Host: Windows 11 (10.0.26200), 24 logical CPUs, 47.2 GiB, services in Docker Desktop (server 29.9.3, kernel 6.18.33.1-microsoft-standard-WSL2), repository and results on NTFS. `.wslconfig` of 2026-12-06 in effect (20 processors, 32 GB, no swap, NAT networking), so the numbers are not comparable with Docker Desktop runs before that day.
- PostgreSQL 17.11, `shared_buffers` 1 GB, container limit 2,560 MB, `checkpoint_timeout` 30 minutes, `max_wal_size` 8 GB, `track_wal_io_timing` off.

| Phase | Time | Arm-runs |
|---|---|---:|
| Tests | 22:30 to 22:58 | both layouts |
| Preflight, Smoke | 22:58 to 22:59 | 1 |
| Ladder | 22:59 to 23:28 | 25 |
| Dispatch | 23:28 to 00:02 | 30 |
| Producer | 00:03 to 00:52 | 45 |
| Topology | 00:52 to 01:20 | 24 |
| Tuning | 01:20 to 02:17 | 48 |
| Kafka burst, traced, paced | 02:17 to 02:42 | 78 |

Tests: SingleTable 1,586 passed, 0 failed, 13 min 56 s; Split 1,586 passed, 0 failed, 13 min 55 s. This is the first full local suite on the code merged with pull requests #29 and #30.

Preflight, `pg_test_fsync -s 3`, one 8 kB write: `fdatasync` 1,569 per second (637 microseconds each), `fsync` 1,232, `open_datasync` 1,213.

## 3. The run was disturbed from 00:43

What the records show:

1. The harness creates a database per run and drops it at the end. `DROP DATABASE` forces a checkpoint, and PostgreSQL discards the dropped database's pages first, so that checkpoint has almost nothing to write. From 22:59 to 00:42 every one of them wrote about 50 buffers and took under 0.6 s.
2. From 00:43:44 the same checkpoints wrote 64,000 to 128,000 buffers (0.5 to 1 GB, up to 98% of the buffer pool) and took up to 15.2 s. A drop-time checkpoint can only write that much if another database on the server has that many dirty pages. Extra forced checkpoints also appeared in the middle of the owner's runs, about every two minutes: 00:45:27, 00:47:42, 00:49:43, 00:51:26. The one at 00:51:26 came with a "terminating connection due to administrator command" line, which is what `DROP DATABASE ... WITH (FORCE)` from another client produces. A forced checkpoint in the middle of a run writes that run's dirty pages at full speed.
3. Windows holds five crash dumps of `~/.dotnet/dotnet` from the Ubuntu distro (abort signal), written at 00:45:35, 00:47:44, 00:49:54, 00:51:32 and 00:53:39, 288 to 408 MB each, 1.7 GB together, into the Windows temporary folder on the same drive. Each follows one of the extra checkpoints by 2 to 11 seconds.
4. At 23:45 on 2026-12-06 the Ubuntu distro had no .NET SDK and its clone was on `docs/handover-2026-12-06`. At 03:16 it has SDK 10.0.404 under `~/.dotnet` and the clone is on `33a3c27` (the ProtoPromise plan branch). No experiment folder exists under `~/.local/share/OutboxExperiments`.
5. After 00:58 the large checkpoints come in small groups about every 15 minutes (01:07 to 01:09, 01:19, 01:34, 01:49 to 01:51, 02:03) and stop after 02:04. No crash dump matches those; their source is not identified.

So between 00:43 and 00:58 a second .NET workload, started inside the Ubuntu distro, wrote to the same PostgreSQL server, dropped databases while the owner's runs were measuring, and crashed five times. Who started it is not recorded anywhere this analysis could read. The link between the crash dumps and the extra checkpoints is by time (five of five within seconds), not by a log line that names the client.

What this does to the results:

| Phase | State |
|---|---|
| Ladder, Dispatch | Clean of this disturbance. |
| Producer rounds 1 to 4 (00:03 to 00:42) | Clean. |
| Producer round 5 (00:42 to 00:52) | Disturbed in every arm. Round 5 was the lowest or near-lowest round of all nine arms. |
| Topology (00:52 to 01:20) | Disturbed: densely until 00:58, then at 01:07 to 01:09 and 01:19. |
| Tuning (01:20 to 02:17) | Disturbed in places (01:34, 01:49 to 01:51, 02:03). The controls of this phase, eight copies of one configuration, have medians from 1,983 to 2,553 per second. |
| Kafka (02:17 to 02:42) | No large checkpoint in this window. |

The session script cannot see such a disturbance today. A cheap guard would be to record PostgreSQL's checkpoint counters and the number of other client connections around every run; the per-run counters added on `bench/e2e-disk-capture` give the first of the two.

## 4. Ladder (clean)

RabbitMQ, direct Npgsql inbox, 4 dispatcher batches, inbox group cap 4, 5 events per producer transaction, five rounds per rate, about 60 seconds each.

| Offered per second | Rounds that held | Reached per second, median | p99 commit to handler, median | Dropped offers |
|---:|---:|---:|---:|---:|
| 1,500 | 4 of 5 | 1,500 | 14.6 ms | 8,315 (one round) |
| 2,000 | 4 of 5 | 1,987 | 50.8 ms | 415 |
| 2,500 | 0 of 5 | 2,395 | 60.9 ms | 35,810 |
| 3,000 | 0 of 5 | 2,650 | 63.2 ms | 103,595 |
| 3,500 | 0 of 5 | 2,957 | 58.7 ms | 167,770 |

- The highest rate that held is 2,000 per second.
- In every round that did not hold, the producer rate equals the handler rate: the producers fell behind the offered rate and the rest kept up.
- Round 3 was the worst round at 1,500, 2,000, 3,000 and 3,500. Those rounds are about 5.6 minutes apart. Timed checkpoints are not the cause (none ran all night: the forced checkpoint at the end of every run resets the 30-minute timer). The cause is not known.

## 5. Dispatch (clean)

Same settings with 1, 2 or 4 dispatcher batches (`ConcurrentBatches`), five rounds each.

| Dispatcher batches | 1,500 offered: held | p99 | 3,000 offered: held | Reached per second | p99 |
|---:|---:|---:|---:|---:|---:|
| 1 | 5 of 5 | 32.8 ms | 0 of 5 | 2,735 | 53.2 ms |
| 2 | 3 of 5 | 42.5 ms | 0 of 5 | 2,758 | 53.7 ms |
| 4 | 5 of 5 | 14.4 ms | 0 of 5 | 2,699 | 58.1 ms |

- At 3,000 per second the three settings overlap fully, because the producers are the limit there. This phase cannot rank `ConcurrentBatches` at the target rate on this host.
- At 1,500 per second four batches give the lowest p99 (14 ms against 33 ms for one). Two batches came out worse than one; no explanation, possibly noise.

## 6. Producer (rounds 1 to 4 clean, round 5 disturbed)

3,000 offered. The middle column uses rounds 1 to 4 only.

| Arm | Reached per second, rounds 1 to 5 | Median of rounds 1 to 4 | p99 commit to handler, rounds 1 to 5 (ms) | Held |
|---|---|---:|---|---:|
| control | 2,697 2,587 2,657 2,693 2,106 | 2,675 | 56 61 60 50 74 | 0 |
| 1 event per transaction | 1,074 919 1,011 862 550 | 965 | 10 30 9 31 57 | 0 |
| 3 events per transaction | 2,071 2,077 2,041 2,092 1,025 | 2,074 | 45 45 38 37 69 | 0 |
| 8 producers | 2,852 2,925 2,633 2,645 2,240 | 2,749 | 217 224 9,728 6,800 10,436 | 0 |
| 16 producers | 2,999 2,928 2,754 2,870 2,281 | 2,899 | 3,661 290 8,977 6,138 20,605 | 0 |
| 1 event, 16 producers | 2,133 2,274 1,906 2,525 1,325 | 2,203 | 59 50 78 50 75 | 0 |
| 3 events, 16 producers | 2,678 2,601 2,718 2,867 2,367 | 2,698 | 5,407 9,307 9,532 9,048 14,162 | 0 |
| 8 producers, commit with insert | 2,535 2,428 2,760 1,949 1,943 | 2,482 | 15,172 12,929 8,470 21,022 24,719 | 0 |
| queue 2048 | 2,863 2,685 2,676 2,963 2,483 | 2,774 | 58 60 60 35 71 | 1 (round 4) |

- With the default producers, the producers fall behind and the pipeline behind them stays fast (p99 about 60 ms).
- With 8 or 16 producers, the producers come close to 3,000 per second (16 producers: 2,999 in round 1), and then the dispatcher and inbox fall behind: p99 grows to seconds. So the whole host tops out between about 2,700 and 3,000 per second, whichever side is given the load.
- One event per transaction is capped near 1,000 events per second with the default producers; with 16 producers it reaches about 2,200.
- Commit with insert was worse in this setup (2,482 per second, p99 of 8 to 21 seconds in the clean rounds).
- The target held once: `queue2048`, round 4.

## 7. Topology (disturbed)

3,000 offered, three rounds, none held. Reached per second and p99 per round:

| Workers | Group cap | Dispatcher batches | Reached per second | p99 (ms) |
|---:|---:|---:|---|---|
| 8 | 4 | 2 | 2,466 2,523 2,582 | 58 58 58 |
| 8 | 4 | 4 | 2,582 1,713 2,786 | 60 81 43 |
| 8 | 16 | 2 | 2,562 1,828 2,138 | 63 124 65 |
| 8 | 16 | 4 | 2,382 2,639 2,588 | 82 60 61 |
| 16 | 4 | 2 | 2,619 2,503 2,509 | 51 56 55 |
| 16 | 4 | 4 | 2,102 2,467 2,233 | 66 55 63 |
| 16 | 16 | 2 | 1,421 1,889 2,460 | 93 80 60 |
| 16 | 16 | 4 | 1,887 1,959 1,889 | 70 81 81 |

The spread inside one arm (1,713 to 2,786) is as large as the spread between arms, and the phase ran in the disturbed window. No ranking is taken from it.

## 8. Tuning (disturbed in places)

3,000 offered, three rounds, a control and a candidate per lever, none held.

| Lever | Control: reached per second | Candidate: reached per second | Control p99 (ms) | Candidate p99 (ms) |
|---|---|---|---|---|
| async dispatch commit | 1,946 2,571 2,205 | 2,300 2,543 2,462 | 85 62 80 | 48 49 45 |
| batch publish | 2,582 2,491 2,550 | 2,626 2,179 2,761 | 56 59 55 | 54 74 43 |
| claim with save | 1,966 2,565 2,153 | 2,544 2,751 2,852 | 81 58 75 | 61 54 48 |
| commit with insert | 2,382 2,469 2,158 | 2,358 2,666 2,617 | 61 60 76 | 90 88 86 |
| dispatch source | 2,547 2,544 2,109 | 2,479 2,268 2,825 | 60 58 70 | 62 72 66 |
| no reset on close | 2,553 2,547 2,805 | 2,547 2,578 1,921 | 62 60 51 | 61 61 79 |
| publish parallelism | 2,497 2,619 2,518 | 2,458 2,626 2,622 | 66 75 59 | 50 53 52 |
| publisher connection | 1,950 1,983 2,370 | 1,787 2,893 2,753 | 83 82 66 | 69 38 57 |

- The eight controls are one configuration and range from 1,946 to 2,805 per second. With three rounds and that spread, no lever is decided.
- Leads worth their rounds in the WSL 2 session, because the candidate was better in all three rounds on at least one measure: claim with save (rate and p99), async dispatch commit (p99), publish parallelism (p99), publisher connection (p99). Commit with insert had the worse p99 in all three rounds, as in the Producer phase.

## 9. Kafka (after the disturbance)

Burst arms (no pacing, three rounds; events per second per round):

| Arm | Confluent | Dekaf |
|---|---|---|
| control | 1,403 4,740 4,671 | 2,351 2,255 2,502 |
| batch | 2,974 4,722 4,743 | 1,985 2,379 2,361 |
| batch, parallelism 64 | 4,756 4,682 3,740 | 4,280 4,156 3,345 |
| linger 1 ms | 4,739 3,417 4,756 | 826 872 1,380 |
| linger 5 ms | 3,517 3,601 2,205 | 1,084 1,214 1,018 |
| parallelism 1 | 3,334 3,251 2,022 | 1,807 1,731 1,461 |
| parallelism 4 | 4,734 4,832 4,771 | 2,076 2,038 1,924 |
| parallelism 64 | 3,764 4,720 1,983 | 4,788 4,865 2,739 |
| 4 partitions | 4,698 4,715 4,695 | 2,420 2,364 2,385 |
| 8 partitions | 4,701 2,154 4,700 | 2,315 2,100 2,436 |

Paced arms at 1,500 per second (three rounds):

| Arm | Reached per second | p99 (ms) | Held |
|---|---|---|---:|
| Confluent control | 1,325 1,489 1,499 | 91 51 25 | 1 of 3 |
| Confluent linger 1 ms | 1,451 1,375 1,442 | 138 158 142 | 0 of 3 |
| Dekaf control | 1,424 1,471 1,497 | 303 243 174 | 0 of 3 |
| Dekaf linger 1 ms | 1,188 844 1,379 | 14,996 54,982 10,561 | 0 of 3 |

Traced arms (one round, 500 sampled messages, p50 in ms):

| Arm | Producer commit to publisher call | Publisher call to confirmation | Confirmation to receipt |
|---|---:|---:|---:|
| Confluent control | 795 | 5.3 | 1,033 |
| Dekaf control | 4,543 | 2.5 | 11 |
| Confluent linger 1 ms | 202 | 5.1 | 2,029 |
| Dekaf linger 1 ms | 9,133 | 17.6 | 1.9 |
| Confluent batch | 798 | 36 | 931 |
| Dekaf batch | 4,282 | 124 | -20 |

- Confluent's burst rate sits near 4,700 per second in most rounds and is not moved by partitions, batch publishing or linger of 1 ms; single rounds drop to 1,400 to 3,000 without a pattern.
- Dekaf with default settings reaches about half of that (2,350). With publish parallelism 64 it reaches Confluent's rate (4,788 and 4,865). Its rate rises with parallelism: 1,731 at 1, 2,038 at 4, 2,351 at 16, 4,788 at 64.
- In the trace a Dekaf call takes 2.5 ms at the median, and the message waits 4.5 seconds before the publisher is called. So the time is lost queueing in front of the publisher, not in one call: at parallelism 16 and 2,350 per second each slot is busy about 6.8 ms per message under load, against under 1 ms for Confluent (4 slots carry 4,770 per second). Why a Dekaf call takes that long under concurrency is the open question for the Dekaf investigation.
- Linger makes Dekaf much worse (872 per second at 1 ms; paced p99 of 10 to 55 seconds). It adds wait to each call and buys no batching here.
- Confluent's time is on the consumer side in the burst arms (about 1 second from confirmation to receipt): there the inbox is the limit, not the publisher.
- The negative value in the Dekaf batch row is expected: the confirmation boundary of that arm is the return of the whole batch, and the consumer can receive a message before the batch call returns.
- At 1,500 per second paced, neither client holds the target reliably on this host (Confluent 1 of 3, Dekaf 0 of 3 with p99 of 174 to 303 ms).

## 10. PostgreSQL counters over the whole night

Read once at 03:12 from the cumulative statistics, which were reset when the server started at 22:58. They cover all phases and also the foreign workload of section 3; they cannot be split per run.

| Counter | Value | Reading |
|---|---:|---|
| WAL written | 282.7 GB | About 21 MB per second averaged over the 3 h 44 min of the run. |
| WAL syncs | 7.57 million | About 560 per second on average; 37 kB of WAL per sync. `wal_buffers_full` is 0. |
| Checkpoints | 0 timed, 268 requested | One forced checkpoint per run from `DROP DATABASE`, plus the foreign ones. They wrote 1.95 million buffers. |
| Buffers allocated | 31.9 million | The 1 GB pool (131,072 buffers) was replaced about 243 times, once every 55 seconds. |
| Page writes by client backends | 5.66 million (44 GB) | 63% of all buffer writes. The backends of producers, dispatcher and inbox evicted 8.41 million pages and wrote most dirty ones themselves. |
| Page writes by the background writer | 1.39 million | It stopped at its per-round limit 13,706 times. |
| Relation extension by backends | 31.2 million pages (243 GB) | The per-run tables grow by about as much as the WAL. |

- The buffer pool is too small for this workload on this host: the processes that commit also do most of the page writing. Those are buffered writes that the kernel flushes later in bulk, on the same virtual disk as the WAL syncs. This is measured for the night as a whole, not yet per arm, and its cost in events per second is not known. The large-buffer arm of the `DiskProof` phase tests exactly this.
- The drive took roughly 280 GB of WAL plus the data pages in under four hours.

The passive disk sample of 00:48 to 00:49 (flush wait up to 7 ms against 0.64 ms idle, one 10-second stall on both virtual disks) lies inside the densest part of the disturbed window. In it, forced checkpoints wrote up to 1 GB at once, the Ubuntu distro was running its own .NET workload on the disk the note called idle, and 300 to 400 MB crash dumps were written to the Windows side of the same drive. The stall "below the virtual disks" has these as likely causes. The sample says how the disk behaves when a second workload and forced checkpoints land on it; it does not say how loaded the disk is in a clean run. The earlier reading "strong support for the disk as the limit" rested on it and is withdrawn to "not shown either way". The clean evidence that remains is indirect: the limit moves between producers and dispatcher at the same total rate (section 6).

Drive health counters could not be read without an administrator shell (`Get-PhysicalDisk | Get-StorageReliabilityCounter`).

## 11. What is known and what is not

Known from clean phases:

- 2,000 events per second holds on this host; 2,500 and above do not.
- At 3,000 offered the host delivers 2,650 to 2,900 per second. More producers move the shortfall from the producers to the dispatcher and inbox.
- Four dispatcher batches give the lowest p99 at 1,500 per second.
- Dekaf needs publish parallelism 64 to match Confluent in a burst; the time is spent waiting in front of the publisher.

Not known:

- Whether the disk, the buffer pool, or processor time limits the rate near 2,700 to 3,000. The `DiskProof` arms (data directory in memory, asynchronous commit, 8 GB buffers) and the per-run WAL counters are built to answer it.
- Which tuning lever helps. The phase must be rerun undisturbed.
- What causes the round-3 dips of the Ladder.
- Who ran the second workload, and what the 15-minute pattern after 00:58 was.
- Anything about Linux: the script's Linux path has never run.

## 12. State for the WSL 2 session

- New harness work is on the local branch `bench/e2e-disk-capture` (built, not run): per-run WAL counters with sync timing, the asynchronous-commit diagnostic switch, and the `DiskProof` phase. The WSL 2 session should run from that branch once it is pushed.
- The Ubuntu clone is on another branch (`33a3c27`) and has an SDK under `~/.dotnet`; Docker Engine and PowerShell were still missing at 03:16. Remaining steps, in order:
  1. Quit Docker Desktop, then `wsl --shutdown` in PowerShell, then `wsl --update` (the owner's decision of 2026-12-07).
  2. In Ubuntu: `cd ~/Outbox`, fetch, check out the branch with the session script, then `bash benchmarks/Outbox.EndToEnd/setup-wsl.sh --yes` and follow what it prints.
  3. Trial: `pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 -Phase Preflight,Smoke`, then `-Phase Preflight,DiskProof -Rounds 1`.
  4. Full run: the same command without `-Phase`. Results go to `~/.local/share/OutboxExperiments/quiet-<stamp>/`.
- Nothing else may use the services during the session. Before starting, check that no other .NET process runs in the distro and that PostgreSQL has no other client.
