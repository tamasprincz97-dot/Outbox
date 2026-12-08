# End-to-end matrix results and handover

**Date** 2026-12-04 · **Branch** `core-review-fixes` at `c1ce58e` plus the uncommitted changes listed under [State of the checkout](#state-of-the-checkout)

This document records every result of the end-to-end runs of 4 December 2026, the conclusions drawn from them, the changes made, and the work that is still open. It is written so that another agent or person can continue without the session that produced it.

## The metric

The owner's metric is the number of messages per second that travel from the producer's committed business transaction to the business code of the inbox consumer. The tables call it **handler entries per second**. The harness field is `firstBusinessHandlerMessagesPerSecond`. Latency is measured from the producer's observed commit to the first entry into the handler (`producerCommitToFirstHandlerMs`).

## How to read the numbers

- Every number comes from one Windows 11 workstation with Docker Desktop (PostgreSQL 17, RabbitMQ, Kafka and NATS in containers). Production runs on Linux. **These numbers are a screen: they rank options and find limits. A Linux run decides a default.**
- A cell is the median of five interleaved rounds, with the lowest and highest round in brackets where it matters. Two arms differ "outside noise" only when their round ranges do not overlap.
- A **burst** arm commits all messages as fast as the producers can and measures how fast the pipeline drains. A **paced** arm offers a fixed rate and measures latency.
- **Workers** are inbox consumers. **Groups of 16** means that one worker processes up to 16 deliveries in one inbox transaction (`InboxProcessor.ProcessBatchAsync`, harness option `--inbox-batch 16`). **Dispatcher batches** is `OutboxOptions.ConcurrentBatches`.
- Bodies are random base64 text, which PostgreSQL cannot compress. Real JSON compresses, so the cost of storage and WAL at 8 KiB is overstated here.
- 36 of the 405 rounds of the full matrix, and every outlier round of the RabbitMQ matrix, contain a pause of 1 to 7 seconds in which the producer, the broker receive and the handler stop together. The cause is not known (see [Open questions](#open-questions)). Medians hide these rounds; the ranges show them.

## Where the data is

| Data | Location |
|---|---|
| Aggregates (median, lowest, highest per arm) | [data/e2e-matrix-2026-12-04](data/e2e-matrix-2026-12-04/): `full-aggregate.csv`, `rabbit-aggregate.csv`, `rabbit-stages-all.csv`, `kafka-aggregate.csv` |
| Lever runs (A/B) | Same folder: `levers.sh`, `rabbit-arms.txt`, `dekaf-arms.txt`, `ef-arms.txt`, `*-results.txt` |
| Aggregate reports per case (first overnight pass, smoke and short runs) | [data/e2e-2026-12-04](data/e2e-2026-12-04/README.md): `cases.json`, `reports.jsonl` and `summary.csv` per dataset, plus `index.json` with run IDs, hashes and container images. The overnight Full set holds the 118 cases that passed before the interruption. |
| Raw reports with per-message timestamps | `benchmarks/Outbox.EndToEnd/bin/matrix/overnight-20261204T011705307Z/` (Full, and under `resume/` Full, Rabbit and Kafka) and `bin/matrix/remaining-20261204T162917Z/` (the 19 Kafka arms that were rerun). `bin` is ignored by git. |
| Sweep with PostgreSQL counters | `benchmarks/Outbox.EndToEnd/bin/sweep-20261204-010716.txt` and `sweep-20261204-013142.txt` |
| Earlier plan and component results | [e2e-performance-research-2026-12-04.md](e2e-performance-research-2026-12-04.md) |

Counts: Full matrix 405 of 405 arms passed. RabbitMQ matrix 120 of 120. Kafka matrix 75 of 75 (56 in the first run, 19 after the fix of the runner's time limit).

## Result 1: the inbox transaction is the limit until groups are used

RabbitMQ (AMQP 0.9.1), 8 KiB JSON, direct Npgsql inbox, four dispatcher batches, 8,000 messages per run.

```mermaid
xychart-beta
    title "RabbitMQ, 8 KiB: handler entries per second"
    x-axis ["1 worker", "8 workers", "16 workers", "8 workers, groups of 16"]
    y-axis "messages per second" 0 --> 8000
    bar [531, 2671, 3970, 7554]
```

| Inbox setting | Handler entries/s | p99 commit to handler in the burst |
|---|---:|---:|
| 1 worker | 531 [422–538] | 14.5 s |
| 8 workers | 2,671 [1,745–2,708] | 2.6 s |
| 16 workers | 3,970 [3,934–4,008] | 1.6 s |
| 8 workers, groups of 16 | 7,554 [7,382–7,722] | 0.9 s |

One worker without groups pays one durable commit per message: the serial arms of the sweep show about 5,620 WAL syncs for 5,500 messages. A worker's transaction takes about 2.0 ms per message without groups and 0.49 ms per message with groups of 16. More workers help less than groups do, because every worker still pays its own commit.

## Result 2: more dispatcher batches help only together with groups

RabbitMQ, 8 KiB, 8 workers, 60,000 messages per run.

| Dispatcher batches | Inbox group cap | Burst, handler entries/s | Paced 1,500/s, p99 | Paced 3,000/s, rate reached | Paced 3,000/s, p99 |
|---:|---:|---:|---:|---:|---:|
| 1 | 1 | 2,723 [2,060–2,781] | 41 ms | 2,781 (falls behind) | 1.5 s |
| 4 | 1 | 2,754 [2,020–2,775] | 349 ms | 2,623 (falls behind) | 3.5 s |
| 1 | 16 | 4,023 [1,860–4,215] | 29 ms | 2,996 | 28 ms |
| 4 | 16 | 6,459 [4,858–7,498] | 25 ms | 2,995 | 44 ms |

- Without groups the consumer is the limit near 2,750 per second, and four dispatcher batches change nothing.
- With groups, one dispatcher batch is the limit near 4,000 per second, and four raise the burst rate by about 60%.
- At 1,500 per second every arm keeps up. At 3,000 per second only the arms with groups keep up.
- At a paced 1,500 per second the time from commit to broker receive is 12.4 / 18.1 / 19.9 ms (p50 / p95 / p99), which is 75 to 80% of the whole 16.3 / 22.5 / 24.7 ms. Latency at a rate the pipeline can hold is decided by the dispatcher's pickup and publish, not by the inbox.

## Result 3: the publisher's connection and the queue type

Same matrix, four dispatcher batches, groups of 16.

| Variant | Burst, handler entries/s | Paced 1,500/s, p99 | Paced 3,000/s, p99 |
|---|---:|---:|---:|
| Control (publisher shares the consumer's connection) | 6,458 [4,555–7,373] | 29 ms | 28 ms |
| One publisher channel | 6,262 [5,107–7,731] | 26 ms | 59 ms |
| Publisher on its own connection | 7,757 [6,225–7,945] | 25 ms | 30 ms |
| Quorum queue | 4,977 [4,631–5,336] | 48 ms | 213 ms |

- The publisher's own connection gives about 20% more in the burst. The ranges overlap, so this is suggestive, not shown.
- One channel instead of four is inside noise.
- A quorum queue with one node costs 23% of the burst rate and about 11 ms at the median.

In the tuned arm the stages are close to balanced: the broker hands over about 7,000 messages per second while the producers still write, and 8,300 to 9,200 per second after they stop. The consumer's buffer stays below its prefetch of 256, so the consumer is not starved by prefetch.

## Result 4: brokers

8 KiB JSON, 8 workers, four dispatcher batches, 8,000 messages per run.

```mermaid
xychart-beta
    title "8 KiB, 8 workers with groups of 16: handler entries per second"
    x-axis ["RabbitMQ 0.9.1", "RabbitMQ AMQP 1.0", "Kafka (Confluent)", "Kafka (Dekaf)", "NATS JetStream"]
    y-axis "messages per second" 0 --> 8000
    bar [7554, 7738, 6821, 1989, 4773]
```

| Broker route | 1 worker | 8 workers | 16 workers | 8 workers, groups of 16 |
|---|---:|---:|---:|---:|
| RabbitMQ AMQP 0.9.1 | 531 | 2,671 | 3,970 | 7,554 |
| RabbitMQ AMQP 1.0 | 535 | 2,679 | 4,002 | 7,738 |
| Kafka (Confluent client) | 413 | 1,974 | 2,913 | 6,821 |
| Kafka (Dekaf client) | 411 | 1,762 | 1,929 | 1,989 |
| NATS JetStream | 430 | 2,179 | 3,403 | 4,773 |

Body size, 8 workers without groups:

| Broker route | 512 B | 4 KiB | 8 KiB | 16 KiB |
|---|---:|---:|---:|---:|
| RabbitMQ AMQP 0.9.1 | 2,910 | 2,765 | 2,671 | 2,449 |
| RabbitMQ AMQP 1.0 | 2,933 | 2,781 | 2,679 | 2,425 |
| Kafka (Confluent client) | 2,140 | 2,052 | 1,974 | 1,792 |
| Kafka (Dekaf client) | 2,083 | 1,951 | 1,762 | 1,617 |
| NATS JetStream | 2,476 | 2,330 | 2,179 | 1,925 |

- The two RabbitMQ protocols are equal.
- From 512 B to 16 KiB the rate falls by 16 to 22%, because the inbox commit, not the body, dominates.
- The Dekaf route stays near 2,000 per second whatever the inbox does. See [Result 8](#result-8-lever-runs) for the cause.
- The producers write 8 KiB messages at about 11,000 per second and 512 B messages at about 60,000 per second, so the producer is never the limit in these arms.

## Result 5: EF Core inbox against direct Npgsql

8 KiB, no groups, 8,000 messages per run. Percent is against `npgsql` on the same broker.

| Inbox mode | What it does | RabbitMQ, 1 worker | RabbitMQ, 8 workers | Kafka, 8 workers | JetStream, 8 workers |
|---|---|---:|---:|---:|---:|
| `npgsql` | Direct Npgsql session, raw SQL business write | 534 | 2,623 | 1,953 | 2,163 |
| `ef-raw` | EF inbox session, raw SQL business write | 516 (−3%) | 2,385 (−9%) | 1,714 (−12%) | 2,077 (−4%) |
| `ef-pooled` | Pooled context, tracked business write | 400 (−25%) | 1,982 (−24%) | 1,589 (−19%) | 1,752 (−19%) |
| `ef` | New context per scope, tracked business write | 391 (−27%) | 1,879 (−28%) | 1,436 (−26%) | 1,674 (−23%) |

The gap is 19 to 30% and not a multiple, because the durable commit takes 1.4 to 2 ms of a 1.8 ms cycle on this machine and both paths pay it. The library's EF inbox path makes the same round trips as the Npgsql path. The tracked business write is what costs: EF wraps a save inside a started transaction in a savepoint, which adds two round trips per delivery. The change under [Changes made](#changes-made) removes them. EF with groups of 16 was not in the matrix; [Result 8](#result-8-lever-runs) measures it.

## Result 6: outbox layout and writer

RabbitMQ, 8 KiB, 8 workers, no groups.

| Layout | Writer | Handler entries/s | Producer messages/s |
|---|---|---:|---:|
| Single table | array | 2,690 | 11,142 |
| Single table | batch | 2,675 | 12,106 |
| Single table | copy | 2,665 | 10,878 |
| Split | array | 2,664 | 10,445 |
| Split | batch | 2,671 | 11,643 |
| Split | copy | 2,682 | 11,059 |

The delivery rate is the same in every cell (within 1%). The batch writer writes 9 to 10% faster than the array and copy writers. The lane ran only at 8 KiB, where PostgreSQL stores the body out of line in both layouts, so the split layout could not show a gain. A run at 1 to 2 KiB is missing.

## Result 7: Kafka offset commits and partitions

Confluent client, 4 KiB MessagePack, 30,000 messages per run.

One worker, no groups:

| Offset commit | Burst, handler entries/s | Paced 250/s, p95 / p99 | Paced 500/s, rate reached | Paced 500/s, p99 |
|---|---:|---:|---:|---:|
| Every message | 390 [344–398] | 230 / 240 ms | 419 (falls behind) | 11.4 s |
| Every 16 messages | 533 [503–542] | 181 / 189 ms | 500 | 189 ms |

Eight ordered workers:

| Partitions | Burst, handler entries/s | Paced 250/s, p95 / p99 | Paced 500/s, p95 / p99 |
|---:|---:|---:|---:|
| 1 | 517 [473–549] | 180 / 188 ms | 230 / 271 ms |
| 4 | 707 [701–709] | 115 / 124 ms | 122 / 133 ms |
| 8 | 782 [614–785] | 97 / 105 ms | 106 / 122 ms |

- An offset commit for every message costs 27% of the capacity and about 50 ms at p95.
- Four partitions give 37% more than one. Eight give another 10%, and that step is borderline.
- The p95 near 180 ms with one partition is the harness consumer's wait per poll, not the library.

## Result 8: lever runs

**Not run yet.** The arms are prepared and the owner runs them later on an idle machine. A first attempt on 4 December between 17:53 and 17:57 ran beside another benchmark and is void (see [Collision with the second session](#collision-with-the-second-session)).

Run them with five interleaved rounds each, one list after the other, with nothing else on the machine:

```bash
cd docs/performance/data/e2e-matrix-2026-12-04
bash ./levers.sh 5 ef-arms.txt     | tee ef-results.txt      # about 8 minutes
bash ./levers.sh 5 rabbit-arms.txt | tee rabbit-results.txt  # about 10 minutes
bash ./levers.sh 5 dekaf-arms.txt  | tee dekaf-results.txt   # about 13 minutes
```

| List | Arms | Question it answers | What decides |
|---|---|---|---|
| `ef-arms.txt` | `npgsql`, `ef` before the change, `ef` after the change; each with 8 workers, and with 8 workers and groups of 16. RabbitMQ, 8 KiB, publisher on its own connection, 20,000 messages. | How much does the removal of EF's savepoint give, and how far is EF from Npgsql once groups are used? | The savepoint is two of about five round trips per delivery without groups, so a gain of 10 to 25% without groups is expected, and a small one with groups (two round trips per group of 16). Keep the change either way: it removes work and the test covers it. The number goes into the release notes. |
| `rabbit-arms.txt` | Shared against own publisher connection; `BatchPublish`; `PublishParallelism` 64; `BatchPublish` with 64; groups of 32 with prefetch 512; 8 dispatcher batches with 16 workers; the same with `BatchPublish` and 64. 30,000 messages. | Which dispatcher setting raises the tuned rate above about 7,500 per second? | An arm counts when its five rounds lie above the five rounds of `sep cb4 8x16 pp16`. Read the column "after-producers" too: it is the rate without the producers' load on PostgreSQL. |
| `dekaf-arms.txt` | Confluent as reference; Dekaf with `PublishParallelism` 16 and 100; Dekaf with linger 1 ms and 5 ms; Dekaf with `BatchPublish`. 20,000 messages. | Why does the Dekaf route stay near 2,000 per second? | The expected cause is in the remarks of `KafkaDekafOutboxPublisher.cs` (lines 37 to 41): at linger 0 the Dekaf client leaves a partial batch open while an earlier one is in flight, so each of the 16 publishes of a window waits for the one before it. If linger 1 ms or `BatchPublish` brings the route near the Confluent rate, that is the cause, and the fix is a default linger or a flush in the single publish path. The matrix ran with `BatchPublish` off, so the flush inside `PublishBatchAsync` cannot be the cause of the matrix number. |

The `ef` arms before the change use the build of `c1ce58e`, kept in `benchmarks/Outbox.EndToEnd/bin/base-c1ce58e/` (ignored by git; SHA-256 of `Outbox.EndToEnd.dll` starts with `f2bb8ad7`). If that folder is gone, build `c1ce58e` in a worktree and point the third field of the two `ef old` lines at its `Outbox.EndToEnd.dll`.

## Sweep with PostgreSQL counters

Four rounds, medians [lowest–highest], taken before the matrix.

| Arm | Handler entries/s |
|---|---:|
| RabbitMQ, 8 KiB, 1 worker | 529 [522–531] |
| RabbitMQ, 8 KiB, 16 workers, 4 dispatcher batches | 3,803 [3,779–3,912] |
| RabbitMQ, 8 KiB, 8 workers with groups of 16, 1 dispatcher batch | 4,046 [3,953–4,114] |
| RabbitMQ, 8 KiB, 8 workers with groups of 16, 4 dispatcher batches | 7,267 [7,002–7,510] |
| RabbitMQ, 1 KiB, 8 workers with groups of 16, 4 dispatcher batches | 10,337 [10,319–10,344] |
| Kafka, 4 KiB, 1 worker | 415 [392–418] |
| Kafka, 4 KiB, 8 workers with groups of 16, 4 dispatcher batches | 7,766 [7,376–7,854] |

PostgreSQL counters from the same runs:

- At 8 KiB, 20,500 messages write 198 MB of WAL, and 179 MB of that is the outbox insert.
- The outbox insert of 100 rows takes 20 ms at 8 KiB and 1.8 ms at 1 KiB.
- The dispatcher's read of 100 rows takes 9 to 10 ms at 8 KiB.

## Conclusions

1. **Use inbox groups.** Processing up to 16 deliveries in one inbox transaction is the largest single gain on every broker: +183% on RabbitMQ, +246% on Kafka, +119% on JetStream.
2. **Raise `ConcurrentBatches` only together with groups.** Four dispatcher batches add about 60% in the burst once the inbox uses groups, and nothing without them. The default stays 1 until a Linux run confirms the gain.
3. **Give the RabbitMQ publisher its own connection.** About +20% in the burst, to be confirmed.
4. **Latency at a sustainable rate is decided by the dispatcher**, which holds 75 to 80% of the 25 ms.
5. **The EF Core inbox pays for tracked writes**, not for the inbox itself. The savepoint change removes two of its round trips.
6. **Storage layout and writer do not change the delivery rate at 8 KiB.**
7. **On Kafka, commit offsets in groups and use at least four partitions.**

## Changes made

All changes are uncommitted in the working tree.

| File | Change | Verified |
|---|---|---|
| `benchmarks/Outbox.EndToEnd/run-matrix.ps1` | A burst arm with more than 6,000 messages gets a drain limit of `Messages / 100` seconds and a run limit of that plus 120 seconds. The resume comparison ignores the two time limits. | The seven arms that had failed pass in the rerun. |
| `benchmarks/Outbox.EndToEnd/run-remaining.ps1` (new) | Runs the arms of the five-round Full, Rabbit and Kafka matrices that have no passed result under `bin/matrix`. `-PlanOnly` prints the plan. It reuses the Release binary, so it must run before a rebuild. | It ran the 19 missing Kafka arms; all passed. |
| `Princz.Outbox.Persistence.EFCore/Inbox/Repository/EFCore/EFCoreInboxRepository.cs` | `ProcessingSession.CommitAsync` turns `AutoSavepointsEnabled` off around its final `SaveChangesAsync` and restores it. | See the test below. |
| `Princz.Outbox.Test/TestCases/InboxProcessingTests.cs` | New test `Commit_SavesTrackedChangesWithoutSavepoint`. | It fails without the change (one savepoint counted) and passes with it. The 46 tests of `InboxProcessingTests` pass. The full suite has not run yet. |

**The failed Kafka arms were a harness fault, not a library fault.** The harness stopped a run when the inbox had not drained 60 seconds after the last producer commit (`ProducerLoad.cs`, default in `Settings.cs`). One serial consumer needs about 75 seconds for 30,000 messages.

The Release binary of the harness was rebuilt after the EF change. `run-matrix.ps1` refuses to resume earlier runs with a different binary, so the earlier matrices are closed.

## State of the checkout

- Branch `core-review-fixes`, HEAD `c1ce58e`. Nothing of the above is committed.
- **A second session works in the same checkout.** During this session it added the `RabbitBatching` profile to `run-matrix.ps1`, a section "End-to-end benchmark timing" to the root `README.md`, a section to `benchmarks/Outbox.EndToEnd/README.md`, and `docs/performance/2026-12-04-inbox-outbox-research.md`. Those edits are not part of this work. Check `git status` before a commit and commit with explicit paths.
- The full test suite has not run after the EF change. Only `InboxProcessingTests` (46 tests) ran.
- Repository rules: no AI attribution in commits or pull requests; pass the git identity per command; do not push or rewrite history without the owner's word.
- The containers `outbox-comparisons-pg`, `-rabbit`, `-kafka` and `-nats` were left running.

### Collision with the second session

The second session started a `RabbitBatching` matrix at 17:51:42 local time with `-NoBuild` (folder `benchmarks/Outbox.EndToEnd/bin/matrix/20261204T165142Z-rabbitbatching-c532da8475e340408ba0d02966a4f454`). This session did not know and worked on the same machine at the same time:

| Local time | What this session did | Effect on the `RabbitBatching` run |
|---|---|---|
| 17:52 to 17:53:46 | Built and ran the EF test twice | Load beside its arms |
| 17:53:22 to 17:53:40 | Rebuilt the harness in `bin/Release/net10.0` | Every arm started after this ran a binary that differs from the hash in its manifest (`F2BB8AD7…` recorded, `700DD8BF…` on disk). The difference is the EF change, which its `npgsql` arms do not execute. |
| 17:53:56 to 17:57:06 | Ran the EF lever arms | A second harness and a second database on the same PostgreSQL and RabbitMQ |

Only the first arm of that run (`rabbit-npgsql-cb2-cap4` at 3,000 per second, 17:51:45 to 17:51:58) is free of this. **Its other arms up to 17:57 must be run again**, and the manifest hash no longer describes the binary. The lever runs of this session from the same window are void for the same reason: `npgsql` with 8 workers showed 895 to 1,726 per second against 2,623 in the matrix.

Before a benchmark starts, check that no other harness runs:

```powershell
Get-CimInstance Win32_Process -Filter "name='dotnet.exe'" | Where-Object CommandLine -match 'Outbox.EndToEnd' | Select-Object ProcessId, CreationDate
```

## Open questions

1. **What causes the pauses of 1 to 7 seconds?** Candidates are a WAL or checkpoint sync in the Docker VM and a garbage collection in the harness (it runs with workstation GC). The harness records neither. Until it does, a round with a pause cannot be attributed.
2. **Does the gain of the publisher's own connection hold?** The matrix shows +20% with overlapping ranges.
3. **Do the results hold on Linux?** No arm of this document ran on Linux.

## Suggested next steps

0. Run the three lever lists of [Result 8](#result-8-lever-runs) on the idle machine and write the medians and ranges into that section. Then run the full test suite (`dotnet test -c Release`) and commit.
1. Run the four RabbitMQ cells of Result 2 and the publisher connection pair on the Linux host, five interleaved rounds, burst and paced.
2. Make the publisher's own connection the default of the matrix. Sharing it with the consumer is a property of the harness, not of a deployment.
3. Record the garbage collection pause time and PostgreSQL's checkpoint and WAL sync times per run, and report the rate after the producers stop beside the rate of the whole run.
4. Add a payload profile that compresses like real JSON, an EF lane with groups of 16, and an outbox layout lane at 1 to 2 KiB.
5. In the Kafka harness, record the partition of each message and the time of the publish acknowledgement.
6. Add a line for the EF change to `docs/performance/release-notes.md`.

## How to rerun

```powershell
# Arms of the three matrices without a passed result (none remain for the old binary)
pwsh -File benchmarks/Outbox.EndToEnd/run-remaining.ps1 -PlanOnly

# One matrix from scratch
pwsh -File benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Rabbit -Rounds 5 -Messages 60000 -OfferedRate 1500,3000
```

```bash
# Lever runs: interleaved rounds, one line per run
bash docs/performance/data/e2e-matrix-2026-12-04/levers.sh 5 docs/performance/data/e2e-matrix-2026-12-04/rabbit-arms.txt
```

`levers.sh` prints the handler rate, the rate after the producers stopped, the producer rate, p50 and p99 from commit to handler, the longest pause between two handler entries, and the mean group size. Its third field per arm selects another binary, which is how the EF runs compare the build before the change with the build after it. It needs Git Bash and Python on the PATH.

PowerShell 7 is not on the PATH of Git Bash on this workstation. It is at `C:\Users\tamas\.dotnet\tools\.store\powershell\7.7.0\powershell.win-x64\7.7.0\tools\net11.0\win-x64\pwsh.exe`.
