# E13: what a wake-up path costs the producers (2026-11-10)

A dispatcher that runs in another process than the producers has three ways to learn about a commit: its poll, LISTEN/NOTIFY
(`AddOutboxListenNotify`), and the WAL watcher (`AddOutboxWalWatcher`). E7 measured how fast NOTIFY wakes the dispatcher. It
did not measure what NOTIFY costs the transactions that send it. E13 measures that, and the same for the WAL watcher.

E13 ran twice. Run set A measured the library as it was: the writers sent NOTIFY inside the producer's transaction
(`OutboxOptions.NotifyChannel`). Its result is the reason that option is gone: the notifier now sends NOTIFY after the
commit, on its own connection. Run set B measured that new path next to the old behaviour.

Harness: `benchmarks/Experiments/e13-notify-commit-lock`.

## Result

100 producers, each committing 3 messages per transaction as fast as it can, 15 s windows.

Run set A (library at `f0bab2d` plus the WAL watcher, 13 runs per arm):

| Arm | Commits/s, median | Quartiles | Min to max | Against off | Commit p50 | Commit p99 |
|---|---:|---:|---:|---:|---:|---:|
| off (no wake-up statement) | 13,820 | 13,331 to 14,390 | 9,928 to 14,544 | 1.00x | 6.5 ms | 15.7 ms |
| NOTIFY in the producer transaction | 1,119 | 756 to 1,260 | 435 to 1,268 | 0.08x | 79 ms | 145 ms |
| wal (WAL watcher attached) | 12,702 | 9,992 to 13,096 | 5,370 to 13,600 | 0.92x | 7.1 ms | 20 ms |

Run set B (after the change, 6 runs per arm, on a noisier host; see the limits):

| Arm | Commits/s, median | Min to max | Commit p50 | Commit p99 | Notifications in a run |
|---|---:|---:|---:|---:|---:|
| off | 9,450 | 5,611 to 13,016 | 7.3 ms | 44 ms | |
| intx (NOTIFY in the producer transaction, by a trigger) | 871 | 597 to 1,241 | 104 ms | 212 ms | 10,974 to 22,343 |
| notify (the notifier's NOTIFY after the commit) | 11,384 | 5,890 to 13,032 | 7.2 ms | 26 ms | 4,939 to 11,580 |
| wal | 9,906 | 5,168 to 12,048 | 7.7 ms | 42 ms | |

Wake-up latency, one producer committing every 10 ms, 500 commits per run. "After the commit" is the wake-up time minus
the commit time, both medians:

| Path | Run set | Commit p50 | Commit start to wake, p50 | After the commit |
|---|---|---:|---:|---:|
| NOTIFY in the producer transaction | A, two runs | 2.13 to 2.14 ms | 2.18 to 2.20 ms | about 0.05 ms |
| intx (trigger) | B, two runs | 2.90 and 7.07 ms | 2.92 and 7.10 ms | about 0.03 ms |
| notify (after the commit) | B, two runs | 2.06 and 2.55 ms | 2.74 and 3.28 ms | about 0.7 ms |
| wal | A, two runs | 2.13 to 2.17 ms | 2.20 to 2.22 ms | about 0.07 ms |
| wal | B, two runs | 2.05 and 2.45 ms | 2.17 and 2.53 ms | about 0.1 ms |

Reading:

- **NOTIFY inside the producer transaction costs about 10x in commit throughput at 100 concurrent producers** (0.08x in
  set A, 0.09x in set B). PostgreSQL takes one cluster-wide lock at the commit of every transaction that sent a
  notification and holds it until the commit is done, so these commits cannot share a WAL flush. In set B every intx run was
  below 1,250 commits/s and every run of every other arm was above 5,100.
- **NOTIFY after the commit shows no producer cost that this host can resolve.** Its runs and the off runs cover the same
  range (best runs 13,032 and 13,016 commits/s). Its higher median (1.20x of off) comes from which runs met the host's
  slow periods; it is not a gain. The notifier sent about one NOTIFY per 20 commits at 13,000 commits/s (11,580
  notifications in an 18 s run), where the trigger sent one per commit.
- **Its price is latency: the waiter wakes about 0.7 ms after the commit returns**, against about 0.05 ms when the NOTIFY
  is part of the commit. The signal crosses to a background sender, which runs one more round trip.
- **The WAL watcher costs the producers about 8% in set A.** The producers send nothing. The cost is the server decoding
  the WAL for the watcher (one WAL sender process) and the watcher reading the stream, on a machine that also ran the 100
  producers. Whether the box was CPU-bound was not measured, so do not carry the 8% to a server with spare cores. Set B is
  too noisy to confirm or refine it (best run 12,048 against 13,016 for off, 0.93x).

## Method

- One PostgreSQL 17.11 container (Testcontainers) for a whole run, with `fsync=on`, `synchronous_commit=on`,
  `full_page_writes=on` and `wal_level=logical` in every arm, so the arms differ only in the wake-up path.
- Closed loop: every producer opens a unit of work, adds 3 messages (200-character text, JSON), commits, and repeats.
  The default Array writer. No dispatcher runs, so only the write path is measured.
- Set A, NOTIFY in the transaction: `OutboxOptions.NotifyChannel` set (the writers appended `NOTIFY` to their insert),
  and one session that listens, as a dispatcher would.
- Set B, intx: the same behaviour without that option: a statement trigger on the outbox table calls `pg_notify`, once per
  insert statement, which is once per commit. One listening session.
- Set B, notify: `AddOutboxListenNotify` with a 4-connection data source for the notifier. The writers signal it after
  their commit; one background sender runs `pg_notify` with `synchronous_commit` off for that statement. One listening
  session.
- wal arm: `NpgsqlWalOutboxNotifier` attached (publication on the outbox table, temporary slot), and a task that waits on it.
- Each run truncates the table and runs `CHECKPOINT` first, then 3 s warm-up, then the 15 s window.
- Set A: three run sets, 39 runs: two with the arm order rotated each round (3 and 6 rounds), one fixed sequence
  (`notify,off,notify,wal,off,wal`, twice) to check for order effects. Set B: one run set, 6 rounds, arm order rotated.
- The harness fails a run of a wake-up arm that delivered no wake-up.

Environment: Windows 11 (10.0.26200), AMD64 Family 26 Model 68, 24 logical cores, .NET 10.0.10, workstation GC, Docker
Desktop on WSL2, `max_connections=150`, `shared_buffers=128MB`.

## What limits the result

- **One noisy host.** In set A, four periods of about 40 to 80 s slowed every arm that ran in them (off fell to 9,928,
  the in-transaction arm to 435, wal to 5,370). In set B about half of the runs met such a period, and the off arm ranged
  from 5,611 to 13,016 commits/s, so set B's medians for off, notify and wal say little; its ranges and its intx result say
  what the reading above uses. No run that recorded server counters (all of set B, one run set of A) had a checkpoint in its window. The cause on the host was not found. The tables
  include every run.
- **Six runs per arm in set B.** Enough to separate the in-transaction arm from the others, not to rank the others.
- **The trigger is not the removed option.** Set B's intx arm adds a PL/pgSQL call to each insert. Set A measured the
  option itself; the two agree (0.08x and 0.09x).
- **Latency under noise.** In set B's latency runs the p99 of every arm was between 4.5 and 607 ms, so only medians are
  reported. The intx arm ran first in both and had the higher commit median; set A showed no such difference, so it is not
  attributed to the trigger.
- **Outbox-only transactions.** A transaction that also writes business rows spends more time outside the commit, so the
  relative cost of the notification lock is lower. The lock still serialises the commits.
- **Throughput at saturation only.** At a low commit rate the lock is rarely contended. The cost appears with concurrency.
- **One watcher, one database.** Each dispatcher instance with a watcher adds one WAL sender, and each decodes all WAL of
  the database. That cost was not measured against a database with other heavy writes.

## Reproduce

```bash
dotnet run -c Release --project benchmarks/Experiments/e13-notify-commit-lock -- --rounds 6
```

```bash
dotnet run -c Release --project benchmarks/Experiments/e13-notify-commit-lock -- --mode latency --samples 500
```

Options: `--producers`, `--per-tx`, `--payload`, `--seconds`, `--warmup`, `--rounds`, `--sequence off,intx,notify,wal,...`,
`--image`. Each run writes `results/<stamp>/summary.md` and `raw.csv` (not tracked), with WAL volume, checkpoint and
autovacuum counts and the commits of each second per run. Set A cannot be reproduced with the current library, because
the option it measured is removed; the intx arm stands in for it.
