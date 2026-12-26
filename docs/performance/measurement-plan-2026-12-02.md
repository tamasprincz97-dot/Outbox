# Measurement plan (2026-12-02)

**Update (2026-12-03).** Use the [512 B to 16 KiB benchmark plan](benchmark-plan-message-sizes-2026-12-03.md) for the next product-decision runs. It supersedes the older payload grids for those runs, including A12's large-message stress case. Keep the original cells below for reproducing historical comparisons.

Every measurement that is still owed on 2026-12-02, planned so that each can be run by copying commands, on the right
kind of host, and so that each ends in a decision. Sources:
[results of 2026-11-27](unmeasured-items-results-2026-11-27.md) (sections 3, 5 and 6), [session handoff 2026-12-02](session-handoff-2026-12-02.md),
[decision gates 2026-11-12](decision-gates-2026-11-12.md), [not measured 2026-11-12](not-measured-2026-11-12.md),
[options](options.md), the top of the [release notes](release-notes.md), and the harnesses under `benchmarks/`.

**Update (2026-12-02, evening).** The harness work of section 6 for A1, B9, B10, B11 and B14 is built (see each item
and section 6), and new items A9 to A12, B15 to B20 and C8 to C10 are added from the two reviews of 2026-12-02
([results review](results-review-2026-12-02.md), [open changes](open-changes-2026-12-02.md)) and the work packages that
answered them; [changes-status-2026-12-02.md](changes-status-2026-12-02.md) maps every review row to its item. `v0.1.0`
is tagged at `7eca285`, so where this plan says "before 0.1.0" or "about to ship in 0.1.0", read "in the Unreleased
section of the release notes". Every item that measures time is for the owner's quiet Linux host (review O1, not yet
named); nothing below has run on it.

Nothing here has run. Every command line was checked against the argument parsing of its harness on `9da333c` (the
branch with E2). Where no argument or row can answer a question today, the plan says
"needs: ..." and names the harness change; it does not invent the argument.

## The hosts and the rule

| Host class | What it is | What it decides |
|---|---|---|
| Workstation | The owner's Windows 11 desktop: Ryzen 9 9900X, Docker Desktop on WSL2, Git Bash | Allocation, and counts that the host's speed does not move (duplicates, retries charged, outages, transactions held open, dead tuples). Times are leads |
| Quiet Linux VPS | Rented, dedicated vCPUs, Ubuntu 24.04, at least 8 vCPUs, 16 GB, NVMe. `host.sh check` shows steal below 1% | Time and throughput gates (`gates.py --host-class dedicated`: 3%), and anything the workstation decides |
| CI | GitHub Actions `ubuntu-24.04` standard runners, 2 shared vCPUs (Latchkey cannot run jobs since `8c232e9`; corrected 2026-12-02) | Allocation only, never time. Not used by this plan |

The repository's rule ([benchmark-rules.md](benchmark-rules.md); until `c685dd8`, an earlier rules file, restated in the results of 2026-11-27): on a shared or desktop
host, allocation numbers are results and time or throughput numbers are leads, and a time difference below 5% is not
trusted. Only a quiet Linux host decides a time gate. A VPS whose steal rises above 1% during a run is `shared` for that
run (5%); the run is repeated before a change is dropped.

Conventions used below:

- `R` is the results folder of the session, `B` the build flags, `CMP` and `TUN` the comparison and tuning harnesses:

  ```bash
  R=~/results/plan-2026-12-02; mkdir -p $R
  B=(-c Release -p:RunAnalyzers=false -v minimal)
  dotnet build benchmarks/Outbox.Comparisons "${B[@]}" --artifacts-path artifacts/plan/cmp
  dotnet build benchmarks/Outbox.Tuning "${B[@]}" --artifacts-path artifacts/plan/tuning
  CMP=artifacts/plan/cmp/bin/Outbox.Comparisons/release/Outbox.Comparisons.dll
  TUN=artifacts/plan/tuning/bin/Outbox.Tuning/release/Outbox.Tuning.dll
  PSQL="docker exec -i outbox-comparisons-pg psql -U postgres -d outbox_compare -v ON_ERROR_STOP=1"
  ```

- Services come from `benchmarks/compose.yml` (PostgreSQL 17.11 with `benchmarks/postgresql.conf`, RabbitMQ 4.4, Kafka
  4.4.0, NATS 2.15.3), fresh per block: `docker compose -f benchmarks/compose.yml down -v`, then
  `docker compose -f benchmarks/compose.yml up -d --wait <services>`.
- Base builds come from detached worktrees under `$HOME`, never inside the checkout (BenchmarkDotNet then finds two
  projects of one name): `git worktree add --detach ~/outbox-base-88d7bf1 88d7bf1`. `88d7bf1` is `main` before E2. (Corrected 2026-12-02: this said
  no file under `benchmarks/` differs between it and the head. 36 files differ between it and `1f58651`, 1,051 lines
  added and 62 removed, `git diff --shortstat 88d7bf1 1f58651 -- benchmarks`, and the harness changes of 2026-12-02 add
  more.) A block that builds the base from its own tree runs that older harness. Prefer the head's harness built
  against the base library: `Outbox.Gates` takes `-p:OutboxLibraryRoot=<base worktree>/` (as `remaining-runs.sh`'s
  `capacity` block does); for the other harnesses, each block names which tree's harness measures the base.
- A shallow clone lacks the commits of 2026-11-12 and older (`f7613c2~1` = `d7bc78e`, `df3522e`): run
  `git fetch --unshallow origin` once, then check with `git cat-file -t d7bc78e`. The cloud container of this session
  has `d7bc78e` but not `df3522e`.
- `bash benchmarks/remaining-runs.sh <block>` runs a block of that script. Six blocks were added for this plan:
  `e2stall`, `e3batch`, `e5pin` and `u12` (workstation, pinned shell) and `o1` and `capacity` (Linux only). The
  workstation blocks check the shell as the existing ones do (the Windows guide, step 3, on the workstation).
- Durations are estimates from the harness's own arithmetic or from earlier runs of the same harness; "not timed" marks
  those with no earlier run.

## 1. Summary

The order puts first what the E2 change, now in review and about to ship in 0.1.0, may have broken (B9 to B11): a fix
there is cheapest before the release. Then the gates that already wait on a run with an existing harness (A1 with A8,
A3, A5), then the quiet-host floor and the time gates that need only a network delay (C1, A4), and last the items that
need harness work first or decide little (A2's full grid, B12 to B14, C7).

| # | Id | Question | Harness | Host | Duration | Decides |
|---:|---|---|---|---|---|---|
| 1 | B9 | Does a stall longer than `PublishBatchTimeout` with `ConcurrentBatches` above 1 cost more retries, outages or open transactions than on `main`? | E2 (`e2stall` block); stall arm `--stall batch` (built 2026-12-02) | Workstation (counts); VPS for times | 1 h | Whether the drain may report the publisher unavailable while other lanes publish |
| 2 | B10 | Does the wake relay make producer signals costlier during a drain? | Stall arm capacity (`capacity` block); micro class `N27` (built 2026-12-02) | VPS | 15 min + 1 h | Whether the relay re-arms only after the drain has taken the wake |
| 3 | B11 | Does a lane held open for 60 s bloat the table or slow claims while other lanes complete rows? | E5 `--pin-seconds` (`e5pin` block) | Workstation (dead tuples, size); VPS for claim times | 4 h (both completion modes and both claims) | Whether lanes need a cap during a suspected outage, or only an alert |
| 4 | A1 | Delete on complete (`DeleteInline`) as the default | `gates.py` O1 (`o1` block); storage lane; E4 library arms (built 2026-12-02) | VPS | 40 min + 25 min (+80 min E4) | The completion default |
| 5 | A8 | Read Buffer Size 64 KiB on the dispatch source | `gates.py` R3, same run as A1 | VPS | in A1 | The dispatch source's read buffer default |
| 6 | A3 | Duplicates after a stall on the batch path | E3 `--batch-publish` (`e3batch` block) | Workstation | 45 min | Whether `BatchPublish` stays, and what options.md says it costs |
| 7 | A5 | `ZeroCopyBody`: keep or delete | E16, publishers lane at 256 KiB and 1 MiB | VPS | 30 min | Keep the option and `IOutboxContentLease`, or delete both |
| 8 | C1 | The lanes' A/A floor on Linux | `run-ci.sh` twice, `compare_results.py` | VPS | 2 h | Which lanes can carry a throughput comparison on the VPS |
| 9 | A4 | `ClaimWithSave` at a 1 to 2 ms round trip | `Outbox.Tuning --stage chain` with netem | VPS | 1 h | From which round trip the option is recommended, or its removal |
| 10 | A2 | What limits RabbitMQ 0.9.1 at about 21.5k msg/s | Publishers lane (channel count 4 today); grid needs harness rows | VPS | 45 min today, 1 h grid | Which of five limiters to fix, and the `ChannelCount` default |
| 11 | C2 | Does a Dekaf batch flush wait for other lanes' sends? | E17 `--paths batch,window --lanes 1,4 [--slow-neighbour]` | VPS | 1 h 30 min | Dekaf's batch path: flush or awaited window |
| 12 | B13 | Where the complete path loses to Wolverine in mark-processed mode | Storage lane, `pg_stat_statements`, delay proxy, `dotnet-trace` | VPS | 30 min | Which change to the save statement to try next |
| 13 | C6 | N24 `LargeBetween`: the alternate array after a message over 16 KiB | `micro` block | Workstation | 1 h | U4's fix measured |
| 14 | C4 | The reused phase deadline against `f7613c2~1` | `u12` and `bdn` blocks; dispatcher session cannot build | Workstation | 1 h | U12 measured |
| 15 | C5 | AMQP 1.0 message build before the shared header | `Amqp10MessageBenchmark` on `df3522e` | Workstation | 20 min | U6's before value |
| 16 | A6 | Fillfactor 70 on the churn table, three repetitions | E12, 5-minute checkpoints, 660 s windows | VPS (overnight) | in A7's run | Whether options.md keeps "70 for rows near 1 KiB" |
| 17 | A7 | Split layout for 1 to 4 KiB | E12, 5-minute checkpoints, per-record WAL | VPS (overnight) | 5 h 10 min (+1 h 30 min `-P`) | A size band in storage-layouts.md, and partitioning |
| 18 | B12 | AMQP 1.0 and NATS publisher allocation (investigated 2026-12-02; the lane check is left) | Publishers lane | Workstation | 30 min each | Whether each fix holds without a regression |
| 19 | B14 | N09 with two serializers alternating on one thread | Micro; the arms exist (2026-12-02) | Workstation | 30 min | Whether N09 stays |
| 20 | C7 | `ChargeUnavailableAfter`, the Wolverine closure per send, nested saves (R-4) | None today | Workstation | not timed | Records only; no default depends on them |
| 21 | B15 | D1: `SemaphoreSlim` (shipped) against an own lock for the RabbitMQ send lock | N26 (`Sync`, `Yield`, `Try`) and the publishers lane | Quiet Linux host | 1 h 30 min + 20 min | D1 option A or C |
| 22 | B16 | D4: async `Promise` inside the RabbitMQ publisher, end to end | Publishers lane `-layers-p16` against `-promise-p16` | Quiet Linux host | 40 min + the `aa` floor | D4 |
| 23 | A9 | Kafka `linger.ms=0` default (in Unreleased) against librdkafka's 5 ms | Publishers and broker lanes | Quiet Linux host | 1 h | Keep the new default or revert it |
| 24 | A10 | E5 three-arm autovacuum run for the shipped reloptions | E5 `--arms shipped,threshold,pgdefault` | Quiet Linux host | 3 h | `ChurnStorageParameters` |
| 25 | A11 | Bounded fresh claim | E5 `--claim unbounded` against `after-last` | Quiet Linux host (times); workstation (blocks) | in B11 + 1 h | Whether the claim gets a lower bound (a code change) |
| 26 | A12 | Row-lock dispatch at 128 KiB with `ConcurrentBatches` above 1 | `Outbox.Tuning --stage row-lock` | Quiet Linux host | 1 h 30 min | Whether options.md recommends `ConcurrentBatches` 2 to 4 for large payloads |
| 27 | B17 | EF Core inbox against the Npgsql repository | Inbox lane `Princz-ef-repository` | Any host (allocation); quiet Linux host (time) | 30 min | Whether EF inbox work is worth doing |
| 28 | B18 | EF unit of work insert against the Npgsql writers, per row | BenchmarkDotNet `EfInsertOutboxMessagesBenchmark`, `InsertOutboxMessagesInBusinessTransactionBenchmark` | Workstation (allocation) | 40 min | Whether the EF path gets the UNNEST writer |
| 29 | B19 | Sample apps: the one-message gap on main, its attribution, and the CommitWithInsert and pooled-context arms | `benchmarks/Outbox.SampleApps/run.sh`, `dotnet-trace`, `pg_stat_statements` | Quiet Linux host | 3 h | Where publish and save time goes in a real app |
| 30 | B20 | MessagePack LZ4 threshold (1024 B) and the pooled LZ4 control | CodecComparison | Any host (bytes, allocation); quiet Linux host (CPU, msg/s) | 1 h | Whether `lz4MinBytes` 1024 stays |
| 31 | C8 | One end-to-end lane pair under server GC, then with DATAS off | Broker and publishers lanes | Quiet Linux host | 1 h | How allocation-only items rank under server GC |
| 32 | C9 | 0.1.1 packages: exact sibling ranges, metadata, mixed-version restore | `ci/pack-release.sh` | Any | 15 min | That the release pack is right before `publish-nuget.yml` runs |
| 33 | C10 | AMQP 1.0 `CreateAsync` for a missing exchange on Windows | `dotnet test` filter, ten runs | Owner's Windows desktop | 15 min | That the about 3-in-10 failure is gone there |

## 2. Setting up the hosts

### 2.1 The workstation

As for the runs of 2026-11-27: a checkout outside any worktree folder, Docker Desktop, Git Bash, and the two shells of
`benchmarks/remaining-runs.sh` (plain for `micro` and `bdn`, pinned to the second CCD for everything with Docker).
`bash benchmarks/remaining-runs.sh prepare` builds the harnesses it knows; the new blocks build their own.

### 2.2 The VPS

```bash
sudo apt-get update
sudo apt-get install -y dotnet-sdk-10.0 docker.io docker-compose-v2 git python3 sysstat
sudo usermod -aG docker "$USER"            # then log in again
git clone <repository URL> ~/Outbox && cd ~/Outbox
git fetch --unshallow origin 2> /dev/null || true
git worktree add --detach ~/outbox-base-88d7bf1 88d7bf1
dotnet tool install --global dotnet-trace
bash benchmarks/Outbox.Gates/host.sh check > ~/host-check.txt    # steal (vmstat st) below 1, CPU pressure avg10 below 1
docker build -t outbox-e10-netem - < benchmarks/Experiments/e10-pooled-vs-lanes/netem.Dockerfile
```

With 8 vCPUs, give the containers four and the harness the other four: `docker update --cpuset-cpus 0-3
outbox-comparisons-pg outbox-comparisons-rabbit` after each `up`, and `export GATES_HARNESS_CPUS=4-7` (read by
`gates.py`; the Gates README's table calls it `BENCHMARK_HARNESS_CPUS`, which nothing reads). A network delay on a
container, and its removal (netem delays what leaves the container, so each round trip grows by the delay once):

```bash
delay() { docker run --rm --network "container:$1" --cap-add NET_ADMIN outbox-e10-netem tc qdisc replace dev eth0 root netem delay "$2"; }
nodelay() { docker run --rm --network "container:$1" --cap-add NET_ADMIN outbox-e10-netem tc qdisc del dev eth0 root || true; }
```

`benchmarks/Outbox.Gates/delay_proxy.py` does the same for PostgreSQL in one process, but it is a Python thread per
direction, and nothing has measured whether it keeps up with a broker at 20k messages per second; use netem for brokers.

## 3. The measurements

### A1. Delete on complete as the default

**Question.** Is `OutboxCompletion.DeleteInline` past Wolverine's complete at 512 B and 8 KiB, batch 1 and 100, on a
quiet host (gate O1)? And what do `DeleteInline`, `DeleteMessage` and `MarkProcessed` cost at 512 B, 2 KiB, 8 KiB and
64 KiB in complete time, WAL bytes per message and dead tuples? `DeleteInline` has never been measured.

Known: complete at 512 B x 100 on a quiet host: delete 1.067 ms, Wolverine 1.222 ms, MarkProcessed 1.823 ms. Delete
writes 38% to 47% less WAL (E12). Delete is 1.5x slower than MarkProcessed at 8 KB. On the workstation mark-processed ran
at 0.82 to 0.95 of Wolverine in 6 of 6 runs and delete at 0.96 to 1.13, ahead in 5 of 6 (corrected 2026-12-02 from
`lanes-cells.csv`: run r2-base had 0.96).

Decided 2026-12-02, before this run: `DeleteMessage` is the default from 0.1.0 (release notes, "Changed (default)"). The
run below is still owed; the `Princz` rows pin `MarkProcessed`, so the commands measure what they did before.

**Commands.**

1. Gate O1 (and R3, A8, from the same rounds), ten rounds of the `storage` step, one row per process:
   `bash benchmarks/remaining-runs.sh o1` (on the VPS, `HOST_CLASS=dedicated` by default). It runs:

   ```bash
   python3 benchmarks/Outbox.Gates/gates.py run $R/o1/gates --rounds 10 --steps storage --head-comparisons $CMP \
     --base-comparisons $CMP --head-tuning $TUN --read-split 500
   python3 benchmarks/Outbox.Gates/gates.py report $R/o1/gates $R/o1/report.md --host-class dedicated
   ```

   `report` exits 2 because the O3 producer, endtoend and inbox items have no rounds here; read the O1, R3, O3-read and
   O3-complete lines. (2026-12-02: the storage rounds now have five arms, one more process per round, and O3-complete
   judges `Princz-delete`, the default, with `Princz` (MarkProcessed) as a supporting check; O1 has a supporting check
   `Princz-deleteinline` against `Princz-delete` at 8 KiB.)
2. The three modes side by side (the storage lane shuffles its rows every sample, so each sample is a round), three
   processes:

   ```bash
   for n in 1 2 3; do
     OUTBOX_COMPARISON_LIBRARIES=Princz,Princz-delete,Princz-deleteinline,Wolverine \
       dotnet $CMP --storage --samples 10 --iterations 10 --output $R/a1-modes-$n
   done
   ```

3. WAL per completed message, per statement, one row per process (`pg_stat_statements` is preloaded by
   `postgresql.conf`):

   ```bash
   mkdir -p $R/a1-wal
   for row in Princz Princz-delete Princz-deleteinline Wolverine; do
     $PSQL -c "SELECT pg_stat_statements_reset()"
     OUTBOX_COMPARISON_LIBRARIES=$row dotnet $CMP --storage --samples 3 --iterations 10 --output $R/a1-wal/$row
     $PSQL -c "COPY (SELECT calls, rows, wal_records, wal_fpi, wal_bytes, round(wal_bytes / NULLIF(rows, 0)) AS wal_per_row,
       left(regexp_replace(query, '\s+', ' ', 'g'), 160) AS statement FROM pg_stat_statements WHERE wal_bytes > 0
       ORDER BY wal_bytes DESC LIMIT 15) TO STDOUT WITH CSV HEADER" > $R/a1-wal/$row.csv
   done
   ```

   The lane runs 512 B and 8 KiB in one process, so a statement's WAL per row is their mix.
4. Steps 2 and 3 at each size: the storage lane reads `OUTBOX_COMPARISON_STORAGE_PAYLOADS` (default 512,8192; built
   2026-12-02, recorded in `environment.json`):

   ```bash
   for n in 1 2 3; do
     OUTBOX_COMPARISON_STORAGE_PAYLOADS=512,2048,8192,65536 \
     OUTBOX_COMPARISON_LIBRARIES=Princz,Princz-delete,Princz-deleteinline,Wolverine \
       dotnet $CMP --storage --samples 10 --iterations 10 --output $R/a1-modes-$n
   done
   ```

   and the same variable before `dotnet $CMP` in step 3's WAL loop. Decides: `DeleteInline` against `DeleteMessage` at
   each size.
5. E4 on the library's store (built 2026-12-02): arms `lib-mark`, `lib-delete` and `lib-inline` register
   `NpgsqlPooledOutboxStore` through `AddOutboxCompletion(mode)`; the prototype arms `update` and `delete` keep their
   meaning, so `--arms mark,delete,inline` is wrong (`delete` is still the prototype store). Sustained WAL per message,
   dead tuples (heap and TOAST), cleanup time and drain at each size, PostgreSQL on 55432 and RabbitMQ on 55672
   (`OUTBOX_COMPARISON_CONNECTION`, `OUTBOX_COMPARISON_AMQP`): `dotnet run -c Release --project
   benchmarks/Experiments/e4-delete-on-complete -- --reps 5 --payloads 512,2048,8192,65536 --arms
   lib-mark,lib-delete,lib-inline --output $R/a1-e4` (60 runs of about 80 s). These feed the decision rule below.
6. O3-DEL, the shipped default against Wolverine (added 2026-12-02): `host.sh check`, then

   ```bash
   python3 benchmarks/Outbox.Gates/gates.py run $R/o3del/gates --rounds 10 --steps storage,endtoend --head-comparisons $CMP \
     --base-comparisons $CMP --head-tuning $TUN
   python3 benchmarks/Outbox.Gates/gates.py report $R/o3del/gates $R/o3del/report.md --host-class dedicated
   ```

   Storage about 5 processes by 10 rounds, endtoend 3 by 10 (about 35 to 45 s per endtoend process on the shared VM;
   not timed on the VPS). Decides whether `DeleteMessage` and the shipped end-to-end defaults (`Princz-delete`,
   `PrinczDispatcher-p16-delete`) have overtaken Wolverine (O-3). Expected not met at 512 B x 100: pr10 had delete
   ahead in 7 of 10 rounds, and the check needs 9.

**Host and duration.** VPS. Step 1 not timed (40 processes; about 40 minutes, more with the fifth arm), steps 2 and 3
25 minutes (about four times that at four sizes), step 5 80 minutes, step 6 not timed.

**Record.** `report.md` (O1 and R3 verdicts with per-round ratios), the host-check files before and after, every
`samples.json`, the WAL CSVs, and E4's `report.md` and `runs.csv`.

**Decision rule.** O1 is met when every required check is met: `Princz-deleteinline` ahead of `Wolverine` in 9 of 10
rounds and by a median of at least 3% (`dedicated`) in all four cells. `DeleteInline` becomes the default when O1 is
met, its WAL per message at 512 B and 2 KiB is at least 25% below `MarkProcessed`'s, and at 8 KiB and 64 KiB (rows it
marks processed, as `MarkProcessed` does) its complete time is not behind `MarkProcessed` by more than 3% in the
step 2 samples and its WAL not above by more than 5%. O1 not met at 512 B: `DeleteInline` stays opt-in. (Written before
the 2026-12-02 decision; the default is now `DeleteMessage`, so the rule decides between `DeleteInline` and `DeleteMessage`,
and `MarkProcessed` stays the opt-in for history.)

**Decides.** The completion default (decision O-1). options.md "Completion mode" and the gates README get the numbers;
O1 leaves `CHECKS` when decided.

### A2. The RabbitMQ (AMQP 0.9.1) throughput ceiling at batch 100

**Question.** Why does `RabbitMQ.Client-confirmed-raw-p64` stop at 21,511 msg/s (512 B x 100) where AMQP 1.0 reaches
45,081, NATS 51,221 and Dekaf 42,124, and why did parallelism 16 to 64 give nothing (21,248 to 21,737) while the others
doubled? The lane uses `ChannelCount = 4`.

(Added 2026-12-02.) Those figures are from the Windows workstation (`lanes-samples.csv`:7935, run `r3-base-1355`). On
the quiet KVM host (2 vCPU EPYC 9645, Linux 6.12, 2026-11-12, pr10) `raw-p16` gave 17,936 and `raw-p64` 26,881 msg/s,
1.5x. So the first output is whether p16 to p64 plateaus on the VPS at all: `OUTBOX_COMPARISON_PUBLISHERS` set to
`RabbitMQ.Client-confirmed-raw-p16`, then to `-raw-p64`, one row per process, interleaved, ten rounds, `--samples 5
--iterations 20`. Only if it plateaus is the grid below worth its harness work (channels, p256, connections, a second
queue, confirm percentiles, CPU per message), built on top of the integrated D4 change.

By Little's law each message is in flight for at most 64 / 21,511 = 3.0 ms at p64 (AMQP 1.0: 1.4 ms), and the flat line
from 16 to 64 behaves like one serial resource of about 46 µs per message. The grid separates five places it can be:

| Hypothesis | Expected in the grid | Expected in the captures |
|---|---|---|
| H1 Channel count too low | msg/s rises with channels at p64 and p256 | confirm latency falls with channels |
| H2 Confirm tracking contention in `RabbitMqConfirmedChannel` | flat in channels at a fixed in-flight per channel; client CPU per message rises with parallelism | profile time in the channel's lock or its waiters |
| H3 The broker's single queue process | flat in channels and parallelism, at 512 B and 8 KiB alike | one broker scheduler near 100% (`runtime_thread_stats`); argues against: AMQP 1.0 reaches 45k into the same queue |
| H4 The frame write lock in RabbitMQ.Client (one connection) | flat in channels; rises with connections | profile time waiting on the connection's write path |
| H5 The lane's consumer shares the publisher's connection | flat in channels; rises when the publisher has its own connection | the AMQP 1.0 rows already publish on a connection of their own |

**Commands today** (the channel-count-4 column, parallelism 4, 16 and 64; the prefix matches only those three rows):

```bash
run_c4() {   # $1: label
  mkdir -p $R/a2-$1
  ( while sleep 1; do docker stats --no-stream --format '{{.Name}},{{.CPUPerc}}' outbox-comparisons-rabbit; done ) > $R/a2-$1/broker-cpu.csv &
  ( while sleep 5; do docker exec outbox-comparisons-rabbit rabbitmqctl -q list_connections name state; done ) > $R/a2-$1/flow.txt &
  ( pidstat -u -C dotnet 1 ) > $R/a2-$1/client-cpu.txt &
  OUTBOX_COMPARISON_PUBLISHERS=RabbitMQ.Client-confirmed-raw-p,RabbitMQ.AMQP.Client-confirmed-raw-p64 OUTBOX_COMPARISON_PAYLOADS=512,8192 \
    dotnet $CMP --publishers --samples 5 --iterations 20 --output $R/a2-$1 | tee $R/a2-$1/log.txt
  kill %1 %2 %3
}
docker compose -f benchmarks/compose.yml down -v && docker compose -f benchmarks/compose.yml up -d --wait rabbit
run_c4 local
delay outbox-comparisons-rabbit 1ms && run_c4 rtt1ms; nodelay outbox-comparisons-rabbit
```

The profile at the ceiling, in a second shell when the log prints `RabbitMQ.Client-confirmed-raw-p64 512B batch=100
sample=0`:

```bash
dotnet-trace collect --profile cpu-sampling --duration 00:00:20 -p "$(pgrep -f Outbox.Comparisons.dll)" -o $R/a2-p64.nettrace
docker exec outbox-comparisons-rabbit rabbitmq-diagnostics runtime_thread_stats --sample-interval 10 > $R/a2-broker-threads.txt
```

**needs** (`PublisherComparison.cs` before the grid can run):

- a channel count per row: `ChannelCount = 4` is fixed at line 64. For example
  `OUTBOX_COMPARISON_RABBITMQ_CHANNELS=1,2,4,8,16` making rows `RabbitMQ.Client-confirmed-raw-c<n>-p<p>`;
- parallelism 256: the rows are a fixed list of 4, 16 and 64;
- a publisher connection of its own (H5) and one connection per channel (H4): the 0.9.1 rows publish on the consumer's
  connection;
- a second queue (H3), with the consumer reading both;
- per-message confirm latency (p50, p90, p99, p99.9) and process CPU per message in `samples.json`, as E3 records them,
  and the client's `ConnectionBlocked` events counted.

The full grid then: channels 1, 2, 4, 8, 16 by parallelism 4, 16, 64, 256 by payload 512 B and 8 KiB, batch 100 (the
lane also runs batch 1), local and with 1 ms added, publisher confirms on (every row confirms), two processes each.

**Host and duration.** VPS. Today 45 minutes. The grid about 1 hour (160 cells, warm-up up to 10 s each).

**Record.** `samples.json` per run, broker CPU, connection states (`flow` or `blocked`), client CPU, the trace, the
broker's thread stats.

**Decision rule.** Within the grid, a change counts when both processes show it by at least 30% (an effect this size
is far above the 5% floor; the limiter is the question, not the last percent).

- H1: c8 or c16 at p64 at least 1.3x c4 at 512 B: raise the `ChannelCount` default to the smallest count within 5% of
  the best, after A3's E3 arm shows no rise in duplicates at that count.
- H2: at least 20% of the client's samples at the ceiling under `RabbitMqConfirmedChannel`'s lock or waits, and CPU per
  message rising with parallelism: change the confirm tracking (one slot array per channel, no shared lock).
- H3: flat everywhere, one broker scheduler saturated, and two queues 1.3x one: a broker limit; document it in options.md.
- H4: separate connections at least 1.3x one: offer connections per channel group as an option.
- H5: a publisher connection of its own at least 1.3x the shared one: a harness defect; fix the lane and requote the
  21.5k figure.
- With 1 ms added, msg/s near in-flight / round trip at p16 and not at p64: the window is the limit at that depth, and
  the default `PublishParallelism` note in options.md gets the figure.

**Decides.** Which limiter to remove, the `ChannelCount` default, and whether the published RabbitMQ figure is the
library's or the harness's.

### A3. `BatchPublish`: duplicates after a broker stall

**Question.** On the batch path a closed channel interrupts up to `PublishParallelism` messages of its batch. Does a
broker stall give more duplicates on that path than on the per-message path and than on `main`? The option is off by
default: 1.11x its per-message twin at parallelism 64 and 10% to 28% less allocation, but its gate (C1) was missed, and
the stall arm never ran.

**Command.** `bash benchmarks/remaining-runs.sh e3batch` (workstation, pinned). It builds E3 on the head and on
`88d7bf1` and runs:

```bash
dotnet <base>/e3-parallelism.dll --arms 16,64 --reps 5 --budget-minutes 60 --output $out/base
dotnet <head>/e3-parallelism.dll --arms 16,64 --reps 5 --budget-minutes 60 --output $out/head
dotnet <head>/e3-parallelism.dll --arms 16,64 --reps 5 --budget-minutes 60 --batch-publish --output $out/head-batch
python3 benchmarks/Outbox.Gates/gates.py experiments $out/report.md --e3-base $out/base --e3 $out/head --e3-batch $out/head-batch
```

`--budget-minutes 60` matters: at the default 14 E3 stops after the fourth repetition when it runs long, and `gates.py
experiments` needs five runs per parallelism. E3 starts and pauses its own RabbitMQ (`rabbitmq:4-alpine`, Testcontainers)
and needs PostgreSQL on 55432.

Optional, on the VPS, the throughput lead in pairs, three processes (about 30 minutes):

```bash
for n in 1 2 3; do
  OUTBOX_COMPARISON_LIBRARIES=PrinczDispatcher-p64,PrinczDispatcher-p64-batch \
    dotnet $CMP --broker --samples 10 --iterations 10 --output $R/a3-p64-$n
done
```

**Host and duration.** Workstation, about 45 minutes (three builds' runs of 11 processes).

**Record.** `report.md`, each `runs.csv` (duplicates, retries charged, throughput, confirm percentiles) and
`environment.json`.

**Decision rule.** The verdict of `gates.py experiments` for "pull request, BatchPublish": met (highest count not above
the base commit's), unclear (within twice the parallelism), worse (above twice). Met or unclear: the option stays
opt-in and options.md records the counts. Worse: options.md states that a stall on the batch path costs more
duplicates than the per-message path, and the owner decides whether the 10% to 28% allocation saving is worth keeping
the option. The default does not change in any case unless the C1 throughput gate is met on the VPS.

**Decides.** Whether `BatchPublish` stays, and the cost options.md names.

### A4. `ClaimWithSave` at a 1 to 2 ms round trip

**Question.** The option saves one round trip per batch. Measured: 1.09x with one lane at 0.66 ms (quiet host), 1% to
5% at 0.76 ms (CI); the arithmetic says about 1.5 ms for the gate's 10%. Does it reach 10% at 1 and 2 ms?

**Commands** (`--stage chain` runs `drain-chained-cb1`, `drain-unchained-cb1`, `-cb4` of each; RabbitMQ is needed):

```bash
docker compose -f benchmarks/compose.yml down -v && docker compose -f benchmarks/compose.yml up -d --wait pg rabbit
for d in 1ms 2ms; do
  delay outbox-comparisons-pg $d
  dotnet $TUN --read-split --iterations 500 --output $R/a4-$d/read-split      # the round trip, measured
  for n in $(seq 1 10); do
    dotnet $TUN --stage chain --payloads 512 --samples 5 --iterations 20 --output $R/a4-$d/run-$n
  done
done
nodelay outbox-comparisons-pg
```

netem on the PostgreSQL container delays every client, the producer included; the arms are compared on
`messagesPerSecond` and `dispatchMilliseconds`, which time the drain.

**Host and duration.** VPS, about 1 hour (20 processes of about 2 minutes, plus the probes).

**Record.** `read-split.md` (empty round trip median), each `samples.json`, `environment.json`.

**Decision rule.** Per process, the ratio of chained to unchained drain rate at cb1 and cb4. Gate C2: at least 1.10 at
512 B x 100 with chained ahead in 9 of 10 processes. Met at 1 ms: options.md recommends the option from 1 ms. Met only
at 2 ms: from 2 ms. Below 1.05 at 2 ms: the option saves less than its code costs to keep; the owner decides on removal.
The default stays off (a local database is the common case).

**Decides.** The round trip from which `ClaimWithSave` is recommended, or its removal.

### A5. `ZeroCopyBody`: keep or delete

**Question.** The option's own gate (options.md): it stays only if E16 shows the owner arm ahead in processor time per
message at a payload size that matters, with ranges that do not overlap. The workstation could not read processor time
(a 15.6 ms process clock). Also: what does the library gain at 256 KiB and 1 MiB where the client gained 1.167x, and the
first measurement of the 1 MiB slab fix.

**Commands** (the `e16` and `zerocopy` blocks, written out for Linux):

```bash
docker compose -f benchmarks/compose.yml down -v && docker compose -f benchmarks/compose.yml up -d --wait rabbit
for n in 1 2; do
  dotnet run -c Release --project benchmarks/Experiments/e16-body-owner -- --amqp amqp://compare:compare@localhost:55672/ --rounds 20 > $R/e16-$n.txt
done
for n in 1 2; do
  OUTBOX_COMPARISON_PUBLISHERS='RabbitMQ.Client-confirmed-raw-p16,RabbitMQ.Client-confirmed-raw-zerocopy-p16,RabbitMQ.Client-confirmed-raw-batch-p16,RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16' \
  OUTBOX_COMPARISON_PAYLOADS=262144,1048576 dotnet $CMP --publishers --samples 5 --iterations 20 --output $R/zerocopy-$n
done
```

E16 writes `samples.csv` to `benchmarks/Experiments/e16-body-owner/results/e16-<stamp>/`.

**Host and duration.** VPS. E16 about 4 minutes per process, the rows about 10 minutes per run: 30 minutes.

**Record.** E16 `samples.csv` (msg/s, CPU µs per message, bytes per message per round and arm) and the printed table;
the rows' `samples.json`.

**Decision rule.** Keep when, in both E16 processes, `B-owner`'s CPU µs per message is below `A-copy`'s at 65,536 B or
1,048,576 B with ranges that do not overlap, and the `-zerocopy` rows at 1 MiB are not behind their controls in
throughput by more than 3% (median of samples, both runs). Otherwise delete the option and `IOutboxContentLease`. The
rows' allocation at 1 MiB is recorded as the slab fix's first number, with the lane's caveat (an in-memory store ends a
batch before the client's hold).

**Decides.** Keep or delete `ZeroCopyBody` (D4 of 2026-11-28).

### A6. Fillfactor 70 on the churn table

**Question.** One 660 s repetition with five-minute checkpoints showed 19.5% less WAL for fillfactor 70 (heap 1.23x).
Does it hold over three repetitions, at 4 KiB, and on the Split layout's state table?

**Command** (one E12 run with A7; `L1-UF70` is in the standard matrix at 256, 1k and M only):

```bash
docker compose -f benchmarks/compose.yml down -v
PG_CHECKPOINT_TIMEOUT=5min docker compose -f benchmarks/compose.yml up -d --wait pg
E12=(run -c Release --project benchmarks/Experiments/e12-split-layout --)
dotnet "${E12[@]}" --arms L1-U,L1-UF70,L1-D,S-U,S-D --payloads 1k,4kj --window 660 --dry-run     # expect 9 cells
dotnet "${E12[@]}" --arms L1-U,L1-UF70,L1-D,S-U,S-D --payloads 1k,4kj --window 660 --reps 3 --output $R/e12-1k-4k
```

needs:

- `L1-UF70` at `4kj`: one entry in `Arms.Matrix` (`Add(arm, ["256", "1k", "M"])` for `L1UF60` and `L1UF70`).
- `S-UF` (state fillfactor 70) at 1k and 4kj: the standard matrix has it at M only; the full matrix has it at every
  size but also adds, for L1-U and S-U, 5% and 20% retries, ConcurrentBatches 4 and 8 and the Batch, Copy and EF writers.
- A cell filter (for example `--cb 1 --retry 0 --writer array`), so that `--payloads M` does not bring the four extra
  L1-U and S-U cells at M (5% retries; ConcurrentBatches 4, 8, and 8 with 5%). Until then the M runs are left out here.

**Host and duration.** VPS, overnight: part of A7's 27 runs.

**Record.** `results.md`, `runs.csv` (`wal_bytes_per_msg` and its split, `claim_p99_ms`, `drain_msg_s`,
`size_end_bytes`), `wal_records.csv`, `relations.csv`.

**Decision rule.** REVISION 6's rule, as `results.md` applies it: fillfactor is documented when it wins at least 10%
WAL or drain without raising claim p99 by more than 10%, with ranges over the three repetitions that do not overlap.
Met at 1 KiB (and at 4 KiB once it runs): options.md keeps "70 for rows near 1 KiB" with the three-repetition figure.
Not met: the recommendation goes; `ChurnFillFactorSql` stays an opt-in statement.

**Decides.** The fillfactor recommendation (A2 of 2026-11-12).

### A7. Split layout for 1 to 4 KiB payloads

**Question.** Is Split worth recommending between 1 and 4 KiB, judged at five-minute checkpoints with the WAL broken
down per record type? And do the `-P` partitioning arms (never run) pay?

**Command.** The E12 run of A6 covers L1-U, L1-D, S-U and S-D at 1k and 4kj (`wal_records.csv` is filled because
`postgresql.conf` sets `wal_keep_size=8GB`). The partitioning arms, a second night, at E12's design checkpoints
(30 s), profile M:

```bash
docker compose -f benchmarks/compose.yml down -v
PG_CHECKPOINT_TIMEOUT=30s docker compose -f benchmarks/compose.yml up -d --wait pg
P=L1-U-P,S-U-P,L1-D-P,S-D-P,L1-U-P25,S-U-P25,L1-U-P38,S-U-P38,L1-U,S-U,L1-D,S-D
dotnet "${E12[@]}" --arms $P --payloads M --dry-run
dotnet "${E12[@]}" --arms $P --payloads M --reps 3 --output $R/e12-partitions
```

needs: a 2 KiB payload (`AllPayloads` has 256, 1k, 4kj, 16kj, 64k, M; `4kj` is JSON, `1k` random bytes), for the
middle of the band.

**Host and duration.** VPS. The 1k and 4kj run: 27 runs of 689 s, 5 hours 10 minutes. The partitioning run: about 20
cells by 3 of 89 s, 1 hour 30 minutes (the dry run gives the exact count).

**Record.** As A6, plus `io.csv` (pg_stat_wal) and `timeseries.csv`.

**Decision rule.** §7 rule 3 per size and mode: Split recommended at no more than 0.75 of SingleTable's WAL per message
with ranges apart; SingleTable at 0.90 or more; "either" between. Rule 1 (loss, foreign id, pending row, unexplained
duplicate) disqualifies an arm. The partitioning arms: REVISION 4's rules 1 to 7 as `results.md` applies them.

**Decides.** A size band in storage-layouts.md "Choosing a layout" (options.md "Storage layout" says results are
pending), whether partitioning is recommended, and the `MaxPartitions` cap.

### A8. Read Buffer Size 64 KiB (gate R3)

**Question.** Is `Princz-readbuffer` (Read Buffer Size 65536 on the dispatch source) faster than `Princz` reading 8 KB
rows, and not slower at 512 B?

**Command.** The `o1` block of A1: the same storage rounds carry the R3 checks. `--read-split 500` adds
`Outbox.Tuning --read-split` with the 64 KiB source beside the plain ones.

**Host and duration.** VPS, inside A1's run.

**Record.** R3's lines in `report.md`, `read-split/direct/read-split.md`.

**Decision rule.** gates.py R3: faster at 8192 B for batch 1 and 100 (9 of 10 rounds, median at least 3%), not slower
at 512 B; allocation at 8 KB supports. Before a default changes, O-5 also asks for a 128 KiB memory check. needs: that
check has no harness and no written definition in the repository; the nearest is the comparisons' `--retained`
diagnostic, which covers producer rows only.

**Decides.** Whether `UseOutboxDispatchSettings` sets a 64 KiB read buffer (after the memory check).

### A9. Kafka `linger.ms=0` as the Confluent publisher's default (added 2026-12-02)

**Question.** `KafkaOutboxPublisher` now sets `linger.ms=0` when the caller sets neither `linger.ms` nor
`queue.buffering.max.ms` (Unreleased, commit `53766ab`; open-changes S3, owner decision O2 asks whether it should have
waited for this run). Does 0 ms hold against librdkafka's 5 ms on a quiet host, in msg/s and in `outbox.dispatch`
`transaction_duration` p99, and does batch 100 lose throughput without the linger? Known: about 64 msg/s at batch 1 with
5 ms (options.md, workstation, 2026-11-27); 8.8k against 2.2k msg/s on the shared VM (a lead).

**Commands.** After this change the plain Confluent rows run at 0 ms, so they and the `-linger0` rows should match;
any difference between them is the A/A spread. needs: a Confluent `-linger5` row in each lane (`KafkaEndpoint` with
`lingerMs: 5`, as the Dekaf `-linger5` rows have), because no row runs 5 ms any more; and the lanes' Limitations text
and `PublisherComparison.cs`'s boundary text still say "linger.ms 5" for the plain rows. Then, Kafka up, ten rounds,
one process per round, the rows in turn:

```bash
OUTBOX_COMPARISON_PUBLISHERS=Confluent.Kafka-confirmed-raw-p16,Confluent.Kafka-confirmed-raw-batch-p16,Confluent.Kafka-confirmed-raw-linger0-p16,Confluent.Kafka-confirmed-raw-linger0-batch-p16,<the -linger5 rows> \
  OUTBOX_COMPARISON_PAYLOADS=512 dotnet $CMP --publishers --samples 5 --iterations 20 --output $R/a9-pub-$n
OUTBOX_COMPARISON_LIBRARIES=PrinczDispatcher-kafka-p16,PrinczDispatcher-kafka-p16-batch,PrinczDispatcher-kafka-linger0-p16,PrinczDispatcher-kafka-linger0-p16-batch,<the -linger5 rows> \
  dotnet $CMP --broker --samples 5 --iterations 20 --output $R/a9-broker-$n
```

Confirm the row names against `benchmarks/Outbox.Comparisons/README.md` before the run.

**Host and duration.** The quiet Linux host. About 1 hour.

**Record.** `samples.json` per run (msg/s, allocation per message), batch 1 and 100, p16; the dispatch
`transaction_duration` p99 where the lane records it.

**Decision rule.** Keep 0 ms when the 0 ms rows are not behind the 5 ms rows by more than the host's threshold at batch
100 in 9 of 10 rounds (batch 1 is expected far ahead). If 5 ms wins at batch 100 by more than that, the default goes
back to 5 ms (revert `53766ab`) or becomes a documented choice per workload.

**Decides.** The Confluent publisher's linger default.

### A10. The shipped autovacuum reloptions: E5's three arms (added 2026-12-02)

**Question.** `OutboxSchema.ChurnStorageParameters` (migration `20261109204411_OutboxInitialSchema.cs`, lines 69-76:
thresholds 1,000, scale factors 0, no cost delay) shipped without a measurement: E5 on 2026-11-08 saw autovacuum never
fire (experiments-2026-11-08.md:123-125), and U16 did not run (11-27:44). B11 and `e5pin` run `--arms shipped` only. Do
the shipped settings bound dead tuples, table size and claim cost better than a plain threshold or PostgreSQL's
defaults? (Results review R14.)

**Command.** E5 starts its own PostgreSQL per process:

```bash
dotnet run -c Release --project benchmarks/Experiments/e5-autovacuum -- --arms shipped,threshold,pgdefault --processes 6 \
  --duration 900 --completion mark
```

and, if time allows, the same with `--completion delete` (compare within one mode).

**Host and duration.** The quiet Linux host. About 3 hours per mode (6 processes, each running the three arms for 900 s,
plus starts).

**Record.** `summary.md` (autovacuum runs per arm and run, the rate check), `raw.csv` (dead tuples, sizes, claim time and
blocks hit per window).

**Decision rule.** Valid only when every arm saw at least 3 autovacuum runs in each process (`summary.md` flags the
rest). `shipped` stays when its median table plus index size and claim blocks hit are not above `threshold`'s and
`pgdefault`'s by more than 10%. If `pgdefault` matches it within 10%, the reloptions go (fewer settings to explain); if
`threshold` beats it, the shipped threshold moves to E5's `--threshold`.

**Decides.** `ChurnStorageParameters`.

### A11. A bounded fresh claim (added 2026-12-02; the measurement gates any code change)

**Question.** The fresh claim reads `ORDER BY id LIMIT $1` with no lower bound (`OutboxStorageLayout.cs`:120), so it
can walk dead index entries after a pin. A SQL probe gave 1,122 against 12 buffers per claim (7,796 with a pinned
horizon), and an E5 smoke run 40 to 1,285 blocks unbounded against 42 to 73 with `--claim after-last` (leads only;
open-changes S14, workstream F). Does the claim's cost grow with dead tuples on a real churn run, and does the
diagnostic lower bound stop that?

**Command.** B11's sets with `--claim unbounded` and `--claim after-last` (eight sets on the workstation); on the quiet
Linux host the pinned pair once per claim:

```bash
dotnet run -c Release --project benchmarks/Experiments/e5-autovacuum -- --arms shipped --processes 6 --duration 240 \
  --pin-seconds 60 --completion delete --claim unbounded
dotnet run -c Release --project benchmarks/Experiments/e5-autovacuum -- --arms shipped --processes 6 --duration 240 \
  --pin-seconds 60 --completion delete --claim after-last
```

**Host and duration.** Workstation for blocks hit (in B11); the quiet Linux host for claim time, about 1 hour.

**Record.** Claim p50 and p99 and blocks hit per window, before, during and after the pin.

**Decision rule.** Implement the bounded claim (F1) only if, unbounded, claim blocks hit during or after the pin are at
least 5x the pre-pin windows while `after-last` stays within 2x, and claim p99 differs by more than the host's
threshold. Keep a periodic unbounded pass in any version, because client-generated ids commit out of order. Otherwise
document only (F0: naptime and `backend_xmin` alerts).

**Status (2026-12-26).** A bound ships, but not this variant: `after-last` bounded the claim by the highest id claimed
and could hide events whose transactions commit out of order, while the shipped bound comes from each backlog query (the
oldest pending fresh row it saw, at most the query's start less 10 s), expires after 15 s, turns itself off for 10
minutes when a query finds a row it hid, and is set only while the statistics say that at most half the rows are
pending, because otherwise the planner runs the bounded claim on the primary key (release notes, "Unreleased").

**Decides.** Whether the fresh claim gets a lower bound.

### A12. Row-lock dispatch at 128 KiB with `ConcurrentBatches` above 1 (added 2026-12-02)

**Question.** With row locks, a batch holds its connection and transaction while it publishes. At 128 KiB x 100 the
Windows run of 2026-11-05 (row-lock-dispatch-results-2026-11-05.md:30 and :42, one host, three runs) went from 572 to
549 msg/s repetitive (-4%) and 289 to 242 random (-16%, p95 1,510 to 1,905 ms), and only `ConcurrentBatches` 1 was
measured (:52). Does overlapping batches (`ConcurrentBatches` 4) recover the large-payload case on Linux? (Results
review R33; combine with A8's memory check, O-5.)

**Command.** Three processes, interleaved:

```bash
for n in 1 2 3; do
  for mode in "" --random; do
    dotnet $TUN --stage row-lock --only claim-p32-b100-group4,claim-p32-b100-group4-overlap4,claim-p4-b100,claim-p4-b100-overlap4 \
      --payloads 512,8192,131072 $mode --samples 5 --iterations 40 --output $R/a12-$n${mode:+-random}
  done
done
```

**Host and duration.** The quiet Linux host. About 1 hour 30 minutes.

**Record.** msg/s, p95, WAL and allocation per message per case, and the connection count the harness reads from
`pg_stat_activity`. Peak payload memory needs A8's definition (no harness records it).

**Decision rule.** Document `ConcurrentBatches` 2 to 4 for large payloads in options.md only if `-overlap4` beats its
pair at 131,072 B in all three processes with ranges apart, and its held connections stay within `ConcurrentBatches`.
Otherwise options.md states the 128 KiB cost with this host's figures.

**Decides.** The large-payload guidance for `ConcurrentBatches` (the default of 1 is review O8, the owner's).

### B9. A broker stall longer than `PublishBatchTimeout` with `ConcurrentBatches` above 1

**Question.** With the E2 change a batch that times out with nothing published reports the publisher unavailable, the
drain adds its lanes' results with `PublisherUnavailable` ORed (`OutboxPipeline.cs`, line 108; line 126 at
`1f58651`, where `MayReadLocked`, lines 530-531, also stops every lane's reads), and
`OutboxBackgroundService` backs the whole worker off on it (1 s, doubling to 30 s) although other lanes published during
the stall; and each wake during the stall starts another lane, which hangs as well. What does that cost
in rows delayed, retries spent, transactions held open and time to recover, against `main` (`88d7bf1`) and against
`ConcurrentBatches` 1?

**Command today: a whole-broker stall.** E2 pauses its own RabbitMQ with `docker pause` for 60 s (the library's
`PublishBatchTimeout` is 30 s), `ConcurrentBatches` 1 and 4, a baseline window per lane count, PostgreSQL on 55432:
`bash benchmarks/remaining-runs.sh e2stall`. It runs, for the head and for a worktree of `88d7bf1`:

```bash
dotnet run -c Release --no-build --project <tree>/benchmarks/Experiments/e2-broker-stall -- --reps 5 --stalls 60 --cbs 1,4 \
  --output $results/e2stall-<side>
```

**What the stall arm had, and what it lacked** (built 2026-12-02; see the command after this list).
`dotnet Outbox.Gates.dll stall` took `--stall every|first`,
`--stall-ms`, `--every`, `--rate`, `--warmup`, `--duration`, `--capacity-seconds`, `--load`, `--slack-ms`,
`--drain-timeout`, `--reps`, `--backlog`, `--idle-ms`, `--payload` and `--out`. `ConcurrentBatches` is a constant (4) and
`PublishBatchTimeout` is the default (30 s). Its stalls are per message: the rest of the batch publishes, so the batch
is charged a retry and is never an outage, which is not the case above. needs, in `StallArm.cs`:

- `--stall batch`: every publish of one claimed batch hangs (a route or channel that stops), while the other lanes'
  publishes complete;
- `--publish-timeout <s>` setting `PublishBatchTimeout`, so a stall above it costs seconds, not half a minute;
- `--concurrent-batches <n>`;
- in the JSON: `outbox.publisher_outages` and `outbox.messages_retried` (the meters E2 reads), the time from the stall's
  start to the first confirmed message of another lane, and the time the worker spent in backoff.

Built 2026-12-02: `--stall batch` (from a batch's first publish to `--stall-ms` or its publish limit),
`--publish-timeout`, `--concurrent-batches` (default 4) and `--completion mark|delete|inline`; the JSON has
`publisherOutages`, `messagesRetried`, `backoffMs`, `backoffs`, and in batch mode `perStall`,
`stallToFirstOtherConfirmMedianMs`, `stallToFirstNewConfirmMedianMs` and `scheduledDuringStalls`. Five runs each, in
turns, head and base `88d7bf1` built as in the Gates README ("The control"):

```bash
dotnet Outbox.Gates.dll stall --stall batch --stall-ms 5000 --publish-timeout 3 --concurrent-batches 4 --rate 2500 \
  --every 10000 --out <side>-cb4-<n>.json
dotnet Outbox.Gates.dll stall --stall batch --stall-ms 5000 --publish-timeout 3 --concurrent-batches 1 --rate 2500 \
  --every 10000 --out <side>-cb1-<n>.json
```

This command reports `stalledShare` 0.33 (a 3 s hang in a 9 s cycle). A batch stall is tied to the batch: rows a
timed-out batch released are claimed by a new, unstalled batch, so it models one batch's channel hanging, not a route
that stays down. Optionally, add `--completion delete` to the `e2stall` block to cover the shipped default under a
whole-broker stall (workstation, about 1 hour per build).

**Host and duration.** E2 on the workstation, about 1 hour (per build: 5 repetitions of 2 lane counts by a 100 s stall
arm and a 33 s baseline arm, plus process starts). The stall-arm runs on the VPS once they exist, about 20 minutes.

**Record.** E2's `results.md`, `runs.csv` (`retries`, `outages`, `idle_in_tx_sessions_max`, `xmin_age_max`,
`dead_outbox_max`, `pending_max`, `recovery_s`, `received`, `duplicates`), `timeseries.csv`. The stall arm's JSON:
`publisherOutages`, `messagesRetried`, `backoffMs`, `stallToFirstOtherConfirmMedianMs`,
`stallToFirstNewConfirmMedianMs`, `scheduledDuringStalls` (p50 against the stall length) and `perStall`. Apply the
lane-stall rule below to `scheduledDuringStalls.p50` minus the hang, and to `stallToFirstOtherConfirm`.

**Decision rule.** For the whole-broker stall: with `ConcurrentBatches` 4 the head must not spend retries where `main`
spends none, must not hold more transactions open than `ConcurrentBatches`, and its `recovery_s` must be within 2 s of
`main`'s (a lead on the workstation, within the backoff's 1 s step). For the lane stall, once measurable: if the head
delays rows committed during the stall by more than 1 s beyond the stall (median) while other lanes confirmed messages
within it, the drain stops reporting the publisher unavailable when another lane acknowledged anything in the same drain,
or backs off only the lane that timed out. If a lane that hangs is followed by new lanes that hang (open transactions
rising to `ConcurrentBatches` during one stall), new lanes are not started while a lane's publish has passed half of
`PublishBatchTimeout`.

**Decides.** Whether the E2 drain changes its outage handling (review O2: may one lane's timeout stop all lanes and back
off the worker). 0.1.0 shipped it; a change goes under Unreleased as a behaviour change.

### B10. The producer's cost of a signal during a relayed drain

**Question.** The wake relay reads the notifier again at once, so during a drain the notifier's pending flag is
cleared after each wake and every commit burst writes to its channel; on `main` the flag stayed set for the whole drain
and later signals only read it. What does `OutboxNotifier.SignalNewMessages` cost from 1, 4 and 16 producer threads
while a relayed drain is attached and busy, against the same with no relay? Does the capacity of the whole worker move?

**Commands.**

1. Capacity without a stall, head against `88d7bf1`, ten pairs with the order turning:
   `bash benchmarks/remaining-runs.sh capacity` (VPS). It builds the stall arm twice (the second with
   `-p:OutboxLibraryRoot=$HOME/outbox-base-88d7bf1/`), runs `stall --stall every --out <side>-<n>.json` for each, and
   prints the head/base ratio of `capacityRate` per pair, the median and how many pairs the head lost.
2. The micro class exists since 2026-12-02 as `N27_SignalDuringRelayedDrain` (`NotifierRelayBenchmarks.cs`; N26 is
   the RabbitMQ send lock), with `micro.py` `ITEMS` (informational) and `CONTENDED` (`Threads`) entries. As planned, with
   `[Params(1, 4, 16)] Threads`; `Control`: a notifier whose pending flag stays set (no reader, `main` during a drain);
   `Relayed`: the same with an `OutboxWakeRelay` attached to a sink that takes each wake at once (the head); one operation
   is 1,024 signals per thread; `ControlAgain` for the A/A; an entry in `ITEMS` of `micro.py`. The relay is internal and
   `Princz.Outbox.Benchmark` has `InternalsVisibleTo`. Then:
   `MICRO_FILTER='Princz.Outbox.Benchmark.Micro.N27*' OUTBOX_MICRO_ROUNDS=10 bash ci/micro-measure.sh` and
   `python3 benchmarks/Outbox.Micro/micro.py report results/micro $R/n27.md --host-class dedicated`. N27 is contended:
   a case is judged only when `Threads` is at most the cores minus one, so `Threads=4` needs 5 physical cores and
   `Threads=16` needs 17. On a 2-vCPU VPS only `Threads=1` is judged, and this rule's 4- and 16-thread part cannot be
   applied there; it needs the quiet Linux host with enough cores. `Relayed` runs the relay loop on the thread pool, so
   it uses one more core than its thread count.

**Host and duration.** VPS (capacity); the quiet Linux host with at least 17 cores for N27's contended cases. Capacity
15 minutes; N27 about 1 hour (9 cases by 10 rounds).

**Record.** The twenty JSON files and the printed ratios; `n27.md` (time and allocation per arm, per thread count).

**Decision rule.** Change the relay to re-arm on the notifier only after the drain has taken the wake when either holds:
the capacity ratio's median is below 0.97 with the head behind in 9 of 10 pairs; or `Relayed` is slower than `Control`
by at least 3% at 4 or 16 threads in 9 of 10 rounds, or allocates. Otherwise keep the relay as it is. The 2-vCPU
container gave 0.95, 1.07 and 1.04, which decides nothing.

**Decides.** The relay's re-arm point.

### B11. Autovacuum while a publish is stalled

**Question.** With lanes, other lanes keep completing rows while a hung lane holds its transaction, and its xmin, for up
to `PublishBatchTimeout` plus 30 s. How far do dead tuples, table and index size and claim latency grow during and after
such a pin, with the shipped autovacuum settings (`OutboxSchema.ChurnStorageParameters`: thresholds 1,000, scale factors
0, no cost delay), for `MarkProcessed` and `DeleteMessage`?

**Command.** `bash benchmarks/remaining-runs.sh e5pin` (workstation, pinned). It runs, after `docker compose down`:

```bash
dotnet run -c Release --no-build --project benchmarks/Experiments/e5-autovacuum -- --arms shipped --processes 6 --duration 240 --pin-seconds 60
dotnet run -c Release --no-build --project benchmarks/Experiments/e5-autovacuum -- --arms shipped --processes 6 --duration 240 --pin-seconds 0
```

The pin starts at a third of the run (80 s) and ends at 140 s, leaving 100 s (six naptime checks of 15 s) after it.
E5 takes `--completion mark|delete|inline` since 2026-12-02 (default mark). Run each of the two commands with
`--completion mark` and with `--completion delete`, and each also with `--claim after-last` (open-changes S14; see A11):
eight sets. `remaining-runs.sh e5pin` runs that loop (added 2026-12-02, follow-up) and copies each set to
`$RESULTS/e5pin-<completion>-<claim>-<pin>`. Under delete the table shrinks as the seeded history ages out, so compare
within one mode, not across modes.
needs, for the pin to be a lane: none; a session holding `txid_current()` pins the same horizon a
hung lane's transaction does, while E5's dispatcher keeps completing rows.

**Host and duration.** Workstation, about 4 hours with both modes and both claims (48 processes of about 5 minutes; the
original set was 12). Claim latency is a lead there; rerun the pinned set on the quiet Linux host (30 minutes per mode)
if its decision rests on claim time.

**Record.** `summary.md`, `raw.csv` (5 s windows marked `pinned`: `n_dead_tup`, table and index sizes,
`pgstattuple_approx`, claim time and blocks hit), `runs/*.json` (pin start and end).

**Decision rule.** Compare the windows before, during and after the pin, and the pinned run with the unpinned one.
Within bounds when, within two autovacuum cycles after the pin ends, table plus index size returns to within 10% of the
pre-pin size and claim blocks hit return to within 20%, and claim p99 during the pin stays below 2x the pre-pin windows.
Within bounds: options.md keeps its alert advice (`outbox.transaction_duration`, `idle_in_transaction_session_timeout`)
and adds the figures. Outside: new lanes are not started while a lane's publish has passed half of `PublishBatchTimeout`
(as in B9), or `ConcurrentBatches` above 1 gets a documented bloat cost.

**Decides.** Whether a hung lane needs a cap on the other lanes, or only the documented alert.

### B12. AMQP 1.0 and NATS publisher allocation

Both investigations ran on 2026-12-02 in a cloud container: publisher alone against the broker in Docker, totals from
`GC.GetTotalAllocatedBytes(true)`, attribution from .NET 10 `AllocationSampled` events with stacks. (Corrected 2026-12-02: this linked the review
handoff, `session-handoff-2026-12-02-review.md`, which is in no ref; the summaries in B12a and B12b below are
the record.)

#### B12a. AMQP 1.0: results (2026-12-02)

- Publisher alone, awaited one at a time, with the dispatcher's cancelable token: 3,249 to 3,316 B per message at 512 B
  and 54,010 B at 51,200 B, against 352 and 356 B for AMQP 0.9.1.
- The payload copy is AMQPNetLite's encode buffer: `SenderLink.SendInternal` calls `Message.Encode` with the connection's
  buffer manager, RabbitMQ.AMQP.Client never sets one, so every send makes a `new byte[40 + estimate]`. At 51,200 B that
  one array is 95.6% of the bytes. The library's own slice is not copied.
- Of the fixed part at 512 B (about 3.1 KB): 14% is the library's message objects, 9% RabbitMQ.AMQP.Client, 77% AMQPNetLite
  (encode and frame buffers, the delivery, the send and receive tasks).
- No library change was made: nothing was both small and clearly safe. The large items need a change upstream (a buffer
  manager set or exposed by RabbitMQ.AMQP.Client; an encode buffer sized from the real section sizes in AMQPNetLite).
- New question, not measured in the lane: AMQPNetLite sizes the encode buffer from 64 B per section. With a correlation
  id, a traceparent and a type name of 20 characters or more the estimate is too small and the buffer doubles: a second
  payload-sized allocation and a copy, on the large object heap above about 42 KB. needs: a publishers-lane row (or a
  micro arm) with correlation id, traceparent and a long type name at 512 B, 8 KiB and 51,200 B, to see how often the
  doubling happens with the wire formats.

Regression check after a fix, once one exists (workstation, allocation; base = the commit before the fix, a worktree under `$HOME`;
two runs each side, in turns):

```bash
OUTBOX_COMPARISON_PUBLISHERS=RabbitMQ.AMQP.Client,RabbitMQ.Client-confirmed-raw-p16,RabbitMQ.Client-confirmed-raw-p64 \
OUTBOX_COMPARISON_PAYLOADS=512,8192,51200 dotnet <side>/Outbox.Comparisons.dll --publishers --samples 5 --iterations 20 --output $R/b12a-<side>-<n>
```

Rule: `RabbitMQ.AMQP.Client-confirmed-raw-p16` and `-p64` allocate less per message at every size and batch size, lowest
samples apart; the `RabbitMQ.Client` rows move by no more than `compare_results.py`'s limits (10% and 2 KB).

#### B12b. NATS: results (2026-12-02)

- Publisher alone: 1,892 to 1,939 B per message at 512 B before, 1,717 B after `f8be605` (the PubAck reader); 2,131 to
  2,169 B at 8 KiB before, 1,982 to 1,988 B after. The consumer of the comparison harness costs another 2.4 to 2.7 KB
  per message at 512 B and makes the payload copy seen in the lane rows.
- What is left in the publisher is the client's request and reply machinery (about 1.3 KB) and the row id header string
  (95 B).

Regression check for `f8be605` (workstation, allocation; base = `f8be605~1`): the B12a command with
`OUTBOX_COMPARISON_PUBLISHERS=NATS.JetStream` (rows `-p4`, `-p16`, `-batch-p16`, `-p64`) and only NATS up. Rule: the four
NATS rows allocate about 176 B less per message at every size, lowest samples apart; no other row moves beyond
`compare_results.py`'s limits.

### B13. The complete path against Wolverine in mark-processed mode

**Question.** `Princz` (MarkProcessed) completes 512 B x 100 in 1.823 ms where Wolverine's delete takes 1.222 ms (quiet
host); on CI 27% to 53% behind. Where does the gap go: statement text, round trips, WAL records per message, client CPU?

**Commands** (storage lane, one row per process; PostgreSQL only):

```bash
mkdir -p $R/b13
for row in Princz Wolverine; do
  $PSQL -c "SELECT pg_stat_statements_reset()"
  $PSQL -c "SELECT * FROM pg_stat_wal" > $R/b13/$row-wal-before.txt
  OUTBOX_COMPARISON_LIBRARIES=$row dotnet $CMP --storage --samples 5 --iterations 10 --output $R/b13/$row-direct
  $PSQL -c "SELECT * FROM pg_stat_wal" > $R/b13/$row-wal-after.txt
  $PSQL -c "COPY (SELECT calls, rows, round(total_exec_time::numeric, 1) AS ms, wal_records, wal_fpi, wal_bytes, query
    FROM pg_stat_statements ORDER BY total_exec_time DESC LIMIT 25) TO STDOUT WITH CSV HEADER" > $R/b13/$row-statements.csv
done
# Round trips: the same cells through a fixed delay; the added time over the added time of one empty round trip.
python3 benchmarks/Outbox.Gates/delay_proxy.py 55440 127.0.0.1 55432 1.0 &
D="Host=127.0.0.1;Port=55440;Database=outbox_compare;Username=postgres;Password=outbox_compare"
OUTBOX_COMPARISON_CONNECTION=$D dotnet $TUN --read-split --iterations 500 --output $R/b13/rtt-delayed
dotnet $TUN --read-split --iterations 500 --output $R/b13/rtt-direct
for row in Princz Wolverine; do
  OUTBOX_COMPARISON_CONNECTION=$D OUTBOX_COMPARISON_LIBRARIES=$row dotnet $CMP --storage --samples 3 --iterations 10 --output $R/b13/$row-delayed
done
kill %1
# Client CPU, complete cells included
for row in Princz Wolverine; do
  OUTBOX_COMPARISON_LIBRARIES=$row dotnet-trace collect --profile cpu-sampling -o $R/b13/$row.nettrace -- \
    dotnet $CMP --storage --samples 5 --iterations 10 --output $R/b13/$row-traced
done
```

Round trips per complete = (complete mean delayed minus direct) / (empty round trip delayed minus direct), from the
`complete` lane's `MeanMilliseconds` and `read-split.md`. The WAL per message comes from the complete statement's
`wal_bytes` / `rows` and from the `pg_stat_wal` difference over the run (which also holds the writes before the clock).

**Host and duration.** VPS, about 30 minutes. The statement and WAL counts are host-independent and could run anywhere.

**Record.** The CSVs, the two `pg_stat_wal` snapshots per row, the delayed and direct `samples.json`, both traces.

**Decision rule.** Attribution, not a gate. The difference of 0.6 ms per batch is split into round trips (count times
the measured round trip), server time (`total_exec_time` per call of the complete statement) and client time (trace).
The largest share names the next change, which then gets its own gate: more round trips than Wolverine's complete
leads to folding the save into fewer commands; more WAL records per message (a non-HOT update, index entries on
`processed_on_utc`) to the statement or index shape; client time to the save's command building.

**Decides.** Which change to the complete path is tried next, and the comparison text of the README.

### B14. N09 with two serializers alternating on one thread

**Question.** N09 keeps one parked JSON writer per thread keyed to a serializer instance. With per-type serializers a
thread can alternate instances, and then it creates a writer at each switch. What does that cost?

**Command.** The arms exist since 2026-12-02: `ControlAlternating` (one writer pool per serializer instance) and
`ThreadSlotAlternating` (the shipped slot) serialize once with each of two instances (default and Web options) per
operation; `micro.py` judges the second against the first. On the workstation: `MICRO_FILTER='Princz.Outbox.Benchmark.Micro.N09*' OUTBOX_MICRO_ROUNDS=10 MICRO_AFFINITY=81920 bash
ci/micro-measure.sh` (Docker stopped) and `python3 benchmarks/Outbox.Micro/micro.py report results/micro $R/n09.md
--host-class shared`.

**Host and duration.** Workstation for allocation, about 30 minutes; time on the VPS (`--host-class dedicated`) if
allocation is level.

**Record.** `n09.md` (row "ThreadSlotAlternating (against ControlAlternating)"), the micro JSON reports. `counters.py`
does not know the second control yet, so read N09 from `micro.py`, not from a counters run.

**Decision rule.** The alternating arm allocates more than its control (a writer per switch): N09 goes back to the pool,
or keys the slot to the writer options rather than the instance. Level allocation and not slower by 3% on the VPS:
N09 stays and stops being a lead.

**Decides.** Whether N09 stays.

### B15. D1: `SemaphoreSlim` against an own send lock (added 2026-12-02)

**Question.** D1 shipped `SemaphoreSlim(1, 1)` as the RabbitMQ 0.9.1 send lock (Unreleased). Uncontended it is faster
than DotNext's lock on the async acquire; contended with an await inside the lock (N26 `Hold=Yield`, desktop) it was
1.056x at 4 tasks and allocated about 376 B per acquire. N26 has a third arm, `Own` (option C, `OwnSendLock`: one
interlocked operation per uncontended acquire and release, pooled waiters, no allocation with waiters), and since
2026-12-02 a `Hold=Try` case for the `TrySend` fast path (`Wait(0, CancellationToken.None)` against one CAS). Which
should the library use on Linux? (Results review R1, R2, R27; WP1 plan entry D1-AC.)

**Commands.**

1. `MICRO_FILTER='Princz.Outbox.Benchmark.Micro.N26*' OUTBOX_MICRO_ROUNDS=10 bash ci/micro-measure.sh`, then
   `python3 benchmarks/Outbox.Micro/micro.py report results/micro $R/n26.md --host-class dedicated` (27 cases: Tasks 1,
   4, 8 by `Sync`, `Yield`, `Try`). N26 is informational, so the report never recommends apply; read the rows.
2. The lane, RabbitMQ up, two processes:
   `OUTBOX_COMPARISON_PUBLISHERS=RabbitMQ.Client-confirmed-raw-p16 dotnet $CMP --publishers --samples 5 --iterations 20
   --output $R/d1-semaphore-<n>` for n = 1, 2. The lane uses the library's lock. needs, for a C row: a library build with
   `OwnSendLock` as the channel lock (a branch or a lane copy); it does not exist.

**Host and duration.** The quiet Linux host (review O1). N26 about 1 hour 30 minutes; the lane 20 minutes.

**Record.** `n26.md` (time and bytes per case), the lane's `samples.json` (msg/s and bytes per message).

**Decision rule.** Take C if the lane's bytes per message with A exceed C's by more than the host's A/A spread, or if
`Own` beats `Semaphore` in `Hold=Yield` beyond P06's `ControlAgain` spread. The `Hold=Try` rows say what the uncontended
`TrySend` costs each way; they decide alone only if `Semaphore` is slower there beyond the threshold in 9 of 10 rounds.
Otherwise A (shipped) stands.

**Decides.** D1 option A or C.

### B16. D4: async `Promise` inside the RabbitMQ publisher, end to end (added 2026-12-02)

**Question.** The promise arms retire fewer instructions on both hosts but were faster only on Linux (P01 at 16, P03).
D4 is reopened pending a Linux end-to-end run: does the publisher's slow path written as async `Promise` beat pooled
async `ValueTask` in the publishers lane? (ProtoPromise results, D4, D8.)

**Commands.** RabbitMQ up. `-promise` turns on ProtoPromise's flowing switch, which is process-wide and one-way, so it
runs alone in its own process; since 2026-12-02 the lane refuses a selection that runs another RabbitMQ or MassTransit
row after it. The command is the ten-round loop in `benchmarks/Outbox.Comparisons/README.md` (section on the D4 pair):
per round the arms `layers`, `promise`, `layers-again` (the A/A) and `raw` (the shipped row), one row per process, the
order alternating by round, `--samples 5 --iterations 20`. Then the whole-lane floor on the same host in the same
session: `bash benchmarks/remaining-runs.sh aa`. D8: profile P01 and P03 (Ultra with `--pmc`, or `perf`) in the same
session. D7: the interleaved counter runner's fix must be in before any counters run here.

**Host and duration.** The quiet Linux host. About 40 minutes (the README's estimate) plus the `aa` floor (C1).

**Record.** `samples.json` and `environment.json` per round and arm (ProtoPromise version, switch state), the `aa` floor.

**Decision rule.** The README's: `-promise` beats `-layers` in messages per second or bytes per message by more than the
spread between `-layers` and `-layers-again`, with the median of per-round ratios at least 3% and the promise ahead in 9
of 10 rounds per cell. Then option B (promises inside the publisher) is the candidate. Otherwise option A stands and D9
removes ProtoPromise from the benchmark project and from `benchmarks/Outbox.Comparisons` (csproj reference,
`LayeredRabbitMqPublisher.cs`'s promise path, the `Route.Promise` row, the `protoPromise` environment block).

**Decides.** D4, and with it D8 and D9's scope.

### B17. The EF Core inbox against the Npgsql repository (added 2026-12-02)

**Question.** Shipping (EF inbox) had the highest consumer CPU in the sample apps, 1.84 ms per event (whole app). What
does a delivery cost through the EF Core integration's inbox (`AddInboxServices<OutboxDbContext>`) against the Npgsql
repository, first and duplicate deliveries? (Open-changes S11.)

**Command.** The inbox lane's new row `Princz-ef-repository` (built 2026-12-02):

```bash
for n in 1 2 3; do
  OUTBOX_COMPARISON_LIBRARIES=Princz-repository,Princz-ef-repository dotnet $CMP --inbox --samples 10 --iterations 20 \
    --output $R/ef-inbox-$n
done
```

**Host and duration.** Allocation on any host; time on the quiet Linux host. About 30 minutes.

**Record.** `samples.json` (time and bytes per delivery, first and duplicate).

**Decision rule.** Both rows keep one context for the whole run, so per-delivery context creation is not in this
figure. If the EF row allocates more than 2x the repository per delivery, or is slower by more than the threshold in all
three processes, EF inbox work (a lighter path, or pooled contexts in the guide) is worth doing; otherwise document the
figure.

**Decides.** Whether EF inbox work is worth doing.

### B18. The EF unit of work insert against the Npgsql writers (added 2026-12-02)

**Question.** The EF unit of work inserts outbox rows as EF entities (`OutboxSaveChangesInterceptor.cs`:293 calls
`OutboxMessages.Add`); the Npgsql writers use UNNEST arrays, batches or COPY. "About 15 KB per row" is an old estimate.
What does a row cost through EF? (Open-changes S17; this "EF-2" is round 3's, not U9's.)

**Command.** BenchmarkDotNet, PostgreSQL up as `OutboxDatabaseBenchmarkBase` expects, from a checkout outside any
worktree folder:

```bash
dotnet run -c Release --project Princz.Outbox.Benchmark -- --filter '*EfInsertOutboxMessagesBenchmark*' \
  '*InsertOutboxMessagesInBusinessTransactionBenchmark*' --memory --artifacts $R/b18
```

**Host and duration.** Workstation, allocation only. About 40 minutes.

**Record.** Bytes per operation: `EfInsertOutboxMessagesBenchmark.Sent` at `Rows` 1, 5, 10 and 100, and the Npgsql
writer benchmark (100 rows per unit); divide by rows.

**Decision rule.** Reuse the Npgsql UNNEST writer for the EF path only if `Sent` allocates at least 2x the Npgsql
writer per row at 5 and 100 rows; otherwise record the figures in remaining-ideas.md and close the candidate. A time
comparison, if the allocation gap is real, goes to the quiet Linux host.

**Decides.** Whether the EF path gets the UNNEST writer.

### B19. The sample apps: the one-message gap, its attribution, and two arms (added 2026-12-02)

**Question.** On a shared 2-vCPU VM in November (sample-apps-2026-11-13.md, a lead) publish took 3.3 ms against a
0.64 ms floor and save 2.1 ms against 0.41 ms. Does the gap hold on main, where does it go, and what do
`CommitWithInsert` and pooled contexts change? (Open-changes S12, results review R49; switches built 2026-12-02.)

**Commands.** `run.sh` passes the caller's environment to the apps (see `samples/README.md`, Switches). Keep
`Worker__Completion` at `MarkProcessed`: with a delete mode the `published` stage is empty.

1. SA1, the gap on main: `benchmarks/Outbox.SampleApps/run.sh --rounds 3 --duration 20 --rates 20,100`, twice
   interleaved, as is and with `SAMPLE_FAULT_INJECTION=off`.
2. SA2, attribution, during SA1's place-open-20 and place-open-100 phases:
   `dotnet-trace collect -p <Orders.Worker pid> --profile cpu-sampling --duration 00:00:20`, and `pg_stat_statements`
   reset before the phase and read after.
3. SA3, CommitWithInsert: `run.sh` twice interleaved with and without `Billing__CommitWithInsert=true` (Billing's
   `WriterMode` Array, the default, or Batch, never Copy, which fails at start), then the same pair with the billing
   database behind `delay_proxy.py` at 1 ms.
4. SA4, pooled contexts: `run.sh` twice interleaved with and without `Samples__PooledDbContextFactory=true`.

**Host and duration.** The quiet Linux host. About 3 hours.

**Record.** Each run's report (stage P50 and P95), the traces, the `pg_stat_statements` CSVs.

**Decision rule.** SA1: if publish on main is within 2x the floor, close the gap item. SA2: name the top three frames
and statements by share. SA3: CommitWithInsert counts when capture P50 drops by about one round trip behind the 1 ms
proxy; on localhost little is expected. SA4: document pooled contexts in the guide when CPU per event or
`inbox.handler_duration` P50 drops by more than the threshold in both runs.

**Decides.** Where a real app's publish and save time goes, and what the guide recommends for capture and contexts.

### B20. The MessagePack LZ4 threshold and the pooled LZ4 control (added 2026-12-02)

**Question.** `AddRabbitMqOutboxSerializer()` writes plain MessagePack; with `useLz4: true` it compresses bodies of at
least `lz4MinBytes` (1024, not measured; `MessagePackOutboxSerializer.cs`:33 says LZ4 costs more below 1 KiB). Is
1024 right? And does the pooled-scratch allocation result (rabbitmq-codecs-streaming-2026-11-05.md:48-55) hold now that
`contractless-lz4-pooled` compresses again (fixed 2026-12-02)? (Results review R23, R45.)

**Commands.** From a Release build of the harness:

```bash
python3 benchmarks/Outbox.CodecComparison/run-comparison.py --binary benchmarks/Outbox.CodecComparison/bin/Release/net10.0/Outbox.CodecComparison.dll \
  --mode micro --codecs rabbitmq-default,rabbitmq-lz4,contractless-lz4-pooled,contractless-lz4 --chars 256,512,1024,2048,4096 \
  --entropy both --minimum-ms 1000 --samples 3 --output artifacts/codec-threshold/micro
```

then the same with `--mode broker --output artifacts/codec-threshold/broker` (a dedicated broker through
`OUTBOX_COMPARISON_AMQP`); and the control rerun `--codecs contractless-lz4,contractless-lz4-pooled --chars 8192,131072
--minimum-ms 1000 --samples 3`, micro then broker.

**Host and duration.** Bytes and allocation on any host; CPU time and msg/s on the quiet Linux host. About 1 hour.

**Record.** `summary.csv` (payload bytes, encoding, allocation, time per message).

**Decision rule.** Keep 1024 when LZ4 at every size (`contractless-lz4-pooled`) is slower or not smaller than plain
below 1024 and level or better above it. Move the threshold to the smallest size where LZ4 is not slower and saves at
least 10% of the bytes. If the run is not made, soften the comment at `MessagePackOutboxSerializer.cs`:33. Numbers about
the default itself use the arm `rabbitmq-default`.

**Decides.** `DefaultLz4MinBytes`, and whether the streaming page's pooled result stands.

### C1. The A/A noise run on Linux

**Question.** R1 on the workstation: one cell in ten moved by 29% to 174% between two runs of one build. What is the
floor on the VPS?

**Commands.**

```bash
docker compose -f benchmarks/compose.yml down -v && docker compose -f benchmarks/compose.yml up -d --wait
bash benchmarks/Outbox.Comparisons/run-ci.sh $R/aa-a || cat $R/aa-a/failed-lanes.txt
bash benchmarks/Outbox.Comparisons/run-ci.sh $R/aa-b || cat $R/aa-b/failed-lanes.txt
python3 benchmarks/Outbox.Comparisons/compare_results.py --baseline $R/aa-a $R/aa-b $R/aa-report.md
```

**Host and duration.** VPS, about 2 hours (two runs of about 50 minutes; the workstation's took 35 to 50 minutes
without its stall).

**Record.** Both result folders, `environment.txt`, `aa-report.md`, and per lane the median, 90th percentile and worst
of |B/A - 1| over cells, for throughput and allocation, as in section 4.1 of the results of 2026-11-27.

**Decision rule.** A lane whose 90th percentile throughput change is below 5% can carry a throughput comparison between
runs on this VPS; others only paired rounds (gates.py). Allocation's 90th percentile becomes that lane's allocation
floor for B12.

**Decides.** U1 measured; which lanes' throughput can be quoted from the VPS.

### C2. E17, the Kafka clients

**Question.** U9: does Dekaf's batch path (`FireAsync` plus `FlushAsync` per run of `maxInFlight`) wait for other
lanes' sends, so a slow partition holds back a healthy one? The earlier lead: 34,600 against 47,500 msg/s without a
neighbour, 11,200 against 21,800 with it.

**Commands** (the `e17` block, on a fresh broker each; E17 now bounds and deletes its topics):

```bash
fresh_kafka() { docker compose -f benchmarks/compose.yml down -v && docker compose -f benchmarks/compose.yml up -d --wait kafka; }
fresh_kafka
dotnet run -c Release --project benchmarks/Experiments/e17-kafka-clients -- --paths batch,window --lanes 1,4 --rounds 10 > $R/e17-plain.txt
fresh_kafka
dotnet run -c Release --project benchmarks/Experiments/e17-kafka-clients -- --paths batch,window --lanes 1,4 --rounds 10 --slow-neighbour > $R/e17-slow.txt
```

**Host and duration.** VPS, about 1 hour 30 minutes (not timed: run 1 of 2026-11-27 failed at 64 KiB).

**Record.** Both `samples.csv` and `memory.csv` under `benchmarks/Experiments/e17-kafka-clients/results/e17-<stamp>/`,
the console text.

**Decision rule.** With `--slow-neighbour` and 4 lanes, Dekaf's `window` path at least 1.2x its `batch` path in 9 of
10 rounds (or batch p99 at least 2x window's): Dekaf's `PublishBatchAsync` moves to awaited sends in a window. Otherwise
the flush stays and options.md's "Open" note closes. Allocation per message of the two clients is recorded for the
package decision.

**Decides.** Dekaf's batch path.

### C3. E16

Planned as A5.

### C4. The phase deadline against `f7613c2~1`

**Question.** U12: the reused time limit per batch (`f7613c2`) should cut the process lane's allocation per batch by
about 432 to 464 B. The run of 2026-11-27 had a base that already contained it.

**Commands.**

- `bash benchmarks/remaining-runs.sh bdn` (workstation, plain shell, Docker stopped): `BatchTimeLimitBenchmark` alone.
- `bash benchmarks/remaining-runs.sh u12` (pinned): fetch first if the clone is shallow
  (`git fetch --unshallow origin`); the block builds `Outbox.Comparisons` on the head and on a worktree of `d7bc78e`
  (`f7613c2~1`) and runs `--process --samples 1 --iterations 40` ten times per side, the order turning.
- The dispatcher session (`Outbox.Gates`, `OUTBOX_GATES_BASE_ROOT`) cannot build against `d7bc78e`: its project
  references `Princz.Outbox.Persistence.EFCore`, which does not exist there. needs: a build property that leaves the
  stall arm and that reference out, for bases older than the package split.

**Host and duration.** Workstation: `bdn` about 30 minutes, `u12` about 30 minutes.

**Record.** The BenchmarkDotNet tables; each side's `AllocatedBytesPerOperation` of the `Princz` row per payload.

**Decision rule.** The head's lowest sample per batch is below the base's by at least 400 B at batch 100 with the two
sides' ranges apart: U12 measured, the release note gets the figure. Not lower: the reuse is checked for a path that
still allocates.

**Decides.** U12's record.

### C5. The AMQP 1.0 message build before the shared header

**Question.** U6 has absolute numbers only (`Build` 920 B text id, 792 B uuid id); the base is `df3522e` (`aad4fe8~1`).

**Commands** (workstation, Docker stopped):

```bash
git fetch --unshallow origin 2> /dev/null || true
git grep -l 'class Amqp10MessageBenchmark' df3522e -- Princz.Outbox.Benchmark || echo "no such class at the base: U6 keeps no before value"
git worktree add --detach ~/outbox-base-df3522e df3522e
(cd ~/outbox-base-df3522e && dotnet run -c Release --project Princz.Outbox.Benchmark -- --filter '*Amqp10MessageBenchmark*' --memory --artifacts $R/u6-base)
dotnet run -c Release --project Princz.Outbox.Benchmark -- --filter '*Amqp10MessageBenchmark*' --memory --artifacts $R/u6-head
```

**Host and duration.** Workstation, about 20 minutes. `df3522e` is not in this session's clone, so the presence of the
class was not checked.

**Decision rule.** Allocation is exact here: the head's `Build` at or below the base's closes U6; above it by more than
1% reopens the shared header.

**Decides.** U6's before value.

### C6. N24 `LargeBetween`

**Question.** U4's fix (a small alternate array survives a message over 16 KiB), with the stream of 512, 32,768,
1,024 and 512 bytes; a dry run gave 8,597,504 B against Control's 8,800,256 B per 1,024 messages.

**Command.** `bash benchmarks/remaining-runs.sh micro` (workstation, plain shell, Docker stopped, `./results` moved
aside): N24, ten rounds, with the dispatcher session against `6c89de5`.

**Host and duration.** Workstation, about 1 hour.

**Decision rule.** `Alternate` allocates less than `Control` on `LargeBetween` in every round: U4's fix is measured.
The second array's default needs more (options.md: GC pauses and heap size under a Kafka workload), not this run.

**Decides.** U4's record.

### C7. Items with no harness

| Item | What would measure it (needs) | Host | Decision rule |
|---|---|---|---|
| `ChargeUnavailableAfter` | B9's `--stall batch` plus a `--charge-after <s>` option setting it: time until messages are charged, retries and dead letters per stall length | VPS | Documented only; the default (null) stays unless a stall of the documented length dead-letters messages |
| The Wolverine publisher's closure per send (about 100 B by estimate) | A micro class: the current closure against a static callback with state; allocation per send | Workstation | More than 64 B per send and a static form that passes `WolverineSendMetadataTests`: change it; otherwise accept |
| Nested saves with EF (R-4) | A BenchmarkDotNet class: an EF save with an interceptor that saves again, on the head and on the commit before R-4's fix; allocation of a normal save | Workstation | A normal save allocates the same within 1% (the release note says normal saves do not change): close the item |

The 1 MiB slab fix has its first number from A5's rows at 1,048,576 B.

### C8. One end-to-end lane pair under server GC (added 2026-12-02)

**Question.** Nothing has run under server GC (11-27:802), and ASP.NET hosts default to it; epyc10 and E3 ran
workstation concurrent GC. Does the ranking of the allocation-only items change when the host runs server GC, and with
DATAS off? (Open-changes S13; review O6 asks the owner for the production GC mode.)

**Commands.** The same rows three times per round, in turns, ten rounds:

```bash
OUTBOX_COMPARISON_LIBRARIES=PrinczDispatcher-p16-delete,Wolverine-native-pass dotnet $CMP --broker --samples 5 --iterations 20 --output $R/c8-wks-$n
DOTNET_gcServer=1 OUTBOX_COMPARISON_LIBRARIES=PrinczDispatcher-p16-delete,Wolverine-native-pass dotnet $CMP --broker --samples 5 --iterations 20 --output $R/c8-svr-$n
DOTNET_gcServer=1 DOTNET_GCDynamicAdaptationMode=0 OUTBOX_COMPARISON_LIBRARIES=PrinczDispatcher-p16-delete,Wolverine-native-pass dotnet $CMP --broker --samples 5 --iterations 20 --output $R/c8-svr-nodatas-$n
```

If the owner says production runs server GC, add the same three settings to B16's two rows and to P01.

**Host and duration.** The quiet Linux host. About 1 hour.

**Record.** `samples.json` (msg/s, bytes per message, GC counts and pause where recorded) per setting.

**Decision rule.** If server GC moves either row's msg/s by more than the threshold, the allocation-only items are
ranked by the setting production uses; if not, they keep their ranking by bytes.

**Decides.** How allocation-only items rank, and whether the time gates need a server-GC column.

### C9. The 0.1.1 packages (added 2026-12-02)

**Question.** Do the release packs carry exact sibling dependencies, the shared metadata and ObjectPool 10.0.0, and does
a mixed-version install fail at restore? (Open-changes S1.) Not a time measurement.

**Commands.**

1. PK1: `bash ci/pack-release.sh 0.1.1 /tmp/pk1`, then for each `/tmp/pk1/*.nupkg`:
   `unzip -p "$p" '*.nuspec' | grep -E '<(authors|license|readme|description)|<dependency'`. Done once on the shared VM
   on 2026-12-02: exit 0, 14 nupkg and 14 snupkg, every sibling `[0.1.1]`.
2. PK2: in an empty console project, reference `Princz.Outbox.Transport.RabbitMq` 0.1.1 (the PK1 folder as a local
   source) and `Princz.Outbox` 0.1.0 (nuget.org), then `dotnet restore`. Not run yet.

**Host and duration.** Any Linux host with the .NET 10 SDK and unzip. About 15 minutes.

**Decision rule.** PK1 passes and PK2 fails with NU1608 or NU1107: `publish-nuget.yml` may run for 0.1.1 (after the owner's
license and `RepositoryUrl` decisions). Check also that `dotnet nuget push "*.nupkg"` pushes the `.snupkg` files.

**Decides.** That the 0.1.1 pack is right.

### C10. AMQP 1.0 `CreateAsync` for a missing exchange on Windows (added 2026-12-02)

**Question.** The original `Create_ForAMissingExchange_Throws` failed about 3 in 10 times on the owner's desktop
(Docker Desktop). The fix of 2026-12-02 was reproduced and checked on Linux through a slow proxy. Is it gone there?
(Open-changes S8.)

**Command.** `dotnet test Princz.Outbox.Test -c Release --filter
"FullyQualifiedName~RabbitMqAmqp10OutboxPublisherTests.Create_"`, ten times.

**Host and duration.** The owner's Windows desktop with Docker Desktop. About 15 minutes.

**Decision rule.** 0 failures in 10: closed. Any failure: the check's assumption (the broker writes the detach before
the management answer) does not hold there; reopen.

**Decides.** S8's record.

## 4. One evening on the Windows workstation

Items decided by allocation or by counts that the host's speed does not move. Times printed by these runs are leads.

| # | Shell | Command | Item | Duration |
|---:|---|---|---|---|
| 1 | plain, Docker stopped (`wsl --shutdown`) | `bash benchmarks/remaining-runs.sh prepare` | all | 10 min |
| 2 | plain, Docker stopped | `bash benchmarks/remaining-runs.sh micro` | C6 | 1 h |
| 3 | plain, Docker stopped | `bash benchmarks/remaining-runs.sh bdn` | C4 | 30 min |
| 4 | plain, Docker stopped | the C5 commands | C5 | 20 min |
| 5 | pinned, Docker Desktop started | `bash benchmarks/remaining-runs.sh e2stall` | B9 | 1 h |
| 6 | pinned | `bash benchmarks/remaining-runs.sh e3batch` | A3 | 45 min |
| 7 | pinned | `bash benchmarks/remaining-runs.sh e5pin` | B11 | 4 h |
| 8 | pinned | `bash benchmarks/remaining-runs.sh u12` | C4 | 30 min |
| 9 | pinned, once the fixes exist | the B12a and B12b commands | B12 | 30 min each |
| 10 | plain, Docker stopped | the B14 commands (added 2026-12-02) | B14 | 30 min |
| 11 | pinned | the B18 commands (added 2026-12-02) | B18 | 40 min |
| 12 | pinned | C10, ten test runs (added 2026-12-02) | C10 | 15 min |

About 8 hours 15 minutes without steps 9 to 12 (2026-12-02: step 7 now runs both completion modes and both claims,
about 4 hours instead of 1; see B11). `$RESULTS/timeline.txt` gets each block's start and end. Copy
`~/results/remaining` and the E5 results folders to the analysis machine afterwards.

## 5. One day on a quiet Linux VPS

Time gates, in this order; the daytime part is about 9 hours 30 minutes and the E12 run takes the night.

| # | Command | Item | Duration |
|---:|---|---|---|
| 1 | Section 2.2 (packages, clone, base worktree, netem image, `host.sh check`) | all | 45 min |
| 2 | `HOST_CLASS=dedicated bash benchmarks/remaining-runs.sh o1` | A1, A8 | 40 min |
| 3 | A1 steps 2 and 3 (three modes; WAL per statement) | A1 | 25 min |
| 4 | `bash benchmarks/remaining-runs.sh capacity` | B10 | 15 min |
| 5 | The C1 commands (`run-ci.sh` twice, `compare_results.py`) | C1 | 2 h |
| 6 | The A5 commands (E16 twice, the four rows at 256 KiB and 1 MiB twice) | A5 | 30 min |
| 7 | The A4 commands (netem 1 ms and 2 ms on PostgreSQL, ten chain runs each) | A4 | 1 h |
| 8 | The A2 commands of today (local and 1 ms, captures, one profile) | A2 | 45 min |
| 9 | The B13 commands | B13 | 30 min |
| 10 | The C2 commands (E17 plain and with the slow neighbour) | C2 | 1 h 30 min |
| 11 | Optional: the A3 throughput pairs (`PrinczDispatcher-p64` against `-p64-batch`) | A3 | 30 min |
| 12 | Overnight: the A6 and A7 E12 run at 5-minute checkpoints (`--dry-run` first) | A6, A7 | 5 h 10 min |
| 13 | A second night, optional: the E12 partitioning run | A7 | 1 h 30 min |

Run `bash benchmarks/Outbox.Gates/host.sh check` before steps 2, 5 and 12 and keep the output with the results; a run
with steal above 1% is read with the `shared` threshold. Once the harness work of section 6 exists, B9's lane stall
(20 minutes), B10's micro class (1 hour), A2's grid (1 hour) and A1's E4 arms and payload sizes (1 hour 45 minutes) fill
a second day.

(Added 2026-12-02.) The harness work for B9, B10 and A1 is built. The items added on 2026-12-02 that measure time, all
for the owner's quiet Linux host (review O1): B15 (1 h 50 min), B16 with the `aa` floor, A9 (1 h, after its `-linger5`
rows exist), A10 (3 h per mode, overnight), A11 (1 h), A12 (1 h 30 min), B17 (30 min), B19 (3 h), B20 (1 h), C8 (1 h),
and A1 step 6 (O3-DEL). N27's contended cases (B10) need a host with at least 17 cores. Together with the second day
above this is about three days; the owner orders them once the host is named.

## 6. Harness work before a measurement can run

| For | needs |
|---|---|
| A1 | Done 2026-12-02: `OUTBOX_COMPARISON_STORAGE_PAYLOADS`; E4 arms `lib-mark`, `lib-delete`, `lib-inline` on `NpgsqlPooledOutboxStore`; `Arm("head", "Princz-delete")` and `PrinczDispatcher-p16-delete` in `gates.py` as the required O3 rows |
| A2 | First the p16/p64 plateau check (no harness work). Then: publishers lane: channel count per row, parallelism 256, a publisher connection of its own and one per channel, a second queue, per-message confirm latency and CPU per message in `samples.json` |
| A6, A7 | E12: `L1-UF70` at `4kj`, `S-UF` at 1k and 4kj in the standard matrix, a 2 KiB payload, a cell filter for retries, ConcurrentBatches and writer |
| A8 | A definition and a harness for O-5's 128 KiB memory check (A12 needs it too for peak payload memory) |
| A9 | A Confluent `-linger5` row in the publishers and broker lanes; the lanes' Limitations and boundary texts still say the plain Confluent rows linger 5 ms |
| B9 | Done 2026-12-02: `--stall batch`, `--publish-timeout`, `--concurrent-batches`, `--completion`, outage and retry counts and backoff time in the JSON |
| B10 | Done 2026-12-02: `N27_SignalDuringRelayedDrain` and its `micro.py` entries |
| B11 | Done 2026-12-02: E5 `--completion mark|delete|inline`. The `e5pin` block of `remaining-runs.sh` loops over `mark` and `delete` and both claims (follow-up, 2026-12-02) |
| B14 | Done 2026-12-02: `ControlAlternating` and `ThreadSlotAlternating`. Left: `counters.py` does not know a second control |
| B15 | A library build with `OwnSendLock` as the channel lock, for a lane row of option C |
| C4 | `Outbox.Gates`: a property that drops the stall arm and the EFCore reference, so the dispatcher session builds against `d7bc78e` |
| C7 | `--charge-after` on the stall arm; a micro class for the Wolverine closure; a BenchmarkDotNet class for the nested save |

## 7. Found while planning

- `gates.py run` reads `/proc/stat`, so it runs on Linux only; the `o1` block refuses other systems.
- The Gates README's noise table names `BENCHMARK_HARNESS_CPUS`; `gates.py` and `host.sh` use `GATES_HARNESS_CPUS`.
- `gates.py report` exits 2 on a run of the storage step alone, because the O3 producer, endtoend and inbox items are
  then not measured. The `o1` block ignores the exit code; read the O1 and R3 lines.
- E3's default `--budget-minutes 14` can stop it after four repetitions, which `gates.py experiments` reports as not
  measured; the `e3batch` block passes 60.
- E12's `--arms` and `--payloads` filter the profile's matrix, so a cell that the matrix lacks is not run, and the
  matrix adds retry, ConcurrentBatches and writer variants of L1-U and S-U at some sizes. Run `--dry-run` before a
  long run.
- The publishers lane's RabbitMQ.Client rows publish on the consumer's connection (H5 of A2), the AMQP 1.0 rows on
  their own.
