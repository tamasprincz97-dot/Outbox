# Performance ideas in detail, 2026-12-22

This page describes the open performance ideas so that someone who did not follow the work can judge them, run them or
reject them. One run is ready to start: C (EF inbox pooling). The owner dropped run B (`ClaimWithSave` on disk) on
2026-12-24; the option stays. Both are in [performance-plan-2026-12-22.md](performance-plan-2026-12-22.md), beside run A,
which should not start now. Older
open items are in [remaining-ideas.md](remaining-ideas.md).

Code was read at `bd20ce8` plus the changes on this branch. Numbers keep their source. "Estimated" means that nobody has
measured the figure.

**In short**

1. **On a slow disk a producer transaction waits for about two WAL syncs, however large the inbox groups are.** In a
   model of the commits with inbox groups of 2 or more, everything the inbox does costs a producer transaction 0.3 ms at
   0.7 ms per sync and 0.04 ms at 2 ms. So larger inbox groups, asynchronous inbox commits and `commit_delay` do not
   help the producers, and run A is not worth its 50 minutes now ([the model](#what-a-model-of-the-commits-shows)).
2. **`CommitWithInsert` is the largest saving in that transaction that repeated.** It exists and is off by default: 0.25
   to 0.8 ms less in 14 of 14 recorded pairs in memory, and on disk 0.14 to 0.27 ms less in three pairs with 4 producers
   but mixed in five pairs with 8 ([21](#21-commitwithinsert-where-a-retry-is-safe)). `lz4` saves 0.1 ms with the syncs
   included ([7](#7-lz4-for-the-payload-column)).
3. **Five rounds on the test disk can show a difference of 1 ms in the mean transaction, not of 0.2 ms**
   ([3](#3-rules-that-can-decide)). In the model, a server in memory with a fixed sync time showed 0.1 ms;
   `benchmarks/compose.syncdelay.yml` gives the harness such a server ([17](#17-a-test-server-with-a-fixed-sync-cost)).
4. At 3,000 events/s and with the default retention, the measured storage sizes for 8 KB messages imply roughly 11 to 22 hours on a 1 TB disk
   ([13](#13-retention-and-completion-at-the-target-rate)), and before 0.2.0 every pass of the inbox purge was slower
   than the last until a vacuum ran ([14](#14-the-inbox-purge-at-the-target-rate)).
5. The recipes now include consumer settings and dispatcher wakeups. In E7, a standalone dispatcher with the default
   poll had an end-to-end p50 of 2.5 s. LISTEN/NOTIFY brought it to 4.5 ms
   ([10](#10-consumer-settings-that-decide-the-throughput)).

## The target, in parts

The measure is messages per second from the producer's business commit to the first line of the consumer's business
code. The target is 3,000 events/s with p99 under 100 ms on a disk with durable commits. A run can miss it in three
ways, and they need different ideas:

| Part | Condition | State on the disk host |
|---|---|---|
| Admission | 3,000/s accepted without dropped offers | The control missed in 30 of 41 recorded rounds, each time with dropped offers. In the phase that also ran a longer producer queue (`queue2048`) it missed in 4 of 5, and the longer queue dropped nothing in 5 of 5 |
| Wait before the commit | p99 up to 100 ms from offer to commit, and no dropped events (owner, 2026-12-24) | The screen used here sets no bound. The raw JSON of newer runs also has `durableScreen`: p99 from the offer to the inbox's commit and to the acknowledgement under 100 ms, without drops. With `queue2048` the median p99 of that wait was 356 ms, and 1,238 ms in one round. So `queue2048` misses this limit, although it dropped nothing |
| Commit to handler | p99 under 100 ms | Met in every `queue2048` round, median 53.6 ms |

So the target is met or missed depending on whether the wait before the commit counts. **Decided 2026-12-24**
([decision 1](#decisions-that-only-the-owner-can-make)): the 100 ms run from the producer's commit to the handler, and
the wait before the commit has a separate limit: p99 up to 100 ms and no dropped events. In these runs 16 producers met
the wait limit in 4 of 5 rounds, and both limits in 3 of 5. The control (4 producers), the control with a queue of 2,048,
and 8 producers each met the wait limit in 1 of 5 ([data](data/tail-2026-12-23/producer.csv)). So on the test disk neither
a longer queue nor 8 producers helped, 16 producers came near, and no setting met the limit in every round.

Offers are dropped because the harness has only 4 producers that each run one transaction at a time, and they are busy
about 75% of the time. With 16 producers the median p99 from offer to commit was 40 ms instead of 671 ms, but only 3 of
5 rounds met the target, and in one that missed it p99 from commit to handler reached 0.8 s for half of the window.
Eight producers met the target as rarely as four, in 1 of 5 rounds, and their median p99 from commit to handler was 534
ms against 56 ms. The cause is not known. Sources: [quiet session](quiet-session-wsl-2026-12-07.md).

All of these runs lasted 60 seconds on a nearly empty database, without a checkpoint, a purge or an aged table. They say
nothing about a day at that rate. Ideas 12 to 15 do.

## How to read an idea

- **Today** says what the code or the database does now.
- **Change** is the smallest version that would show the effect.
- **Expected** gives the effect, with its evidence.
- **Risk** covers delivery guarantees first, then cost.
- **Settle** names the measurement and the rule that decides, fixed before the run.

Allocation counts on any host. Time and rate count only on a quiet Linux host.

| Word | Meaning |
|---|---|
| Harness | `benchmarks/Outbox.EndToEnd`: producers, dispatcher, RabbitMQ, consumer and inbox in one benchmark |
| Disk host, test host | Ubuntu in WSL 2 on one workstation. Its disk is virtual |
| Arm, round | One configuration in a comparison; one pass over all arms in shuffled order |
| Offer | An event that the harness schedules. It is dropped when the producer queue is full |
| Screen | The pass condition of a run: no dropped offers, no growing backlog, p99 under 100 ms in both halves |
| Marker | The inbox row that records a message as processed |
| Cap, worker | The largest inbox group allowed; one consumer loop that handles one group at a time |
| Control | 4 producers with 5 events per transaction, 4 dispatcher batches, 8 inbox workers, cap 4. The command below writes one business row per message; run A writes one insert per group, so do not compare the two |
| `writeTransactions` | Transactions that got an id, so they wrote or locked something. `commits` also counts Npgsql's session resets |
| `producerTransactionMeanMs` | The mean time from opening the producer's unit of work to its commit, without the wait in the queue |
| `inboxMeanGroup` | The group size that was reached, which can be far below the cap |
| `ClaimWithSave`, `CommitWithInsert` | Options that save a round trip: the dispatcher's save also claims the next batch; the producer's insert also commits |
| `DeleteMessage` | A completion mode: the message is deleted after the publish instead of marked as processed |
| Split layout, Copy writer | A [storage layout](../storage-layouts.md) with two outbox tables; a producer option that inserts with `COPY` |
| Run A, B, C | The three registered runs in the [plan](performance-plan-2026-12-22.md#runs-for-a-quiet-host) |
| E2 to E23 | Scripts in `benchmarks/Experiments` |

This runs the control for five rounds on a host where the benchmark services may use the disk. Start it in the
repository root. It replaces the benchmark's `pg` container before every run, because later runs on the same server
start from a different state. On disk the data directory stays, so only the server process and its cache are new.

```powershell
$env:DOTNET_gcServer = '1'             # production uses Server GC, see idea 18
$env:PG_TRACK_WAL_IO_TIMING = 'on'     # without it the time per sync is reported as zero
$compose = '-f', "$PWD/benchmarks/compose.yml"
$fresh = {
    docker compose @compose up -d --force-recreate --wait pg
    do { Start-Sleep 1; docker exec outbox-comparisons-pg pg_isready -h 127.0.0.1 } while ($LASTEXITCODE)
    docker exec outbox-comparisons-pg vacuumdb -U postgres --all --analyze-only --quiet
    docker exec outbox-comparisons-pg psql -U postgres -c CHECKPOINT
    Start-Sleep 2
}
& $fresh
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile RabbitBatching -OfferedRate 3000 -InboxWorkers 8 -InboxCap 4 -DispatcherBatches 4 -ProducerBatch 5 -WindowSeconds 60 -P99BudgetMs 100 -Rounds 5 -BeforeEachCase $fresh
```

For the server in memory, add `$compose += '-f', "$PWD/benchmarks/compose.tmpfs.yml"` before `& $fresh`, and add
`-InMemoryDiagnostic` to the last command. Without it the script refuses the server. Repeat a round that `summary.csv`
marks as disturbed.

## Three facts behind the ranking

1. **On this disk the limit at 3,000/s is the time of a WAL sync.** There are about 760 syncs per second at about 1.08
   ms each, so the WAL is busy about 80% of the time. Without sync cost the target holds in 5 of 5 rounds. The 12 of 142
   recorded runs with a p99 under 20 ms (the fast runs) made more syncs than the others: about 970 per second at 0.79 ms
   against 800 at 1.0 ms
   ([quiet session](quiet-session-wsl-2026-12-07.md#7-two-groups-at-3000-and-the-tuning-phase-pairs)). So a cheaper sync
   helps. Fewer commits hardly do, because all commits that wait share the next sync.
2. **The inbox makes about 60 to 70% of the commits that write**, the producer most of the rest and the dispatcher 2 to
   14%. That holds for 5 events per producer transaction. With one event per transaction the producer makes most of
   them.
3. **The payload decides the WAL volume.** With 8 KB of random text the outbox insert is about 90% of the WAL, and the
   payload alone about 81% ([matrix results](e2e-matrix-results-2026-12-04.md)). With 8 KB of JSON the insert writes
   about 4 KB instead of 9 KB. Everything except the insert is about 1 KB per message, before any purge.

### What a model of the commits shows

E21 replays only the commits of 3,000 events/s with `pgbench`: 4 producers with five 8 KB rows per transaction, beside
inbox transactions of different sizes. It contains no library code, broker or dispatcher. The first column ran on the
disk host, whose sync took 0.70 ms. For the others the data was in memory and a sync did nothing but wait, so its time
is exact. The recorded runs had 1.08 ms. Rounds of 3 seconds, two on disk, eight at 1.08 ms, three at 1.98 ms:

| Producer transaction p50, ms | 0.70 ms per sync | 1.08 ms | 1.98 ms |
|---|---:|---:|---:|
| Producers only | 1.47 to 1.55 | 2.04 to 2.20 | 4.00 to 4.01 |
| Inbox groups of 2 | 1.76 to 1.79 | 2.30 to 2.39 | 4.04 to 4.06 |
| Inbox groups of 8 | 1.52 to 1.62 | 2.21 to 2.24 | 4.01 to 4.04 |
| Groups of 2, inbox commits asynchronous | 1.46 to 1.53 | 2.05 to 2.18 | 4.00 to 4.02 |
| Groups of 2, `commit_delay` 300 µs, `commit_siblings` 1 | 2.04 to 2.11 | 2.80 to 2.88 | 4.78 to 4.83 |

- A commit waits for the sync that is running and then for its own, so the transaction takes about two syncs. Everyone
  who waits shares the second one. In the harness about 2.1 ms of other work comes on top (idea 2). At 1.98 ms, groups
  of 2 put 4.3 commits into each sync, groups of 8 only 2.1.
- The slower the disk, the less the inbox costs the producers. The disks that miss the target are the slow ones.
- `commit_delay` makes producers slower at every sync time.

Two limits. In memory the bytes written cost nothing, so the model says nothing about a disk whose bandwidth is full.
And the disk of the test host has a slow state: in one session every arm changed after about a minute to 1.2 to 1.9 ms
per sync with p99 up to 100 ms, and nothing in the workload had changed. A checkpoint alone did not cause it. To look
for the cause, run `benchmarks/Experiments/e21-commit-traffic/run.sh series 300` on that host and compare the time per
sync with the device's flush time when the state changes. That matters only for runs that must decide on this disk.

## Overview

"Main measure" says whether the idea can move the target. Rank is the order in which to spend time: first what costs
little or needs no run.

Ideas 2, 17, 21 and 22 wait for idea 1. If the production disk is fast enough, the target does not need them.
[Decision 1](#decisions-that-only-the-owner-can-make) is made: the wait does not count toward the 100 ms, but
it has its own limit of p99 up to 100 ms with no dropped events. A producer queue of 2,048 does not meet that limit on
the test disk (median p99 356 ms), so a longer queue alone is not a way around these ideas. Run C is not
ranked: it is ready, needs about half an hour on a quiet host, and is not expected to move the target. Run B was
dropped.

| Rank | Idea | Main measure | Needs | Effort |
|---:|---|---|---|---|
| 1 | [1. The production disk, and who shares it](#1-the-production-disk-and-who-shares-it) | Decides whether the disk is a problem at all | Four answers and one command | Minutes |
| 2 | [18. Server GC in every run](#18-server-gc-in-every-run) | Validity of every later run | One variable | Minutes |
| Done | [10. Consumer settings](#10-consumer-settings-that-decide-the-throughput) | Yes, for readers who copy them | Documentation | Hours |
| Done | [13. Retention and completion](#13-retention-and-completion-at-the-target-rate) | Holding the rate | A guide section | Hours |
| Done | [14. The inbox purge](#14-the-inbox-purge-at-the-target-rate) | Holding the rate | A small code change and a test | Hours |
| 6 | [7. `lz4` for the payload](#7-lz4-for-the-payload-column) | 0.1 ms per producer transaction, JSON only; server CPU | Done: new and existing databases (owner, 2026-12-24) | A migration |
| 7 | [2. What slow producer transactions wait for](#2-what-slow-producer-transactions-wait-for) | Diagnosis of the dropped offers | One run on disk; the sampler exists | An hour |
| 8 | [17. A test server with a fixed sync cost](#17-a-test-server-with-a-fixed-sync-cost) | Needed for ideas 21 and 22 | A compose file and a build script, five runs | Hours |
| 9 | [21. `CommitWithInsert` where a retry is safe](#21-commitwithinsert-where-a-retry-is-safe) | 0.25 to 0.8 ms per producer transaction, in memory | Ten pairs | A day |
| 10 | [22. Two RabbitMQ publisher settings](#22-two-rabbitmq-publisher-settings) | A lead: 6 to 10 ms less p99 at 6,000/s in memory | Ten pairs each | An hour |
| Done | [16. Metrics for the consumer side](#16-metrics-for-the-consumer-side) | Makes it visible | Code | A day |
| 12 | [15. Recovery after an outage](#15-recovery-after-an-outage) | Holding the rate | E2 with three options | Hours |
| 13 | [12. WAL size and checkpoints](#12-wal-size-and-checkpoints) | Holding the rate | Two runs of 5 minutes | Hours |
| 14 | [8. EF Core: pooled contexts and groups](#8-ef-core-pooled-contexts-and-groups) | Allocation, commits | Three commands | An hour |
| 15 | [9. Prepared statements](#9-prepared-statements-for-ef-and-handler-sql) | Server CPU | E18 | An hour |
| 16 | [11. One statement per handler](#11-claim-and-business-write-in-one-statement) | Only with a remote database | A guide section | Hours |
| Done | [19. Small allocation changes](#19-small-allocation-changes) | No | A benchmark each | Hours |
| 18 | [20. AMQP 1.0 client buffers](#20-amqp-10-client-buffers) | No | Two upstream reports | Hours |
| Parked | [4. Larger inbox groups](#4-larger-inbox-groups) | Groups are needed at 3,000/s with 8 workers; three rounds showed no gain from a cap above 4 | Nothing now | None |
| Done | [3. Rules that can decide](#3-rules-that-can-decide) | Shows what a run on disk can find | | |

Ideas 5 and 6 were [rejected](#considered-and-rejected).

## Before anything else

### 1. The production disk, and who shares it

**Today.** The 41 recorded control rounds on disk come from one virtual disk whose idle `fdatasync` takes 0.63 ms. The
guide says "measure your own commit rate" and gives no number.

**Status 2026-12-24.** Production will be the owner's own Linux server. Its disk is still to be measured with
`pg_test_fsync` (question 1).

**Change.** Answer four questions about production.

1. How fast is the disk? On a production-class host, put Docker's data on the disk that would hold the WAL, start `pg`
   as above and run
   `docker exec -u postgres outbox-comparisons-pg pg_test_fsync -s 3 -f /var/lib/postgresql/data/fsync.tmp`. Read the
   `fdatasync` line for one 8 kB write. The control always uses this container. A single run of the harness without
   `run-matrix.ps1` can use another disposable server through `OUTBOX_COMPARISON_CONNECTION`.
2. How many producer transactions run at the same time, and how many events does each write? The harness has 4 with 5
   events each. With one event each, even 16 producers missed the target in 5 of 5 rounds.
3. Do producer and consumer share a PostgreSQL server? Services that need a broker between them often do not.
4. How large is a stored message, and is it JSON? The figures in ideas 7, 12 and 13 are for 8 KB. At 3 KB of JSON `lz4`
   saves a quarter as much per row, and below about 4.5 KB `DeleteMessage` also completes faster than marking
   ([README](../../README.md#completion-mode)).

**Expected.** The fast runs on the test host had 0.79 ms per sync under load. A sync under load took 1.7 times its idle
time there, so about 2,100 `fdatasync` per second may be enough. Only a run can tell. The shared server matters little
for the producer's transaction, at most 0.3 ms in the model. It matters for the WAL volume and for how soon a freeze
comes (idea 13).

**Risk.** None. Do not reach the number by turning off the drive's write-cache flushing: that loses acknowledged
commits.

**Settle.** Above about 2,100 per second, run five rounds of the control on that host, with the answers to question 2 as
`-Producers` and `-ProducerBatch` (1, 3, 5 or 10). If all five meet the target, the disk is not the problem, and what
remains is holding the rate: ideas 12 to 15. One round is not enough: on the test disk 27% of single rounds passed by
chance. Otherwise continue with idea 2 if offers were dropped. If p99 from commit to handler missed, as with 8
producers, first compare `producerCommitAtMs`, `brokerReceivedAtMs` and `firstHandlerAtMs` per message in the raw JSON:
they show whether the wait is before or after the broker.

### 2. What slow producer transactions wait for

**Today.** The average is explained. Without sync cost a producer transaction takes about 2.1 ms on average; two syncs
of 1.08 ms make it 4.3 ms, and the 41 recorded control rounds had a median of 4.6 ms. The stalls are not explained. In
one phase, the three control rounds that dropped offers had single transactions of 339 to 642 ms. One round with larger
buffers missed at the highest load without any transaction over 73 ms, so a high average can be enough.

**Change.** Reuse the loop of `PgDiagnostics.ActivitySampler` in `benchmarks/Experiments/Shared` with a new query.
Today's query returns totals and filters by application name, but in the harness all roles share one pool without a
name. So tell the roles apart by the table they have locked: join `pg_locks` on `pid`. A backend with a lock on
`bench_producer` is a producer, one with a lock on `outbox.inbox_messages` is an inbox worker. The locks are held until
the commit is flushed, so the wait for the sync is counted too. Group by role, wait event and whether the transaction is
older than 50 ms (`clock_timestamp() - xact_start`). Add the WAL counters per second to the run's report, so that a
change of the disk's state is visible. In the harness this needs an option in `Settings.cs` that is off by default, a
matching parameter in `run-matrix.ps1`, the start of the sampler in `MeasureAsync` (`Program.cs`) and the WAL counters
in the timeline of `BenchmarkReport.cs`. Write the samples to a CSV file beside the run's JSON.

**Expected.** No gain by itself. Follow the largest row among the samples from transactions older than 50 ms; if two are
within 10 points, follow both:

| Producers mostly wait for | Then |
|---|---|
| `IO:WalSync`, `IO:WalWrite`, or `LWLock:WALWrite` (another backend's flush) | The disk stalls. Nothing in the library helps: a faster disk, or find the cause of the slow state |
| `IO:WalInitWrite`, `IO:WalInitSync` | New WAL segments are created during the run: idea 12 |
| `IO:DataFileExtend`, `Lock:extend` | The table's growth, not commits |
| `idle in transaction` | The client: thread pool, GC or the harness itself. Ideas 18 and 21 |
| None (running) | Server CPU. Ideas 7 and 9 lower it in production, but not in this harness |

**Risk.** The sampler adds load: 100 queries per second at an interval of 10 ms (its default is 5 ms), and its wait loop
keeps one core busy, so replace that loop with a delay. Use it in a diagnostic run, not in one that decides. Keep the
connection pools as they are, because separate pools per role would change the control.

**Settle.** One control run on disk with at least one round that drops offers.

**Status, 2026-12-23.** The option exists as `--producer-diagnostics 1`, with stage times per producer transaction beside the
waits ([harness README](../../benchmarks/Outbox.EndToEnd/README.md#producer-stage-diagnostics-idea-2)). It uses a delay and
its own thread instead of the wait loop, and has no parameter in `run-matrix.ps1`: `producer-stages.sh` runs the pairs. The
run that settles the question is still open.

## A shorter producer transaction

### 7. `lz4` for the payload column

**Today.** PostgreSQL compresses a row above about 2 KB with `pglz`. For 8 KB JSON the insert takes 84.6 µs per row with
`pglz`, 32.0 µs with `lz4` and 35.2 µs without compression. The WAL per row is 3,987, 4,114 and 9,153 B
([E20](options.md#payload-column-compression)). The harness sends random text that does not compress, so no end-to-end
run shows a difference.

**Change.** `ALTER TABLE outbox.outbox_messages ALTER COLUMN content SET COMPRESSION lz4`, or `outbox_message_records`
in the Split layout. It affects new rows only. It was documented as an option until 2026-12-24. Giving it to new
databases changed `outbox.sql`, `outbox-split.sql` and `OutboxSchema.PostCreateSql`, in a `DO` block that keeps the
default when the server lacks lz4; the EF model cannot express that fallback. A new migration per layout switches
existing databases at their next upgrade, with the lock described under Risk.

**Expected.** In the model of the commits, with 1.08 ms per sync and five rows of 8 KB JSON, the producer's p50 was 2.36
to 2.40 ms with `pglz` and 2.27 to 2.29 ms with `lz4`, lower in 5 of 5 rounds (`run.sh lz4`). That is 0.1 ms, not the
0.26 ms that five rows save by themselves, because a commit that arrives earlier waits longer for the running sync. The
server also saves about 16% of one core at 3,000/s. The dispatcher reads 100 rows faster: 11.7 against 17.2 µs per row.

**Risk.** The statement needs an exclusive lock on the table. It is brief, but it waits behind open transactions and
everything else waits behind it, so set `lock_timeout`. It fails on a server built without lz4, so a default must fall
back to `pglz` there, and databases would then differ silently by age and server. Rows written with lz4 stay lz4 after
switching back. Two older pages advise against lz4: [a tuning note](session-data-2026-12-03/raw/readme-tuning.md) and
[the compression research](session-data-2026-12-03/research/compression.md). They looked at size, not at the insert.

**Settle.** Measured, and settled by the [owner decision](#decisions-that-only-the-owner-can-make) of 2026-12-24.

**Status.** Done. The owner decided on 2026-12-24 for new and existing databases. `OutboxSchema.PayloadCompressionSql`
is part of `PostCreateSql`, and a new migration per layout (`OutboxPayloadCompression`, `OutboxSplitPayloadCompression`)
switches existing databases, partitions included. On a server without lz4 it keeps the default. The `ALTER`s wait at
most 5 s in all for their locks, parent and partitions together; then the migration fails, is not recorded, and the next
deployment tries again. With `EnableRetryOnFailure()` that repeats at once: 7 attempts over about 92 s with its defaults.

### 8. EF Core: pooled contexts and groups

**Today.** A save through `AddDbContext` or `AddDbContextFactory` allocates 64.7 KB for one event, against 22 to 24 KB
with `AddPooledDbContextFactory` ([results](ef-2026-12-22.md)). On the inbox side the pooled factory saves 42 to 45 KB
per message, with one message per transaction. Both savings are the price of building a context.

**Change.** The application registers a pooled factory. For consumers there is a second way: groups, which pay for one
context per group. In a short check at 500/s a cap of 16 gave groups of only 1.4, so `ef-pairs.py` now has
`--inbox-linger-ms`, which lets a worker wait for its group to fill.

**Expected.** The pooled producer is measured and documented. For the inbox, the difference between the factories should
fall to about 11 KB per message in groups of 4 and 3 KB in groups of 16. Groups also remove commits; pooling does not.

**Risk.** A pooled context must not keep state of its own between uses. The library cannot check that, so it stays
opt-in.

**Settle.** Build the harness first (`dotnet build -c Release benchmarks/Outbox.EndToEnd`), because the script does not.
Set `OUTBOX_COMPARISON_CONNECTION` and `OUTBOX_COMPARISON_AMQP`, then make three calls, for groups of 1, 4 and 16 with
waits of 0, 60 and 300 ms. This is the last one:

```bash
python3 benchmarks/Outbox.EndToEnd/ef-pairs.py artifacts/ef-group-16 --rounds 2 --seconds 20 --rates 500 --producer-batch 5 --handlers tracked --inbox-batch 16 --inbox-linger-ms 300
```

The latency screen fails because of the wait. Compare only `cpu.allocatedBytesPerMessage`, which is already per message.
Use a run only if `inboxMeanGroup` came close to the cap (at least 3.5 and 14). The three calls check that the saving is
44 KB divided by `inboxMeanGroup`, within 2 KB in both rounds. If so, advise groups alone only where the mean group
really reaches about 9 (5 KB per message), and both otherwise. If not, advise groups alone only at a group size whose
measured saving is under 5 KB. Without a wait, groups on RabbitMQ at a steady rate rarely exceeded 5 messages. For a
consumer that cannot use groups, [run C](performance-plan-2026-12-22.md#runs-for-a-quiet-host) decides.

**Related.** `EFCoreOutboxUnitOfWork` could insert its outbox rows with the array insert instead of tracked entities,
about 2 KB per commit instead of 9.4 KB per row, for one more round trip. Item B18 of the
[measurement plan](measurement-plan-2026-12-02.md) has the rule. Add to it that the commit's p50 must not rise.
**Tried and undone:** with 1 to 5 events per commit it was 0.24 to 0.41 ms slower on loopback, because of the third
round trip.

### 9. Prepared statements for EF and handler SQL

**Today.** The library explicitly prepares selected statements. With Npgsql's default `Max Auto Prepare=0`, EF commands
and typical handler commands are parsed and planned on each execution.

**Change.** `Max Auto Prepare=20;Auto Prepare Min Usages=2` in the connection string. No library code.

**Expected.** Less server time per statement; no fewer round trips and no less WAL. The nearest figure is the claim with
`lockWaitTimeout`, 363 µs prepared against 505 µs unprepared, on a host that was not quiet
([results](inbox-lock-wait-2026-12-22.md)).

**Risk.** Verify prepared statement support in the deployed transaction-mode pooler and rerun after representative
schema changes. The lock-limited inbox claim deliberately skips explicit preparation. With automatic preparation
enabled, a planning failure can leave a half-prepared statement on that connection in Npgsql 10.0.3. Exercise a
table-lock timeout and subsequent reuse before recommending the setting for that data source.

**Settle.** The end-to-end harness has no EF producer. `benchmarks/Experiments/e18-ef-save/prepare.sh 6 1000 8192 one`
compares the two connection strings on one build in six alternating pairs, with one event through the interceptor per
save. Run it with `unit` as well if the recommendation should cover the EF unit of work. Recommend the setting for the
measured arm if save p50 falls in all six pairs (1 in 64 under a symmetric, independent null with no ties). Measure
handler SQL separately.

### 21. `CommitWithInsert` where a retry is safe

**Today.** A producer's save takes two round trips, the insert and `COMMIT`. `CommitWithInsert` sends both together. It
is [documented](../../README.md#commitwithinsert) and off by default, and the production checklist does not mention it.

**Change.** The test for a lost connection exists since 0.2.0: `NpgsqlRetryTests` cuts it while the insert waits for a
lock, and the row is committed later. Only if the rule below is met, name the option in the guide's "Performance choices and evidence" and
widen the README's row for it, which limits it to single-message saves over a network. No new library code.

**Expected.** The mean producer transaction, computed again from the recorded run files at 6,000/s in memory:

| Runs in memory | Pairs | Without, ms | With, ms | Saved, ms |
|---|---:|---:|---:|---:|
| 2026-12-09, producer phase, 8 producers | 5 | 2.86 to 3.13 | 2.41 to 2.67 | 0.43 to 0.52 |
| 2026-12-15, producer phase, 8 producers | 5 | 3.21 to 3.42 | 2.74 to 2.96 | 0.25 to 0.58 |
| Both days, tuning phase, 8 producers | 4 | 3.01 to 3.73 | 2.48 to 2.93 | 0.53 to 0.80 |

It was lower in all 14 pairs. None of them ran with the control's 4 producers. On disk three pairs with 4 producers at
3,000/s were lower too, by 0.14 to 0.27 ms, and five pairs with 8 producers went both ways. The disk hides part of the
gain, as with `lz4`. One figure went the other way: in the producer phase of 2026-12-15 the median p99 from commit to
handler was 53.6 ms against 47.1 ms. In the tuning phase of that day it was lower in 3 of 3 pairs
([results](wsl-inmemory-results-2026-12-15.md)).

`ClaimWithSave` showed more on disk, 0.7 to 3.1 ms in 3 of 3 pairs. Rounds vary there by more than that, so it can be
chance. In memory it changed nothing outside bursts, because only about 6% of the batches were full. Run B would have
tested it on disk; the owner dropped it on 2026-12-24.

**Risk.** A connection that is lost during `COMMIT` always leaves open whether the transaction committed. The option
widens that window to the whole insert, including any wait for a lock: the transaction may still commit after the caller
gave up. A caller that retries then writes its business change and its message twice. So it suits only producers whose
retry is safe, for example with a unique key. `NpgsqlRetryTests` covers that case
([guide, Retrying with the Npgsql writer](../guide.md#retrying-with-the-npgsql-writer)). The Copy writer rejects the
option and the EF Core writer ignores it; EF Core has `UseCommitWithInsert()` since 0.2.0.

**Settle.** On the server of idea 17: the control command with `-CompareOption commit-with-insert`, and `-Rounds 10` in
place of `-Rounds 5`. Recommend it if `producerTransactionMeanMs` is lower in at least 9 of 10 rounds and p99 from
commit to handler is higher in at most 7. Otherwise the result is "no advice", not "no gain".

## Consumers

### 10. Consumer settings that decide the throughput

**Done.** The guide, the integration recipes and the Shipping sample now set these. The defaults cost:

| Where | Setting and its default | Price |
|---|---|---|
| `InboxBatchConsumer` in the [guide](../guide.md) and [integrations](../integrations.md) | The MassTransit settings. The defaults in 8.5.12 are 10 messages, **one group at a time** and a wait of up to **1 second** | A group that does not fill waits 1 s. For scale: in the harness, without MassTransit, one worker drained a burst at 1,778/s, four at 4,962/s and eight at 6,366/s ([one Windows run each](e2e-performance-research-2026-12-04.md)) |
| `samples/Shipping.Consumer/Program.cs` | `SetConcurrencyLimit`, and a prefetch for more than one group. Its batch mode, off by default, sets the size, the 10 ms wait and a prefetch of at least one group | One group at a time |
| The RabbitMQ.Client consumer in the guide | `ConsumerDispatchConcurrency`, whose default is 1, and the prefetch count | The harness measured 531/s with one worker and 2,671/s with eight workers behind one callback. The client setting was outside that comparison |
| The group example in the guide | It sends one statement per delivery | 18 round trips for a group of 16 instead of 3 |
| "or one `SaveChangesAsync`" in the guide's group section | The inbox session saves when it commits. A handler that saves too adds a savepoint | Extra round trips per group |
| The standalone dispatcher in integrations | `AddOutboxListenNotify`, in the dispatcher **and in every producer process**. Without it the dispatcher finds new messages by polling every 5 s | p50 of 2,545 ms instead of 4.5 ms ([README](../../README.md#waking-the-dispatcher), Windows, small messages) |

**What the recipes show.** Documentation and one sample; no library code.

- MassTransit: a starting configuration of 16 messages, 10 ms and eight concurrent groups. In 8.5.12
  the endpoint raises prefetch to at least `MessageLimit × ConcurrencyLimit` (128 here). That product must stay
  within RabbitMQ's 16-bit prefetch field. The starting values came from the raw-client harness and need a MassTransit
  performance run. A failed group goes to the error queue after the endpoint exhausts its retries.
- Shipping sample: the same concurrency limit and automatic prefetch. With eight groups, the configured batch size
  is limited to 8,191.
- RabbitMQ.Client: a dispatch concurrency of 8 and a prefetch of 16, with what that costs: messages lose their
  order, the handler must be thread-safe, and acknowledgements share a channel.
- Group example: one `unnest` insert on `session.Transaction`, as `WriteInboxBusinessGroupAsync` in
  `benchmarks/Outbox.EndToEnd/Persistence.cs` does. The Shipping sample (`OrderPlacedConsumer.cs`) has the EF form.
- Group section: "or tracked entities, which the session saves when it commits".
- Standalone dispatcher: `AddOutboxListenNotify` in the recipe, and every producer process needs it too.
- Guarantees: which commits can be lost when an asynchronous standby is promoted, when synchronous replication
  protects confirmed commits, and how to reconcile and resend selected retained messages. See
  [Guarantees, ordering, tracing and correlation](../guide.md#guarantees-ordering-tracing-and-correlation).

**Risk.** Concurrency changes ordering, so the text must say so beside the setting.

**Settle.** Nothing to measure for the documentation. Compile the snippets.

### 4. Larger inbox groups

**Today.** The library processes the group it is given; it has no queue and no cap of its own. The harness, MassTransit
or the application forms the group. In the harness a group is whatever is queued when a worker becomes free, about 2.1
messages at 3,000/s with 8 workers and a cap of 4. More workers make groups smaller.

**Change.** Nothing in the library. A larger cap, and if needed a wait of a few milliseconds:

| Harness | MassTransit | RabbitMQ.Client, Kafka |
|---|---|---|
| Cap | `MessageLimit` | The application's list size |
| Wait | `TimeLimit` | The application's timer |
| Workers | `ConcurrencyLimit` | Consumer loops |
| | `PrefetchCount` of at least cap × workers | The same |

With a wait, a group fills to about `1 + rate × wait / workers`: about 8 for 4 workers and 10 ms at 3,000/s.

**Expected.** With 8 consumers, groups are needed at this rate, and the library's default is one message per
transaction. At a steady 3,000/s with one dispatcher batch, 8 consumers without groups reached 2,781/s with a p99 of 1.5
s; with groups of up to 16 they kept up with a p99 of 28 ms. Without groups, 16 consumers drained a burst at 3,970/s,
with one commit per message ([guide](../guide.md)). The rest of this idea is about going beyond a cap of 4.

A cap above 4 has shown no gain so far. With 8 workers, three rounds on disk at 3,000/s could not separate a cap of 16
from a cap of 4 (p99 52.0 and 50.5 ms, [quiet session](quiet-session-wsl-2026-12-07.md)). In a burst it was not
compared: 8 workers processed 2,448/s without groups and 6,366/s with a cap of 16, but a cap of 4 was not part of that
series. With a cap of 16, 4 workers processed 4,962/s ([research](e2e-performance-research-2026-12-04.md)). At 6,000/s
in memory both caps kept up, with p99 53.8 and 59.0 ms, and 16 made about 14% fewer syncs. Larger groups use fewer
transaction ids, so a freeze comes later. For the producers they bring 0.1 ms or less at the sync time of the recorded
runs. Start with 8 workers. The burst and guide figures come from a Windows workstation.

**Risk.** A message that always fails takes its whole group with it. MassTransit then moves the group to the error
queue, and a RabbitMQ delivery limit counts every redelivery against the good messages too: up to 15 of them with a cap
of 16. After a failed group, process its messages one at a time with `ProcessAsync`. Markers and row locks stay until
the commit. The wait delays the first message of a group by up to its full length, most visibly at a low rate.

**Settle.** Nothing now. Run A asked whether groups help the producers. The model says at most 0.1 ms, and five rounds
on disk cannot see that. If the consumer's capacity becomes the limit, compare worker counts and caps on the server of
idea 17.

### 11. Claim and business write in one statement

**Today.** A new message with one business statement makes three round trips: marker, business statement, commit.

**Change.** Nothing in the library. When the handler is one SQL statement, both fit in one statement with its own
transaction. The group form also saves commits:

```sql
WITH msg AS (
    SELECT DISTINCT ON (id) id, order_id
    FROM unnest($1::uuid[], $2::bigint[]) WITH ORDINALITY AS m (id, order_id, ord)
    ORDER BY id, ord
), claim AS (
    INSERT INTO outbox.inbox_messages (message_id, consumer_id)
    SELECT id, $3 FROM msg ORDER BY id
    ON CONFLICT (message_id, consumer_id) DO NOTHING
    RETURNING message_id
)
INSERT INTO shipments (message_id, order_id)
SELECT msg.id, msg.order_id FROM msg JOIN claim ON claim.message_id = msg.id;
```

`$3` is the consumer's id, `InboxConsumerId.Of(typeof(Handler))`.

**Expected.** One round trip instead of three, with the same commit. It matters when the database is on another machine.
On the disk host the sync costs more, and the single-message form still makes one commit per message.

**Risk.** Checked on PostgreSQL 17.11: a duplicate does nothing; a duplicate of an open message waits, then does nothing
if that one commits and does the work if it rolls back; a failing business insert leaves no marker; an id that appears
twice in a group is processed once. The handler cannot read before it writes. An `UPDATE` that matches no row still
commits the marker, so the recipe suits inserts. A wait for another consumer has no limit unless a command timeout or
`lock_timeout` is set. The library's metrics do not see these messages.

**Settle.** Two new arms in E19: marker, insert and commit through the library, and the one statement. Time both from
opening the connection to the completed commit; the arms that exist stop the clock before the commit and write no
business row. Use a database with a network round trip of at least 0.5 ms. Write the guide section if the p50 of the one
statement is lower by at least one round trip in 5 of 6 alternating rounds; otherwise drop the idea.

## Holding the rate for days

### 12. WAL size and checkpoints

**Today.** The harness marks checkpoints inside a timing window as a disturbance. PostgreSQL's default `max_wal_size`
is 1 GiB. Using E22 insert WAL alone at 3,000 messages/s and a threshold near 1 GiB / 1.9 gives roughly 21 seconds
for random text and 53 seconds for JSON. Including the whole-life WAL at the same rate gives roughly 10 and 25 seconds.
These are steady-rate estimates. Actual checkpoint intervals depend on segments, full-page images and other writes.

**Change.** The [production checklist](../../README.md#production-checklist) gives a sizing starting point:
1.9 times the WAL generated during a five-minute `checkpoint_timeout` at the default `checkpoint_completion_target`
of 0.9. Based on E22's whole-life WAL at 3,000 messages/s, that is about 32 GB (decimal) for random text or 13 GB for
JSON with `MarkProcessed`, and about half with `DeleteMessage`. Measure the whole database's WAL rate, including cleanup,
to choose a setting. Tune `min_wal_size` to retain reusable segments when generation dips.

**Expected.** Unknown for the real system. In the model, checkpoints caused by the default size left the time per sync
at 0.70 to 0.75 ms, doubled the bytes written, and made one transaction take 34 ms. That is a mild effect on a table
that only grows. A table that is also updated writes full page images after every checkpoint, and the model has none.

**Risk.** More WAL to replay after a crash, so a longer restart.

**Settle.** No rule; it gives the first number. Two runs of the control with `-WindowSeconds 300` and `-Rounds 1`, and
without `-BeforeEachCase`. The harness accepts at most 1,000,000 messages, so a run cannot be longer. `compose.yml` has
no variable for the WAL size, so set it by hand:

```powershell
$env:PG_CHECKPOINT_TIMEOUT = '2min'
docker compose -f benchmarks/compose.yml up -d --force-recreate --wait pg
do { Start-Sleep 1; docker exec outbox-comparisons-pg pg_isready -h 127.0.0.1 } while ($LASTEXITCODE)
docker exec outbox-comparisons-pg psql -U postgres -c "ALTER SYSTEM SET wal_keep_size = 0" -c "ALTER SYSTEM SET max_wal_size = '1GB'" -c "SELECT pg_reload_conf()"
```

The second run uses `'8GB'`. Afterwards run `ALTER SYSTEM RESET ALL`, then `Remove-Item Env:PG_CHECKPOINT_TIMEOUT`, and
recreate `pg`. Compare dropped offers and the longest transaction. The harness marks both runs as disturbed because of
the checkpoints, which is expected here.

### 13. Retention and completion at the target rate

**Done.** The guide section below exists. How long processed messages must be kept is not decided yet
([decision 3](#decisions-that-only-the-owner-can-make)).

**Today.** Nothing is deleted unless a host registers `AddOutboxCleanupService()`. With it, the defaults keep processed
messages for 7 days. At 3,000/s that is about 1.8 billion rows. E22 measured 8,715 B per stored random-text row,
4,293 B per JSON row and 135 B per inbox marker, including TOAST and indexes. Those sizes imply 15.8 TB of random
text or 7.8 TB of JSON after seven days. The outbox alone would fill a 1 TB disk in about 11 or 22 hours, respectively.
One consumer retaining its markers for 30 days would keep 7.8 billion markers, about 1 TB.
At 2,050 writing transactions per second, a relation's unfrozen XID age could grow by 200 million in about 27 hours.
PostgreSQL schedules anti-wraparound vacuum for individual relations as they reach their age threshold.

E22 counted the WAL of a message over its whole life, with 20,000 messages of 8 KB:

| Payload | Completion | Insert | Complete | Purge | Vacuum | Total, B |
|---|---|---:|---:|---:|---:|---:|
| JSON order lines | Mark, purge later | 3,586 | 270 | 3,473 | 165 | **7,495** |
| JSON order lines | Delete | 3,586 | 171 | 0 | 113 | **3,870** |
| Random text | Mark, purge later | 9,161 | 270 | 8,955 | 339 | **18,725** |
| Random text | Delete | 9,161 | 342 | 0 | 225 | **9,728** |

The purge after a checkpoint logs full-page images that include payload bytes. The [README](../../README.md#completion-mode)
reports both the completion cost (1.8 ms per 100 for mark, 2.6 ms for delete in the 8 KB test) and the E22 whole-life WAL.
E4 measured 4% less WAL with delete at 8 KB when the purge ran seconds after insert, before a checkpoint. E22 measured
about half the WAL when the mark-and-purge arm ran a checkpoint before purging. These counts apply to the measured
SingleTable workload and checkpoint sequence.

[E4](experiments-2026-11-08.md) also points to the latency. With marking, 8 KB messages at 1,000/s and a cleanup every
10 s, the producer stalled in 2 of 3 runs by up to 2.8 s, and the median p99 was 733 ms against 31.7 ms with delete (a
Windows host). So the purge may cost latency as well as WAL.

**Change.** [Retention at a high rate](../guide.md#retention-at-a-high-rate) gives the disk sizing formula and compares
shorter `ProcessedRetentionDuration`, `DeleteMessage` and partitioning. The README completion section links to it and
includes the E22 whole-life WAL measurements.

**Expected.** About half of the WAL per message with `DeleteMessage`. Partitions keep the history and drop an expired
day without WAL per row, as long as that day has no pending message and no unexpired dead letter.

**Risk.**

- Shorten only `ProcessedRetentionDuration`. The consumer's `InboxRetentionDuration` must stay at least as long as the
  producer's `FailedRetentionDuration`, or a replayed message is processed twice. To shrink the inbox, shorten the
  producer's setting first, then the consumer's to no less than that.
- `DeleteMessage` keeps no history, so published messages cannot be sent again after a consumer lost its last commits
  (idea 10). Its save is slower for messages stored out of line.
- Partitions are experimental and unmeasured. They can be enabled only on a new, empty database, there is no way back,
  and they do not cover the inbox. One dead letter, kept 30 days by default, or one pending message keeps its whole
  partition, and the rows of that partition are then purged one by one ([storage layouts](../storage-layouts.md)). A
  dead letter can also outlive `FailedRetentionDuration` there, because it stays until its partition passes
  `ProcessedRetentionDuration`. So keep the consumer's `InboxRetentionDuration` also at least as long as that setting
  plus one partition interval and one cleanup period.

**Settle.** E22 counted WAL for its payloads, layout and checkpoint sequence. Use those counts for sizing estimates.
The choice follows from the required history and performance on the deployed workload
([owner decision](#decisions-that-only-the-owner-can-make)).

### 14. The inbox purge at the target rate

**Before 0.2.0.** The outbox purge remembers where the last batch ended. The inbox purge did not. When PostgreSQL used
the index on `processed_on_utc`, every batch of 1,000 started at the oldest entry and walked over all entries that
earlier batches deleted, until a vacuum removed them.

E22, in memory, 3 million markers, with autovacuum and sequential scans turned off:

| Purge | Batches before it | ms per batch | Buffers per batch |
|---|---:|---:|---:|
| Library | 0 to 500 | 1.72 | 3,725 |
| Library | 500 to 1,000 | 2.11 | 5,092 |
| Library | 1,000 to 1,500 | 2.53 | 6,458 |
| Starting at the last deleted time | 1,500 to 2,000 | 1.54 | 3,015 |
| Library, after a vacuum | 2,000 to 2,100 | 1.51 | 3,190 |

Each 1,000 batches add about 0.8 ms to every later batch. At 3,000/s one day is 259,000 batches, and a cleanup pass
every 5 minutes has 900. With 30 days of markers, autovacuum by dead rows starts after about six days of deletes.
PostgreSQL 18 also starts it at 100 million dead rows, after about 9 hours, so there a pass stays under 75 s. The rest
of this paragraph is about older versions. Extended in a straight line, a pass takes about 190 s after a day without a
vacuum and exceeds its 5-minute interval after about 38 hours. On a shared server a forced freeze cleans the index
first. The first one comes after the 27 hours of idea 13, each later one after about 150 million transaction ids,
because a freeze leaves the newest 50 million unfrozen: about 20 hours. With fewer transactions it comes later: after
about 29 hours on a server of its own, 40 hours with groups of 8, 49 hours with groups of 16, and 4.6 days with a server
of its own and groups of 8. From hour 38 until then the purge falls behind, in the last case for about three days.

**Change.** In `InboxPurgeSql` (`OutboxStorageLayout.cs`) add `AND processed_on_utc >= $3 ORDER BY processed_on_utc` and
return the deleted times. `NpgsqlOutboxStore.PurgeAsync` passes the largest one to the next batch, as it does with the
id for the outbox. Leave the vacuum settings alone: each vacuum reads both indexes of the inbox in full, about 0.4 TB at
30 days (estimated), so the outbox's low thresholds would load the disk all the time.

**Expected.** A constant 1.5 ms per batch, about 1.4 s per pass. Only the first batch of a pass still walks the dead
entries, about 0.2 s after a day.

**Risk.** `processed_on_utc` is not unique, and commits do not arrive in its order. So compare with "greater or equal",
keep the position only within one pass, and start each pass from the beginning.

**Settle.** A test in `RetentionTests.cs` that a pass deletes every expired row, with more equal timestamps than a batch
holds. It guards against skipped rows and passes today as well. To show the effect, load E22's 3 million markers, which
are 1 ms apart, turn autovacuum off on the server and sequential scans off in the store's connection string
(`Options=-c enable_seqscan=off`; a `SET` in psql does not reach it), and time three calls of `PurgeAsync` with a batch
size of 1,000 and `inboxBefore` 500, 1,000 and 1,500 s after the first marker. Each call purges 500 batches. The third
may take at most 15% longer than the first; today it takes about 47% longer.

**Status, 2026-12-24.** Done. A version that keeps the position within a pass was
[measured](inbox-purge-2026-12-23.md): over four passes the last took 2% longer than the first. It failed two of its own,
stricter rules, and the owner adopted it nevertheless.

### 15. Recovery after an outage

**Today.** Recovery was measured only at 200/s or after short pauses, and always with small messages
([results](experiments-2026-11-08.md)):

| Run | Broker pause | Setting | Reported relay drain after |
|---|---:|---|---:|
| E2, 200/s, 4 publishes in flight | 60 s | 1 or 4 dispatcher batches | 4.8 or 1.8 s |
| E2, the same | 300 s | 1 or 4 dispatcher batches | 22.8 or 6.8 s |
| E3 | 10 s | 4 or 16 publishes in flight (default 16) | 1.46 or 0.25 s |

**Change.** Start the ordinary `pg`, then pause the broker with E2:
`dotnet run -c Release --project benchmarks/Experiments/e2-broker-stall -- --stalls 60 --cbs 1,4 --rate 1500 --post 120 --output artifacts/e2-outage`.
The default event contains 512 repeated characters plus JSON overhead, below the usual PostgreSQL TOAST threshold.
Use `--payload 8192`, `--batch-size 100` or `500` and `--publish-parallelism 16` or `64` to compare 8,192 B of encoded
random text with batches of 100 and 500 and with 16 and 64 publishes in flight. E2 measures `recovery_s` from unpause to the
first sample when pending rows are at or below the larger of 100 rows and the highest pre-pause backlog.
`recovery.csv` also reports `consumer_done_s`, when the consumer has committed every message the producer committed
before unpause, including messages committed during the outage. An empty value in a paused run means the milestone
was not observed before the scheduled end of the measured window. Require `shed=0`. The current single consumer may fall behind at 1,500/s, in
which case the run can show relay drain while consumer completion remains unmeasured.

**Expected.** The time is `backlog / (capacity − rate)`, counted from the moment the dispatcher resumes. Before that it
may wait for up to 30 s, while the backlog grows. With 5,000/s capacity and 3,000/s arriving, one minute of outage takes
1.5 minutes to drain. With 3,400/s it takes 7.5 minutes.

**Risk.** Without `--output` the script deletes the results of an earlier E2 run.

**Settle.** No rule; it shows how much capacity above the rate is needed. Larger dispatcher batches act only in this
state, so test them here. More publishes in flight should shorten it too; their effect without an outage is idea 22.

## Measuring

### 16. Metrics for the consumer side

**Done.** Both instruments and the monitoring table shipped (release notes, "inbox metrics").

**Today.** The target ends at the consumer, but the library measures the age of a message only up to the publish
(`outbox.message_age_at_publish`). For the inbox it has the handler's duration and a count of duplicates. An operator
cannot see the size of inbox groups or how old a message is when its handler starts.

**Change.** Two instruments in `OutboxInstrumentation.cs`, recorded in `InboxProcessor.cs`:

- A counter `inbox.messages_processed`. Add the new messages of each attempt where `inbox.handler_duration` is recorded,
  failed attempts included, because the timing counts them too, but outside its `if (handlerStarted != 0)`, which is
  skipped when nobody listens to the histogram. The two together give the mean group size.
- A histogram `inbox.message_age_at_handler` in seconds, like `outbox.message_age_at_publish`, with one value per new
  message, also in a group: the system clock just before the handler, minus the time in the message id
  (`OutboxMessageIds.GetUnixMilliseconds`, which never throws; `GetTimestamp` does for some foreign ids). Skip ids from
  before `OutboxMessageIds.MinTimestamp` or more than one minute ahead, because ids that other systems made may carry no
  time.

Add a table to [monitoring.md](../monitoring.md): which metric shows which limit.

**Expected.** Ideas 4 and 10 become visible in production. The age is an upper bound for the target, because it starts
when the id is made, before the producer's commit.

**Risk.** The age compares two clocks and includes the producer's transaction.

**Settle.** A test that reads both with a `MeterListener`, a failed group included. The harness listens to neither
instrument nor to `inbox.handler_duration`, so add all three to a `MeterListener` beside the one in `DispatchTrace.cs`.
With it, `cpu.allocatedBytesPerMessage` of the control must not rise by more than 1% in one pair of runs in memory.

### 17. A test server with a fixed sync cost

**Today.** Five rounds on disk find a difference of about 1 ms in the producer transaction (idea 3). Every option on
this page whose saving has repeated saves less.

**Change.** Keep the data in memory and let each WAL sync wait a fixed time. E21 does this with a small preloaded
library that replaces `fdatasync` with a sleep, built with `as` and `ld` alone.

Done: `benchmarks/build-syncdelay.sh <microseconds> <output.so>` builds the library and `benchmarks/compose.syncdelay.yml`,
loaded after `compose.tmpfs.yml`, mounts it. x86-64 Linux only. `compose.tmpfs.yml` stays without a sync cost, because
other phases and idea 18 need such a server.

`commit_delay` cannot do this job: a commit that arrives during the delay still joins the flush, while a real sync makes
it wait for the next one.

**Expected.** In the model, rounds of one arm lie at most 0.16 ms apart at 1.08 ms per sync, and five rounds showed a
difference of 0.1 ms. The library, the broker and .NET will add noise. Two equal arms pass "lower in at least 9 of 10
pairs" by chance in 1% of cases.

**Risk.** It ranks options for a disk with that sync time and unlimited bandwidth. It does not show how a real disk
stalls.

**Settle.** Five rounds of the control with a sleep of 1,000 µs, which gives about 1.08 ms per sync. Start it like the
server in memory, with the new compose file as a third one. The gap between the highest and the lowest
`producerTransactionMeanMs` is about the smallest gain that ten pairs find in 90% of cases. On disk idea 21 saved 0.14
to 0.27 ms, so:

- Up to 0.14 ms: use the server for idea 21.
- Up to 0.27 ms: use it, but ten pairs can miss a real gain, so a failed rule means "no advice".
- More: do not run idea 21 there. The option stays opt-in, as it is.

Idea 22 has its own metric. Run it there only if the same gap of that metric is at most 10% of its median, the smallest
gain its rule accepts.

### 3. Rules that can decide

**Today.** Run A was to prefer larger groups if p99 was "not higher in more than one of five rounds". If two arms are in
truth equal, that rule rejects the change in 81% of cases. `writeTransactions` also falls when offers are dropped, so a
bad arm could look good.

**Change.** Done. The plan and the harness README have this rule for run A, in three steps. Step 1 fits only options
that remove commits; any other option needs its own first step.

1. The option worked: `writeTransactions` per delivered event is at least 25% lower at the median.
2. It helped: `producerTransactionMeanMs` is lower in at least 4 of 5 rounds, and in total over the five rounds no more
   offers are dropped than in the control.
3. It did no harm: p99 is under 100 ms in at least as many rounds as in the control.

If step 1 or 2 fails, the result is "no advice". If step 3 fails, the option is rejected.

**Expected.** E23 checked step 2 against the 41 control rounds of 2026-12-07, whose mean producer transaction was 3.4 to
7.3 ms. It draws two groups of five at random and makes one of them faster by a known amount:

| True gain | Lower in at least 4 of 5 rounds | Also no more dropped offers |
|---:|---:|---:|
| None | 19% | 15% |
| 0.2 ms | 33% | 24% |
| 0.5 ms | 55% | 36% |
| 1.0 ms | 87% | 48% |

The last column is a lower bound, because the check does not lower the drops of the faster arm. So the whole step finds
a gain of 1 ms in 48 to 87% of cases.

Runs that follow each other directly differ as much as independent ones (1.04 and 1.06 ms), so pairs do not help. To
find 0.2 ms on this disk would take about 170 pairs. So "no advice" from a run on disk does not mean "no gain".

**Risk.** None.

**Settle.** Settled: `python3 benchmarks/Experiments/e23-rule-check/check.py` repeats the check in a few seconds.

### 18. Server GC in every run

**Today.** Production uses Server GC. The paced end-to-end runs on Linux used workstation GC, except one session of
2026-12-10 that compared async builders ([evidence](pr40-benchmark-evidence.md)). In memory, at 6,000 events/s, the
collector's pauses added up to 507 to 534 ms per run ([results](wsl-inmemory-results-2026-12-15.md)).

**Change.** Set `DOTNET_gcServer=1` before every future end-to-end run. The harness has no option for it, so the whole
shell needs it. Once, run five rounds of the control on the server in memory with `0` and five with `1`, to connect old
and new results.

**Expected.** Unknown. It decides how much the allocation items below are worth.

**Risk.** Results from before and after are not comparable without those ten rounds.

**Settle.** No rule; production decides the setting. The ten rounds only report `cpu.cpuMicrosecondsPerMessage` and
`gc.pauseMs` from each raw JSON, and `firstHandlerP99Ms` from `summary.csv`.

### 22. Two RabbitMQ publisher settings

**Today.** The publisher shares its RabbitMQ connection with the consumer in the harness, and it has 16 publishes in
flight.

**Change.** Nothing in the library. Measure two settings again: a separate connection, and `PublishParallelism` 64.

**Expected.** In memory at 6,000/s, each lowered p99 from commit to handler in a typical second in 3 of 3 rounds: from
about 50 to 40 ms with a separate connection, and by 6 to 9 ms with 64 publishes in flight
([results](wsl-inmemory-results-2026-12-15.md#rabbitmq-and-postgresql-tuning)). The order of the runs was not balanced,
so these are leads. With 64 publishes in flight the p99 of the worse half of the window rose in 2 of 3 rounds. On disk
at 3,000/s three rounds showed no difference, but three rounds decide nothing there.

**Risk.** After a broker stall each dispatcher batch can publish up to 64 instead of 16 messages twice, and up to double
that if it already had a confirmed publish (E3, one batch). With the control's 4 batches that is up to 256 messages
against 64 today, or 400 (whole batches of 100) against 128 if every batch already had a confirmed publish. The messages
in flight of such a batch also use up one retry each and wait for at least five seconds. A second connection costs the
broker a little memory.

**Settle.** On the server of idea 17: the control command with
`-CompareOption publisher-connection,publish-parallelism`, and `-Rounds 10` in place of `-Rounds 5`. The metric is the
median of `producerCommitToFirstHandlerP99Ms` over seconds 3 to 59 of the timeline in each run's raw JSON; `summary.csv`
does not have it. This prints it:

```bash
python3 -c "import json,statistics,sys; print(statistics.median(x['producerCommitToFirstHandlerP99Ms'] for x in json.load(open(sys.argv[1]))['report']['stall']['timeline'][3:60]))" run.json
```

Recommend a setting if that is lower in at least 9 of 10 rounds, by at least 10% at the median, and the worse of
`firstHalfP99Ms` and `secondHalfP99Ms` is higher in at most 7. Otherwise the result is "no advice". This decides for
3,000/s with 4 producers only; the leads come from 6,000/s with 8.

## Small changes

### 19. Small allocation changes

**Done.** Both changes shipped, with their bytes in the release notes ("allocations").

None of these moves the target. Each is a few lines and needs its own measurement first.

| Change | Expected | Settle |
|---|---|---|
| `SharedPoolValueTaskMethodBuilder` in `MassTransitOutboxPublisher` and `WolverineOutboxPublisher`, as in the AMQP 1.0, Dekaf and NATS publishers | 220 to 280 B per message, estimated; the others saved 127 to 291 B | Bytes per message with 16 publishes in flight |
| `InboxBatchConsumer` passes the original array when no message is a duplicate; the two methods in `NpgsqlInboxInsertMany` get the pooled builder | Under 1 KB per group of 16, estimated | E19 for the claim; a test for order and duplicates |

Keep the first if it saves at least 100 B per message and the second if it saves at least 500 B per group. A pooled
`ValueTask` must be awaited once. All callers in the library do.

### 20. AMQP 1.0 client buffers

**Today.** AMQPNetLite, the library under RabbitMQ.AMQP.Client, estimates the encoded size before it allocates a buffer.
With the MassTransit and Wolverine wire formats the estimate is 3 to 62 B too small, so the buffer grows to twice its
size: about 25.5 KB instead of 8.5 KB for an 8 KB body, by a model of its encoders. Without those formats, each message
still allocates its 8.4 KB buffer, and RabbitMQ.AMQP.Client offers no way to pool it.

**Change.** Two reports: the estimate that is too small to AMQPNetLite's maintainers, and the missing way to pool the
buffer to RabbitMQ.AMQP.Client's. Measure first: `I03_Amqp10WireFormat` in `Amqp10InteropBenchmark.cs` uses an empty
payload and never encodes. The public `Encode()` always grows its buffer, so measure a real send.

**Expected.** About 17 KB less per interop message, and at most 8.4 KB for every message.

**Risk.** A buffer released while a late frame still reads it would send wrong bytes. That is why both belong upstream.
The library cannot fix either point.

**Settle.** Send the reports if a real send of an 8 KB body with the MassTransit format allocates more than 16 KB for
its buffer. They need the owner's approval.

**Related.** RabbitMQ.AMQP.Client 1.6.0, in use since 0.2.0, no longer throws when a publish completes twice during a
link detach. With 1.4.1 the publisher caught it, so the effect was a reconnect and retries, not a lost message.

## Closed

These were open and are answered now.

| Item | Answer |
|---|---|
| Statement counts beside the commit count | In `producer/r1-queue2048` of 2026-12-09, a run with 407,966 commits, the server counted 203,844 `RESET ALL` and 194,321 `COMMIT`. Session resets are half of `xact_commit`, as assumed |
| Dispatcher batches of 250 or 500 | The fixed round trips are about 5% of a cycle, and below 5,000/s batches are not full. Revisit it with idea 15 |
| A positional batch for `CommitWithInsert` | Moved to [remaining-ideas.md](remaining-ideas.md): about 770 B per move between connections, for an option that is off by default |

## Considered and rejected

| Idea | Why not |
|---|---|
| 5. `commit_delay` | In the model it made the producer's transaction slower at every sync time, by 0.3 to 0.8 ms, because the session that leads a flush sleeps while it holds the WAL write lock and everyone waits behind it |
| 6. Asynchronous inbox commits with a held acknowledgement | The best case is 0.3 ms per producer transaction at 0.7 ms per sync and 0.04 ms at 2 ms. A wrong design loses messages: it must hold back duplicates, refuse handlers that write outbox messages, wait for a synchronous standby, handle Kafka offsets, and reject held messages after a database restart |
| An API that sends the caller's `NpgsqlBatch` together with the inbox marker | It saves round trips, not commits, and its safety depends on how the caller sets up the batch. With error barriers each part is its own transaction, so the marker can commit while the business write fails: a lost message. Idea 11 gives the same round trips |
| Sending the last business statement with the outbox insert | An `UPDATE` that matches no row would still commit its event, because the caller sees the row count only after the commit |
| Turning EF savepoints off inside `InboxFilter` | Consumer retries rely on a transaction that survives a failed save |
| Returning from an EF duplicate before its rollback ends | The scoped context can be used again while the rollback runs. The gain exists only for duplicates over a network |
| Asynchronous commits for the dispatcher as a default | It stays a documented option. In memory it saved 4.3% of the syncs, and after a crash messages may be published again |
| Skipping `SaveChangesAsync` in the inbox when nothing is tracked | Outbox messages that the handler added are written during that save, so they would be lost |
| No session reset for the inbox data source | About 16 µs of roughly 2 ms per message, under 1%, and a handler's session state would leak to the next message |
| Removing or replacing the inbox index on `processed_on_utc` | It saves 40 to 67 B of WAL per marker, and the purge needs it |
| Keeping compressed payloads in the row with a higher `toast_tuple_target` | Rows below the target are not compressed at all, so the WAL about doubles |
| A wake grace of 10 ms instead of 50 ms | Measured with injected stalls only. It helps only while the disk stalls, and in one loaded round batches shrank from 40 to 27 rows. Dropped by the owner on 2026-12-24 |
| Checking the payload in the harness without deserializing it | The harness already reports that cost separately, and a real consumer does deserialize |

## Decisions that only the owner can make

1. **Decided 2026-12-24:** no. The 100 ms run from the producer's commit to the handler; the wait before the commit has
   a separate limit: p99 up to 100 ms and no dropped events. The question was: does the wait before the producer's commit
   count toward the 100 ms? If not, a producer queue of 2,048 met the commit-to-handler target in 5 of 5 recorded rounds
   of 60 s on the test disk, but not the wait limit (median p99 356 ms), so ideas 2, 17, 21 and 22 stay open unless
   the production disk is faster. If it does count, `durableScreen` is the pass condition. Read it from each run's raw
   JSON, because `summary.csv` and the script's final count use the other screen. The recorded runs at 3,000/s on disk
   are older than that field. In memory at 6,000/s, with 5 events per transaction, the control and the queue of 2,048
   each passed it in 3 of 5 rounds of one phase, and 8 or 16 producers in 5 of 5. Over all phases of that day the
   setting with 8 producers passed in 23 of 31.
2. **Partly answered 2026-12-24:** an own Linux server, whose disk is still to be measured with `pg_test_fsync`.
   In production: what disk is it, how many producer transactions run at the same time, how many events does each write,
   how large is a stored message and is it JSON, and do producer and consumer share a PostgreSQL server?
3. **Not decided yet (2026-12-24).** How long must processed messages be kept at 3,000/s? The answer chooses between marking, deleting and partitions (new
   databases only).
4. Should new databases get `lz4` for the payload column, with `pglz` on servers that lack it? And should a migration
   switch existing databases? Decided on 2026-12-24: yes to both ([idea 7](#7-lz4-for-the-payload-column)).
5. Can your producers repeat a save safely after a lost connection? If so, `CommitWithInsert` suits them.
6. **Decided 2026-12-24:** the registered gate (Readiness, pilot and `DispatchCheck` at 1,500/s) stays. The question
   was: may the registered gate for two dispatcher batches be replaced, and what happens to PR 36? The
   [plan](performance-plan-2026-12-22.md#the-seven-items-in-their-new-order) has the recommendation.
7. May the two AMQP 1.0 reports go to the maintainers of AMQPNetLite and RabbitMQ.AMQP.Client?
