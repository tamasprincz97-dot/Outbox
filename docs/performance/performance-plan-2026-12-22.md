# Performance work: reviewed order, 2026-12-22

Status: the code changes below are measured and tested. The runs for a quiet host have not been started.

Seven proposed items were checked against `bd20ce8`, the recorded runs and the source of the clients they depend on.
Then new ideas were collected, from the code and from the database side, and every claim was checked a second time with
the aim of refuting it. This page gives the resulting order, what each item still needs, and the rule that decides it.

The measure that counts is messages per second from the producer's business commit to the consumer's business code.
The target is 3,000 events/s with p99 under 100 ms on a disk with durable commits. Defaults stay as they are until a
rule below is met.

## In short

- **On disk the limit is the number of durable commits, and most of them belong to the inbox.** Of the commits that
  write WAL, the inbox makes about 60 to 70%, the dispatcher 2 to 14% and the producer the rest. So larger inbox
  groups come before more dispatcher concurrency.
- **Earlier commit counts were about double the real number.** `xact_commit` also counts Npgsql's session reset on every reuse
  of a pooled connection. The reset writes nothing. The harness now reports `writeTransactions` without it.
- **The default compression of PostgreSQL is a producer cost that had not been measured.** For 8 KB JSON the outbox insert takes
  85 µs per row with `pglz` and 32 µs with `lz4`. The harness sends random text, which does not compress, so no
  end-to-end run could show it.
- **Of the seven items, two need nothing more, two are of low value, and one waits for a decision about its gate.**

## Changed on this branch

| Change | Effect | Evidence |
|---|---|---|
| `EFCoreOutboxUnitOfWork.CommitAsync` saves without EF Core's automatic savepoint | Two round trips fewer; p50 1,966 to 1,484 µs and 2.3 to 3.1 KB less per unit over loopback | [ef-2026-12-22.md](ef-2026-12-22.md#unit-of-work-commit) |
| Harness: `writeTransactions`, per WAL sync and per message | Counts only transactions that got an id, so resets and read-only transactions are left out | [harness README](../../benchmarks/Outbox.EndToEnd/README.md) |
| Harness: `--inbox-business-mode per-group` | One business insert per inbox group. Before, a group of 16 made 18 round trips, 15 of them the harness's own | same |
| Harness: phase `InboxGroups` and `order-lines.txt` | Compares group sizes and a payload that compresses, at 3,000/s | same |
| `ef-pairs.py`: `--producers`, `--inbox-batch`, disk counters and achieved group size | Needed for the EF comparison below | same |
| E20, payload column compression | Insert, read, WAL and size for `pglz`, `lz4` and none | [options.md](options.md#payload-column-compression) |
| Documentation | `lz4` option, pooled producer context, savepoints in your own EF transactions, meaning of `xact_commit` | [options.md](options.md), [guide](../guide.md) |

## The seven items, in their new order

| New | Was | Item | State | What it still needs |
|---:|---:|---|---|---|
| 1 | 7 | Npgsql inbox batching | Shipped. A claim of 100 ids allocates 4.6 KB, a claim of one id 1.1 KB. Unknown: which group size and worker count the disk target needs. The read buffer was measured on 2026-11-27: 64 KiB allocated less in three of six runs and more in three, so the default stays | Run A |
| 2 | 2 | Pooled against ordinary EF inbox | Allocation is settled: 74,945 to 31,051 B, 58.6% less, with all requested controls. Missing: a rate that both factories sustain | Run C |
| 3 | 3 | Dispatch and concurrency on disk | Open. The defaults will probably stay (below) | A decision on the registered gate; run B |
| 4 | 1 | EF Core save interceptor | Answered in #62 and #63: the correctness fix costs an ordinary save nothing. The gaps, the unit of work and unpooled producer contexts, are measured now | Nothing |
| 5 | 4 | AMQP 1.0 encoding buffer | The array belongs to AMQPNetLite. RabbitMQ.AMQP.Client has no hook for it, and a buffer manager alone makes it worse, because the client never returns the buffer. At most 8.4 KB of the 8.6 KB could go | An upstream change; a decision whether to propose one |
| 6 | 5 | Kafka inbox pool misses | The cause is fan-out from one thread, not Kafka. At most 680 B per delivery, so the sampled 737 to 752 B was too high | A 1-minute probe, only if someone needs the bytes |
| 7 | 6 | JetStream trace with aligned windows | The mismatch came from an external script, and that run dropped 40,600 of 200,000 offers. The dispatch path is 7.7% of the sampled bytes, the receive side 88.8%, and no library decision waits for the split | Recommendation: drop it. A new trace must offer less than 2,000/s |

**Why item 3 is unlikely to change a default.** A second dispatcher batch acts when a claim comes back full (100 rows)
or when a wake has waited 50 ms, and `ClaimWithSave` acts only from the second full claim in a row. In the recorded
Windows runs at least 100 rows waited 0 to 0.17% of the time with four producers, and 2 to 75% with eight, where the
runs were already overloaded. At 1,500/s in memory one, two and four batches had the same p99 (4.62, 4.64 and 4.62
ms). There is one lead the other way: a single short run at 3,000/s had 29 ms p99 with two batches and 1,256 ms with
one. The dispatcher makes 2 to 14% of the commits that write WAL, so neither option can relieve the disk much.

The gate for the default of two batches is registered: Readiness, pilot and `DispatchCheck` at 1,500/s
([rules](quiet-session-wsl-2026-12-07.md#12-next-measurements)). It stays in force until the owner replaces it. The
recommendation is to replace it, because at 1,500/s the two settings almost never behave differently, so the gate
mostly measures the disk's noise. If it is replaced, keep the default of one batch and decide what to do with PR 36.
Its branch `origin/bench/wsl-followup` holds the only remote copy of commit `ef0675ea`, so do not delete it.

## Runs for a quiet host

None of these has been started. They need the WSL2 disk host without other work. Runs A and B start the benchmark
services themselves. Run C needs `OUTBOX_COMPARISON_CONNECTION` and `OUTBOX_COMPARISON_AMQP` to point at them.

### Run A: what fills an inbox group (about 50 minutes)

```powershell
./benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 -Phase Preflight,InboxGroups -Seed 20261222
```

Six arms at 3,000/s on disk with four dispatcher batches, shuffled in each of five rounds: 8 workers with groups of up
to 4 as the control, the same with one insert per message, 8 workers with groups of up to 16, 4 workers with groups of
up to 16, the same with a 10 ms wait to fill the group, and the control with the compressible payload.

The control against `cap16` is the comparison of cap 4 and cap 16 at a fixed worker count that was planned on
2026-12-15.

- **Prefer 4 workers with groups of 16** if `writeTransactions` in `session-arms.csv` is lower than the control in
  every round (each arm offers the same 180,000 events) and p99 is not higher in more than one round. Do the same
  comparison for the 10 ms wait against 4 workers without it.
- **Change the harness default payload** only if the compressible payload changes a verdict. Otherwise report it as a
  second payload.
- Do not judge by p99 alone. On this disk the time per sync varied about twofold between runs.

### Run B: `ClaimWithSave`, as registered on 2026-12-07 (about 35 minutes)

```powershell
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile RabbitBatching -OfferedRate 3000 -InboxWorkers 8 -InboxCap 4 -DispatcherBatches 4 -ProducerBatch 5 -CompareOption claim-with-save -Rounds 10 -WindowSeconds 60 -P99BudgetMs 100 -Seed 20261222
```

Ten rounds against its control at 3,000/s, with the rule fixed then: adopt it if it meets the screen more often in a
one-sided Fisher's exact test at p < 0.05. The rule is unchanged. The expected value is low for the reason above, so
run it after A and C.

### Run C: EF inbox pooling at a rate that both sustain (about 8 minutes for the pilot, 20 for the runs)

```bash
# Pilot: find the highest rate at which both factories pass.
python3 benchmarks/Outbox.EndToEnd/ef-pairs.py artifacts/ef-pilot --rounds 2 --seconds 20 --rates 500 1000 1500 --producer-batch 5 --producers 4 --handlers tracked
# Then the pairs. Replace 1000 with the rate from the pilot.
python3 benchmarks/Outbox.EndToEnd/ef-pairs.py artifacts/ef-rate-1 --rounds 6 --seconds 70 --rates 1000 --producer-batch 5 --producers 4 --handlers tracked
```

The original workload, one tracked row per message, stays the same. The empty and SQL controls are already measured,
so only `tracked` runs here. The earlier pairs could not pass: 2,000/s is about the capacity of one message per
transaction, and producer groups of 100 put p99 at 73 to 86 ms by themselves.

- **Recommend the pooled factory in the README** if both factories pass the durable screen in all six rounds and the
  pooled one uses less CPU per message in every pair. It used 10 to 17% less in the four 70-second pairs, and less in
  21 of all 22 pairs.
- Report the p99 from producer commit to handler entry too (`measuredFirstHalf`, `measuredSecondHalf`). The durable
  screen measures from the scheduled offer.
- The registration stays the application's choice either way, because a pooled context has conditions.

## New ideas, ranked

Each idea is described in full in [performance-ideas-2026-12-22.md](performance-ideas-2026-12-22.md), with its risks and
the rule that decides it.

| Rank | Idea | Expected effect | Needs |
|---:|---|---|---|
| 1 | Larger inbox groups at a steady rate, by fewer workers or a short wait | Fewer durable commits per event, the limit on disk | Run A |
| 2 | `lz4` for the payload column | 53 µs less per 8 KB JSON row in the producer's insert, 3% more WAL | A decision whether new databases get it by default. It needs a server built with lz4 |
| 3 | Pooled context for EF producers | About 42 KB less per save | Documented as an opt-in. The sample could use it |
| 4 | EF inbox with groups | The context is paid once per group instead of once per message | `ef-pairs.py --inbox-batch 16`; allocation counts on any host |
| 5 | `commit_delay` | Fewer syncs for the same commits | Two arms on disk. It acts only while at least `commit_siblings` (5) other transactions are open, so include a lower value |
| 6 | One-statement inbox handlers: marker and business insert in one CTE | One round trip instead of three | A guide recipe, after a test with a concurrent duplicate |
| 7 | Max Auto Prepare for EF and handler SQL | Less parse and plan time, no fewer round trips | A switch in the EF insert benchmark |
| 8 | Shared pooled builder in the MassTransit and Wolverine publishers | About 220 to 280 B per message, estimated | An allocation check first; the same change saved 127 to 291 B in three other publishers |
| 9 | `InboxBatchConsumer` passes the original array when nothing is a duplicate | Under 1 KB per group of 16, estimated | A small change with a test |
| 10 | No Reset On Close for a data source used only by the inbox | About 16 µs of server time per message; no WAL | Safe only if no handler leaves session state |
| 11 | Dispatcher batch size of 250 or 500 | Small; the fixed round trips are about 5% of a batch | Only if 6,000/s becomes a goal |

Two more, from the client reviews. With interop wire formats the AMQP 1.0 client underestimates the message by 3 to 62
B and allocates a second buffer of twice the size: about 25.5 KB instead of 8.5 KB for an 8 KB body, by a model of its
encoders that no run has confirmed yet. And production uses Server GC, while the paced end-to-end runs on Linux used
workstation GC; one pair with `DOTNET_gcServer=1` closes that gap.

Two leads from the in-memory runs still wait for a balanced repetition: a separate RabbitMQ connection for the
publisher, and `PublishParallelism` 64. The producer's transaction takes about 5 ms while one sync takes about 1 ms.
Sampling `pg_stat_activity` wait events during a run would show where the rest goes, and is worth adding before any
producer change.

## Checked and rejected

- **An API that sends the caller's `NpgsqlBatch` together with the inbox marker.** With error barriers in that batch,
  each part becomes its own transaction. The marker can then commit while the business write fails, and the redelivery
  is skipped: a lost message.
- **Sending the last business statement with the outbox insert.** A conditional update that matches no row would still
  commit its event.
- **Turning savepoints off inside `InboxFilter`.** Consumer-level retries depend on a transaction that survives a
  failed save.
- **Returning from an EF duplicate before its rollback.** The scoped context can be used again while the rollback
  still runs, and the gain exists only for duplicates over a network.
- **Asynchronous commits for the dispatcher.** It makes only 2 to 14% of the writing commits.
