# Quiet session in WSL 2 Ubuntu, 2026-12-07: analysis

The second full run of `benchmarks/Outbox.EndToEnd/run-quiet-session.ps1`, the first inside WSL 2 Ubuntu, which stands in for the Linux production hosts. Times are UTC. Compare arms only within this session; runs on other hosts are measured under other conditions.

**December 15 follow-up.** At 1,500 offered events/s, one, two and four batches all measured about 4.6 ms median p99 in the in-memory run. This leaves the earlier low-rate latency improvement unconfirmed. At 6,000/s one batch saturated. Two batches met the tail budget in 5 of 5 runs of the Dispatch phase and 0 of 12 in the later Topology phase; four batches met it in 5 of 5 and 11 of 12. Both phases interleaved the settings. Those runs were in memory and say nothing about 3,000/s on disk. The earlier disk observations and gate criteria are retained below. [WSL in-memory results](wsl-inmemory-results-2026-12-15.md#rabbitmq-dispatch-and-topology).

**December 22 correction: `xact_commit` counts more than the application's commits.** When Npgsql hands out a pooled connection again, it sends its session reset before the first command, and PostgreSQL counts that reset as one more committed transaction. A probe on PostgreSQL 17.11 counted 2.00 commits per rented connection with the reset and 1.00 with `No Reset On Close=true`. The reset writes no WAL and needs no sync. So most of the unexplained 0.7 to 1.5 commits per entry below are resets, not work of the dispatcher, and "commits per sync" is about twice the number of commits that waited for a sync: about 2.7 instead of 5.4. Of the commits that write WAL, the inbox makes about 60 to 70%, the dispatcher 2 to 14% and the producer the rest. The figures below are left as recorded. The harness now also reports `writeTransactions`, which leaves the resets out.

Terms (the [harness README](../../benchmarks/Outbox.EndToEnd/README.md) has the full definitions):

- **Entry**: the first inbox handler entry of a delivered event. Entries/s is the delivered rate in paced runs; in burst runs it is the cohort rate, from the first producer commit to the last handler entry. Commits per entry divides the commits of the run's own database (`xact_commit`, read-only transactions included) by the paced entry rate times the loaded seconds of the run.
- **Met**: the run met the screen. In short: no dropped offer, no growing backlog, at least 98% of the offers, commits and entries inside the 60 s window, and the p99 of both halves of the window within 100 ms. "Worst half p99" is the higher of the two half-window values; "(max)" in a column title means the maximum over the runs, not the median.
- **p99**: producer commit to first handler entry. Rates and p99 values are medians over the runs of an arm.
- **Offer to commit**: from the time a producer transaction was scheduled to its commit, including the wait in the producer queue. That queue holds 256 transactions by default; when it is full, the whole offered transaction is dropped. Dropped counts are events. Dropped transactions have no commit and are not in the offer-to-commit values.
- **Sync share**: WAL sync time divided by the loaded part of the run, as a fraction. WAL syncs are counted for the whole server, commits for the run's database.
- **Arm labels** `cbB-capC-eventsE`: B dispatcher batches (`OutboxOptions.ConcurrentBatches`), an inbox group cap of C deliveries per inbox transaction, E events per producer transaction.
- **Control topology** `rabbit-batching cb4-cap4-events5`: RabbitMQ, 8 KiB JSON messages, 4 producers, 4 dispatcher batches of up to 100 messages on the shared data source (the dispatcher uses the same Npgsql data source as the rest of the process, not one of its own), publish parallelism 16, 8 inbox workers with prefetch 256 and groups of up to 4, 5 events per producer transaction. The library's own defaults differ: 1 dispatcher batch and no inbox groups.

Phases ran in this order: Tests, Preflight, Smoke, Ladder (25 runs), Dispatch (30), Producer (45), Topology (24), Tuning (48), Kafka in three parts, burst (60), paced (12) and traced (6), and DiskProof (20); 270 runs in all. Preflight and Smoke passed; the preflight facts (`preflight.txt`) are in section 2. Sections are ordered by finding, not by phase; the disk comes first because most other findings depend on it.

## 1. Summary

- **No run aborted, and no loaded window had a checkpoint or another client.** 270 measured runs, plus 6 smoke runs outside them. One Kafka paced round had 18 unexplained row writes in another database. Six runs are marked disturbed by the harness's check for writes in other databases: the five `tmpfs` rounds (probably not a real disturbance; cause unconfirmed, section 9) and one Kafka paced round. Fourteen Kafka burst runs had slow syncs that the check does not catch (section 10).
- **The target of 3,000 events/s with p99 under 100 ms does not hold on this machine with the harness's control topology, but not for lack of throughput** (sections 3 and 4). The ladder met the screen at 2,000 events/s in 5 of 5 rounds, at 2,500 in 2 of 5 and at 3,000 in 0 of 5; at 3,500 offered it still delivers 3,361 entries/s. The runs at 3,000 fail mostly through dropped offers: in the control runs that missed, the offer-to-commit p99 was about 600 to 1,400 ms, long enough for the producer queue to fill.
- **The limiting resource at 3,000 is the WAL sync, and it shows at the producers** (section 3). In the runs with synchronous commit, WAL syncs take 0.71 to 0.91 of the loaded time, about 0.8 in most runs. A producer transaction then takes about 5 ms on average, so the 4 producers are busy about three quarters of the time (load 0.73 to 0.79 in the DiskProof control). At that load a few slow commits fill the queue of 256 transactions, and whether a round does so is close to chance. With the sync cost removed, by `synchronous_commit=off` or by a data directory in memory, a transaction takes about 2 ms (load about 0.3), and 3,000 met the screen in 5 of 5 rounds with median p99 of 6.3 and 8.3 ms.
- **Runs at 3,000 fall into two groups** (section 7). 12 of 142 runs are fast (p99 7 to 20 ms): about 970 syncs a second at 0.79 ms each. The rest are slow (p99 from 31.7 ms, median about 50 ms): about 800 syncs a second at about 1.0 ms each. Both spend about 0.8 of the time on syncs. The fast group appears in ten arms, so a three-round arm can meet the screen by landing in it, and no three-round result in this session decides a setting.
- **Fewer commits per entry is one candidate, not a tested lever** (sections 3, 4 and 8). The producer pays 0.2 commits per entry (one commit per 5 events) and the inbox 0.44 to 0.48 in the DiskProof control (groups of about 2.1 deliveries). In the control topology the total is 1.41 to 2.17, so the dispatcher and the read-only transactions account for the rest, about 0.7 to 1.5. The runs with fast syncs or none commit more per entry than the slow runs, partly because their inbox groups are smaller (about 1.45 deliveries without sync cost), so the count is partly a result of the backlog, not only its cause.
- **`claim-with-save` (3 of 3 met, p99 11.7 ms) is a candidate, not a result.** Two of its three rounds are fast runs (section 7).
- **`queue2048` (5 of 5 met) removed the drops, with a lower median offer-to-commit p99 than the control** (356 against 671 ms; its rounds range 54 to 1,238 ms). That wait lies outside the measured p99 in every arm (section 5).
- **Candidate `ConcurrentBatches` default of 2.** The experimental branch proposes the change only if `run-quiet-session.ps1 -Phase DispatchCheck` (1 against 2 batches, inbox groups of up to 1 and 4) passes the merge gate; otherwise it is dropped. In the Dispatch phase at 1,500 events/s, 2 or 4 batches gave p99 5.7 ms against 9.7 ms for 1 batch (inbox groups of 4); the same 4-batch setting gave 10.3 ms in the Ladder phase, so drift between phases may account for the gap. At 3,000 the settings cannot be told apart (section 8).
- **Kafka** (section 10): paced at 1,500, Dekaf's control met 2 of 3 and Confluent's 1 of 3 (p99 10.7 against 43.4 ms), three rounds each; three rounds do not separate the clients. In one traced burst round per arm, Dekaf's p50 from commit to the publisher call was 198.6 ms against Confluent's 14.0 ms. Three Dekaf burst rounds collapsed to 3,150 to 4,120 entries/s, two of them untraced.

## 2. The run

- Started at 03:31 and ended at 07:52. Built from `7dd6ba2` (`build-head.txt`) with a clean tree (`build-status.txt` empty). Results: `~/.local/share/OutboxExperiments/quiet-20261207T033124Z` inside the distro.
- Host (`preflight.txt`): AMD Ryzen 9 9900X, WSL 2 with 20 logical CPUs and 31.3 GiB, kernel 6.18.33.1-microsoft-standard-WSL2, Ubuntu 24.04.5, Docker Engine 29.10.1 (overlayfs), results and repository on ext4. SMT on, no CPU steal, clock source `tsc`.
- PostgreSQL 17.11. `track_wal_io_timing=on` in every arm (set by the session script through `compose.yml`). `pg_stat_statements` is preloaded by `benchmarks/postgresql.conf`.
- `pg_test_fsync -s 3` in the data directory, one 8 kB write: `fdatasync` 1,578 per second (634 microseconds), `open_datasync` 1,602, `fsync` 1,273. `pg_test_timing`: 17.44 ns per loop.
- Tests (`tests/SingleTable.log`, `tests/Split.log`): 1,596 of 1,597 pass in both outbox storage layouts (one table, or split tables). The failure is `OutboxMessageBatchTests.CopyFrom_Warm_AllocatesOnlyTheBatchObject`: a warm copy allocated 72 bytes against a bound of 64. The cause is open.

## 3. The disk limit (DiskProof)

Five rounds of the control topology at 3,000 in four arms on three servers: the ordinary server (control), the same server with `synchronous_commit=off` set per connection (async-commit), a server with its data directory in memory (tmpfs) and one with 8 GB `shared_buffers` (big-buffers). The last three are diagnostics, not settings the library would ship with.

| Arm | Met | Entries/s | p99 ms | Dropped (median) | Offer to commit p99 ms | WAL syncs/s | ms per sync | Commits per sync | Sync share | Commits per entry |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| control | 2 of 5 | 2,968 | 53.5 | 1,920 | 614 | 761 | 1.08 | 5.5 | 0.82 | 1.41 |
| async-commit | 5 of 5 | 3,000 | 6.3 | 0 | 6.7 | 29 | 1.48 | 208 | 0.04 | 1.98 |
| tmpfs | 5 of 5 | 3,000 | 8.3 | 0 | 10.0 | 2,849 | 0.0006 | 2.1 | 0.00 | 1.96 |
| big-buffers | 4 of 5 | 2,999 | 51.5 | 0 | 53.6 | 757 | 1.08 | 5.4 | 0.82 | 1.38 |

What follows from it:

1. Every commit that writes WAL, the producer's included, waits for a WAL sync. With the sync cost removed, the producer's offer-to-commit p99 falls from 614 ms to 7 to 10 ms, nothing is dropped, and the p99 falls under 10 ms. So the limiting resource at 3,000 is the WAL sync.
2. The sync shows at the producers as load. The 4 producers each commit one transaction at a time, and at 3,000 events/s they must commit 600 transactions a second. The run files record each transaction's duration without the queue wait (`producerTransactionMs`, from the start of its insert to its commit, connection acquisition included). Producer load is 600 a second times the mean duration, divided by 4 producers:

   | Arm | Round | Met | Offer to commit p99 ms | Mean transaction ms | Producer load | Longest transaction ms |
   |---|---:|---|---:|---:|---:|---:|
   | control | 1 | no | 959 | 5.24 | 0.79 | 642 |
   | control | 2 | yes | 42 | 4.89 | 0.73 | 99 |
   | control | 3 | yes | 44.5 | 4.92 | 0.74 | 61 |
   | control | 4 | no | 678 | 5.00 | 0.75 | 343 |
   | control | 5 | no | 614 | 4.92 | 0.74 | 339 |
   | big-buffers | 1 | yes | 53.6 | 4.95 | 0.74 | 116 |
   | big-buffers | 2 | yes | 8.7 | 3.40 | 0.51 | 44 |
   | big-buffers | 3 | yes | 74.2 | 4.97 | 0.75 | 83 |
   | big-buffers | 4 | yes | 11.0 | 3.44 | 0.52 | 29 |
   | big-buffers | 5 | no | 788 | 5.40 | 0.81 | 73 |

   Without sync cost the mean is 2.02 to 2.12 ms (load 0.30 to 0.32) in all ten rounds, and the offer-to-commit p99 is 6.7 to 11.4 ms. With synchronous commit the producers are busy about three quarters of the time. The queue of 256 transactions holds about 0.43 s at 600 a second. At that load, slow commits pile up behind each other: the control rounds that missed had single transactions of 339 to 642 ms, and big-buffers round 5 missed at the highest load, 0.81, without any transaction over 73 ms. Which round fills the queue is close to chance, which fits the met counts. The two big-buffers rounds of the fast group ran at load 0.51 and 0.52. What makes a transaction take about 5 ms on average when a sync takes about 1 ms is not measured (p50 3.5 ms, against 2.0 ms without sync cost); it inserts five 8 KiB outbox rows and a business row, and may wait for a sync already in progress.
3. The limit shows as waiting, not as a throughput ceiling: at 3,500 offered the control topology still delivers 3,361 entries/s (section 4). When the producer's commits wait long enough, its queue of 256 transactions fills and offers are dropped, which fails the screen. `queue2048` removes the drops by lengthening that queue, and `producers16` lowers the load per producer (section 5).
4. At 3,000 on this disk with synchronous commit, the sync share stays between 0.71 and 0.91, about 0.8 in most runs: in the control, in big-buffers, and in the fast and the slow groups (section 7). Why it does not go nearer 1 is not measured.
5. With synchronous commit, a sync in these runs costs 0.79 to 1.08 ms (medians), more than the 0.63 ms of `pg_test_fsync`, which flushes one 8 kB page.
6. Big-buffers met 4 of 5 against the control's 2 of 5, but its sync rate (757 against 761 per second) and sync cost (1.08 ms) are unchanged, and two of its runs are in the fast group. The buffer pool is not the limit.
7. These numbers belong to this virtual disk. A disk with a faster `fdatasync` would be expected to leave more room at 3,000 and a slower one less; neither was measured.

Candidate ways out, none tested:

- **Fewer commits per entry in the library.** The producer pays 0.2 per entry and the inbox 0.44 to 0.48 in the DiskProof control (one commit per group; inbox group sizes are recorded in every run); the dispatcher (claim, save) and the read-only transactions the rest. `pg_stat_statements` was loaded in every run, but the harness does not record it per run, so which statement owns how many commits, and how many of them are read-only, is not known. Against this candidate: PostgreSQL already gathers the commits that arrive during one sync into the next sync, about 5.4 of them, so removing commits reduces the syncs less than one for one. Also, the runs with fast syncs or none commit more per entry (async-commit 1.98, tmpfs 1.96, fast group 1.73) than the slow runs (control 1.41, slow groups about 1.55), partly because without a backlog the inbox groups are smaller (1.45 deliveries without sync cost against about 2.1 in the control). Whether fewer commits shorten the producer's transactions is open.
- **Larger groups per sync** (`commit_delay`, `commit_siblings`). It trades a fixed delay per commit for fewer syncs.
- **More producers, or shorter producer transactions.** Lower producer load leaves room for slow commits; `producers16` points that way (section 5).
- **`synchronous_commit=off` for the dispatcher's own commits only.** The `async-dispatch-commit` pair did not separate from its control in three rounds (1 of 3 against 1 of 3). The async-commit arm above applies the setting to every commit, including the producer's business commit, which a library cannot recommend as a default.

## 4. Ladder

Control topology, five rounds per rate.

| Offered events/s | Met | Entries/s | p99 ms | Worst half p99 ms (max) | Dropped (median) | WAL syncs/s | ms per sync | Sync share | Commits per entry |
|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 1,500 | 5 of 5 | 1,500 | 10.3 | 80.2 | 0 | 730 | 0.89 | 0.64 | 2.07 |
| 2,000 | 5 of 5 | 2,000 | 28.2 | 36.4 | 0 | 804 | 0.88 | 0.71 | 1.92 |
| 2,500 | 2 of 5 | 2,471 | 48.0 | 129.6 | 540 | 879 | 0.88 | 0.77 | 1.81 |
| 3,000 | 0 of 5 | 2,859 | 61.8 | 75.9 | 7,260 | 789 | 1.02 | 0.81 | 1.54 |
| 3,500 | 0 of 5 | 3,361 | 44.4 | 141.0 | 7,050 | 891 | 0.88 | 0.80 | 1.41 |

- The sync share grows with the rate and stays near 0.8 from 2,500 on.
- Commits per entry fall as the rate rises, from 2.07 at 1,500 to 1.41 at 3,500, already between 1,500 and 2,000, where every run met the screen. Fuller dispatcher batches and inbox groups would explain it. Inbox group sizes are recorded in every run but are not summarised here for the ladder; dispatcher batch sizes are not recorded.
- At 3,500 every round dropped offers. In four of five rounds the sync cost stayed near 0.88 ms; round 5 had 1.69 ms per sync and p99 120 ms. Falling behind does not by itself bring the heavier syncs of the slow group.
- The p99 at 3,500 (44.4 ms) is lower than at 3,000 (61.8 ms). The 3,000 rounds had heavier syncs (1.02 against 0.88 ms); the cause is not known.
- The highest tested rate met in every round is 2,000 events/s; the rates step by 500.

## 5. Producer (five rounds at 3,000)

Each arm changes the control's producers: `producersN` runs N producers instead of 4, `eventsN` puts N events in a producer transaction instead of 5, `queue2048` raises the producer queue from 256 to 2,048 transactions, and `producers8-commit-with-insert` runs 8 producers with `CommitWithInsert` on.

| Arm | Met | Entries/s | p99 ms | Worst half p99 ms (max) | Dropped (median) | Offer to commit p99 ms |
|---|---|---:|---:|---:|---:|---:|
| control | 1 of 5 | 2,916 | 55.8 | 79.8 | 3,815 | 671 |
| queue2048 | 5 of 5 | 2,999 | 53.6 | 63.5 | 0 | 356 |
| events1 | 0 of 5 | 1,548 | 6.7 | 29.9 | 86,869 | 184 |
| events3 | 0 of 5 | 2,572 | 41.7 | 47.7 | 25,281 | 820 |
| events1-producers16 | 0 of 5 | 2,775 | 47.1 | 63.6 | 13,217 | 148 |
| producers8 | 1 of 5 | 2,931 | 534.3 | 5,366.6 | 2,570 | 643 |
| producers8-commit-with-insert | 1 of 5 | 2,931 | 561.1 | 813.8 | 3,180 | 735 |
| producers16 | 3 of 5 | 2,986 | 74.2 | 841.8 | 0 | 40 |
| events3-producers16 | 3 of 5 | 2,985 | 60.7 | 7,908.6 | 0 | 39 |

- **`queue2048`** dropped nothing in any round. Its median offer-to-commit p99 is lower than the control's (356 against 671 ms), but one round reached 1,238 ms (rounds: 1,238, 174, 632, 54 and 356). Why the control's wait is higher is not known. In both arms that wait is outside the measured p99. For an application whose offer is a user request, the wait is latency. Before this setting is judged, the screen should also bound the time from offer to first handler entry, in every arm.
- **Sixteen producers** with 3 or 5 events per transaction reach a median of 0 drops (`producers16` dropped in 1 of 5 runs, `events3-producers16` in 2 of 5). Sixteen producers halve the load per producer (section 3). Their worst runs reached a half-window p99 of 0.8 s (`producers16`) and 7.9 s (`events3-producers16`), against median p99 of 74.2 and 60.7 ms.
- **Eight producers** still drop, and their median p99 is about ten times the control's (534 and 561 against 55.8 ms). Why eight producers do worse than four or sixteen is not known.
- **One event per transaction** limits the producers at about 1,550 entries/s: a transaction takes about 2.5 ms at p50, so 4 producers manage about 1,550 transactions a second, one event each. It raises the commits per entry to 3.84. Three events per transaction reach 2,572 entries/s.

## 6. Topology (three rounds at 3,000)

`workers16` runs 16 inbox workers instead of 8.

| Arm | Met | Entries/s | p99 ms | Dropped (median) |
|---|---|---:|---:|---:|
| cb4-cap4-events5 (control) | 2 of 3 | 2,999 | 50.5 | 0 |
| cb4-cap16-events5 | 1 of 3 | 2,960 | 52.0 | 1,485 |
| cb4-cap4-events5-workers16 | 1 of 3 | 2,846 | 53.4 | 7,905 |
| cb4-cap16-events5-workers16 | 1 of 3 | 2,936 | 52.4 | 3,810 |
| cb2-cap4-events5 | 1 of 3 | 2,905 | 55.1 | 4,315 |
| cb2-cap16-events5 | 1 of 3 | 2,912 | 55.0 | 3,950 |
| cb2-cap4-events5-workers16 | 1 of 3 | 2,995 | 47.8 | 275 |
| cb2-cap16-events5-workers16 | 1 of 3 | 2,891 | 52.1 | 6,510 |

No arm separates from the control in three rounds; all are within the range the two groups of section 7 produce at 3,000.

## 7. Two groups at 3,000 and the Tuning phase pairs

### Two groups

The population is the 157 runs at 3,000 except the five `events1` runs (their producers cannot pass about 1,550 entries/s whatever the sync costs; the other arms below 3,000 stay in) and the ten async-commit and tmpfs runs (no sync cost): 142 runs. A run is fast when its p99 is under 20 ms; no run lies between 19.7 and 31.7 ms.

| Group | Runs | p99 ms | WAL syncs/s | ms per sync | Sync share | Commits per sync | Commits per entry | Entries/s |
|---|---:|---|---:|---:|---:|---:|---:|---:|
| fast | 12 | 7.4 to 19.7 | 974 | 0.79 | 0.77 | 5.3 | 1.73 | 3,000 |
| slow, met | 39 | from 31.7 | 814 | 0.98 | 0.80 | 5.5 | 1.52 | 3,000 |
| slow, not met | 91 | from 35.0 | 789 | 1.01 | 0.81 | 5.5 | 1.56 | 2,891 |

Columns after p99 are medians over the group's runs.

- The fast group syncs more often with lighter syncs; the slow groups sync less often with heavier ones. All three spend about 0.8 of the time on syncs and gather about 5.4 commits per sync.
- Every fast run met the screen; 39 of 130 slow runs did too.
- The fast runs are spread over ten arms: dispatch `cb2`, three topology arms, four tuning candidates or controls, `claim-with-save` (2 runs) and `big-buffers` (2 runs). Which group a run lands in looks close to chance at this rate. Why the syncs are lighter in the fast group is not measured.

### Tuning pairs

The control-topology pool at 3,000 is 41 runs, 11 of them met (27%): Ladder (5), Dispatch with 4 batches (5), Producer control (5), Topology control (3), DiskProof control (5) and six Tuning controls (18). The controls of `no-reset-on-close` and `async-dispatch-commit` are left out: both run on a dedicated dispatch data source. The met runs of the pool have p99 of 31.7 to 50.8 ms.

Three rounds each. Each candidate changes one option against its own control:

- `claim-with-save`: `ClaimWithSave` on.
- `dispatch-source`: the dispatcher on a dedicated data source instead of the shared one.
- `commit-with-insert`: `CommitWithInsert` on.
- `batch-publish`: a dispatcher batch published in one call.
- `async-dispatch-commit`: `synchronous_commit=off` for the dispatcher's commits.
- `publish-parallelism`: 64 instead of 16.
- `publisher-connection`: the publisher on a separate broker connection.
- `no-reset-on-close`: no session reset when a dispatch connection returns to its pool.

`no-reset-on-close` and `async-dispatch-commit` run on a dedicated dispatch data source on both sides.

| Pair | Candidate met | Control met | Candidate p99 ms | Control p99 ms |
|---|---|---|---:|---:|
| claim-with-save | 3 of 3 | 0 of 3 | 11.7 | 57.5 |
| dispatch-source | 2 of 3 | 1 of 3 | 35.3 | 54.9 |
| commit-with-insert | 2 of 3 | 0 of 3 | 52.3 | 41.7 |
| batch-publish | 0 of 3 | 2 of 3 | 47.5 | 50.8 |
| async-dispatch-commit | 1 of 3 | 1 of 3 | 41.8 | 52.2 |
| publish-parallelism | 1 of 3 | 1 of 3 | 43.2 | 48.4 |
| publisher-connection | 1 of 3 | 1 of 3 | 48.5 | 65.1 |
| no-reset-on-close | 0 of 3 | 1 of 3 | 60.5 | 40.2 |

- `ClaimWithSave` lets the dispatcher's save of a full batch also claim the next batch in the same command, which saves a round trip while a backlog drains ([README](../../README.md#claimwithsave)). Its rounds: p99 39.4, 11.1 and 11.7 ms.
- How likely is 3 of 3 by chance? Against the pool's 27% met rate, about 2%. Against the fast group's base rate of about 8% (12 of 142, which includes this arm's own two fast runs), two of three fast runs is also about 2%. With eight candidates screened, the chance that at least one shows a result this unlikely by luck alone is about 15%.
- Its candidate runs commit 1.73 per entry against the control's 1.55, at a lighter sync (0.78 against 0.98 ms): the profile of the fast group, not of fewer commits.
- No other pair separates from the noise of its control.

## 8. Dispatch: the `ConcurrentBatches` default

Control topology with 1, 2 or 4 dispatcher batches, five rounds. The library's default is 1.

| Dispatcher batches | 1,500: met | 1,500: p99 ms | 1,500: worst half p99 ms (max) | 3,000: met | 3,000: p99 ms |
|---:|---|---:|---:|---|---:|
| 1 | 5 of 5 | 9.7 | 83.2 | 2 of 5 | 49.9 |
| 2 | 5 of 5 | 5.7 | 17.5 | 2 of 5 | 57.6 |
| 4 | 5 of 5 | 5.7 | 13.5 | 1 of 5 | 56.6 |

- At 1,500, two or four batches cut the p99 by about 40% and lower the worst half-window p99 from 83.2 ms to 17.5 and 13.5 ms.
- The same 4-batch arm at 1,500 gave p99 10.3 ms and a worst half of 80.2 ms in the earlier Ladder phase. That gap is as large as the gain, so part of the gain may be drift between phases. An interleaved comparison would settle it.
- Commits per entry at 1,500 are about 2.1 to 2.2 in all three arms (2.17 with 4 batches).
- Every arm here uses inbox groups of 4. More than one dispatcher batch without inbox groups was not measured in this session.
- At 3,000 the three settings cannot be told apart.

## 9. Runs marked disturbed

All five `tmpfs` rounds carry "188 row writes in other databases", the same number every round, so `session-summary.txt` leaves the arm out. The other servers keep their data volume between runs. The `tmpfs` server is initialised anew before every round. The image then runs the init script in the `outbox_compare` database (`POSTGRES_DB` in `benchmarks/compose.yml`), where it creates ten extensions. The most likely writer is autovacuum analysing that database's fresh catalogs within its first minute. Its `pg_statistic` writes count as row writes in another database, because the disturbance check in `Program.cs` counts every database except the run's own. Not confirmed: the container logs of those servers were removed when the containers were recreated.

The tmpfs data shows no checkpoint and no other client, and the arm's numbers are used above. Leaving `outbox_compare` out of the check is not an option: several other benchmark programs connect to it, and the check exists to catch them. The proposed fix is to settle a fresh server before the first run: `ANALYZE` in every database, then a short wait for the statistics to be reported. If the 188 writes disappear, that also confirms the cause.

The one other disturbed run, `kafka-paced confluent-linger1` round 3 (18 row writes), is left out. Unlike the tmpfs rounds, it ran on the ordinary server with an unchanged volume, so there is no fresh-server explanation for it.

## 10. Kafka

Two Kafka clients are compared: Confluent (`Confluent.Kafka`, on librdkafka) and Dekaf. The Kafka arms use the control's message size, producer count and dispatcher; burst arms put 100 events in a producer transaction. The inbox runs 8 workers with groups of up to 16, on one partition. Variants: `parallelN` sets publish parallelism N (control 16), `lingerN` sets the client's linger to N ms, `batch` publishes a dispatcher batch in one call, `partitionsN` uses N partitions.

### Burst

Three rounds, 20,000 events offered at once in transactions of 100, entries/s:

| Variant | Confluent | Dekaf |
|---|---:|---:|
| control | 8,061 | 7,703 |
| parallel1 | 5,116 | 3,434 |
| parallel4 | 8,347 | 5,836 |
| parallel64 | 8,027 | 8,240 |
| linger1 | 8,074 | 8,407 |
| linger5 | 7,337 | 8,651 |
| batch | 8,265 | 8,557 |
| partitions4 | 8,079 | 7,955 |
| partitions8 | 4,545 | 4,449 |
| batch-parallel64 | 8,076 | 5,012 |

- With enough publish parallelism, 7 of 10 Confluent arms reach 8,027 to 8,347 entries/s and 4 of 10 Dekaf arms 8,240 to 8,651; Dekaf's control gives 7,703. Dekaf trails at low parallelism.
- Because the whole backlog is offered at once, the medians of the burst p99 are 1.2 to 4.8 s and are not compared here.
- **Slow syncs in burst runs.** Fourteen burst runs had more than 2 ms per WAL sync (up to 32.6 ms); elsewhere a sync typically costs about 1 ms. The disturbance check does not flag this: no checkpoint, no other client, no other database. A possible cause, not measured, is Kafka's own log flush on the same disk. The `partitions8` arms of both clients and Dekaf's `batch-parallel64` have the slowest syncs, 5.2 to 6.6 ms per sync (median); their rates may reflect the disk rather than the clients.
- **Dekaf collapses.** Three Dekaf burst rounds fell far below their siblings with normal sync cost and a low sync share (0.11 to 0.17 against about 0.25 to 0.30): `linger1` round 3 (3,151 entries/s, against 8,407 and 8,697), `linger5` round 1 (4,115, against 8,651 and 8,665) and the traced `linger1` round below (3,322). Tracing is not required for a collapse, and it is not specific to `linger1`.

### Paced at 1,500

Three rounds each:

| Arm | Met | p99 ms | Offer to commit p99 ms |
|---|---|---:|---:|
| Confluent control | 1 of 3 | 43.4 | 1,109 |
| Dekaf control | 2 of 3 | 10.7 | 7.6 |
| Confluent linger1 (per round) | 1 of 2 | 11.2 and 51.4 | 7.7 and 935 |
| Dekaf linger1 | 1 of 3 | 54.5 | 666 |

Confluent `linger1` round 3 is disturbed and left out; its two clean rounds are given one by one. Per round, the offer-to-commit p99 of Dekaf's control is 1,108, 7.6 and 7.6 ms, and of Dekaf `linger1` 3,246, 666 and 10.4 ms. Confluent's control rounds give 1,540, 387 and 1,109 ms. The control met counts, 2 of 3 against 1 of 3, differ by one round, so three rounds do not separate the clients.

### Traced

Burst, one round each, from the separate `kafka-traced` phase (six runs; three shown), p50 ms. "Commit to publisher call" runs from the producer's commit to the start of the publisher call for that event; "Publisher call" runs from the call to the broker's confirmation.

| Arm | Commit to publisher call | Publisher call | Entries/s |
|---|---:|---:|---:|
| Confluent control | 14.0 | 1.20 | 8,237 |
| Dekaf control | 198.6 | 1.61 | 7,823 |
| Dekaf linger1 | 4,426.7 | 3.42 | 3,322 |

In the burst, Dekaf's extra time sits in front of the publish call. Its call is 0.41 ms (34%) slower at p50; with bounded publish parallelism a slower call can lengthen the wait in front of it, so the extra time may still come from the client.

## 11. What is known and what is not

Known from this run:

- On this disk the WAL sync makes a producer transaction take about 5 ms on average at 3,000 events/s, which keeps the 4 producers about three quarters busy; slow commits then fill the producer queue and offers are dropped; the pipeline still delivers 3,361 entries/s at 3,500 offered. Without the sync cost it met the screen at 3,000 in every round, with p99 under 10 ms.
- 2,000 events/s met the screen in every round with the control topology.
- With inbox groups of 4, two or four dispatcher batches gave a lower p99 than one at 1,500 in this phase, and could not be told apart at 3,000.
- A producer queue of 2,048 transactions removed the drops at 3,000 in 5 of 5 rounds, with an offer wait outside the measured p99.
- In Kafka bursts, 7 of 10 Confluent arms and 4 of 10 Dekaf arms reach 8,000 to 8,650 entries/s.

Not known:

- Why a producer transaction takes about 5 ms on average when a sync takes about 1 ms.
- Which statements own the commits outside the producer, how many are read-only, and whether fewer commits would shorten the producer's wait.
- Why the fast group syncs more often with lighter syncs, and what puts a run in it.
- Whether `claim-with-save` moves the odds of the fast group.
- Whether two dispatcher batches help without inbox groups, and how much of the 1,500 gain is phase drift.
- Why eight producers do much worse than four or sixteen.
- What causes the 188 row writes, the slow syncs in the Kafka burst runs, the Dekaf burst collapses and the two forms of the offer wait in the Kafka paced arms.
- Why the failing allocation test is 8 bytes over its bound, and whether it also fails on Windows.

## 12. Next measurements

1. Ten rounds per side at 3,000 of `claim-with-save` against its control, interleaved, on the ordinary server. Rule: adopt it if its met count beats the control's in a one-sided Fisher's exact test at p < 0.05; with ten rounds that needs about 7 of 10 against 2 of 10. A smaller gain, for example a met rate of 60% against 27%, would likely go unseen at this size.
2. A per-run snapshot of `pg_stat_statements`, reset at the window start, so every run reports commits per statement for the dispatcher and the inbox. The harness now writes it to `<run>.statements.csv` beside the run's JSON.
3. A per-run mean and p99 of the producer transaction time, and the producer load derived from it. The report now carries `producerTransactionMeanMs`, and `summary.csv` and `session-arms.csv` carry `producerTransactionMeanMs` and `producerTransactionP99Ms`.
4. Dispatcher batch sizes per run, before any arm that changes the batch size of 100. The report's `dispatchBatchSizes` field now holds a histogram of rows per claimed batch inside the window, and the CSV files carry `meanDispatchBatchSize`. The same files add `offerToCommitP99Ms`, the p99 from the scheduled offer to the producer commit, and `session-arms.csv` adds `pgVariant`, the server a run used.
5. A ladder on the in-memory server: 3,000, 4,000, 5,000, 6,000 and 8,000 events/s, three to five rounds each. With the sync cost gone, the rate where it stops meeting the screen shows the next limit, in the library, the broker or the CPU. This is `run-quiet-session.ps1 -Phase MemoryLadder`; its rows are diagnostics and stay out of the main medians.
6. Dispatcher batches 1 against 2 at 1,500, inbox group cap 1 and cap 4, five rounds each, interleaved: `run-quiet-session.ps1 -Phase DispatchCheck`. The experiment tests the candidate `ConcurrentBatches` default of 2 with a rule fixed before the run. A pair is the 1-batch and 2-batch arm with the same run folder, round and inbox cap; a disturbed run drops its pair, and so does a gap of more than 15% on `msPerWalSync` between its two runs, or a missing value. A rerun is `-Phase DispatchCheck -Rounds 1` in a new run folder, at most two reruns in total. Fewer than five clean pairs at either cap fails the gate, and the default stays at 1; with more than five, the earliest five count. At cap 1 and at cap 4 separately, over those five pairs, 2 batches become the default only if the median `firstHandlerP99Ms` and the median of the larger of `firstHalfP99Ms` and `secondHalfP99Ms` are at or below those of 1 batch, 2 batches have the lower `firstHandlerP99Ms` in at least four of the five pairs, the median `firstHandlerPerSecond` is at least 99.5% of the 1-batch median, the median `offerToCommitP99Ms` is not worse by both more than 10% and more than 1 ms, and every 2-batch run has `dropped` 0 and `sustainableScreen` true. The case this guards against is the 349 ms p99 seen earlier with 4 batches and no inbox groups.

   **Readiness, 2026-12-09: NO-GO.** The check that precedes this gate ran the 4-batch control 12 times at 1,500 events/s on the ordinary on-disk server (build `327ea8f`, run folder `quiet-20261209T023033Z`). It needs all 6 pairs of adjacent runs within 15% of each other on milliseconds per WAL sync, and 2 of 6 were: the gaps were 111.2, 1.7, 28.1, 58.7, 44.6 and 9.1%. Across the 12 runs of this one arm, the sync cost ranged from 0.74 to 1.57 ms and the p99 from 5.3 to 81.7 ms. The counted gate has not run, and the default stays at 1. The [harness README](../../benchmarks/Outbox.EndToEnd/README.md#the-readiness-phase) has the rule.
7. One pair with `commit_delay` (for example 50 to 200 microseconds with `commit_siblings` 5) against the control.
8. `queue2048` only once the screen bounds the time from offer to first handler entry in every arm.

   **2026-12-24:** the owner set a limit for the wait before the commit: p99 up to 100 ms from offer to commit, and no dropped events. In this session `queue2048` met it in 1 of 5 rounds, the control and `producers8` in 1 of 5 each, and `producers16` in 4 of 5 ([data](data/tail-2026-12-23/producer.csv)).
