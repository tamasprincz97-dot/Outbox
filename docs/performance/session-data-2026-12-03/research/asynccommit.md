## Facts

**Scope of the evidence.** Async commit (`synchronous_commit=off`) was measured only on the dispatcher side (outcome commit). No producer-insert async-commit measurement exists. Searches of README.md, docs/ and the benchmark READMEs found no other measurement. results-2026-11-04.md contains no async-commit number.

**How the library supports it (read from source)**
- There is no `OutboxOptions` switch. It is opt-in per data source. Give the dispatcher its own `NpgsqlDataSource` with `ConnectionStringBuilder.Options = "-c synchronous_commit=off"` and pass it as `dispatchDataSource`.
  - `AddNpgsqlOutboxServices(..., NpgsqlDataSource? dispatchDataSource = null, OutboxDispatchConnections connections = Pooled)`: Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlOutboxServiceCollectionExtensions.cs:70-72. Its doc comment (lines 62-68) states the trade-off: "Saved messages are unaffected, and a replay still waits for the disk."
  - The store is built from `dispatchDataSource ?? dataSource` at the same file, lines 79-81.
  - Passing `dispatchDataSource` when an `IOutboxStore` is already registered throws: same file, lines 76-77.
  - `NpgsqlDataSourceBuilder.UseOutboxDispatchSettings(int concurrentBatches, OutboxDispatchConnections connections)`: Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxDataSourceExtensions.cs:28. It sets pool sizes, `NoResetOnClose=true` (line 35), `Enlist=false`, `Multiplexing=false`, keepalive and the application name. Its doc comment (line 26) says "`synchronous_commit=off` stays a separate choice".
- The EF registration `AddOutboxServices<T>(services, connections)` has no `dispatchDataSource` parameter: Princz.Outbox.Persistence.EFCore/Outbox/BackgroundService/EFCoreOutboxServiceCollectionExtensions.cs:23-24. Its store clones the DbContext's connection (lines 29-34). My inference, not tested: on the EF path use `ALTER ROLE ... SET synchronous_commit=off` on a dedicated dispatch role, or register your own store first.
- The only documented opt-in snippet is docs/guide.md:446-456 ("Faster dispatch commits"). The caveats are in docs/guide.md:481-488:
  - "Leave `synchronous_commit` on" for the saving data source.
  - A crash or failover can forget the last outcome commits, so messages "can be published again".
  - `ReplayAsync` still waits for the disk.
  - `Options` is a startup parameter that a pooler may reject or drop. Behind a pooler, use a separate role and `ALTER ROLE <dispatch role> SET synchronous_commit = off`. The same advice is in README.md:279.
- The library already forces durability where it matters. `ReplayAsync` runs `SET LOCAL synchronous_commit = on` inside its transaction: Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs:283. The comment above it (line 280) says a forgotten replay "silently dead-letters the message again", unlike a forgotten completion, which only republishes. Test: Princz.Outbox.Test/TestCases/OutboxDispatchDataSourceTests.cs:62-66 (the test container runs with `synchronous_commit=off`, so the durable source must ask for "on").
- The library already uses async commit for the LISTEN/NOTIFY wake-up: `SELECT set_config('synchronous_commit','off',true), pg_notify(...)` at NpgsqlOutboxNotifier.cs:55 (Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/). That is a NOTIFY the poll covers anyway.
- Producer inserts have no async-commit option in the library. `CommitWithInsert` (Princz.Outbox/Outbox/Options/OutboxOptions.cs:88) is unrelated: it sends COMMIT in the insert's round trip and the commit is still durable. The Npgsql unit of work exposes `INpgsqlOutboxUnitOfWork.Transaction` (Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/INpgsqlOutboxUnitOfWork.cs:12), so a user could run `SET LOCAL synchronous_commit = off` themselves. That is an inference; the library neither documents nor tests it. The benchmark harness opens separate async data sources for producer-side comparison rows of other libraries only (benchmarks/Outbox.Comparisons/ComparisonHarness.cs:39-42).
- Benchmark switches:
  - Tuning stage: benchmarks/Outbox.Tuning/Program.cs:196 (`async-commit` arm, `Parallelism: 32`) and :234 (`Options = "-c synchronous_commit=off"`).
  - Comparison harness: `CreateDispatchSource(asyncCommit: true)`, benchmarks/Outbox.Comparisons/ComparisonHarness.cs:48-55. It asserts `SHOW synchronous_commit` equals "off" or "on" as intended.
  - Comparison rows named `*-asynccommit`: benchmarks/Outbox.Comparisons/OperationComparisons.cs:74 (`Princz-asynccommit`) and BrokerComparison.cs:91 (`PrinczDispatcher-p64-asynccommit`).
  - Harness README.md:232 says every `*-asynccommit` row gives up a guarantee.
- A crash test exists: `--crash` (benchmarks/Outbox.Comparisons/CrashComparison.cs; README at benchmarks/Outbox.Comparisons/README.md:250-263). It runs three arms per round: on+saver, off+saver, off with no saver. It kills the container with SIGKILL after 10,000 acknowledged completions and counts acknowledged saves missing, handed rows gone and completions forgotten. No crash.json result file is checked in, so the number of forgotten completions is **not measured in the repo**. Two caveats stated in the README (line 263):
  - SIGKILL of the container spares the OS page cache, so a power loss could lose more.
  - The durable saver's commits flush earlier async commits too. Rounds with a saver are a floor; the no-saver rounds show the cost. A no-op publisher runs faster than a real broker, so a real dispatcher would forget fewer completions per crash.

**Measured numbers: end to end, `PrinczDispatcher-p64` against `-p64-asynccommit`**

Source: docs/performance/comparison-2026-11-11.md, broker lane, medians of 3 samples of 10 batches, real RabbitMQ with confirms. The workstation OS and CPU were not recorded (status note at line 15), so every throughput column is a lead only. Allocation stands. Both rows use `MarkProcessed` completion (BrokerComparison.cs:70,91). Other experiments in docs/performance ran on a Windows 11 Ryzen 9 9900X with Docker Desktop/WSL2 (docs/performance/experiments-2026-11-08.md:30-34); I did not find the comparison file naming its host, so I only assume it is the same.

| Payload / batch | p64 sync (msg/s, min-max) | p64 async commit (msg/s, min-max) | Ratio | Ranges overlap? | Source lines |
|---|---|---|---|---|---|
| 512 B / 100 | 14,075 (8,563-16,474) | 15,861 (14,761-22,774) | 1.13x | yes | 146-147 |
| 512 B / 1 | 463 (462-463) | 642 (639-663) | 1.39x | no | 165, 167 |
| 8 KB / 100 | 4,511 (3,937-4,656) | 6,285 (4,845-6,661) | 1.39x | yes (4,845-4,656 barely touch) | 180-181 |
| 8 KB / 1 | 410 (406-417) | 583 (574-614) | 1.42x | no | 199, 201 |

- Mean per batch of 100: 512 B 7.10 ms against 6.30 ms; 8 KB 22.17 ms against 15.91 ms (lines 146-147, 180-181).
- Allocation per message is unchanged by async commit: 2,452 B against 2,437 B at 512 B; 17.7 kB for both at 8 KB.
- 4-8 KB sits between the two measured payloads. 1-4 KB, 128 KB and other sizes are **not measured** for async commit.

**Measured numbers: the complete lane, storage only (read rows, then mark processed)**

Source: docs/performance/data/unmeasured-items-2026-11-27/appendix-lanes.md:105-112, R1 A/A runs a and b, 3 samples per cell, msg/s. Host: Windows 11, Ryzen 9 9900X, Docker Desktop/WSL2, workstation GC, user session partly active (appendix header). The appendix says all throughput is a lead, and the A/A noise in this lane is large (median 3%, p90 66%, max 478%, line ~29).

| Payload / batch | `Princz` (MarkProcessed), runs a / b | `Princz-asynccommit`, runs a / b |
|---|---|---|
| 512 B / 1 | 862.8 / 847.6 | 2,058 / 2,057 |
| 512 B / 100 | 73,266 / 71,107 | 139,425 / 137,289 |
| 8 KB / 1 | 366.2 / 297.2 | 2,263 / 2,179 |
| 8 KB / 100 | 13,128 / 75,100 (ranges do not overlap, unstable) | 144,090 / 140,221 |

- This lane exaggerates the effect (about 2x to 6x). It isolates the commit, while the end-to-end lane includes the publish. Use the end-to-end table for expectations.
- The `read` lane does not use the dispatch commit, and the two rows agree within noise (2,230 against 2,093 msg/s at 512 B / 1, appendix-lanes.md:346,350). That is a sanity check that the complete-lane gap comes from the commit.
- Related: `endtoend PrinczDispatcher-p64-asynccommit` at 8 KB / 100 gave 4,030 / 1,831 (run a / b, appendix-lanes.md:439) and 114,316 / 113,758 in other pairings (:705). Those cells are flagged as spread by up to 3x (appendix-lanes.md:861,1008). Treat them as noise, not as an effect.

**Context for the size of the benefit**
- On the workstation, `pg_test_fsync` measured fdatasync at about 1,544 ops/s (648 µs): docs/performance/experiments-2026-11-08.md:34. The single-message commit is about 1.5 ms (comparison-2026-11-11.md:38).
- The gain scales with the production disk's fsync latency. **Not measured on Linux production hardware, a cloud VM or a quiet KVM host.** The Linux hosts documented (cloud VM, KVM) did not run an async-commit arm.
- `ConcurrentBatches` and `ClaimWithSave` interplay with async commit: **not measured**. Only the p64 rows have an async-commit arm.

**Drawbacks (partly from PostgreSQL behaviour, general knowledge, not measured here)**
- On a server crash or power loss, the last commits not yet flushed are lost. PostgreSQL bounds the loss window at about 3 × `wal_writer_delay` (default 200 ms, so about 600 ms). There is no corruption risk. A clean shutdown and an application crash lose nothing, because the commit already reached the server. For the dispatcher, a lost outcome means the row comes back as pending and is published again. That is a duplicate, which at-least-once delivery already allows (docs/guide.md:482-484). The comparison README confirms this is the expected cost (benchmarks/Outbox.Comparisons/README.md:261).
- Other dispatcher outcomes also revert if lost. A lost dead-letter state or retry count means the message is retried again. A lost `DeleteMessage`/`MarkProcessed` means a republish. A lost failure record loses only retry accounting. I read the code only for `ReplayAsync`, so these outcome cases are inference from the design, not tested.
- Ordering is not a new concern, because the guide already states "No per-entity ordering" (docs/guide.md:72).
- Producer inserts with async commit: the business row and the outbox row commit in one transaction, so both are lost together. Consistency holds. The client, however, was told success: it got an HTTP 200 or a confirmation, and the order or payment vanished. This is unacceptable for most systems unless the business data is itself disposable. The library therefore keeps the saving data source durable (docs/guide.md:481-482).
- Replicas and `synchronous_standby_names`: with `synchronous_commit=off` the commit does not wait for a standby either, so a failover can lose more than 3 × `wal_writer_delay` of dispatch outcomes. This is more duplicates, never lost messages, as long as the saving source stays on. docs/guide.md:482 already says "crash or failover". Mixed sessions: a durable producer commit flushes all earlier WAL, including earlier async commits (benchmarks/Outbox.Comparisons/README.md:263). So on a busy system the real loss window is usually much shorter than 3 × `wal_writer_delay`.
- Poolers: `Options=-c synchronous_commit=off` is a startup parameter that PgBouncer in transaction mode may drop; use `ALTER ROLE` (README.md:279, docs/guide.md:486-488).
- Idle gaps: with no traffic, the WAL writer flushes within about 600 ms, so a quiet system loses almost nothing.
- Note on docs state: README.md:279 and docs/guide.md:226 say `DeleteMessage` is the default completion, while the uncommitted working tree has `MarkProcessed` edits in flight. That is the owner's separate default change. The async-commit numbers above use `MarkProcessed`.

## README draft

### Faster dispatch commits (asynchronous commit)

**What it does.** The dispatcher commits one transaction per batch to record outcomes (published, retry, dead letter). By default each commit waits for the WAL fsync. Give the dispatcher its own connection pool with `synchronous_commit=off` and those commits return before the flush. Saved messages stay durable: your business transaction still uses the normal data source and waits for the disk. This is a dispatcher-only setting, not a switch for producers.

**Measured effect** (a lead: one Windows workstation with Docker, OS and CPU not recorded for the comparison run; PostgreSQL 17.11, RabbitMQ with confirms; `PrinczDispatcher-p64`, `MarkProcessed`; docs/performance/comparison-2026-11-11.md:142-201):

| Payload / batch | Sync commit | Async commit | Gain |
|---|---:|---:|---:|
| 512 B / 100 messages | 14,075 msg/s | 15,861 msg/s | 1.13x (ranges overlap) |
| 8 KB / 100 messages | 4,511 msg/s | 6,285 msg/s | 1.39x (ranges nearly touch) |
| 512 B / 1 message | 463 msg/s | 642 msg/s | 1.39x |
| 8 KB / 1 message | 410 msg/s | 583 msg/s | 1.42x |

Your 4-8 KB envelope falls between the 512 B and 8 KB rows, so expect the larger end of the gain; 4 KB itself is not measured. The gain depends on how slow your disk's fsync is; Linux production hardware is not measured. Allocation per message does not change.

**Drawbacks.**
- After a PostgreSQL crash, power loss or failover, outcome commits from the last moments (up to about three times `wal_writer_delay`, default 200 ms, so about 0.6 s) can be forgotten. Those messages are published again. Consumers must be idempotent, which at-least-once delivery requires anyway. No message is lost and nothing is corrupted.
- With a synchronous standby (`synchronous_standby_names`), async commit also stops waiting for the standby, so a failover can forget more outcomes. This means more duplicates. A message already saved is never lost.
- A busy durable producer flushes the WAL for everyone, so the real window is often shorter than the maximum.
- `ReplayAsync` always waits for the disk (`SET LOCAL synchronous_commit = on`).
- Pooler warning: the `Options` startup parameter may be dropped by PgBouncer in transaction mode. Use `ALTER ROLE <dispatch role> SET synchronous_commit = off` on a dedicated dispatch role.

**When to use.** Your consumers are idempotent, you can accept a few duplicate publishes after a crash, and dispatch commit latency or `ConcurrentBatches` contention is your bottleneck. Do not use it where a duplicate has side effects that cannot be deduplicated.

**Do not set it on the saving data source.** A producer insert at `synchronous_commit=off` is lost together with the business data after a crash, so the data stays consistent, but your caller was told "success". Keep your normal data source for `dataSource`.

**Opt in.**

```csharp
var dispatch = new NpgsqlDataSourceBuilder(connectionString)
    .UseOutboxDispatchSettings(concurrentBatches: 4, OutboxDispatchConnections.Pooled);
dispatch.ConnectionStringBuilder.Options = "-c synchronous_commit=off";
await using var dispatchDataSource = dispatch.Build();

services.AddNpgsqlOutboxServices(dataSource, dispatchDataSource: dispatchDataSource);
```

Use the same `concurrentBatches` and `connections` values as your `OutboxOptions.ConcurrentBatches` and registration. Use the dispatch data source only for the dispatcher. On the EF Core registration (`AddOutboxServices<T>`) there is no `dispatchDataSource` argument, so use a dedicated database role with `ALTER ROLE ... SET synchronous_commit = off`.

## Default recommendation

**Keep the default: synchronous commit on. Do not make async commit the default, for dispatch or for producers.** Reasons:
1. The measured gain at 4-8 KB is a lead of roughly 1.1x to 1.4x end to end. The 512 B / 100 case overlaps the sync range, and the 8 KB / 100 case barely separates. The larger 2x to 6x gains come from the storage-only lane and are inflated by the lane's own noise.
2. Nothing is measured on Linux with server GC or production-grade fsync latency, so the true gain on the owner's target host is unknown. The repo's own CLAUDE note says the shared VM cannot decide a benchmark gate.
3. It turns on duplicate publishes after any crash or failover. It cannot be a data-source-level default anyway: `dispatchDataSource` defaults to `dataSource` (NpgsqlOutboxServiceCollectionExtensions.cs:79-81), so a default would need the library to create a second data source or apply `SET LOCAL`.
4. Producers: never default. The client is told success and then loses the order together with the business data.

**Dispatch transactions only: possible later, but only as an explicit option.** If the owner still wants a default, the minimal code route is this. It is cheaper and safer than creating a data source automatically, though I did not test it:
- In `NpgsqlOutboxStore` (Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs), issue `SET LOCAL synchronous_commit = off` at the start of the outcome-save transaction, the inverse of the `SET LOCAL ... = on` already at line 283 in `ReplayAsync`. That also works behind a pooler, unlike `Options`.
- Add an `OutboxOptions` boolean in Princz.Outbox/Outbox/Options/OutboxOptions.cs next to `CommitWithInsert` (line 88), default false at first.
- Keep `ReplayAsync` on `on` (line 283 stays).
- Update docs/guide.md:446-488, README.md:279 and the `dispatchDataSource` doc (NpgsqlOutboxServiceCollectionExtensions.cs:62-68).
- Before flipping the default, measure on the Linux target: async against sync at 4 KB and 8 KB, `ConcurrentBatches` 1/4, with the `--crash` run (benchmarks/Outbox.Comparisons/README.md:250) recorded in the repo, so the number of duplicates after a kill is a real figure. These are **not measured** today.

**Not measured, so absent from the draft:** async commit at 1-4 KB and 128 KB, the crash duplicate count, the Linux production host, and any producer-side async-commit effect.

I wrote no scratch files and edited no repository file.