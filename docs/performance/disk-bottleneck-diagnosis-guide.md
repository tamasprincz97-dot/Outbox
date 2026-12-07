# Is the disk the bottleneck? A diagnosis guide for the end-to-end benchmark

Written on 2026-12-07. It covers the end-to-end benchmark in `benchmarks/Outbox.EndToEnd` on the Windows workstation, with the services either in Docker Desktop or in Docker Engine inside the WSL 2 Ubuntu distro. Every option has its pros, its cons, the assumptions it rests on, and its sources. Source keys such as [P1] point to the list at the end.

Two research passes checked the sources on 2026-12-07. Where a source did not support a claim, the text says so. Section 11 lists what was not verified on this machine.

## 1. The question

The first quiet session on Windows (see `quiet-session-windows-2026-12-06.md`) did not hold 3,000 events per second. Latency was inside the limit; the rate was not. Giving more load to the producers moved the backlog to the dispatcher and inbox, and the whole host topped out between about 2,700 and 3,000 events per second. The suspect is the disk: every commit of the producers, the dispatcher and the inbox waits for the same device to make the write-ahead log durable.

"The disk is the bottleneck" can mean three different things. The tools differ for each.

| Claim | What it means | Fits this benchmark? |
|---|---|---|
| Sync budget | The device can finish only so many cache flushes per second, and commits queue for them. | The main suspect. |
| Stalls | The device or the path to it stops answering for tens or hundreds of milliseconds from time to time. | Seen once in the sample of section 9. |
| Volume | The device cannot write enough megabytes per second. | Unlikely: 3,000 events of 8 KiB are about 24 MB per second of payload, and an NVMe drive writes far more. Not measured. |

## 2. Assumptions of this guide

1. PostgreSQL is `postgres:17.11-alpine` from `benchmarks/compose.yml`, container `outbox-comparisons-pg`. The view and column names below are those of version 17. Version 18 moves the WAL sync counters (option B1).
2. The harness requires `fsync=on` and `synchronous_commit=on` (`Program.cs` checks both and stops otherwise). Only the dispatcher can be switched to asynchronous commit, with `--async-dispatch-commit 1`.
3. The benchmark database runs with `checkpoint_timeout` 30 minutes (compose command line), `max_wal_size` 8 GB, `wal_keep_size` 8 GB and `shared_buffers` 1 GB (`benchmarks/postgresql.conf`). The container has a memory limit of 2,560 MB.
4. `wal_sync_method` is the Linux default, `fdatasync` [P3]. This was not read from the running server.
5. The PostgreSQL data directory has no named volume. It lives in the anonymous volume that the image declares at `/var/lib/postgresql/data` [P12], on the Docker data disk.
6. All WSL 2 distros run in one virtual machine and share one kernel [W1]. Docker Desktop runs in that same machine, in its own distro [D3]. So a kernel counter read in Ubuntu covers Docker Desktop's disk as well. The sample of section 9 confirmed this: the Ubuntu distro saw the writes of the benchmark on `sdd`.
7. The virtual disks are VHDX files on the same consumer NVMe drive, on NTFS. The location of the files was not checked.
8. The kernel is 6.18.33.1-microsoft-standard-WSL2 and WSL is version 2.7.8.0 (both read on 2026-12-07).
9. `.wslconfig` gives the virtual machine 20 processors and 32 GB and turns swap off. With no swap, memory-backed storage cannot be pushed to disk.
10. RabbitMQ uses a durable classic queue unless an arm asks for a quorum queue. For such a queue the broker confirms a persistent message after it is on disk, and it batches its syncs over a few hundred milliseconds [B1]; a quorum queue confirms when a majority of its members have the message [B2]. Kafka runs with one replica and does not sync per message (comment in `compose.yml`, and [B3]). So the brokers sync far less often than PostgreSQL and write most of their data through the page cache.
11. A Windows run and a WSL 2 run are different hosts for this question: different virtual disk, different network path between harness and services. Findings from one do not carry over without a rerun.

## 3. How a commit uses the disk

A transaction that changes data writes its records into the write-ahead log (WAL). At commit, PostgreSQL writes the WAL up to the commit record to the file and calls `fdatasync`. The call returns when the device reports that the data is on stable storage. One backend at a time does this. The others wait for it, and the next flush covers every commit record that arrived in the meantime. This is group commit: several commits share one flush [P5].

Below PostgreSQL, the request passes through these layers. A tool sees the time of its own layer and of everything below it.

| Layer | What happens | Tools that see it |
|---|---|---|
| PostgreSQL | Backend waits for the WAL flush, or for the backend that is flushing | B1, B2, B5 |
| System call | `fdatasync` on the WAL file | D1, D5 |
| File system (ext4) | Journal commit, then a flush request to the block device [L6] | D3 |
| Block layer of the guest | Write and flush requests on `sdc` or `sdd`; the kernel runs one flush at a time and merges waiting ones [L1] | C1, D2, D4 |
| Hyper-V virtual disk | The request leaves the guest; the host writes into the VHDX file without the Windows file cache [W5] | none in the guest |
| Windows storage path | NTFS, optional encryption and file-system filters, the NVMe driver | F1, F3 |
| The drive | Writes its volatile cache to flash | F2, E2, E4 |

The guest cannot split the time below its block layer. Only tools on the Windows host can tell the hypervisor, Windows and the drive apart.

A rough budget for the target, as an estimate from the arm settings and not a measurement:

- The preflight measured 1,569 `fdatasync` calls per second for one writer on an idle disk, 637 microseconds each.
- 3,000 events per second with 5 events per producer transaction is 600 producer commits per second.
- The inbox with a group cap of 4 commits at least 750 times per second when every group is full.
- The dispatcher commits on top of that; its count is not known here.
- So the commits wanted per second are near or above what one stream of flushes can do. The target is reachable on this disk only when several commits share each flush, and any rise of the flush time under load cuts the budget further.

Option B1 replaces this estimate with measured numbers.

## 4. The short path

1. **Read what costs nothing.** Checkpoint lines in the container log (B4), the passive disk sample (C1), I/O pressure (C2). Five minutes, no change to the run.
2. **Turn on WAL timing and sample wait events** for one arm at 3,000 per second (B1, B2). This says how full the sync budget is and where the sessions wait.
3. **Take the disk away** for one arm (A1). This is the proof: it changes the cause and shows the effect.
4. **If the disk is confirmed:** find out which kind of limit it is. Measure the budget and look for stalls (E2, E3), then check the host (F1, F2, F4). Then choose between accepting the host limit, running on a server-class disk (G2), or software levers that need fewer flushes per event.
5. **If the disk is not confirmed:** the wait events of step 2 name the next suspect. Off-CPU profiles (D3) show where the processes sleep.

## 5. Options

### Group A: experiments that remove or change the cause

Counters show that the disk is busy. Only an experiment shows that the disk is what holds the rate down.

#### A1. PostgreSQL data directory in memory (`tmpfs`)

What it answers: would the benchmark hold the target if the disk cost nothing?

How: start the database with its data directory on a memory-backed mount, then run one arm at 3,000 per second. `fsync` stays on, so the harness check passes; a sync on `tmpfs` returns at once. A compose override such as the following would do it. It is a proposal and is not in the repository.

```yaml
# benchmarks/compose.tmpfs.yml
services:
  pg:
    volumes:
      - type: tmpfs
        target: /var/lib/postgresql/data
        tmpfs:
          size: 12g
    command: ["-c", "config_file=/etc/postgresql/postgresql.conf", "-c", "checkpoint_timeout=30min",
              "-c", "wal_keep_size=0", "-c", "max_wal_size=4GB"]
    mem_limit: 16g
    memswap_limit: 16g
```

```bash
docker compose -f benchmarks/compose.yml -f benchmarks/compose.tmpfs.yml up -d --force-recreate pg
```

The session script starts the services with `--no-recreate`, so a database started this way beforehand should stay in place for the phases that follow. That was read from the script and not tried.

How to read it:

| Result of the arm | Meaning |
|---|---|
| 3,000 per second holds, p99 under 100 ms | The disk was the limit on this host. The software can do the target. |
| Rate rises but stays under the target | The disk was one limit. Another one sits right behind it; B2 names it. |
| Rate does not change | The disk is not the limit. Look at CPU, locks and round trips. |

Pros:
- It is a proof and not a correlation.
- No change to the harness. One override file and one command.
- One arm of about a minute answers the question.
- The same trick on the broker's directory (`/var/lib/rabbitmq`) splits the database from the broker.

Cons:
- It removes all disk work of PostgreSQL, not only the sync: data-file writes and checkpoint writes go too. A positive result says "disk", not "sync" by itself. B1 supplies that part.
- `tmpfs` counts against the container's memory limit [D1]. With the present 2,560 MB limit the database would be killed. The WAL also grows up to `wal_keep_size` (8 GB today). The override above lowers the WAL settings and raises the limit; the sizes are guesses. Read `wal_bytes` from `pg_stat_wal` after an ordinary arm to size them.
- The numbers of such an arm are a diagnosis. They must never appear as a performance result.
- The database is gone when the container stops [D1]. That is fine here, because the harness creates its databases per arm.
- Memory taken by the mount is not available to the page cache and the brokers. With 32 GB in the virtual machine and a 12 GB mount there is room, but it changes the host a little.

Assumptions: assumptions 2, 3, 5 and 9. The image's entry script must be able to take ownership of the mount; mounting `tmpfs` at this path is common practice, but it was not tried here.

Sources: [D1], [D2], [P12].

#### A2. Asynchronous commit

What it answers: would the rate rise if commits did not wait for the flush? The WAL is still written and synced, only later and in the background.

How, part one, available today: run an arm with `--dispatch-data-source dedicated --async-dispatch-commit 1`. Only the dispatcher's commits stop waiting. If the producers then come closer to the offered rate, the producers and the dispatcher were sharing one budget.

How, part two, needs a harness change: allow `synchronous_commit=off` for all three roles behind a diagnostic switch. The setting can be given per session or per transaction [P4].

Pros:
- It isolates the commit wait and leaves all other disk work in place, so it is the sharper test for the "sync budget" claim.
- No corruption risk: after a crash the last commits can be lost, and the database stays consistent [P4].
- Part one needs no code.

Cons:
- Part one removes only one of three committers, so a small effect is hard to read.
- Part two needs a code change in the harness, and the result check in `Program.cs` must learn the new mode.
- With commits no longer waiting, up to three times `wal_writer_delay` of acknowledged work can be lost in a crash (600 ms at the default of 200 ms) [P4]. This matters only as a reminder that the arm is a diagnosis: the outbox promises durable commits.
- Removing the wait can move the limit to a lock inside PostgreSQL. One published case saw the rate rise by about 30% and the waits move to buffer-content locks [P11].

Assumptions: assumption 2. The Tuning phase of the session script may already contain the dispatcher arm; that was not checked.

Sources: [P4], [P3], [P11].

#### A3. `fsync=off`

What it answers: the same as A2, more bluntly: no sync at all, also none for checkpoints.

Pros:
- One server setting.

Cons:
- The harness refuses to run with it, by design.
- It can only be set in the configuration file or on the server command line [P3].
- The documentation warns of unrecoverable corruption after a crash [P3]. Harmless for a throwaway database, but a bad habit to have in a script.
- It tells nothing that A1 does not tell with less risk of misuse.

Verdict: not recommended. A1 covers it.

Sources: [P3].

#### A4. `commit_delay` as a probe

What it answers: does making the groups larger raise the rate? `commit_delay` lets the flushing backend wait a little so that more commits join the flush. It applies only when at least `commit_siblings` other transactions are active [P3].

How: add `-c commit_delay=300 -c commit_siblings=5` to the server command line and rerun the arm. The documentation suggests half of the single 8 kB write-and-flush time from `pg_test_fsync` as a start [P5]; that is about 300 microseconds here.

Pros:
- A server setting; the harness check is not affected.
- Unlike A1 to A3, it is also a setting that could be used in production.

Cons:
- Weak as a proof. Under saturation PostgreSQL already groups commits on its own, because waiting backends are covered by the next flush. A missing effect does not clear the disk.
- Values that are too high lower the throughput [P5].
- It adds latency to every flush, up to the delay.

Verdict: a tuning lever to try after the diagnosis, not the diagnosis.

Sources: [P3], [P5], [P6].

#### A5. A different disk

What it answers: does the rate scale with the sync speed of the device?

How: run the same session on a machine whose drive has power-loss protection. Such drives report a flush as done in tens of microseconds, because their cache survives a power cut. Measured examples: about 25,000 to 45,000 write-and-sync operations per second for two server drives, against about 330 and about 1,100 to 2,100 for two consumer drives [H2]; an older set shows about 7,400 per second for a server drive against about 100 to 270 for consumer drives [H1].

Pros:
- It answers the question on real hardware of the kind a production database uses.
- It gives numbers that can be published, which A1 cannot.

Cons:
- Cost and time. Figures from the decision round of 2026-12-06, not checked again: a rented virtual server about EUR 2.30 per evening, a rented bare-metal server about EUR 200 per week.
- A rented virtual server often has network storage, whose sync cost can be worse than the workstation's. The preflight (`pg_test_fsync`) must be read before trusting it.
- A second machine changes CPU and network too, so the comparison is not clean.
- The owner decided on 2026-12-06 to stay on WSL 2 and not to rent. This option reopens that.

Assumptions: the drive of the workstation has no power-loss protection. Its model was not read. The measured 637 microseconds per sync fits a consumer drive and is too slow for a protected one.

Sources: [H1], [H2].

### Group B: PostgreSQL's own counters

These work in any container, need no kernel access, and say how the database experiences the disk.

#### B1. `pg_stat_wal` with WAL timing

What it answers: how many syncs per second, how long each takes, how many commits share one, and what share of the wall time the WAL is being synced.

How:

```bash
pg() { docker exec outbox-comparisons-pg psql -U postgres -Atc "$1"; }
pg "alter system set track_wal_io_timing = on"; pg "select pg_reload_conf()"
pg "select pg_stat_reset_shared('wal')"
pg "select sum(xact_commit) from pg_stat_database"      # before the arm
# ... run one arm ...
pg "select sum(xact_commit) from pg_stat_database"      # after the arm
pg "select wal_sync, round(wal_sync_time) as sync_ms, wal_write, round(wal_write_time) as write_ms,
           wal_buffers_full, wal_bytes / 1048576 as wal_mb,
           round(extract(epoch from now() - stats_reset)) as seconds from pg_stat_wal"
```

Already in the repository:

- `sweep.sh` in the benchmark folder resets and prints `pg_stat_wal` around each run; it lacks only the two time columns.
- `PgDiagnostics.SnapshotIoAsync` and `DumpIoDeltaAsync` (`benchmarks/Experiments/Shared/PgDiagnostics.cs`, used by experiment E12) take `pg_stat_wal`, `pg_stat_io`, `pg_stat_checkpointer` and `pg_stat_bgwriter` before and after a window and write the differences to `io.csv`. From `pg_stat_wal` they read `wal_sync` and not the two time columns. The end-to-end harness does not link this file.
- `PgDiagnostics.DumpWalStatsAsync` (extension `pg_walinspect`, created by `benchmarks/postgres-init.sql`) counts WAL records by type over a range. Its `Transaction/COMMIT` row is the exact number of commits that wrote WAL in the window, which is a better numerator for "commits per sync" than `xact_commit`.

How to read it:

| Number | Formula | Reading |
|---|---|---|
| Time per sync | `sync_ms / wal_sync` | Compare with the idle 0.64 ms of the preflight. Several times higher means the device is slower under this load. |
| Sync share | `sync_ms / (seconds * 1000)` | Near 1: a sync is in flight almost all the time, the budget is used up. Far below 1 while the rate is short: the limit is elsewhere. |
| Commits per sync | commits in the arm / `wal_sync` | The group size. Above 1 means commits are queueing and being grouped. |
| `wal_buffers_full` | growth during the arm | Backends had to write WAL themselves because the WAL buffers were full. A sign to raise `wal_buffers`, not a disk finding. |

The thresholds in the table are rules of thumb of this guide, not from a source.

Pros:
- Exact counts from the component that does the waiting. No sampling error.
- No install. One setting that needs only a reload [P2].
- Cheap enough to record for every arm.

Cons:
- `wal_sync` and `wal_sync_time` are counted only with `wal_sync_method` `fdatasync`, `fsync` or `fsync_writethrough`. With the two `open_` methods they stay zero and the sync time is inside `wal_write_time` [P1]. Read `show wal_sync_method` once.
- The timing reads the clock twice per operation. The documentation warns of overhead on some platforms and names `pg_test_timing` to measure it [P2]. On a virtual machine the clock source matters; the preflight records it.
- Commits per sync is approximate: `xact_commit` also counts transactions that wrote nothing.
- It shows that syncs are slow or constant, not why. The layers below PostgreSQL stay dark.
- Version 18 removes these four columns and reports WAL I/O in `pg_stat_io` with `object = 'wal'` [P7]. A script written for 17 will fail or print nothing useful on 18.

Assumptions: assumptions 1 and 4. The counters are for the whole server, so the per-arm databases of the harness do not matter.

Sources: [P1], [P2], [P7].

#### B2. Sampling wait events

What it answers: at a random moment, what are the active sessions waiting for?

How: sample `pg_stat_activity` a few times per second during an arm and count.

```bash
q="select coalesce(wait_event_type || ':' || wait_event, '(on CPU)') from pg_stat_activity
   where backend_type = 'client backend' and state = 'active' and pid <> pg_backend_pid()"
for i in $(seq 300); do docker exec outbox-comparisons-pg psql -U postgres -Atc "$q"; sleep 0.2; done \
  | sort | uniq -c | sort -rn
```

Sessions that are active and not waiting print as `(on CPU)`. Each sample must be its own transaction, because the activity data is fixed within a transaction once it has been read [P1]; one `psql -c` per sample takes care of that. The query was not run against the benchmark database while the session was going.

How to read it:

| Most samples show | Meaning |
|---|---|
| `IO:WalSync` and `LWLock:WALWrite` | One session syncs the WAL, the others wait for it. The commit path is the limit. [P1] |
| `IO:WalWrite` | Waiting for the write into the WAL file, before the sync. |
| `(on CPU)` | The sessions are computing. Not the disk. |
| `Client:ClientRead`, or few active sessions at all | The server waits for the application. The limit is the client, the network path or the number of connections. |
| `Lock:...` or `LWLock:BufferContent` and similar | Contention inside the database. |
| `IO:DataFileRead`, `IO:DataFileWrite` | Data-file I/O by the sessions themselves; check `shared_buffers` and checkpoints. |

Pros:
- Shows the whole picture in one view, including the cases where the disk is not the limit.
- No install and no server setting.
- The standard method in published PostgreSQL diagnoses [P11].

Cons:
- It is a sample. Three hundred samples give shares, not exact times; short waits are under-represented when the sampling loop is slow.
- The loop opens a new connection per sample. That is a small load on the server under test (a few short connections per second; starting `docker exec` takes time, so the real sampling rate is below five per second).
- The harness holds the sessions open, and an idle session in a transaction between two statements does not show as active. Round-trip time between the harness and the server is therefore invisible here except as "few active sessions".

Already in the repository: `PgDiagnostics.ActivitySampler` (same file as in B1, used by E12) samples `pg_stat_activity` every 5 ms over one unpooled, prepared connection. That is 40 times the rate of the shell loop above with far less load on the server, and it is the better base for this option. Today it counts only three kinds of wait: `LWLock:LockManager`, `Lock:relation` and "other". `IO:WalSync` and `LWLock:WALWrite` fall into "other", so it needs two more counters, or a count per event name, before it answers the disk question. On Windows its wait loop keeps one core busy (noted in the code).

A sharper variant is the `pg_wait_sampling` extension: it samples every 10 ms inside the server and keeps a profile per process and query [P10].

- Pro: 20 times the sampling rate and no polling connections.
- Con: it must be in `shared_preload_libraries` [P10], and the Alpine image does not contain it. The repository's diagnostics image (`benchmarks/Experiments/Shared/pg-diagnostics/Dockerfile`) already builds three extensions from source and would be the place to add it. That image is by its own rule not for timed comparisons. Not worth it before the 5 ms sampler has proved too coarse.

Sources: [P1], [P10], [P11].

#### B3. `pg_stat_io` and backend sync counts

What it answers: are the sessions writing or syncing data files themselves?

How: `select backend_type, context, writes, fsyncs from pg_stat_io where writes > 0 or fsyncs > 0`. With `track_io_timing = on` the view also has `write_time` and `fsync_time` in milliseconds [P1].

Pros:
- Catches a misconfigured buffer cache or checkpointer: many syncs by `client backend` point there [P1].

Cons:
- In version 17 the view has no WAL rows; they arrive in 18 [P7]. So in 17 it says nothing about commit waits.
- The former `buffers_backend_fsync` column of `pg_stat_bgwriter` is gone in 17; this view replaces it [P8].

Verdict: a side check, cheap, rarely the answer for this workload.

Sources: [P1], [P7], [P8].

#### B4. Checkpoints

What it answers: do dips line up with checkpoints?

How: `log_checkpoints` is on by default since version 15 [P9], so the lines are already in the container log.

```bash
docker logs outbox-comparisons-pg 2>&1 | grep -E "checkpoint (starting|complete)"
```

Each "complete" line carries the time, the buffers written, and the write and sync times. `select * from pg_stat_checkpointer` gives the totals: `num_timed`, `num_requested`, `write_time`, `sync_time`, `buffers_written` [P1].

How to read it: a checkpoint that starts for the reason `wal` instead of `time` means `max_wal_size` forced it. The first change to each page after a checkpoint writes the whole page into the WAL [P5], so the WAL volume, and with it the sync load, jumps right after every checkpoint.

Pros:
- Free and passive. It works on a run that has already finished, as long as the container still exists.
- Exact timestamps to set beside the per-arm times.

Cons:
- With the 30-minute interval of this database, timed checkpoints are rare and are spread over 27 minutes (`checkpoint_completion_target` 0.9 [P3]). They are an unlikely cause of dips that are about 5.6 minutes apart. The log settles it either way.
- The container log is lost when the container is recreated.

Sources: [P1], [P3], [P5], [P9].

#### B5. Commit time in `pg_stat_statements`

What it answers: how long does a `COMMIT` take inside the server, on average?

How: the extension is already loaded (`postgresql.conf`), and `sweep.sh` prints the top statements. Look for the `COMMIT` row and its `mean_exec_time`.

How to read it: a mean commit time several times the idle sync time means commits wait in a queue for the flush.

The diagnostics image adds `pg_stat_monitor`, whose `resp_calls` column is a latency histogram per statement; `PgDiagnostics.DumpMonitorAsync` already writes it to `monitor.csv`. On that image the commit row would show the tail and not only the mean.

Pros:
- Already installed and already printed by one script.

Cons:
- An average only on the timed image; the tail is what p99 feels. The histogram needs the diagnostics image, whose overhead is unmeasured.
- Whether the driver's commit shows up as its own row depends on how the driver sends it. Not checked here.

Sources: none checked for this option; it rests on the repository's own configuration.

### Group C: kernel counters, passive

These are files the kernel keeps anyway. Reading them costs nothing and changes nothing.

#### C1. `/proc/diskstats`, or `iostat -x`

What it answers: per device, how many writes and flushes per second, and how long each waits.

How: `/proc/diskstats` has, per device, the writes completed, the time spent writing, the flush requests completed and the time spent flushing [L1]. The flush fields exist since kernel 5.5 [L2]. A script that prints the difference between two reads needs no install; one was used for section 9. `iostat -x 10` from the `sysstat` package prints the same as `w/s`, `w_await`, `wareq-sz`, `f/s`, `f_await`, `aqu-sz` and `%util` [L3]. Ubuntu 24.04 ships `sysstat` 12.6.1, and the flush columns arrived in 12.3.1 [L3].

How to read it:

- `f/s` times `f_await` is the time per second with a flush in flight. The kernel runs one flush at a time and merges waiting ones [L1], so the count is lower than the number of `fdatasync` calls, and the reported wait can be up to twice the real service time [L3]. Treat the product as an upper bound.
- A high `w_await` together with large writes (`wareq-sz` of hundreds of KiB) while `f/s` collapses is a stall caused by bulk writes.
- If an idle disk on the same drive stalls in the same interval, the cause is below the virtual disks.

Pros:
- Passive and free. It can be read during a measured run.
- Because of the shared kernel it also covers Docker Desktop's disk from the Ubuntu distro (assumption 6).
- Separates writes from flushes, which is the distinction this question needs.

Cons:
- Averages over the interval; no distribution, no tail.
- `%util` is not a saturation measure for devices that serve requests in parallel, such as SSDs [L3]. A drive at 90% can still take more.
- The times include everything below the guest's block layer: hypervisor, Windows and drive, not told apart.
- It does not say which process caused the I/O.

Assumptions: assumption 6. Which `sd` letter belongs to which virtual disk is found by `lsblk` and by watching which one moves; the letters can change after a restart of WSL.

Sources: [L1], [L2], [L3].

#### C2. Pressure stall information

What it answers: what share of the time were tasks stalled on I/O?

How: `cat /proc/pressure/io`. The `some` line is the share of time in which at least one task was stalled, the `full` line the share in which all non-idle tasks were stalled at once; `avg10`, `avg60` and `avg300` are percentages over those windows, `total` is microseconds since boot [L4]. Each cgroup has the same file as `io.pressure` [L4], so with Docker Engine in Ubuntu the pressure of one container can be read from its cgroup.

Pros:
- One number, always there, no install. The session script already stores it in the preflight on Linux.
- `total` is a counter, so the difference over an arm gives the exact stalled time for that arm.

Cons:
- The documentation does not define what counts as an I/O stall. In the kernel source it is a task in the I/O-wait state. A session that waits for another session's flush sleeps on a PostgreSQL lock and is not counted, and not every wait inside `fdatasync` is an I/O wait either. So the number is a lower bound for commit queueing.
- System-wide it mixes all processes: the brokers' writes count too.
- From the Ubuntu distro, the cgroups of Docker Desktop's containers are probably not visible. Not checked.

Sources: [L4], [L5].

#### C3. Who is writing: `pidstat -d`, `iotop`, cgroup `io.stat`

What it answers: which process or container produces the writes?

How:
- `pidstat -d 10` prints `kB_wr/s` and `iodelay` per process [L8].
- `iotop -oa` shows accumulated I/O per process. It needs delay accounting, which is compiled into this kernel and is off until `sysctl kernel.task_delayacct=1` is set; only processes started afterwards are counted [L9].
- The cgroup file `io.stat` of a container has `rbytes`, `wbytes`, `rios`, `wios` per device [L5]. `docker stats` shows the same totals as "BLOCK I/O".

Pros:
- Answers "is it PostgreSQL or the broker that floods the disk", which C1 cannot.
- `io.stat` is passive and exact.

Cons:
- Buffered writes are charged when the page is dirtied, not when the kernel later writes it out, so the timing of a writeback burst does not show.
- Needs the `sysstat` or `iotop` package, and a view of the processes: from Ubuntu, the processes of Docker Desktop's containers are in another distro and are not listed. With Docker Engine inside Ubuntu they are.
- Turning delay accounting on adds a small cost to every task switch.

Sources: [L5], [L8], [L9].

### Group D: tracing

Tracing records single events with their durations. It gives distributions and names the caller, and it costs more to set up.

#### D1. Sync system calls with bpftrace

What it answers: per process, the distribution of `fsync` and `fdatasync` durations. It shows who syncs, how often, and how long the slow ones take.

How:

```bash
sudo bpftrace -e '
tracepoint:syscalls:sys_enter_fdatasync, tracepoint:syscalls:sys_enter_fsync { @start[tid] = nsecs; }
tracepoint:syscalls:sys_exit_fdatasync, tracepoint:syscalls:sys_exit_fsync /@start[tid]/ {
  @microseconds[comm] = hist((nsecs - @start[tid]) / 1000); delete(@start[tid]); }'
```

Stop it with Ctrl+C; it prints one histogram per process name (`postgres`, the broker's process, and so on). Tracepoint probes and `hist()` are documented in [L11].

Pros:
- A full distribution, not an average: the tail that makes p99 is visible.
- Separates PostgreSQL's syncs from the broker's.
- Measures the system call, so it includes the file-system part that the block counters miss.
- Kernel tracepoints are system-wide, so run as root in Ubuntu it should also see the processes of Docker Desktop.

Cons:
- Not tried on this machine. The kernel has what it needs compiled in (BPF, type information, system-call tracepoints: read from `/proc/config.gz` on 2026-12-07), and Microsoft enabled type information "for use by eBPF tools" back in kernel 5.10.74.3 [W3]. No report was found of bpftrace on the stock 6.x kernel, for or against.
- Needs root and the `bpftrace` package.
- Process names are all it has for telling containers apart. Two PostgreSQL servers would merge.
- Each probe costs a little on every sync. At a few thousand syncs per second that is small, but it is not zero, so do not trace during an arm whose numbers will be reported.

Sources: [L11], [W3], [W4].

#### D2. Block-layer latency: `biolatency`, `biosnoop`

What it answers: the distribution of request times at the block device, split by kind of request.

How: `biolatency-bpfcc -F 10` prints one histogram per set of request flags, so flushes and writes are apart; `-D` splits by disk, `-Q` includes the time in the queue [L10]. `biosnoop-bpfcc` prints every request with process and latency [L10]. In Ubuntu the package is `bpfcc-tools` and the commands carry the `-bpfcc` suffix [L10].

Pros:
- A distribution for exactly the layer that C1 only averages.
- Splits flush from write.

Cons:
- The bcc tools compile against kernel headers. Ubuntu has no header package for Microsoft's kernel, and the bcc install notes still tell WSL users to build from the kernel source [L10]. They may not run here without that work. The same histograms can be built with bpftrace on the tracepoints `block:block_rq_issue` and `block:block_rq_complete`, which needs no headers.
- Like C1, it cannot see below the guest.
- `biosnoop` prints one line per request: thousands per second under this load.

Sources: [L10], [L11].

#### D3. Slow file operations and off-CPU time

What it answers: which file operations are slow (`ext4slower`), and where does a process sleep when it is not on the CPU (`offcputime`)?

How: `ext4slower-bpfcc 10` lists ext4 reads, writes, opens and syncs slower than 10 ms [L10]. `offcputime-bpfcc -p <pid> 30` sums the blocked time by stack [L10]; off-CPU analysis as a method is described in [L16].

Pros:
- `offcputime` answers the general question "what is this process waiting for", so it also works when the disk is not the limit.
- `ext4slower` shows stalls with the file name.

Cons:
- Both are bcc tools, with the header problem of D2.
- `offcputime` traces the scheduler; the overhead grows with the rate of task switches and can become significant [L16].
- Note that `syncsnoop` from the same collection traces only the `sync()` call, not `fsync` or `fdatasync` [L10]; it is the wrong tool here.

Sources: [L10], [L16].

#### D4. `blktrace` and `btt`

What it answers: for every request, the time in each phase of the block layer (queued, dispatched to the driver, completed).

How: `blktrace -d /dev/sdX -w 30`, then `blkparse` and `btt` [L12]. It needs block tracing in the kernel and a mounted debugfs. Block tracing is compiled into this kernel (read from `/proc/config.gz`), and debugfs is mounted; Microsoft's configuration file for the 6.6 branch is [W4].

Pros:
- The most detailed view of the guest's block layer: it separates waiting in the queue from waiting for the device.

Cons:
- Large trace files, which are themselves written to disk during the test. Put them on another device or in memory.
- Heavy reading. For this question, C1 and D1 answer most of it with less work.
- Stops at the guest's edge like everything else in the guest.

Verdict: keep for the case where the queue-against-device split is the open question.

Sources: [L12], [W4].

#### D5. `strace`

What it answers: the same as D1, with no kernel features needed.

How: `strace -f -T -e trace=fsync,fdatasync -p <pid>`.

Pros:
- Works everywhere, nothing to check first.

Cons:
- It stops the traced process at every system call. One test measured a slowdown of about 442 times in a worst case [L15]. On a database under load this changes the result it is trying to measure.

Verdict: only for an idle check, never during an arm.

Sources: [L15].

#### D6. `perf`

What it answers: CPU profiles and scheduler events, to see whether the time goes to computing instead of waiting.

Pros:
- The standard CPU profiler on Linux.

Cons:
- No package exists for Microsoft's kernel; it has to be built from the WSL kernel source at the matching tag [L17]. Hardware counters may be missing in the virtual machine [L17]. The sources for this are community write-ups, not Microsoft.
- It answers a different question. For the .NET processes, the runtime's own tools are simpler.

Verdict: not for the disk question.

Sources: [L17].

### Group E: measuring the device's budget

These do not look at the benchmark. They say what the storage can do, so that the benchmark's numbers can be judged against it.

#### E1. `pg_test_fsync`

What it answers: syncs per second for one writer, per sync method.

How: the session script already runs `pg_test_fsync -s 3` in the PostgreSQL container and stores the result in `preflight.txt`. The default is 5 seconds per test; the test file should be on the file system that holds the WAL [P6].

Pros:
- Already part of every session.
- Uses PostgreSQL's own write pattern (8 kB, the same sync calls).

Cons:
- A few seconds on an idle disk: no stalls, no heat, no competing writes. The sample of section 9 shows the flush time under load at up to ten times the idle value.
- One writer. It says nothing about group commit.
- The documentation itself warns that differences here need not matter for real throughput [P6].

Sources: [P6].

#### E2. `fio` with a sync after every write

What it answers: the distribution of sync times over minutes, not seconds.

How:

```bash
mkdir -p ~/fio-test
fio --name=walsync --directory=$HOME/fio-test --rw=write --bs=8k --size=1g --ioengine=sync \
    --fdatasync=1 --runtime=600 --time_based --write_lat_log=walsync
```

`fdatasync=1` syncs after every write, `time_based` keeps going for the whole `runtime`, `write_lat_log` stores the latency of every operation [L13]. The output has a block with the sync percentiles (reported for fio 3.5 and later; check `fio --version`). The etcd project uses the same kind of test and asks for a 99th percentile under 10 ms for its own log [L14].

This command tests the disk of the Ubuntu distro. To test Docker Desktop's disk, run `fio` in a container there.

Pros:
- Percentiles and a time series: stalls and a slow drift show.
- Ten minutes is long enough to see a drive that slows down when warm.
- Independent of PostgreSQL, so a bad result points at the storage alone.

Cons:
- Writes several gigabytes to a consumer drive. Harmless once, not something to loop.
- One writer again.
- It must not run at the same time as a benchmark.

Sources: [L13], [L14].

#### E3. `fio` with a bulk writer beside it

What it answers: do large buffered writes by another process stall the syncs? This copies the situation in which the broker writes megabytes through the page cache while PostgreSQL syncs its log on the same file system.

How: the job of E2 plus a second job in the same command, for example `--name=bulk --rw=write --bs=1m --size=8g --rate=50m`.

Pros:
- Reproduces the stall of section 9 without the benchmark, if the cause is what is suspected. Then every later fix can be tested in ten minutes.

Cons:
- The rate and sizes are guesses and need tuning until the picture matches.
- More wear than E2.
- A reproduction on a synthetic load can still differ from the real cause.

Sources: [L13].

#### E4. DiskSpd on the Windows host

What it answers: what the drive does without the virtual machine in the path.

How: `diskspd -c4G -b8K -w100 -Sh -t1 -o1 -d60 -L <file on the same drive>`. `-Sh` turns off the Windows cache and requests write-through, `-L` collects latency [W10].

Pros:
- Compares the bare path with the virtual one: if the host does 8 KiB write-through writes several times faster than the guest's `fdatasync`, the virtual disk layer is a large part of the cost.

Cons:
- DiskSpd has no mode that flushes after every write [W10]. Write-through is close to it and is not the same operation, so the comparison is rough.
- A download from GitHub that needs the owner's go-ahead.

Sources: [W10].

### Group F: the Windows host

The guest sees one number for everything below it. These options look at that part.

#### F1. PhysicalDisk performance counters

How:

```powershell
Get-Counter '\PhysicalDisk(*)\Avg. Disk sec/Write','\PhysicalDisk(*)\Disk Writes/sec','\PhysicalDisk(*)\Current Disk Queue Length' -SampleInterval 5 -MaxSamples 24
```

How to read it: `Avg. Disk sec/Write` is the mean time per write at the physical disk. Microsoft's general thresholds are under 15 ms healthy, over 25 ms warning, over 50 ms critical, and periods of a minute or more deserve a look [W7]. Those thresholds are for disks in general and are loose for an NVMe drive, where well under one millisecond is normal.

Pros:
- Passive, built in, safe during a run.
- If the host counter stays low while the guest's `w_await` is high, the delay arises between the two: in the virtual disk layer.

Cons:
- Flushes are not a counter of their own.
- Averages only.

Sources: [W7].

#### F2. Drive health

How:

```powershell
Get-PhysicalDisk | Get-StorageReliabilityCounter | Select-Object DeviceId, Temperature, TemperatureMax, Wear, WriteLatencyMax, FlushLatencyMax, PowerOnHours
```

The properties are documented in [W8]; latencies are in milliseconds. The documentation does not say whether an elevated session is needed; if the fields come back empty, try one.

How to read it: a temperature near the drive's limit during a run points at thermal throttling, which can cut a drive to a fraction of its speed [H4]. Consumer drives also write first into a fast cache area and slow down sharply when it is full [H3]. A drive that is nearly full or worn has less of that cache.

Pros:
- One command, passive.
- `FlushLatencyMax` is the only host-side number for flushes found in this research.

Cons:
- Maximum values since some start point, not a time series.
- `nvme-cli` in Linux would show the thermal throttle counters [H5], and it cannot be used here: the guest sees only virtual SCSI disks [W12]. On Windows the vendor's own tool is the alternative.

Sources: [W8], [H3], [H4], [H5], [W12].

#### F3. Windows Performance Recorder

How: in an elevated prompt, `wpr -start DiskIO -start FileIO -filemode`, run one arm, `wpr -stop <file>.etl`, open the file in Windows Performance Analyzer. Both profile names exist on this machine (`wpr -profiles`, 2026-12-07). The Disk Usage graph has the I/O type (read, write, flush), the time at the device and the time including the queue for every request [W9].

Pros:
- The only option here that shows single flush requests on the host with their duration.
- Separates queueing in Windows from time in the drive.

Cons:
- Needs administrator rights [W9].
- Trace files grow fast and are written to the same drive that is under test. Record one arm, not a session.
- The analysis tool has a learning curve.
- The requests are attributed to the virtual machine's worker process, not to PostgreSQL.

Sources: [W9].

#### F4. Settings that change the answer

A checklist. Each item can make the disk look faster or slower than it is.

| Item | Why it matters | How to check |
|---|---|---|
| "Turn off Windows write-cache buffer flushing on the device" | If ticked, Windows stops telling the drive to flush. Syncs become cheap and are no longer durable [W11]. Numbers would not be comparable with a normal host. | Device Manager, the drive, Policies |
| WSL version | A fix merged on 2026-10-27 describes guest write-and-sync times jumping from about 1.1 ms to about 93 ms after Windows-side reads of the VHDX file [W6]. Whether version 2.7.8.0 contains it was not checked. | `wsl --version`, the WSL release notes |
| Programs that read the VHDX files | Related to the item above: backup, indexing or antivirus scanning of the VHDX during a run. | Exclude the VHDX folders from scanning; needs the owner's decision |
| Drive encryption | Adds CPU work to every write on the host. | `manage-bde -status` in an elevated prompt |
| Where the VHDX files are | Two virtual disks on one drive compete. A VHDX on a second drive would not. | Search `%LOCALAPPDATA%` for `*.vhdx` |
| Free space and wear | See F2. | F2 |
| `.wslconfig` | `autoMemoryReclaim` and `swap` change how the guest's page cache behaves [W2]. Already set for benchmarks (assumption 9). | The file itself |

Whether a flush in the guest reaches the drive as a flush is not documented for WSL. Microsoft documents for Hyper-V in general that virtual disks always report a write cache, that the host writes without its file cache, and that forced-unit-access writes from the guest are passed down [W5]; it does not state the same for flush requests. Inside the guest, both virtual disks report their cache as `write back`, which is the state in which the kernel sends flush requests [L7]. The measured 637 microseconds per sync says that something real happens, because a flush that is ignored returns in a few microseconds. Durability of the workstation is not a goal of the benchmark; the cost of the sync is what counts.

Sources: [W2], [W5], [W6], [W11].

### Group G: other hosts

#### G1. Linux on the bare machine

Boot Linux on the workstation, from a second drive or an external one.

Pros:
- No virtual disk and no hypervisor in the path. `nvme smart-log` works [H5]. Every tool of groups C and D runs as on any Linux host, with distribution packages that match the kernel.
- The cleanest numbers this hardware can give.

Cons:
- Needs a drive and an evening of setup. The owner decided against it on 2026-12-06.
- The drive is still a consumer drive. It answers "how much does WSL 2 cost", not "how fast is a server disk".

#### G2. A server with a protected drive

See A5. It is the only option that gives publishable numbers for the hardware class that production uses.

#### G3. Stay on WSL 2 and use A1

Pros:
- Answers the yes-or-no question tonight, free.
- Keeps the decision of 2026-12-06.

Cons:
- Says nothing about how fast a real server would be. If A1 says "disk", the 3,000 per second target on durable storage stays unproven until a run on better storage.

## 6. Comparison

| Option | Answers | Setup | Load on the run | Sees Docker Desktop's containers | State here |
|---|---|---|---|---|---|
| A1 memory-backed data | Is the disk the limit | One override file | Diagnostic arm only | Yes | Not tried |
| A2 asynchronous commit | Is the commit wait the limit | Flag today; code for all roles | Diagnostic arm only | Yes | Flag exists |
| A4 `commit_delay` | Do larger groups help | Server setting | None | Yes | Not tried |
| A5 other disk | Does rate follow sync speed | Another machine | None | n/a | Declined on 2026-12-06 |
| B1 `pg_stat_wal` | Syncs, time per sync, group size, share | One setting | Clock reads | Yes | Snapshot code exists (`PgDiagnostics`, E12), no timing, not linked into the end-to-end harness |
| B2 wait events | Where sessions wait | None | One connection, one core on Windows | Yes | 5 ms sampler exists (`PgDiagnostics`, E12), WAL waits not counted apart |
| B4 checkpoint log | Dips against checkpoints | None | None | Yes | Not read yet |
| C1 disk counters | Flush and write rate and wait | None | None | Yes | Used, section 9 |
| C2 I/O pressure | Share of time stalled | None | None | System-wide only | Used, section 9 |
| C3 per process | Who writes | Package | Small | Only with Docker Engine in Ubuntu | Not installed |
| D1 bpftrace syncs | Sync time distribution per process | Package, root | Small | Probably | Not tried |
| D2, D3 bcc tools | Block and file latency, sleep stacks | Package, maybe kernel headers | Small to noticeable | Probably | Not tried, may not run |
| E1 `pg_test_fsync` | Idle sync budget | None | Before the run | Yes | In every preflight |
| E2, E3 `fio` | Sync distribution, stalls | Package | Separate run | With a container | Not installed |
| F1, F2 host counters | Host write time, drive health | None | None | n/a | Not read yet |
| F3 recorder | Single flushes on the host | Admin prompt | Trace writes | n/a | Profiles present |

## 7. Reading the evidence together

| What is seen | Conclusion |
|---|---|
| Sync share near 1 (B1), sessions on `WalSync` and `WALWrite` (B2), rate rises on memory-backed data (A1) | Sync budget of the disk is the limit. |
| Time per sync under load several times the idle value (B1 against E1) | The device or the path slows down under this load; look at competing writes (C3, E3) and heat (F2). |
| Regular rate, then single intervals with very long write waits and few flushes (C1) | Stalls. If an idle disk on the same drive stalls too, the cause is below the guest (F1, F3, F4). |
| Sync share low, sessions mostly `ClientRead` or few active (B2) | The database is waiting for the application: round trips, connection count, harness CPU. |
| Sync share low, sessions on CPU | Query cost. Not the disk. |
| Sync share low, sessions on locks | Contention in the database. |
| Rate unchanged on memory-backed data (A1) | The disk is cleared for this arm, whatever the counters looked like. |
| Guest shows long waits, host counter (F1) stays low | The virtual disk layer adds the time. Check the WSL version item of F4. |

## 8. What to record for every arm

A proposal for the session script; none of it is implemented. Most of the code exists: `PgDiagnostics` in `benchmarks/Experiments/Shared` has the before-and-after snapshot, the WAL record counts and the 5 ms activity sampler (see B1 and B2). The end-to-end harness would link that file as the experiments do, and the snapshot would gain the two WAL time columns and the sampler the two WAL wait counters.

The repository's own rule (`benchmarks/postgres-init.sql`) keeps anything with unmeasured overhead out of the timed databases. `track_wal_io_timing` is a server setting, not an extension, and falls under the same rule: measure its cost once (`pg_test_timing`, or one arm with and without), or keep it to diagnostic arms.

1. Start PostgreSQL with `-c track_wal_io_timing=on`.
2. Before and after each arm, store one line with: `wal_sync`, `wal_sync_time`, `wal_write`, `wal_write_time`, `wal_buffers_full`, `wal_bytes` from `pg_stat_wal`; the sum of `xact_commit`; `num_timed` and `num_requested` from `pg_stat_checkpointer`.
3. On Linux, also store the `/proc/diskstats` line of the data disk and the `total` values of `/proc/pressure/io` at both points.
4. Add the derived numbers of B1 to `session-arms.csv`: syncs per second, milliseconds per sync, sync share, commits per sync.
5. Add one diagnostic arm on memory-backed data, kept out of the result tables.

With that, every later session answers the disk question for every arm without extra runs.

## 9. Worked example: the sample of 2026-12-07

Correction of 2026-12-07, after the run ended: this sample was taken while a second .NET workload from the Ubuntu distro used the same PostgreSQL server, forced checkpoints wrote up to 1 GB at once, and crash dumps of 300 to 400 MB were written to the same drive (`quiet-session-windows-2026-12-06.md`, section 3). The disk the sample calls idle was not idle. The arithmetic below stays valid as an example of how to read the counters; its conclusion about how loaded the disk is in a clean run does not hold, and the stall has those events as likely causes.

During the Producer phase of the Windows session, nine intervals of 10 seconds were read from the Ubuntu distro with a script that prints differences of `/proc/diskstats` (option C1) and the 10-second I/O pressure (C2). Nothing was installed and nothing was sent to the benchmark's services. `sdd` is Docker Desktop's data disk; `sdc` is Ubuntu's own disk and was idle.

| Measure on `sdd` | Range |
|---|---|
| Flushes per second | 72 to 830 |
| Wait per flush | 0.55 to 7.0 ms (idle preflight: 0.64 ms) |
| Flushes per second times wait | 37% to 69% of the wall time (an upper bound, see C1) |
| Writes per second | 216 to 1,873 |
| Wait per write | 0.9 to 572 ms |
| Device had work in flight | 56% to 96% of the time |
| I/O pressure, `some`, 10-second average | 7.5% to 39% |

What it says, and what it does not:

- The disk is heavily used, and the flush time under load is up to ten times the idle value. This fits the sync-budget claim.
- One interval was a stall: writes of 577 KiB on average, 572 ms per write, 72 flushes per second. The idle disk `sdc` saw 232 ms per write and 137 ms per flush in the same interval. Two virtual disks stalling together points below the guest. This fits the stall claim, with a cause on the host or in the drive.
- The flush count (72 to 830 per second) is below the commit count estimated in section 3 (more than 1,300 per second at the target rate). That is expected: commits share flushes, and the kernel merges flush requests. The commit count of these arms was not measured.
- It is not a proof. The counters show a busy disk during a run that missed its rate; they do not show that the rate would have held on a free disk. A1 is still owed.
- The run and the sample were on the Windows host setup. The WSL 2 setup with Docker Engine in Ubuntu uses another virtual disk and must be sampled again.

## 10. Recommendation

1. After the Windows session ends: read the checkpoint lines (B4) and the drive health (F2). Both are free.
2. Before the WSL 2 session: add the per-arm capture of section 8, steps 1 to 4. It is the cheapest way to never have to ask this question again.
3. In the WSL 2 session: one arm on memory-backed data (A1) at 3,000 per second, next to its ordinary twin.
4. If A1 says "disk": run E2 once for the distribution, check F4, and then decide between accepting the host limit with the evidence written down, and one run on a protected drive (A5).
5. Leave D2 to D4, D6 and F3 alone until a question appears that the options above cannot answer.

## 11. Not verified

- bpftrace and the bcc tools were not run on this kernel. The kernel configuration allows them; the bcc tools may need kernel headers that Ubuntu does not package for this kernel.
- The compose override of A1 was not started. The sizes in it are guesses.
- Whether the session script leaves a database started with the override in place was read from the script, not tried.
- `wal_sync_method`, the drive model, the location of the VHDX files and the write-cache policy of the drive were not read.
- Whether WSL 2.7.8.0 contains the fix of [W6].
- Whether a guest flush is passed to the drive as a flush under WSL 2. No Microsoft statement was found.
- What exactly pressure stall information counts as an I/O stall is taken from the kernel source, not from the documentation.
- The `kernel.task_delayacct` switch is documented [L9]; the kernel version that turned accounting off by default is not stated there.
- Whether `Get-StorageReliabilityCounter` needs an elevated session.
- The commit row in `pg_stat_statements` (B5).
- The thresholds in B1 and section 7 are rules of thumb of this guide.
- The prices in A5 are from the decision round of 2026-12-06.

## 12. Sources

PostgreSQL

- [P1] Monitoring statistics, version 17: `pg_stat_wal`, `pg_stat_io`, `pg_stat_checkpointer`, wait event tables. https://www.postgresql.org/docs/17/monitoring-stats.html
- [P2] Run-time statistics settings: `track_wal_io_timing`, `track_io_timing`. https://www.postgresql.org/docs/17/runtime-config-statistics.html
- [P3] WAL settings: `fsync`, `synchronous_commit`, `wal_sync_method`, `commit_delay`, `commit_siblings`, checkpoint settings. https://www.postgresql.org/docs/17/runtime-config-wal.html
- [P4] Asynchronous commit. https://www.postgresql.org/docs/17/wal-async-commit.html
- [P5] WAL configuration: checkpoints, full-page writes, choosing `commit_delay`. https://www.postgresql.org/docs/17/wal-configuration.html
- [P6] `pg_test_fsync`. https://www.postgresql.org/docs/17/pgtestfsync.html
- [P7] Release notes, version 18: WAL I/O moved from `pg_stat_wal` to `pg_stat_io`. https://www.postgresql.org/docs/release/18.0/
- [P8] Release notes, version 17: `pg_stat_checkpointer`, columns removed from `pg_stat_bgwriter`. https://www.postgresql.org/docs/release/17.0/
- [P9] Logging settings: `log_checkpoints`; on by default since version 15 (https://www.postgresql.org/docs/release/15.0/). https://www.postgresql.org/docs/17/runtime-config-logging.html
- [P10] `pg_wait_sampling` extension. https://github.com/postgrespro/pg_wait_sampling
- [P11] Franck Pachot, "Beyond Disk and WAL: What Limits PostgreSQL Scaling?", DEV Community, November 2026 (year inferred from the test timestamps). https://dev.to/franckpachot/beyond-disk-and-wal-what-limits-postgresql-scaling-2ij0
- [P12] Official `postgres` image: data directory, passing server settings. https://hub.docker.com/_/postgres

Docker

- [D1] tmpfs mounts. https://docs.docker.com/engine/storage/tmpfs/
- [D2] Compose file reference, `tmpfs` and long volume syntax. https://docs.docker.com/reference/compose-file/container-spec/
- [D3] Docker Desktop WSL 2 backend. https://docs.docker.com/desktop/features/wsl/

Brokers

- [B1] RabbitMQ, publisher confirms and persistence. https://www.rabbitmq.com/docs/confirms
- [B2] RabbitMQ, quorum queues. https://www.rabbitmq.com/docs/quorum-queues
- [B3] Kafka 4.4, topic settings `flush.messages` and `flush.ms`, and design notes on the page cache. https://kafka.apache.org/44/configuration/topic-configs/ and https://kafka.apache.org/44/design/design/

Linux

- [L1] I/O statistics fields. https://docs.kernel.org/admin-guide/iostats.html
- [L2] `/proc/diskstats` ABI, with the kernel versions of the discard and flush fields. https://kernel.org/doc/Documentation/ABI/testing/procfs-diskstats
- [L3] `iostat` manual page; `sysstat` change log (https://raw.githubusercontent.com/sysstat/sysstat/master/CHANGES); Ubuntu package (https://packages.ubuntu.com/noble/sysstat). https://man7.org/linux/man-pages/man1/iostat.1.html
- [L4] Pressure stall information. https://docs.kernel.org/accounting/psi.html
- [L5] Control group v2: `io.stat`, `io.pressure`, `io.latency`. https://docs.kernel.org/admin-guide/cgroup-v2.html
- [L6] Write cache control in the block layer. https://docs.kernel.org/block/writeback_cache_control.html
- [L7] Block device sysfs attributes (`write_cache`, `fua`). https://raw.githubusercontent.com/torvalds/linux/master/Documentation/ABI/stable/sysfs-block
- [L8] `pidstat` manual page. https://man7.org/linux/man-pages/man1/pidstat.1.html
- [L9] Delay accounting. https://docs.kernel.org/accounting/delay-accounting.html
- [L10] bcc: tool list, `biolatency` examples, install notes with the WSL section. https://github.com/iovisor/bcc/blob/master/README.md , https://github.com/iovisor/bcc/blob/master/tools/biolatency_example.txt , https://github.com/iovisor/bcc/blob/master/INSTALL.md
- [L11] bpftrace language and standard library. https://bpftrace.org/docs/release_027/language and https://bpftrace.org/docs/release_027/stdlib
- [L12] `blktrace` manual page. https://man7.org/linux/man-pages/man8/blktrace.8.html
- [L13] fio documentation. https://fio.readthedocs.io/en/latest/fio_doc.html
- [L14] etcd FAQ (99th percentile of WAL sync under 10 ms) and a Red Hat note with the fio command. https://etcd.io/docs/v3.5/faq/ and https://access.redhat.com/solutions/5726511
- [L15] Brendan Gregg, "strace Wow Much Syscall", 2014. https://www.brendangregg.com/blog/2014-05-11/strace-wow-much-syscall.html
- [L16] Brendan Gregg, the USE method and off-CPU analysis. https://www.brendangregg.com/usemethod.html and https://www.brendangregg.com/offcpuanalysis.html
- [L17] Building `perf` for the WSL 2 kernel (community write-up). https://zedware.github.io/WSL2PERF

WSL and Windows

- [W1] What is WSL: one managed virtual machine, shared kernel. https://learn.microsoft.com/windows/wsl/about
- [W2] `.wslconfig` settings. https://learn.microsoft.com/windows/wsl/wsl-config
- [W3] WSL kernel release notes (the page stops at 5.15.57.1). https://learn.microsoft.com/en-us/windows/wsl/kernel-release-notes
- [W4] WSL kernel configuration, 6.6 branch. https://raw.githubusercontent.com/microsoft/WSL2-Linux-Kernel/linux-msft-wsl-6.6.y/arch/x86/configs/config-wsl
- [W5] Hyper-V storage: caching layers and data consistency. https://learn.microsoft.com/en-us/previous-versions/troubleshoot/windows-server/hyper-v-storage-caching-layers-data-consistency-requirements
- [W6] WSL pull request 42057 on buffered access to the VHDX file. https://github.com/microsoft/WSL/pull/42057
- [W7] Troubleshooting performance problems in Windows: disk counters and thresholds. https://learn.microsoft.com/troubleshoot/windows-server/performance/troubleshoot-performance-problems-in-windows
- [W8] `Get-StorageReliabilityCounter` and its class. https://learn.microsoft.com/powershell/module/storage/get-storagereliabilitycounter and https://learn.microsoft.com/windows-hardware/drivers/storage/msft-storagereliabilitycounter
- [W9] Windows Performance Recorder profiles and the Disk Usage graph. https://learn.microsoft.com/windows-hardware/test/wpt/built-in-recording-profiles and https://learn.microsoft.com/windows-hardware/test/wpt/optimizing-performance-and-responsiveness-exercise-2
- [W10] DiskSpd command line. https://github.com/microsoft/diskspd/wiki/Command-line-and-parameters
- [W11] Disk write-caching options. https://devblogs.microsoft.com/oldnewthing/20130416-00/?p=4643 and https://learn.microsoft.com/en-us/previous-versions/troubleshoot/windows-server/turn-disk-write-caching-on-off
- [W12] WSL disk space: virtual disks appear as SCSI devices. https://learn.microsoft.com/windows/wsl/disk-space

Drives

- [H1] Yves Trudeau, "Fsync Performance on Storage Devices", Percona, 2018. https://www.percona.com/blog/fsync-performance-storage-devices/
- [H2] Mark Callaghan, "SSDs, power loss protection and fsync", January 2026. https://smalldatum.blogspot.com/2026/01/ssds-power-loss-protection-and-fsync.html
- [H3] Write-cache exhaustion in drive reviews. https://techpowerup.com/review/sabrent-rocket-1-tb-m-2-nvme-ssd/6.html and https://techpowerup.com/review/crucial-p1-nvme-m-2-ssd-1-tb/6.html
- [H4] Thermal throttling. https://techpowerup.com/review/adata-sx6000-pro-1-tb/7.html and https://www.kingston.com/en/blog/pc-performance/ssd-cooling-m2-nvme-heatsink
- [H5] NVMe health log fields. https://manpages.ubuntu.com/manpages/noble/man2/nvme_smart_log.2.html
