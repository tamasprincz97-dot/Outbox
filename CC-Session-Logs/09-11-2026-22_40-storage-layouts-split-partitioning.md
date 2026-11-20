# Session Log: 09-11-2026 22:40 - storage-layouts-split-partitioning

## Quick Reference (for AI scanning)
**Confidence keywords:** Princz.Outbox, Outbox-alloc, perf/dispatch-allocations, E10 pooled vs lanes, NpgsqlLaneOutboxStore drop idle lanes, ClearPool, diagnostics image, pg_stat_monitor, HypoPG, pg_hint_plan, pg_stat_statements, pgstattuple, pg_walinspect, research adoption review, source-note sweep, skill lenses, storage seam, OutboxStorageLayout, OutboxLayoutSql, IOutboxRetention, split by mutability, outbox_message_records, outbox_message_state, content_format, content_encoding, ULID ids, occurred_on_utc dropped, outbox.message_time, MaxIdClockSkew, traceparent, correlation_id, IOutboxCorrelated, id-range partitioning, REVISION 4, OutboxCompletion DeleteState, vacuum_truncate, per-table autovacuum, btree fillfactor 100, no foreign keys, id-range keyset retention, HOT updates, two-partition LIST design, Trade Republic outbox, E12 benchmark, workflows
**Projects:** Princz.Outbox, repo `C:\Users\tamas\source\repos\Outbox-alloc`, branch `perf/dispatch-allocations` (pushed to origin up to `df218e6`); research `C:\Users\tamas\source\repos\Research\outbox-inbox`
**Outcome:** Lanes recovery fixed and measured; diagnostics Postgres image built; full research adoption review published; a switchable storage seam plus an optional split-by-mutability layout, per-row format columns, time-ordered ids, optional id-range partitioning and physical tuning designed (REVISIONS 1-7) and being implemented by a long-running workflow; E12 benchmark harness in progress, not yet run.

## Commits this session (all pushed)
| Commit | Subject |
|---|---|
| `092a924` | fix: drop every idle lane when one lane's connection breaks (E10 re-run: lanes cb4 recovery 6.07 s -> 2.05 s after backend kill, 5.62 s -> 0.06 s after restart) |
| `03dfec5` | chore: diagnostics Postgres image with pg_stat_monitor, HypoPG and pg_hint_plan |
| `df218e6` | docs: research adoption review with skill-lens priorities and source-note sweep |
Earlier in the same long session (before a compaction): `084747f` E2 300 s + PgDiagnostics, `4d5934b` E1/E9 ported to claim lanes, `c587187` E10 harness/results, `76cf78a` Lanes doc note.

## Decisions Made
- **Lanes:** a lane returned with a broken connection clears the Npgsql pool and drops every idle lane. Pooled stays the default (no read advantage on localhost); Lanes opt-in with no recovery penalty.
- **Diagnostics image** (`benchmarks/Experiments/Shared/pg-diagnostics`, container `outbox-diagnostics-pg` on 127.0.0.1:55433): pg_stat_monitor 2.4.0, HypoPG 1.4.5, pg_hint_plan REL17_1_7_2, preloaded `pg_stat_statements,pg_stat_monitor,pg_hint_plan`. pg_stat_monitor plan capture OFF (it breaks EXPLAIN over HypoPG hypothetical indexes). Never used for timed numbers.
- **Rejected tools** (with measurements in docs/reviews/2026-11-09-postgres-tooling.md): pg_qualstats, dexter, pg_flame, aqo, citus, pg_ivm. Best index tooling = HypoPG + pg_hint_plan + pgstatindex + measured runs, not advisors.
- **Storage seam:** `OutboxStorageLayout { SingleTable (default), Split }`, all layout SQL in internal `OutboxLayoutSql`, cleanup behind `IOutboxRetention`; a custom storage = register IOutboxStore + IOutboxRetention + IOutboxUnitOfWorkProvider before the library (TryAdd).
- **REVISION 1:** split by mutability, not payload: `outbox_message_records` (immutable: id, type_id, content_format, content_encoding, traceparent, correlation_id, content) and `outbox_message_state` (mutable: id, processed_on_utc, next_retry_at, failed_permanently_on_utc, retry_count, error).
- **REVISION 2:** per-row `content_format`/`content_encoding` smallint; no length column (`octet_length` reads the header); breaking serializer contract; no MessagePack in-body prefix.
- **REVISION 3:** ids must be ULID/UUIDv7; `occurred_on_utc` dropped; `outbox.message_time(id)`; fresh claim orders by id in both layouts.
- **REVISION 4:** optional id-range partitioning (`OutboxPartitioning`, EnableSql on new DB, `AddOutboxPartitioning()`), partition-drop retention, no DEFAULT partition, no FKs in partitioned mode, maintenance under a transaction-scoped advisory lock, MaxPartitions 48.
- **REVISION 5 (owner picked "Integration" bundle):** traceparent + correlation_id columns (IOutboxCorrelated), error capped 2 KiB type+message, AMQP timestamp from id, counters/histogram/gauge, per-batch ActivitySource span, per-type routing key, batch size <= 1000, MaxIdClockSkew 1 min, NO legacy compatibility (there is no old database), no OutboxLayoutSwitch.
- **REVISION 6:** fresh index `(id)` only (hand-written 2nd Split migration allowed), no foreign keys anywhere, no FK-convention indexes, retention walks the PK by id range (keyset, `outbox.id_upper_bound`), processed indexes dropped, `OutboxCompletion { MarkProcessed, DeleteMessage, DeleteState }` replacing DeleteOnComplete (DeleteState = Split only, delete state row, keep record as history), churn-table `vacuum_truncate=off` + per-table autovacuum, PK btree fillfactor 100.
- **REVISION 7:** two-partition (processed/unprocessed LIST) design measured as harness-only E12 arm L1-LP, not adopted (row moves, moved-tuple 40001 errors under SKIP LOCKED, no global PK, retention unsolved). Split + DeleteState gives the same hot/cold effect.
- **HOT updates are impossible** on these tables: every update changes a column used in a partial-index predicate. Hence DeleteState instead of fillfactor tricks.

## Key Learnings
- Repo E9 already prototyped a payload split: completion WAL ~427 B at every size, dead tuples 7-40x fewer, but insert WAL +200 B, claim buffers 2x, end-to-end WAL a wash (2 reps).
- Research adoption: 127 ideas -> 32 adopted, 34 adopted differently, 8 measured and rejected, 22 partial, 26 not adopted, 5 out of scope. Source sweep: 101 findings, 9 high.
- High findings: repo E7 NOTIFY prototype is a trigger inside the producer transaction (global commit lock anti-pattern); foreign long transaction while dispatch keeps claiming is untested; time-partitioned inbox breaks dedup uniqueness; quorum queues need raised flow-control credits and default delivery limit 20 drops messages without a DLX; version gate belongs in the claim query; the 32.5k msg/s reference came from a removed MassTransit batch publish.
- Column tetris on both split tables is already padding-free; NULLs cost 0 bytes.
- Split inserts: batch = one CTE statement per message in one NpgsqlBatch (1 round trip); array = one statement; COPY = two COPYs + separate COMMIT; EF = batched.

## Files Modified (this session; much still uncommitted, written by the implementation workflow)
- `Princz.Outbox/Outbox/Storage/NpgsqlLaneOutboxStore.cs`, `OutboxDispatchConnections.cs`, contract test `BrokenLane_DropsEveryIdleLane_SoOnlyOneBatchFails` (committed).
- `benchmarks/Experiments/Shared/PgDiagnostics.cs` (monitor.csv), `Shared/pg-diagnostics/Dockerfile` (committed).
- `docs/reviews/2026-11-09-research-adoption.md` + `-appendix.md` (committed), `docs/reviews/2026-11-09-outbox-articles-review.md` (uncommitted).
- `docs/design/2026-11-09-storage-layouts.md`: the plan with REVISIONS 1-7 at the top, plus spike results (uncommitted).
- Uncommitted, in progress by the workflow: `OutboxStorageLayout.cs` (OutboxLayoutSql), `IOutboxRetention.cs`, store/commands/writers/provider/cleanup/registration, EF entity/config/contexts, Split migrations + `outbox-split.sql`, regenerated `outbox.sql`, serializers, publishers, partitioning, tests, `benchmarks/Experiments/e12-split-layout/`.

## Setup & Config
- Timed Postgres: `outbox-comparisons-pg` 127.0.0.1:55432, password `outbox_compare`, db `outbox_compare` (pg_stat_statements preloaded). Diagnostics: `outbox-diagnostics-pg` 127.0.0.1:55433 same password. Harnesses use `OUTBOX_COMPARISON_CONNECTION`.
- Commit with `git -c user.name="Tamas Princz" -c user.email="tamas.princz3@gmail.com" commit`, no AI attribution, stage explicit paths, exclude raw/ BenchmarkDotNet.Artifacts / reads.csv / plans.
- Implementation workflow: script `C:\Users\tamas\.claude\projects\C--Users-tamas-source-repos-Outbox\94edff88-4f7c-4688-87e7-53ff7f210a93\workflows\scripts\storage-layout-implementation-wf_e78fa646-05c.js`, run id `wf_e78fa646-05c` (resume with scriptPath + resumeFromRunId; completed stages replay from cache). Stages: spike, seam, split, format, ids, integration, partition-spike, partitioning, tuning, tests, harness, review x2, fix.

## Pending Tasks
- Implementation workflow (task `wd1zawajh`) is on the **harness** stage (E12 harness incl. L1-LP arm, smoke run, docs), then review (SQL/locking; seam/tests/harness) and a fix stage (full tests + smoke). When it completes: check reports, test counts, review findings; commit in logical pieces; then run E12 `--profile standard` (several hours, longer than 2.5 h now) on the timed container; write up per the fixed decision rules.
- Not yet answered by owner: COPY improvement (COPY records then batch-insert state ids with COMMIT); deleting stale CommandPool/NativePrepareStore projects (owner did not approve; left untouched).
- Plan backlog from the adoption review: E11 lease vs held claim; allocation test red baseline (`WarmSequentialDispatch_AllocatesOnlyItsTimeLimits`); hygiene (Polly.Core, C6 timezone test, timeouts); monitoring docs; E1 on shipped two-lane design; long-transaction run; E5 rerun; remote/quorum runs; inbox dedup key.

## Errors & Workarounds
- E10 re-run harness build blocked while running (exe locked) — harmless.
- pg_stat_monitor build on Alpine needed `openssl-dev krb5-dev` and `with_llvm=no`; pg_hint_plan needed `flex bison`.
- HypoPG EXPLAIN failed with "cache lookup failed for index" while pg_stat_monitor plan capture was on -> capture off by default.
- Workflow redirects: stopped/resumed the implementation run at stage boundaries (watcher on journal.jsonl labels) to add new stages without losing finished ones.

## Key Exchanges
- User: split by mutability, not by payload. Then: store format/encoding per row; length not needed. Then: ids carry time -> drop occurred_on_utc -> partition by id. Then: read 9 outbox articles -> picked Integration bundle. Then: column tetris / fillfactor / indexes / HOT -> REVISION 6. Then: two-partition design -> measure as L1-LP arm, don't interrupt running tests.

## Custom Notes
None.

---

## Quick Resume Context
Branch `perf/dispatch-allocations` in `C:\Users\tamas\source\repos\Outbox-alloc` holds large uncommitted work from the storage-layout implementation workflow (run `wf_e78fa646-05c`); the source of truth for what it implements is `docs/design/2026-11-09-storage-layouts.md` REVISIONS 1-7 (newest first at the top). Next: wait for the workflow (harness -> review -> fix), verify tests and smoke run, commit, run E12, write results against the pre-fixed decision rules.

---

## Raw Session Log
The full transcript is at `C:\Users\tamas\.claude\projects\C--Users-tamas-source-repos-Outbox\94edff88-4f7c-4688-87e7-53ff7f210a93.jsonl`. Condensed chronology of this part of the session:
1. Lanes fix ("Yes, fix lanes") -> test, E10 re-run, commit 092a924.
2. "What PostgreSQL plugins have you adopted?" -> pg_stat_statements, pgstattuple, pg_walinspect in use; others approved.
3. "Reconsider pg_stat_monitor, install explicitly; why reject the others?" -> diagnostics image, reasons from measured re-review.
4. "Better extension for index optimization?" -> HypoPG + pg_hint_plan; "Add them" -> image rebuilt, verified, commit 03dfec5.
5. Research docs review with 9 skills -> two workflows (inventory+verify+lenses; 174-note sweep) -> docs/reviews/2026-11-09-research-adoption*.md, commit df218e6.
6. "Benchmark separate table outbox design ... optional architecture ... switchable abstractions" -> design workflow (map, 3 designs, 2 judges) -> plan -> implementation workflow.
7. Revisions 1-7 from successive owner decisions (see Decisions).
8. Status checks; "Table split benchmark results?" -> none yet, E9 numbers given.
9. "Save to obsidian, prepare for compact" -> this log.
