## Facts

**Where it is defined**
- `UseOutboxDispatchSettings(this NpgsqlDataSourceBuilder, int concurrentBatches, OutboxDispatchConnections connections)` is at `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxDataSourceExtensions.cs:28-42`. It sets `settings.NoResetOnClose = true` at :35. It also sets MinPoolSize (:33; concurrentBatches+1 for Pooled, 0 for Lanes), MaxPoolSize (+3, :34), `Enlist=false` (:36), `Pooling=true`, `Multiplexing=false`, `KeepAlive=30` (:39) and `Application Name=outbox-dispatcher` unless set (:40).
- The docs for the setting are at NpgsqlOutboxDataSourceExtensions.cs:16-17, `NpgsqlPooledOutboxStore.cs:11-14`, `docs/guide.md:446-488` ("Faster dispatch commits") and `docs/performance/options.md:296`. A unit test asserts it: `Princz.Outbox.Test/TestCases/OutboxDispatchDataSourceTests.cs:48-60`, line 55 for NoResetOnClose.
- The Npgsql package is 10.0.3 (`Directory.Packages.props:73`).

**Is it already the default?**
- Only inside `UseOutboxDispatchSettings`, so only when the user calls it and passes the result as `dispatchDataSource`.
- The library never builds a data source itself. The store uses `dispatchDataSource ?? dataSource` (`NpgsqlOutboxServiceCollectionExtensions.cs:70-81`; fallback at :80-81).
- With no `dispatchDataSource`, dispatch runs on the user's own data source with Npgsql's default reset.
- The README does not mention it. `README.md:275` only says to "ideally" use a separate `dispatchDataSource`. The only mention near the quick start is guide.md:446.
- The sample `samples/Billing.Service/Program.cs:33` uses it with `Lanes`.
- The comparison harness runs every Princz store row on it, and keeps writes, resets and checks on a shared plain source (`benchmarks/Outbox.Comparisons/README.md:56`).

**Measured gain**
- D1 means `Outbox.Tuning --read-split`, 2,000 one-message reads, medians in ms, a single run with no ranges (`docs/performance/experiments-2026-11-12-pr10.md:157-171`). Host: quiet 2-vCPU KVM, AMD EPYC 9645, Linux 6.12, Docker on localhost, PostgreSQL 17.11 (same file, :9-11).

| Delay | Data source | Read (ms) | Client remainder | Rollback on dispose | Read p95 | File:line |
|---|---|---:|---:|---:|---:|---|
| none | plain | 0.181 | 0.100 | 0.079 | 0.339 | :163 |
| none | dispatch settings | 0.084 | 0.013 | 0.048 | 0.201 | :164 |
| 0.5 ms | plain | 0.764 | 0.051 | 0.663 | 0.937 | :165 |
| 0.5 ms | dispatch settings | 0.724 | about 0 | 0.690 | 0.844 | :166 |

- The document states "a data source without `UseOutboxDispatchSettings` costs 0.1 ms more per read on localhost" (:171).
- With a 0.5 ms delay the gap is 0.04 ms, about 5%, and the round trip dominates (:169-170). Treat that as a lead only.
- The CI replica is `docs/performance/decision-gates-2026-11-12.md:135-140`, run #5 on a hosted runner. The runner is not named in that section. Plain was 0.182 ms and dispatch settings 0.136 ms (-0.046 ms). Client remainder was 0.072 vs 0.023 ms.
- **Confound:** D1 compares the whole `UseOutboxDispatchSettings` bundle (warm pool, Enlist=false, keepalive and No Reset) against a plain source. It does not isolate No Reset On Close.
- `NpgsqlPooledOutboxStore.cs:13-14` attributes 0.1 ms per one-message read to the reset. It notes the reset "adds no round trip, since it rides on the next batch's read".
- `docs/performance/options.md:296` says "about 23% more store operations per second ... matters little at batch 100". It names no host, file or run, so I cannot verify it.
- An isolating microbenchmark exists: `Princz.Outbox.Benchmark/.../RentAndReturnPooledConnectionBenchmark.cs:8-36` (pooled vs NoResetOnClose, concurrency 1 and 4). I found no recorded results for it in docs. Result: not measured.
- `docs/performance/experiments-2026-11-08.md:325` (E10) found no end-to-end read or throughput difference between the lane store and the pooled store on localhost. The lane store gets prepared statements and no reset. The pooled store with No Reset got that same result against it.
- Not measured: 4-8 KB or 128 KB messages for this setting, Linux server-GC end-to-end throughput attributable to No Reset alone, and a real network.

**What the Npgsql reset normally does**
- From my knowledge of Npgsql, not verified in this repo or the Npgsql 10.0.3 source: on return to the pool the connection is flagged, and the reset (DISCARD ALL or an equivalent such as RESET ALL, UNLISTEN *, advisory unlock-all, DISCARD TEMP/SEQUENCES) is sent with the next command on that connection.
- It clears session GUCs set with SET, temp tables, session advisory locks, LISTEN registrations and cursors.
- It also resets search_path.
- It resets prepared statements only when no persistent prepared statements exist. I believe Npgsql keeps its own prepared statements, but this is unverified.
- Startup parameters from `Options=-c ...` survive a reset, since RESET returns to the session default.

**Session state set by this repo's code (grep of non-test, non-benchmark `.cs` in `Princz.Outbox*`)**
- `SET LOCAL plan_cache_mode = force_custom_plan` (`NpgsqlOutboxCommands.cs:90`, added at :121). It is used when `Partitioning is not null` (`NpgsqlOutboxStore.cs:152`). It is transaction-scoped.
- `SET LOCAL synchronous_commit = on` in `ReplayAsync` (`NpgsqlOutboxStore.cs:283`). Transaction-scoped, in an explicit transaction.
- `SET LOCAL lock_timeout = '2s'` and `pg_try_advisory_xact_lock` (`OutboxPartitioning.cs:619-621`). Both are transaction-scoped.
- No session-level SET, no `pg_advisory_lock` (only xact), no temp tables, no `search_path`, no `DISCARD` and no `PREPARE` SQL.
- LISTEN is on a separate `listenDataSource`, not the dispatch source (`NpgsqlOutboxNotifier.cs:109-112`). The producer-side notifier uses `set_config('synchronous_commit','off', true)`, which is local (:55), on the producer's pooled connection, not the dispatch one.
- Explicit `PrepareAsync` only: `NpgsqlPreparation.cs:20`, `NpgsqlOutboxCommands.cs:269`, `NpgsqlOutboxStore.cs:456`. The producer unit of work prepares at `NpgsqlOutboxUnitOfWork.cs:107`, on the user's data source, not the dispatch source. There is no Max Auto Prepare setting anywhere (zero grep hits).
- `synchronous_commit=off` on the dispatch source comes from a startup option (`guide.md:451-453`), not session SET.

## README draft

### Dispatch data source: `UseOutboxDispatchSettings` and Npgsql's "No Reset On Close"

Npgsql normally resets session state each time a connection returns to its pool. For a data source used only by the dispatcher there is no session state to reset, so `UseOutboxDispatchSettings` turns the reset off (`No Reset On Close=true`) together with a warm pool sized to `ConcurrentBatches`, `Enlist=false`, `Multiplexing=false` and a 30 s keepalive. The dispatcher still prepares its read and save statements once per physical connection, and with no reset they stay prepared across pool returns.

| Measurement | Plain source | `UseOutboxDispatchSettings` | Host / source |
|---|---:|---:|---|
| One-message read, no network delay | 0.181 ms | 0.084 ms | quiet KVM, localhost; `experiments-2026-11-12-pr10.md:163-164` |
| One-message read, hosted CI runner | 0.182 ms | 0.136 ms | `decision-gates-2026-11-12.md:139-140` |
| One-message read, 0.5 ms network delay | 0.764 ms | 0.724 ms | lead only; same file :165-166 |
| 512 B, 1-4 KB, 4-8 KB, 128 KB | not measured | not measured | |

These rows measure the whole settings bundle, not No Reset alone. Over a real network a read is dominated by the round trip (0.68 of 0.72 ms). Each is one single run, so treat the delay row as a lead only. For 4-8 KB messages the gain is tens of microseconds per batch, far below publish time.

**Drawbacks and risks**
- Anything left on a connection leaks into the next batch. The library itself sets no session state on dispatch connections (every SET is `SET LOCAL`), so today there is nothing to leak.
- Never share this source with application code that uses `SET`, temp tables, advisory session locks or LISTEN. It also resizes the pool, so sharing is wrong on its own.
- The saving is small at batch 100. Do not expect more than about 0.05-0.1 ms per batch on localhost.

**When to use:** whenever you give the dispatcher its own data source. That is already the recommendation (`README.md:275`). Skip it if you do not pass `dispatchDataSource`.

**Opt in**
```csharp
var dispatch = new NpgsqlDataSourceBuilder(connectionString)
    .UseOutboxDispatchSettings(concurrentBatches: 4, OutboxDispatchConnections.Pooled); // NoResetOnClose = true
// optional: dispatch.ConnectionStringBuilder.Options = "-c synchronous_commit=off";
await using var dispatchDataSource = dispatch.Build();
services.AddNpgsqlOutboxServices(dataSource, dispatchDataSource: dispatchDataSource,
    connections: OutboxDispatchConnections.Pooled);
```
Pass the same `concurrentBatches` as `OutboxOptions.ConcurrentBatches` and the same `connections` mode as the registration. To set only this option on your own builder: `builder.ConnectionStringBuilder.NoResetOnClose = true` or `No Reset On Close=true` in the connection string.

## Default recommendation

**Keep the current design.** Do not change code.
- No Reset On Close is already on whenever `UseOutboxDispatchSettings` is used (`NpgsqlOutboxDataSourceExtensions.cs:35`). That is the right place: the library-owned dispatch source, never the shared user source.
- Adopting it by default for the fallback (`dispatchDataSource ?? dataSource`, `NpgsqlOutboxServiceCollectionExtensions.cs:80-81`) is not possible. That source is the user's and the library cannot set options on a built data source. Do not make the library mutate it.
- Conditions for the on-by-default stance:
  - The data source must be dispatch-only. This is documented but not enforced.
  - Dispatch SQL must keep to `SET LOCAL`. A future session-level `SET`, session advisory lock, temp table or LISTEN on a dispatch connection would leak across batches. I found no test guarding this (only the setting assertion at `OutboxDispatchDataSourceTests.cs:55`). Add a comment next to `NpgsqlOutboxCommands.cs:90` and `NpgsqlOutboxStore.cs:283`.
- Risk assessment for this library:
  - **Prepared statements and auto-prepare:** no interaction. There is no Max Auto Prepare, and explicit prepares are per physical connection. No Reset keeps them across rents, which is intended.
  - **Pooler (PgBouncer):** not measured. The reset is the pooler's `server_reset_query` job there. Multiplexing is off. The guide says Pooled mode suits poolers (`guide.md:478-480`), but prepared statements through a transaction-mode pooler are a separate, untested question.
  - **Failover and broken connections:** no change. Npgsql discards a broken connection instead of pooling it (`NpgsqlPooledOutboxStore.cs:37`) and keepalive runs every 30 s.
  - **Open transaction at return:** a rolled-back batch still pays its rollback (D1 "Rollback on dispose", 0.048 vs 0.079 ms). Npgsql rolls back the open transaction on close regardless of this option.
- Doc follow-ups, not code:
  - Put the opt-in snippet in README (currently only in `guide.md:446-488`).
  - Fix `options.md:296`, which gives an unsourced 23%. Replace it with the D1 numbers above or attach host and run.
  - Run `RentAndReturnPooledConnectionBenchmark` on the quiet KVM so the README can cite No Reset alone.

Memory: nothing from stored notes bore on this topic. Nothing new to save.