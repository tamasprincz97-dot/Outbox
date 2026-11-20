# Session Log: 08-11-2026 16:31 - Unpinned command pool benchmarks

## Quick Reference (for AI scanning)
**Confidence keywords:** Princz.Outbox, Npgsql 10.0.3, NpgsqlCommand, NpgsqlBatch, NpgsqlBatchCommand, prepared statements, _p1 does not exist, 26000, command pool, connection pool, dispatch slots, pinned connection, lane connection, No Reset On Close, Enlist, synchronous_commit, Minimum Pool Size, multiplexing, BenchmarkDotNet, DataAccessModesBenchmark, OutboxDatabase benchmarks, refactor, benchmark, research
**Projects:** Princz.Outbox (worktree `C:\Users\tamas\source\repos\Outbox-alloc`, branch `perf/dispatch-allocations-v3`), CommandPool reference repo
**Outcome:** Built an unpinned command pool with preparation handled separately, proved why pooled `NpgsqlBatch` fails, and benchmarked every main-flow database operation; the cost is taking a connection per batch, not the command object.

## Decisions Made
- Command pooling and preparation are separate concerns: `Utils/NpgsqlCommandPool.cs` (pool of command objects, bound to a connection only while rented) and `Utils/NpgsqlPreparation.cs` (`EnsurePreparedAsync`: prepare only if not prepared on the current physical connection).
- Pooled commands that need one round trip (UPDATE + COMMIT, INSERT + COMMIT) are multi-statement `NpgsqlCommand`s with named parameters, never pooled `NpgsqlBatch`es (Npgsql 10.0.3 cannot move a prepared batch command between connections).
- Dispatch slots (`NpgsqlBatchBuffers`) deleted; store rents pooled connections per batch. Array writer insert now prepared.
- Rejected the "command pool keyed by connection id" idea: the only public id is the backend PID, which can be reused after a crash, so a stale batch could run the wrong `_p1`; benchmarks also show moving commands costs nothing measurable.
- Rejected multiplexing (explicit Prepare throws under it; transactions bind a connector anyway).
- Benchmarks renamed by use case and split per operation (user request).

## Key Learnings
- Npgsql keeps prepared statements per physical connection (`PreparedStatementManager.BySql`, keyed by SQL), persistent across `Close()`. `NpgsqlCommand` detects a connection change (`_connectorPreparedOn`) and resets; `Prepare()` on a connection that already has the statement is a lookup with no round trip.
- A prepared `NpgsqlBatchCommand` moved to another connection executes the old statement name and fails with `26000: prepared statement "_p1" does not exist`, even after `PrepareAsync`, even after reassigning `CommandText`. Only a brand-new `NpgsqlBatchCommand` works. This was the cause of the earlier session's `_p1` failures.
- Pooled open/close does no network I/O (verified in source): open takes a connector from a FIFO channel (checks only IsBroken and Connection Lifetime, default 3600 s); close returns it and prepends a reset (`SET SESSION AUTHORIZATION DEFAULT;RESET ALL;CLOSE ALL;UNLISTEN *;SELECT pg_advisory_unlock_all();DISCARD SEQUENCES;DISCARD TEMP` when prepared statements exist, else `DISCARD ALL`) to the next query. BEGIN is also prepended. Close sends a real ROLLBACK if a transaction is still open.
- Despite no I/O, renting a connection per batch costs ~0.45 ms (1 lane) / ~0.85 ms (4 lanes) per batch and ~6 KB allocation; cause not yet isolated. No Reset On Close does not remove it.
- `Enlist=true` (default) checks `Transaction.Current` on every pooled open; Npgsql docs say this costs "more time than you'd think". Benchmarks used `Enlist=false`, so production pays more.
- All benchmark writes end in ROLLBACK instead of COMMIT, so no WAL flush is measured; absolute numbers are low and `synchronous_commit=off` cannot show its effect.

## Solutions & Fixes
- Production read/save: rent `NpgsqlOutboxReadCommand` / `NpgsqlOutboxSaveCommand` from per-store pools, `Bind(connection, transaction, ...)`, `await command.EnsurePreparedAsync(ct)`, execute, return.
- Save command builds its four shapes (complete, retry, both, probe) lazily; each shape owns its parameters, all share the value lists.
- Insert: `NpgsqlArrayWriteBuffer` has two shapes (insert, insert + end statement); `end` defaults to `COMMIT`, benchmarks pass `ROLLBACK`.

## Files Modified (all under `C:\Users\tamas\source\repos\Outbox-alloc`, uncommitted)
- `Princz.Outbox/Utils/NpgsqlPreparation.cs` (new): `EnsurePreparedAsync`, documents the batch limitation.
- `Princz.Outbox/Utils/NpgsqlCommandPool.cs` (new): `IPooledNpgsqlCommand`, `NpgsqlCommandPool.Create<T>`.
- `Princz.Outbox/Outbox/Storage/NpgsqlOutboxCommands.cs` (new): read and save commands; `CompleteSql`/`RetrySql` now named parameters (`@completed`, `@retry_ids`, `@retry_counts`, `@retry_errors`, `@retry_delays`, `@max_retries`).
- `Princz.Outbox/Outbox/Storage/NpgsqlOutboxStore.cs`: slot pool replaced by `_reads`, `Saves`, `_batches` pools; `ConnectionLease` no longer `IDisposable`.
- `Princz.Outbox/Outbox/Storage/NpgsqlOutboxReadBatch.cs`: holds lease, transaction, messages, store; save rents command; dispose returns connection and messages.
- `Princz.Outbox/Outbox/Storage/NpgsqlBatchBuffers.cs`: deleted.
- `Princz.Outbox/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlArrayWriteBuffer.cs`: multi-statement command shapes, named params, `IPooledNpgsqlCommand`; policy class removed.
- `NpgsqlOutboxUnitOfWorkProvider.cs`, `NpgsqlArrayOutboxUnitOfWork.cs`: use `NpgsqlCommandPool` and `EnsurePreparedAsync`.
- `Princz.Outbox.Test/TestCases/NpgsqlCommandReuseTests.cs` (new): command moves, multi-statement moves, killed connection, and a test pinning the batch limitation.
- `Princz.Outbox.Benchmark/Benchmarks/Outbox/OutboxDatabase/` (new): `OutboxDatabaseBenchmarkBase`, `InsertOutboxMessagesInBusinessTransactionBenchmark`, `QueryPendingOutboxMessagesBenchmark`, `MarkOutboxMessagesProcessedBenchmark`, `ScheduleOutboxMessageRetriesBenchmark`, `QueryAndMarkProcessedOutboxBatchBenchmark`, `RentAndReturnPooledConnectionBenchmark` (written, not built or run).
- `Princz.Outbox.Benchmark/.../DataAccessModesBenchmark.cs`, `QueryUnprocessedOutboxMessagesBenchmark.cs`: corrected SQL (from earlier in the session).
- `docs/performance/release-notes.md`: unpinned store and prepared Array insert.
- `docs/performance/benchmark-results-2026-11-08.md` (section 4b corrected-SQL results), `docs/performance/handover-2026-11-08-dispatch-simplification.md`.

## Setup & Config
- PostgreSQL in Docker: `outbox-dataaccess-bench-pg` on `127.0.0.1:5432`, user/password `postgres`/`postgres`.
- Benchmark databases: `outbox-benchmark-100000` (DataAccessModes), `outbox-mainflow-benchmark` (OutboxDatabase classes, 10 000 rows of 150 B, seeded once).
- Benchmark connection strings: `MaxAutoPrepare=0`, `Enlist=false`, `Timeout=60`, `MaxPoolSize=100`; no-reset variant adds `NoResetOnClose=true`.
- Run: `cd Princz.Outbox.Benchmark; dotnet run -c Release --no-build -- --filter "*OutboxDatabase.<Class>*"`. Each case takes about 2 minutes out of process; `--inProcess` is faster but ignores server GC.
- Logs of runs: scratchpad `C:\Users\tamas\AppData\Local\Temp\claude\3e9fa871208c477e\94edff88-4f7c-4688-87e7-53ff7f210a93\scratchpad\` (`mf-batch-final.log`, `db-*.log`, `dataaccess-fair.log`).

## Results
DataAccessModesBenchmark, corrected SQL, batch 100: every Npgsql variant 1.11–1.32 ms (tie); production slab allocates least (6.53 KB). No pooling technique beats the slab.

Query pending + mark processed, one batch (old name `DispatchBatchBenchmark`):

| Strategy | 1 lane | 4 lanes | Alloc (1 lane) |
|---|---:|---:|---:|
| FreshPrepared | 1.753 ms | 3.155 ms | 13.62 KB |
| PooledPrepared (current) | 1.763 | 3.038 | 8.95 KB |
| PooledPreparedNoReset | 1.969 | 3.025 | 8.42 KB |
| PooledPreparedLaneConnection | 1.299 | 2.211 | 2.63 KB |
| Pinned (old slots) | 1.345 | 2.181 | 2.69 KB |

Insert outbox messages in business transaction (ties within noise; pooling saves ~19 KB per commit; Fresh at 4 lanes 36 ms ±12 is an anomaly to rerun):

| Strategy | 1 lane | 4 lanes | Alloc (1 lane) |
|---|---:|---:|---:|
| Fresh | 2.490 | 36.017 | 21.94 KB |
| FreshPrepared | 2.208 | 3.568 | 22.36 KB |
| Pooled (Array before) | 2.397 | 3.633 | 2.9 KB |
| PooledPrepared (now) | 2.626 | 3.368 | 2.77 KB |
| PooledPreparedNoReset | 2.116 | 3.612 | 2.7 KB |

## Pending Tasks
- Finish the background run: `QueryPendingOutboxMessagesBenchmark` (8/10 at save time), `MarkOutboxMessagesProcessedBenchmark`, `ScheduleOutboxMessageRetriesBenchmark`.
- Build and run `RentAndReturnPooledConnectionBenchmark` after that run (do not build while it runs).
- Decide on lane-held connections: each processing lane opens one connection for a drain and returns it when idle; lanes then own their read and save commands, so the processing-side command pool can go. Writer keeps its pool.
- Consider a dedicated processor data source: `Enlist=false`, `Minimum Pool Size`=lanes, `Maximum Pool Size`=lanes+2, `Application Name=outbox-processor`, `Options=-c synchronous_commit=off`, `Keepalive=30` if lanes hold connections.
- Make the write benchmarks COMMIT (restoring rows between iterations) so WAL flush is measured.
- Rerun the insert Fresh case at 4 lanes.
- Add all results to `docs/performance/benchmark-results-2026-11-08.md` and the handover; commit (no AI attribution, identity `Tamas Princz <tamas.princz3@gmail.com>`).

## Errors & Workarounds
- `_p1 does not exist` with pooled `NpgsqlBatch`: replaced by multi-statement `NpgsqlCommand` with named parameters.
- `WarmSequentialDispatch_AllocatesOnlyItsTimeLimits` fails (16 896 B vs 512 B limit) both with and without this change; pre-existing, unrelated (in-memory store).
- A benchmark run died on a 15 s connect timeout through the Docker port proxy; set `Timeout=60`.
- A `timeout 900` wrapper killed a long dry run; long runs now go to the background without a time limit.
- Folder rename was refused once (locked); renamed classes in place, then the folder.

## Key Exchanges
- User asked why benchmarks recreate a connection per operation and asked for less harsh, per-operation benchmarks with descriptive names; split into five use-case classes.
- User proposed a command pool that returns a command for a given connection; analysed and rejected with evidence (connection cost dominates; PID reuse hazard).
- User asked whether pooling makes sense for a single call site: the processor needs no pool once lanes own connections; the writer still benefits (allocation).
- Diagrams drawn: strategy timelines for one batch and for the insert, prepared-statement placement, and a bar chart of batch times.

## Custom Notes
None

---

## Quick Resume Context
Work lives in the `Outbox-alloc` worktree, all uncommitted. The unpinned command pool is built and tested (288/289, one pre-existing failure). Benchmarks show that holding one connection per processing lane matches the old pinned slots and that renting a connection per batch costs 35–40%; next steps are the isolation benchmark, the remaining per-operation results, and deciding on lane-held connections plus a dedicated processor data source.

---

## Raw Session Log

The complete conversation transcript is stored at:
`C:\Users\tamas\.claude\projects\C--Users-tamas-source-repos-Outbox\94edff88-4f7c-4688-87e7-53ff7f210a93.jsonl`

Chronological outline of this part of the session:
1. Corrected-SQL DataAccessModes run finished; results added to the benchmark document and handover (section 4b) and sent.
2. Explained why the production read allocates least (pooled slab, descriptors, pooled command).
3. Researched Npgsql prepared-statement ownership; built `NpgsqlPreparation` and `NpgsqlCommandPool`, removed slots, moved the store, read batch and Array writer onto pooled commands.
4. Reproduced and pinned the `NpgsqlBatchCommand` move failure; switched to multi-statement commands with named parameters.
5. Full test suite: 288/289 (pre-existing failure confirmed on HEAD).
6. First single benchmark class replaced by five per-operation, use-case-named classes with No Reset On Close and lane-connection variants.
7. Quick and full batch results; diagrams; research workflow on connection-string options and pooled open/close path, verified against source.
8. Insert results finished; remaining per-operation runs and the isolation benchmark pending.
