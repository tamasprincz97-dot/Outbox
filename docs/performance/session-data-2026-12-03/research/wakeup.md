## Facts

All paths are relative to /home/user/Outbox. Source: docs/performance/experiments-2026-11-08.md (E7) and docs/performance/experiments-2026-11-10-e13.md (E13), plus the code named per bullet.

**Defaults and API**
- Poll is the default. `OutboxOptions.PollInterval` is `TimeSpan.FromSeconds(5)`, sub-second allowed, must be positive: Princz.Outbox/Outbox/Options/OutboxOptions.cs:12, validator :203-204. The poll loop is a `PeriodicTimer` that calls `notifier.Wake()` every tick: Princz.Outbox/Outbox/BackgroundService/OutboxBackgroundService.cs:114-120.
- The default notifier is the in-process `OutboxNotifier`: Princz.Outbox/Outbox/BackgroundService/OutboxServiceCollectionExtensions.cs:18 and :34 (`TryAddSingleton<IOutboxNotifier, OutboxNotifier>`). It only signals a dispatcher in the same process.
- `AddOutboxListenNotify(this IServiceCollection, NpgsqlDataSource listenDataSource, string channel = "outbox")` is at Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlOutboxServiceCollectionExtensions.cs:25-33. It replaces the notifier. The default channel is `NpgsqlOutboxNotifier.DefaultChannel = "outbox"` (NpgsqlOutboxNotifier.cs:29). The channel must be a lowercase identifier (`ValidateChannel`).
- `AddOutboxWalWatcher(this IServiceCollection, string connectionString, string publication = "outbox_wal")` is at NpgsqlOutboxServiceCollectionExtensions.cs:45-55. The publication default is `NpgsqlWalOutboxNotifier.DefaultPublication` (NpgsqlWalOutboxNotifier.cs:41). It replaces the notifier too (test `AddOutboxWalWatcher_ReplacesTheNotifier`, Princz.Outbox.Test/TestCases/OutboxWalWatcherTests.cs:135).
- Opting out to poll-only: no dedicated method exists. Do not call either registration, or remove the call. Guide: "Remove the call to turn the watcher off" (docs/guide.md:76). The publication stays behind, so run `DROP PUBLICATION outbox_wal`. The poll runs in all three modes as the safety net (NpgsqlWalOutboxNotifier.cs:19-22 doc comment, OutboxBackgroundService.cs:116). To make poll-only faster, set `PollInterval` shorter. An empty poll is one index probe (OutboxOptions.cs:9-10).
- The poll only fires in a dispatcher host. Call `AddOutboxProcessorBackgroundService()` only there (README.md:220, docs/guide.md:74). Without a notifier, a dispatcher in its own process learns of a commit only at its next poll (docs/guide.md:74).

**Wake latency, E7** (docs/performance/experiments-2026-11-08.md:164-181)
- Host: the noisy Windows workstation, Docker Desktop on WSL2 (:224). It used a trigger-based NOTIFY on INSERT, not the shipped notifier (:227). The load was about 1 msg/s for 60 s, 3 process pairs per arm, 180 samples pooled (:168-174).

| Arm | e2e p50 | e2e p99 | idle CPU ms/s | trickle CPU ms/s |
|---|---|---|---|---|
| NOTIFY (trigger) | 4.5 ms | 7.1 ms | 0.0 to 1.0 | 13.5 / 14.2 / 15.4 |
| poll 5 s | 2,545 ms | 4,939 ms | 1.0 to 1.6 | 8.2 / 8.7 / 10.2 |

- The ranges do not overlap, so the latency effect is solid. CPU readings have a floor of about 15.6 ms from Windows timer granularity (:224), so the extra ~6 ms/s of CPU for NOTIFY is a lead only. There were no lost or duplicate messages (:176). The verdict was "Make it opt-in, and keep polling as the safety net" (:178; summary :216).
- E7 did not measure the WAL watcher and did not use 4-8 KB payloads. Message size does not enter the wake path: NOTIFY carries an empty payload (`pg_notify('<channel>', '')`, NpgsqlOutboxNotifier.cs:55). The WAL watcher decodes the whole database's WAL (docs/guide.md:76), so its cost follows total write volume. Its cost at 4-8 KB: not measured.

**Producer cost and wake latency, E13** (docs/performance/experiments-2026-11-10-e13.md)
- Host and conditions: Windows 11, 24 logical cores, .NET 10.0.10, workstation GC, Docker Desktop on WSL2 (:79-82). It used 100 producers, 3 messages per commit, 200-character text, 15 s windows, `wal_level=logical`, and `fsync` and `synchronous_commit` on in every arm (:65-67). It was noisy. Four 40-80 s slow periods hit set A and about half of the set B runs (:88-92). The outbox rows were 200 characters, not 4-8 KB.
- Set A, 13 runs per arm (:17-23):

| Arm | Commits/s median | Min to max | Against off | Commit p50 | Commit p99 |
|---|---|---|---|---|---|
| off | 13,820 | 9,928 to 14,544 | 1.00x | 6.5 ms | 15.7 ms |
| NOTIFY in the producer tx | 1,119 | 435 to 1,268 | 0.08x | 79 ms | 145 ms |
| WAL watcher | 12,702 | 5,370 to 13,600 | 0.92x | 7.1 ms | 20 ms |

- Set B, 6 runs per arm, noisier (:25-32):

| Arm | Commits/s median | Min to max | Commit p50 | Commit p99 |
|---|---|---|---|---|
| off | 9,450 | 5,611 to 13,016 | 7.3 ms | 44 ms |
| intx (trigger NOTIFY) | 871 | 597 to 1,241 | 104 ms | 212 ms |
| notify (shipped, after commit) | 11,384 | 5,890 to 13,032 | 7.2 ms | 26 ms |
| WAL | 9,906 | 5,168 to 12,048 | 7.7 ms | 42 ms |

- Medians for off, notify and WAL in set B "say little" (:90-92). The solid result is that every intx run was under 1,250 commits/s and every run of every other arm was above 5,100 (:48-49).
- NOTIFY inside the producer transaction costs about 10x in commit rate at 100 concurrent producers (0.08x in set A, 0.09x in set B). The cause is PostgreSQL's one cluster-wide lock at commit for every notifying transaction (:46-50). Because of this the library removed `OutboxOptions.NotifyChannel` and sends NOTIFY after the commit (:7-9). Producer cost: none that the host could resolve. Its higher median (1.20x of off) is host noise, "not a gain" (:51-54). The notifier sent about one NOTIFY per 20 commits at 13,000 commits/s (:53-54).
- The WAL watcher costs the producers about 8% in set A (0.92x). It is not carried to other servers because CPU saturation was not measured (:57-60). Set B is too noisy to confirm it (best run 12,048 against 13,016, 0.93x).
- Wake latency, one producer committing every 10 ms, 500 commits per run (:34-44). Only medians are reported because the p99 spread was 4.5-607 ms in set B (:96-98).

| Path | Commit start to wake, p50 | After the commit |
|---|---|---|
| NOTIFY in the transaction (A, two runs) | 2.18 to 2.20 ms | about 0.05 ms |
| intx trigger (B) | 2.92 and 7.10 ms | about 0.03 ms |
| notify after commit (B, two runs) | 2.74 and 3.28 ms | about 0.7 ms |
| WAL (A) | 2.20 to 2.22 ms | about 0.07 ms |
| WAL (B) | 2.17 and 2.53 ms | about 0.1 ms |

- These are two runs each, so they are leads. The notify-after-commit path adds about 0.7 ms because the signal crosses to a background sender and runs one more round trip (:56).
- Not measured: a watcher against a database with other heavy writes (:104-105), per-dispatcher cost with several watchers, a spare-core server, and 4-8 KB payloads.
- Reproduce: `dotnet run -c Release --project benchmarks/Experiments/e13-notify-commit-lock -- --rounds 6` (:109), and `-- --mode latency --samples 500` (:111).

**NOTIFY drawbacks** (code and docs)
- Cluster-wide commit lock, only if NOTIFY is in the producer transaction. The shipped notifier sends it after the commit on its own pooled connection with `set_config('synchronous_commit','off',true)` (NpgsqlOutboxNotifier.cs:15-18, :53-55).
- One LISTEN connection is held in the dispatcher. It is reopened with backoff of 1 s doubling to 30 s (NpgsqlOutboxNotifier.cs:20, :128). On connect it signals once, to cover "anything committed while nobody listened" (:115-116). It pings after silence to detect a dead connection (:119-123).
- Missed notifications. A process that dies between its commit and its NOTIFY leaves those messages to the poll (docs/guide.md:75). A failed NOTIFY is logged and costs latency only (NpgsqlOutboxNotifier.cs:17-18). An `IOutboxNotifier` signal can also be missed for commits not signalled by the writer. A commit committed outside EF through an enlisted `DbTransaction` gives no signal. Under a `TransactionScope` the signal comes at save, before the commit, and the woken worker finds nothing (docs/guide.md:74).
- The notification queue grows, and NOTIFY eventually fails, if a listening session stays in a long transaction (docs/guide.md:75).
- PgBouncer in transaction mode: LISTEN does not work through it, and the poll still delivers (docs/guide.md:75, README.md:279). The `listenDataSource` should be a direct connection. This was not tested against PgBouncer here, so the docs state it from PostgreSQL behaviour.
- A pooled-connection cost: the notifier runs one short transaction per burst on `listenDataSource` (docs/guide.md:75).

**WAL watcher drawbacks** (NpgsqlWalOutboxNotifier.cs:12-37, docs/guide.md:76)
- Needs `wal_level = logical` (a server restart), a role with `REPLICATION`, a free replication slot and WAL sender, and a direct connection (a pooler cannot carry replication). It is tested on the primary only. A standby can decode logical WAL only from PostgreSQL 16 (docs/guide.md:76).
- Slot: temporary and named `outbox_wal_<guid>` (NpgsqlWalOutboxNotifier.cs:111-112). PostgreSQL drops it with the connection, so a stopped dispatcher does not make the server keep WAL (:25-26, :110). While connected, the watcher confirms the received LSN every `StatusInterval`, default 10 s (:74, :157-164), because nothing is ever replayed. If confirmation stopped while connected, the server would keep WAL. One slot and one WAL sender are used per dispatcher instance. The server decodes all the database's WAL for each watcher, so cost follows total write volume.
- Publication `outbox_wal` is created on first connect (`EnsurePublicationAsync`, :169ff). This needs ownership of the outbox table and `CREATE` on the database. Otherwise create it beforehand, for inserts only, on `outbox.outbox_messages` (`outbox.outbox_message_state` under Split). It is left behind when the watcher is removed. Creating the slot waits for transactions open at that moment, so a long transaction delays the first connect (the poll carries on).
- Reconnect backoff is 1 s doubling to 30 s, with a signal at every reconnect (:27-29).
- Managed-Postgres support: not measured and not documented in the repo. The docs say only "tested only on the primary". RDS, Aurora, Cloud SQL and Azure each need their own logical-replication parameter and role grant (for example `rds.logical_replication` on RDS). That is outside the repo and unverified here.
- A watcher signals only; rows are still claimed from the table, so a missed signal costs latency only.

**Existing README text**
- README.md:263-271 already has a "Waking the dispatcher" table: poll (default) up to 5 s; `AddOutboxListenNotify` ~0.7 ms; `AddOutboxWalWatcher` ~0.1 ms, with "Producer cost: none".
- That "none" for the watcher is stale. docs/performance/results-review-2026-12-02.md:157 flags it as "about 8% fewer commits/s at 100 producers (12,702 vs 13,820, desktop, 13 runs)".
- Also in README.md:279, the PgBouncer bullet.
- The guide has the long write-up at docs/guide.md:74-76.
- The owner's memory index lists decisions D1-D9 for ProtoPromise. None of them concerns the wake path, and I did not open the note.

## README draft

### Waking the dispatcher

A dispatcher in its own process learns about a commit in one of three ways. The poll always runs as a safety net. In a single-process app the producer wakes the dispatcher at commit and none of this matters.

| Mode | Wake latency after the commit | Producer cost | What it needs |
|---|---|---|---|
| Poll only (default), `PollInterval` 5 s | p50 2,545 ms, p99 4,939 ms (E7) | none | nothing |
| `AddOutboxListenNotify` | about 0.7 ms (E13 set B, two runs, a lead); 4.5 ms p50 and 7.1 ms p99 end to end with a trigger NOTIFY (E7) | no cost this host could resolve (E13 set B, noisy); about one NOTIFY per 20 commits at 13,000 commits/s | a held LISTEN connection, a direct (non-pooled) connection |
| `AddOutboxWalWatcher` | about 0.1 ms (E13, two runs, a lead) | about 8% fewer commits/s at 100 producers on one box that also ran the load (E13 set A, 12,702 vs 13,820; ranges overlap, so a lead only) | `wal_level = logical`, a `REPLICATION` role, a direct connection to the primary |

Numbers come from the owner's Windows workstation (Docker Desktop, WSL2) with 200-character messages. They were not measured at 4-8 KB. The wake path itself does not depend on message size: NOTIFY carries an empty payload. The WAL watcher decodes the whole database's WAL, so its cost follows write volume, and its cost at 4-8 KB is not measured. A larger message makes more WAL per commit.

**NOTIFY in the producer transaction is not offered, on purpose.** At 100 concurrent producers it cut commits/s from 13,820 to 1,119 (E13 set A, 0.08x), because PostgreSQL takes one cluster-wide lock at the commit of every notifying transaction. `AddOutboxListenNotify` sends NOTIFY after the commit instead.

**Drawbacks**

- Poll only: a commit waits up to `PollInterval` for a dispatcher in another process. Sub-second values are allowed, and an empty poll is one index probe.
- LISTEN/NOTIFY:
  - It holds one LISTEN connection per dispatcher.
  - It does not work through PgBouncer in transaction mode (the poll still delivers).
  - A producer that dies between commit and NOTIFY leaves those messages to the poll.
  - A listening session in a long transaction lets the notification queue grow until NOTIFY fails (logged; the poll delivers).
- WAL watcher:
  - It needs a `wal_level = logical` restart and a role with `REPLICATION`.
  - It uses one slot and one WAL sender per dispatcher instance, and the server decodes all WAL of the database for each watcher.
  - Its slot is temporary, so a stopped dispatcher does not make the server retain WAL. While connected it confirms every 10 s.
  - A long open transaction delays the first connect.
  - The publication `outbox_wal` stays behind when you remove the call.
  - It is tested on the primary only.
  - Support on managed PostgreSQL is not measured.

**When to use**

- Dispatcher in the same process as the producers: nothing to do.
- Dispatcher in its own process and a few seconds of latency is fine: poll only. Lower `PollInterval` if you want a smaller tail.
- Dispatcher in its own process and you want millisecond wake-up: `AddOutboxListenNotify` is the default choice. The WAL watcher suits a self-managed primary where `wal_level=logical` is already on, or where PgBouncer in transaction mode rules NOTIFY out and a direct connection is possible.

**Opt in**

```csharp
// Poll only is the default: register neither method.
// To tighten it:
services.Configure<OutboxOptions>(o => o.PollInterval = TimeSpan.FromSeconds(1));

// LISTEN/NOTIFY: call it in the dispatcher AND in the producers.
// listenDataSource must be a direct connection (not PgBouncer transaction mode).
services.AddOutboxListenNotify(listenDataSource);               // channel defaults to "outbox"
// services.AddOutboxListenNotify(listenDataSource, "orders_outbox");

// WAL watcher: dispatcher only. Producers need no change.
// Needs wal_level = logical and a role with REPLICATION; connect directly to the primary.
services.AddOutboxWalWatcher(replicationConnectionString);      // publication defaults to "outbox_wal"
```

The dispatcher host also calls `AddOutboxProcessorBackgroundService()`. To opt out, remove the call. For the watcher, also run `DROP PUBLICATION outbox_wal`. If the role cannot create the publication, create it first on the outbox table for inserts only: `CREATE PUBLICATION outbox_wal FOR TABLE outbox.outbox_messages WITH (publish = 'insert');` (use `outbox.outbox_message_state` under Split). The statement text is my suggestion from the doc comment at NpgsqlWalOutboxNotifier.cs:33-36, not quoted from the repo.

## Default recommendation

**Keep poll-only as the default, and keep both wake-ups opt-in.**

1. A 5 s poll is correct for an app where producer and dispatcher share a process, because the in-process `OutboxNotifier` wakes at commit (OutboxServiceCollectionExtensions.cs:18, :34). A separate dispatcher host is a deliberate deployment choice. It needs a connection string or data source that the library cannot guess.
2. LISTEN/NOTIFY needs a non-pooled connection and a call in producers and dispatcher alike. WAL needs a server restart and a privileged role. None of them can be on by default without failing on common setups (PgBouncer transaction mode, managed PostgreSQL without logical replication). Both already degrade to the poll, which is why opting in is safe.
3. For 4-8 KB messages, the choice between NOTIFY and WAL is not about message size. The NOTIFY path is payload-independent. The WAL path scales with the database's total WAL volume, which is larger with 4-8 KB payloads, and that was not measured. So for 4-8 KB messages across a process boundary, prefer `AddOutboxListenNotify`. Its producer cost could not be resolved from the off arm in E13, and the WAL watcher showed about 8% fewer commits/s in set A, on a box that also ran the load. Use the WAL watcher only when PgBouncer transaction mode or the NOTIFY connection is a real obstacle and `wal_level=logical` is already acceptable.
4. Code that would change: none to the default. Documentation changes only:
   - README.md:268, change "Producer cost: none" for the WAL watcher to "about 8% fewer commits/s at 100 producers, set A, a lead" (already flagged at docs/performance/results-review-2026-12-02.md:157).
   - README.md:263-271, add the E7 baseline row for poll p50 2,545 ms and p99 4,939 ms, and an explicit "poll only: register neither" line.
   - Add a recommendation line: "separate dispatcher host: `AddOutboxListenNotify`".
   - Optionally add a README snippet for the options above (OutboxOptions.cs:12, NpgsqlOutboxServiceCollectionExtensions.cs:25 and :45).
5. A measurement gap before making any wake-up the default or recommending WAL over NOTIFY at 4-8 KB: a watcher against a database with other heavy writes (E13 :104-105), WAL decode cost at 4-8 KB payloads, and a quiet host. The E13 numbers come from a noisy Windows desktop, and production is Linux with server GC (E13 used workstation GC). The 0.7 ms vs 0.1 ms latency difference is small next to a 5 s poll, so it is a tiebreaker only.

Not measured: managed-PG logical replication support, wake behaviour through PgBouncer, 4-8 KB payloads in E7 or E13, server GC runs of E7 or E13, and more than two latency runs per wake path.

Memory: nothing from memory was used. The stored note on ProtoPromise decisions D1-D9 was not opened and does not bear on this topic.