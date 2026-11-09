# Postgres tooling for Princz.Outbox: decision document

**Scope.** This covers 19 extensions and tools, judged against the library's hot SQL: the claim and retry-claim queries, completion by UPDATE or DELETE, batched cleanup, and inserts from application transactions. The library ships as a NuGet package used against customer databases, so it must never **require** an extension. Development runs on Docker `postgres:17-alpine`, and benchmarks live in `benchmarks/Experiments` (E1-E9). Availability and version facts come from the cited primary sources. "Unknown" or "unverified" means exactly that.

---

## 1. Summary

| Tool | What it is | Fit | Verdict |
|---|---|---|---|
| pg_stat_statements | Core contrib. Per-statement time, blocks and WAL stats | Dev harness and user docs | **Adopt now**, and recommend it in docs |
| auto_explain | Core contrib. Logs plans of slow statements | Dev harness and user docs | **Adopt** for diagnostic runs only (not timed runs). Docs mention it, excluding Neon |
| pgstattuple | Core contrib. Exact counts of dead tuples, free space and index density | Dev harness and user docs | **Keep and extend** to indexes and TOAST. Document for users |
| pg_buffercache | Core contrib. Shows what is in shared_buffers | Dev harness | **Adopt** as an occasional probe |
| pg_prewarm | Core contrib. Loads relations into the cache | Dev harness | **Adopt** to control cache state in benchmarks |
| HypoPG | Hypothetical indexes and hiding real indexes from the planner | Dev harness | **Installed** (1.4.5) in the diagnostics image, for "what if" index questions |
| pg_hint_plan | Comment hints that force a scan or join method | Dev harness | **Installed** (PG17 1.7.2) in the diagnostics image, preloaded: measure the plan the planner did not pick |
| dalibo/pev2 | EXPLAIN visualizer, works as one offline HTML file | Dev harness and docs | **Adopt**. Best visualizer here |
| pgmq | SQL-only queue (SQS-style) | Design reference and benchmark baseline | **Do not adopt**. Borrow ideas (section 4) |
| pg_wait_sampling | Background wait-event sampler | Dev harness, optional | **Defer**. Poll `pg_stat_activity` first |
| ankane/pghero | Web dashboard | Docs pointer and dev convenience | Mention in docs **after** the raw queries |
| pg_squeeze | Online table rewrite to remove bloat | Docs only, last resort | Short docs paragraph next to pg_repack |
| pgassistant-community | Self-hosted advisor web app with an optional LLM | Dev, one-off | Low priority: a second opinion at most, LLM off |
| pg_stat_monitor | Percona's pg_stat_statements alternative | Dev harness, diagnostics image only | **Installed** in a separate diagnostics image (see the re-review below). Not in the timed containers |
| pg_qualstats | Predicate stats and an index advisor | None | Reject |
| ankane/dexter | Automatic indexer built on HypoPG | None | Reject |
| mgartner/pg_flame | Flamegraph of EXPLAIN output | None | Reject |
| postgrespro/aqo | Adaptive query optimizer that needs a patched Postgres core | None | Reject |
| citusdata/citus | Distributed Postgres | None | Reject, with at most a docs note |
| pg_ivm | Incrementally maintained materialized views | None | Reject |

---

## 2. Adopt now for development and benchmarks

### 2.1 Docker setup

`pg_stat_statements`, `auto_explain`, `pgstattuple`, `pg_buffercache`, `pg_prewarm` and `pg_walinspect` all ship in `postgres:17-alpine`. Only `pg_stat_statements` and `auto_explain` need preloading. HypoPG and pg_wait_sampling are **not** bundled.

**Two compose profiles, so instrumentation does not skew the timings:**

```yaml
# benchmark profile (timed runs)
command: >
  postgres
  -c shared_preload_libraries=pg_stat_statements
  -c pg_stat_statements.track_planning=off
```

```yaml
# diagnostics profile (plans and WAL breakdowns, never compared against timed numbers)
command: >
  postgres
  -c shared_preload_libraries=pg_stat_statements,auto_explain
  -c auto_explain.log_min_duration=50ms
  -c auto_explain.log_analyze=on
  -c auto_explain.log_buffers=on
  -c auto_explain.log_wal=on
  -c log_destination=jsonlog
  -c logging_collector=on
```

- `auto_explain` must be enabled for the server or the database. One way is `ALTER DATABASE bench SET session_preload_libraries = 'auto_explain'` plus `ALTER DATABASE bench SET auto_explain.…`. A `LOAD` in the harness's own session does **not** reach the library's pooled Npgsql connections.
- `log_analyze=on` instruments every statement in scope, and the docs warn the cost can be significant. Keep it out of timed runs. `auto_explain.log_timing=off` lowers the cost if timings per plan node are not needed.
- Leave `track_planning` off. The docs warn it can be costly when many connections run identical statements, which is exactly what the claim loop does.

Once per benchmark database, as the Docker superuser:

```sql
CREATE EXTENSION IF NOT EXISTS pg_stat_statements;
CREATE EXTENSION IF NOT EXISTS pgstattuple;
CREATE EXTENSION IF NOT EXISTS pg_buffercache;
CREATE EXTENSION IF NOT EXISTS pg_prewarm;
CREATE EXTENSION IF NOT EXISTS pg_walinspect;  -- already used
```

HypoPG needs a separate image. Either use a Debian `postgres:17` base with PGDG `postgresql-17-hypopg`, or build from source on Alpine (musl effort not tested). Keep it out of the default image.

### 2.2 What each experiment gains

| Tool | Harness change | What it answers |
|---|---|---|
| pg_stat_statements | Run `SELECT pg_stat_statements_reset();` before each run. Afterwards, read `calls, mean_exec_time, rows, shared_blks_hit/read/dirtied/written, wal_records, wal_fpi, wal_bytes` for the claim, retry claim, completion UPDATE or DELETE, cleanup DELETE and inserts | Which statement produces the client-side WAL and dirtied pages, for example completion by UPDATE versus DELETE. `id = ANY($ids)` normalizes to one entry, so batch size does not split the stats |
| pg_walinspect (keep) | Stay the source of **total** WAL per message (LSN deltas) | pg_stat_statements misses VACUUM WAL. It charges side-effect WAL (pruning, full-page images triggered by a read) to whichever statement triggered it, and commit-record WAL to the COMMIT entry |
| pgstattuple | After each churn run, also call `pgstatindex('outbox."IX_outbox_messages_pending"')` and the other partial indexes, plus `pgstattuple(<reltoastrelid>)` | Whether bottom-up deletion and VACUUM keep the claim index compact (`avg_leaf_density`, `deleted_pages`), and how much TOAST bloat payloads above about 2 KB cause |
| auto_explain (diagnostics profile) | Collect plans from the jsonlog | Whether the pending partial index is still chosen under bloat, and the buffer counts the LIMIT scan touches. EXPLAIN does **not** report how many rows SKIP LOCKED skipped or how many index entries were dead, so those must be inferred from buffer counts |
| pev2 | Save `EXPLAIN (ANALYZE, BUFFERS, SETTINGS, FORMAT JSON)` of each hot statement at small and large backlog, clean and bloated, next to the BenchmarkDotNet output. Run claim and completion inside `BEGIN … ROLLBACK` | Visual diff of pages touched before LIMIT is satisfied. Use the standalone `pev2.html` offline, not the hosted service |
| pg_buffercache | Sample buffer and dirty-buffer counts per outbox relation, TOAST relation and index, filtered by `reldatabase` | Explains the WAL and bloat numbers. It does not change them |
| pg_prewarm | After loading fixtures, prewarm the heap, each partial index and TOAST | Repeatable warm-start runs. Restarting the container does not drop the host OS page cache, so "cold" runs understate the cold penalty unless the host cache is dropped too |
| HypoPG (separate image) | `ANALYZE` a realistic fixture of pending, retry-due and processed rows, then `hypopg_create_index` or `hypopg_hide_index` | Candidates such as a partial index `(processed_on_utc) WHERE processed_on_utc IS NOT NULL` for cleanup, or one combined claim/retry index. Statistics on a queue table are volatile, so treat results as hints, then build the index for real and measure |
| `pg_stat_activity` polling (no extension) | Poll every few milliseconds during contention runs | `wait_event_type`/`wait_event`, time spent `idle in transaction` during RabbitMQ publishes, `age(backend_xmin)`. This replaces pg_wait_sampling unless it proves too coarse |

pg_buffercache query (filtering by database avoids relfilenode collisions across databases):

```sql
SELECT c.relname, count(*) AS buffers, sum(b.isdirty::int) AS dirty
FROM pg_buffercache b
JOIN pg_class c ON b.relfilenode = pg_relation_filenode(c.oid)
WHERE b.reldatabase = (SELECT oid FROM pg_database WHERE datname = current_database())
  AND (c.relnamespace = 'outbox'::regnamespace
       OR c.oid = (SELECT reltoastrelid FROM pg_class WHERE oid = 'outbox.outbox_messages'::regclass))
GROUP BY 1;
```

---

## 3. Recommend to users in docs

Add a **"Monitoring and troubleshooting"** page. Put the raw catalog queries first, because they work on any provider. Name the optional tools after that. Nothing in the library may call any of them.

**3.1 Long transactions pinning the xmin horizon** (no extension needed). A broker stall can hold the claim transaction open for up to 30 s.

```sql
SELECT pid, application_name, state,
       now() - xact_start AS xact_age,
       age(backend_xmin)  AS xmin_age,
       wait_event_type, wait_event, left(query, 80) AS query
FROM pg_stat_activity
WHERE backend_xmin IS NOT NULL
ORDER BY age(backend_xmin) DESC;
```

**3.2 Dead tuples and autovacuum activity** (no extension needed):

```sql
SELECT relname, n_live_tup, n_dead_tup, n_tup_upd, n_tup_hot_upd, n_tup_del,
       last_autovacuum, last_autoanalyze, autovacuum_count
FROM pg_stat_user_tables
WHERE schemaname = 'outbox';
```

**3.3 Per-table autovacuum.** Document the syntax. The values should come from E-series results, not be guessed:

```sql
ALTER TABLE outbox.outbox_messages SET (
  autovacuum_vacuum_scale_factor = <from benchmarks>,
  autovacuum_vacuum_threshold    = <from benchmarks>,
  autovacuum_analyze_scale_factor = <from benchmarks>
);
```

**3.4 pg_stat_statements** (RDS, Aurora, Azure, Cloud SQL and Neon confirmed. Supabase enables it by default per its query-performance docs). The extension needs `shared_preload_libraries` and the provider's admin role to create. Reading other users' query text needs `pg_read_all_stats`.

```sql
SELECT calls, round(mean_exec_time::numeric, 2) AS mean_ms, rows,
       shared_blks_dirtied, wal_records, wal_fpi, wal_bytes, left(query, 100) AS query
FROM pg_stat_statements
WHERE query ILIKE '%outbox.outbox_messages%'
ORDER BY total_exec_time DESC;
```

Note in the docs that stats reset on Neon compute suspend.

**3.5 Index and table bloat with pgstattuple** (Azure, Cloud SQL, Neon, RDS, Aurora. Supabase unverified). This reads every page, so run it ad hoc and never on a schedule against a large bloated table.

```sql
SELECT * FROM pgstatindex('outbox."IX_outbox_messages_pending"');
SELECT * FROM pgstattuple('outbox.outbox_messages');
```

**3.6 Slow-plan capture with auto_explain**, for RDS, Aurora, Azure (preload) and Cloud SQL (`cloudsql.enable_auto_explain`). Not available on Neon, and unverified on Supabase.

**3.7 Last-resort bloat remediation**, after an incident has drained:
1. Confirm the bloat with pgstattuple.
2. If only the indexes are bloated, run `REINDEX INDEX CONCURRENTLY`.
3. Otherwise use `pg_repack` (RDS, Aurora, Azure, Cloud SQL, Supabase; on Neon only on paid plans after a support ticket) or `squeeze.squeeze_table('outbox','outbox_messages')` (Cloud SQL with `cloudsql.enable_pg_squeeze` + `cloudsql.logical_decoding`, or Azure).

Both rewrites need about 2x the table's disk space and are not MVCC-safe. Neither fixes bloat that comes back because a transaction pins xmin.

**3.8 Optional tools:** PgHero (`ankane/pghero`, 4.1.0 or later, with `disable_kill` set) as a dashboard for the queries above; pev2 standalone to read EXPLAIN output (warn against pasting sensitive plans into explain.dalibo.com).

**3.9 Citus and Azure Elastic Clusters:** a one-line note. Keep `outbox_messages` local or co-located with the business tables, because Citus supports `FOR UPDATE` only in single-shard queries.

---

## 4. Ideas worth borrowing (pgmq and others)

1. **Short-transaction lease claim (pgmq `vt`).** pgmq claims rows with `FOR UPDATE SKIP LOCKED` and then `UPDATE vt = now()+lease` in one short transaction, and the consumer works outside that transaction.
   - Trade-off: one extra non-HOT UPDATE per message (a dead tuple plus WAL), in exchange for never pinning xmin during a broker stall. The cost is redelivery after the lease expires.
   - Commit `e361bc6` just dropped the lease columns, so **measure before reversing that**. This is experiment E11 (section 6; E10 became the pooled-vs-lanes run).
2. **Partition-drop retention.** pgmq uses pg_partman for this. We would use **native** declarative range partitioning on `occurred_on_utc`, opt-in, with no extension. Cleanup becomes `DETACH`/`DROP PARTITION` instead of batched DELETE plus VACUUM. The catch: the PK must include `occurred_on_utc`. Prototype it; do not ship it yet.
3. **Throttled NOTIFY as a wake-up hint (pgmq `enable_notify_insert`).** Keep polling as the source of truth and use NOTIFY only to cut latency.
   - Do **not** copy pgmq's single shared throttle row. Every insert updates it, which may serialize producers (not measured).
   - NOTIFY itself serializes commits (general Postgres behaviour). Measure its cost on insert throughput before offering it.
4. **Wait-state polling instead of an extension** (from the pg_wait_sampling evaluation). The harness polls `pg_stat_activity` and works on any provider.
5. **Skip:** pgmq's archive tables (DELETE+INSERT writes more than our UPDATE), its jsonb payloads, its one-table-per-queue layout and its dynamic SQL through `EXECUTE` (plans are not cached).

Unlogged queues are out of scope, because an outbox needs durability.

---

## 5. Rejected

- **pg_stat_monitor:** not offered by RDS, Aurora, Azure, Cloud SQL or Neon. It needs a custom image, and it makes WAL and block stats inconsistent when run alongside pg_stat_statements.
- **pg_qualstats:** an index advisor for unknown workloads. Ours is a few fixed, hand-indexed statements. Only Cloud SQL offers it.
- **ankane/dexter:** inherits HypoPG's gaps, including Cloud SQL. Its README examples show only single-column indexes (whether it proposes partial indexes is unknown), and `--create` adds write amplification to a churning table.
- **mgartner/pg_flame:** unmaintained since 2020, and our plans are too shallow for a flamegraph to add anything.
- **postgrespro/aqo:** needs a patched Postgres core, has no PG 18 branch, and targets multi-join estimate problems we do not have.
- **citusdata/citus:** the multi-row `FOR UPDATE SKIP LOCKED` claim cannot run across shards, and our bottleneck is single-node churn, not scale-out.
- **pg_ivm:** maintenance holds a view-level ExclusiveLock that serializes writers on UPDATE and DELETE. It is missing on RDS, Aurora and Supabase, and closed to new installs on Neon.
- **pg_wait_sampling (deferred, not rejected):** of the target providers, only Cloud SQL offers it. Build a benchmark image only if `pg_stat_activity` polling cannot explain a contention result.
- **pgassistant-community (for users):** too young to recommend. At most a one-off dev cross-check with the LLM disabled.

---

## 6. Next steps, in order

1. **Compose profiles.** Add `pg_stat_statements` to `shared_preload_libraries` in the benchmark compose file, and add a separate diagnostics profile with `auto_explain`. Run `CREATE EXTENSION` for pg_stat_statements, pg_buffercache and pg_prewarm in the harness setup.
2. **Per-statement stats in the harness.** Reset pg_stat_statements before each E-series run and dump per-statement stats afterwards. Report them next to the pg_walinspect total, and state that VACUUM WAL appears only in the total.
3. **Extend the pgstattuple probes** to `pgstatindex` on each partial index and to the TOAST relation.
4. **Make cache state explicit.** Add a pg_prewarm warm-start step and record warm or cold state in the results.
5. **Plan capture.** Save `EXPLAIN (ANALYZE, BUFFERS, SETTINGS, FORMAT JSON)` for each hot statement at small and large backlog, clean and bloated. Review them in standalone pev2.
6. **Wait-state polling.** Add `pg_stat_activity` polling to the contention experiments (`idle in transaction` time, `age(backend_xmin)`, wait events).
7. **E11, lease claim versus claim held during publish.** Three variants:
   - (a) vt/lease claim in a short transaction;
   - (b) the current claim held open during publish;
   - (c) variant (b) with a 30 s broker stall.

   Measure WAL per message, dead tuples and free space, and xmin age. Decide on the lease design from the results.
8. **Partition-drop retention prototype.** Opt-in native partitioning, compared with batched DELETE cleanup on WAL and bloat.
9. **Index what-ifs.** Build a HypoPG image and check the cleanup-index and combined-claim-index candidates. Build any promising one for real and benchmark it.
10. **Write the "Monitoring and troubleshooting" docs page** (section 3), filling in the autovacuum values from steps 2-8.
11. **Later, only if needed:** throttled-NOTIFY wake-up measurement; a pg_wait_sampling image; a comparison of VACUUM, pg_repack and pg_squeeze.

---

## Sources

- pg_stat_statements: https://www.postgresql.org/docs/17/pgstatstatements.html, https://neon.com/docs/extensions/pg_stat_statements
- auto_explain: https://www.postgresql.org/docs/17/auto-explain.html
- pgstattuple: https://www.postgresql.org/docs/17/pgstattuple.html
- pg_buffercache: https://www.postgresql.org/docs/17/pgbuffercache.html
- pg_prewarm: https://www.postgresql.org/docs/17/pgprewarm.html
- HypoPG: https://github.com/HypoPG/hypopg, https://github.com/HypoPG/hypopg/releases, https://supabase.com/docs/guides/database/extensions/hypopg
- pev2: https://github.com/dalibo/pev2, https://explain.dalibo.com/about
- pgmq: https://github.com/pgmq/pgmq, https://github.com/pgmq/pgmq/blob/v1.13.1/pgmq-extension/sql/pgmq.sql, https://supabase.com/docs/guides/queues
- pg_wait_sampling: https://github.com/postgrespro/pg_wait_sampling
- pghero: https://github.com/ankane/pghero, https://raw.githubusercontent.com/ankane/pghero/master/CHANGELOG.md
- pg_squeeze: https://github.com/cybertec-postgresql/pg_squeeze
- pgassistant-community: https://github.com/beh74/pgassistant-community
- pg_stat_monitor: https://github.com/percona/pg_stat_monitor
- pg_qualstats: https://github.com/powa-team/pg_qualstats
- dexter: https://github.com/ankane/dexter
- pg_flame: https://github.com/mgartner/pg_flame
- aqo: https://github.com/postgrespro/aqo
- Citus: https://github.com/citusdata/citus, https://docs.citusdata.com/en/stable/develop/reference_workarounds.html
- pg_ivm: https://github.com/sraoss/pg_ivm
- Provider extension lists:
  - RDS: https://docs.aws.amazon.com/AmazonRDS/latest/PostgreSQLReleaseNotes/postgresql-extensions.html
  - Aurora: https://docs.aws.amazon.com/AmazonRDS/latest/AuroraPostgreSQLReleaseNotes/AuroraPostgreSQL.Extensions.html
  - Azure: https://learn.microsoft.com/en-us/azure/postgresql/extensions/concepts-extensions-by-engine, https://learn.microsoft.com/en-us/azure/postgresql/extensions/concepts-extensions-versions
  - Cloud SQL: https://docs.cloud.google.com/sql/docs/postgres/extensions
  - Neon: https://neon.com/docs/extensions/pg-extensions
  - Supabase: https://supabase.com/docs/guides/database/extensions

---

## Re-review of five rejected tools (2026-11-09)

Each tool was installed in a throwaway `postgres:17` container, run against a copy of the `outbox_messages` table with our partial indexes and our own statements, and then removed. No container or file belonging to Outbox was changed.

| Tool | Verdict | Changed? | One-line reason |
|---|---|---|---|
| pg_stat_monitor | niche, occasional use | **Yes** (was reject) | Per-minute stats buckets help with long soak or bloat-drift runs. It does not capture plans for UPDATE or DELETE, and its latency histogram can't separate times under 1 ms. Keep it out of the standard E1-E9 image. |
| pg_qualstats | reject | No | It does not record `IS NULL` / `IS NOT NULL` filters, so the claim query and both partial-index conditions leave no trace. |
| dexter (+ HypoPG) | reject | No | It suggests only full indexes on one or two columns, on columns our completion UPDATE writes. It never suggests our partial indexes and ignores write cost. |
| pg_flame | reject | No | Bars are wrong for our plans with subqueries or CTEs: about 2.25 ms shown against 1.73 ms real for cleanup. It drops WAL, has no compare mode and has been unmaintained since 2020. |
| pg_ivm | reject | No | Every writing transaction takes an exclusive lock on the view until commit. Measured cost: 15x lower insert throughput and about 5x WAL per message. |

### pg_stat_monitor (now: niche, occasional use)
- **What it showed:** per-statement stats in time buckets, plus CPU time and `application_name`. The unindexed cleanup DELETE showed up at once as the worst statement for both CPU and latency (mean 7.4 ms against 0.48 ms for the claim). Plans were captured only for plain SELECTs. The claim UPDATE and the cleanup DELETE got no plan. Even after retuning, the latency histogram's lowest useful bucket covers 0.05-1.5 ms, so it can't separate a 0.3 ms claim from a 0.9 ms one.
- **Running it next to pg_stat_statements:** the README warns that the two can disagree. On our statements WAL counts matched almost exactly and block counts differed by about 1.5%. Loading it on its own avoids the issue.
- **Setup that worked:** no PGDG apt package exists for PG17 on Debian trixie. We built it from source with PGXS, which needs `build-essential`, `postgresql-server-dev-17` and `libkrb5-dev`. Then add `shared_preload_libraries='pg_stat_monitor'`, restart, and run `CREATE EXTENSION`. Percona's apt repo was not tried. Overhead was not measured cleanly.
- **Installed (2026-11-09):** `benchmarks/Experiments/Shared/pg-diagnostics/Dockerfile` builds pg_stat_monitor 2.4.0 from source on the same `postgres:17-alpine` base as the timed containers. On Alpine the build needs `build-base`, `openssl-dev` and `krb5-dev`, and `with_llvm=no` skips the JIT bitcode. It preloads `pg_stat_statements,pg_stat_monitor,pg_hint_plan` in that order, with 60 s buckets, 60 buckets and `track_io_timing` on. Plan capture (`pgsm_enable_query_plan`) is **off**: with it on, any EXPLAIN that involves a HypoPG hypothetical index fails with `cache lookup failed for index`, because the capture looks the index up in the catalog. Enable it per session when no hypothetical index is in play. Run it as `outbox-diagnostics-pg` on 127.0.0.1:55433 and point a harness at it with `OUTBOX_COMPARISON_CONNECTION`. `PgDiagnostics` resets pg_stat_monitor with pg_stat_statements and writes `monitor.csv` next to `statements.csv`: one row per statement per bucket, with CPU time, the `resp_calls` histogram and the plan where one is captured. On the timed containers the extension is missing and nothing is written. Overhead is still unmeasured, so numbers from this image are not compared against timed runs.
- **When to use it:** a separate diagnostics image for a long soak, to watch claim latency and WAL per call drift as bloat builds up. Taking periodic pg_stat_statements snapshots from the C# harness gives the same data without a custom build. For docs, it is worth at most one sentence as an optional tool for self-hosted users.
- Sources: https://github.com/percona/pg_stat_monitor · https://github.com/percona/pg_stat_monitor/blob/main/README.md · https://api.github.com/repos/percona/pg_stat_monitor/releases · https://docs.percona.com/pg-stat-monitor/comparison.html · https://docs.percona.com/pg-stat-monitor/

### HypoPG and pg_hint_plan (installed 2026-11-09)
- **Where:** the same diagnostics image, built from source: HypoPG 1.4.5 (`CREATE EXTENSION hypopg`, no preload) and pg_hint_plan `REL17_1_7_2` (preloaded, so hint comments work in every session; queries without one plan as usual). pg_hint_plan's build needs `flex` and `bison` on Alpine.
- **Checked:** on a 100,000-row table with 1% pending rows, `hypopg_create_index('CREATE INDEX ON t (at) WHERE done IS NULL')` makes `EXPLAIN SELECT ... WHERE done IS NULL ORDER BY at LIMIT 10` choose the hypothetical partial index; `hypopg_hide_index` on the real index sends the same query back to Seq Scan + Sort; `/*+ SeqScan(t) */` forces the Seq Scan with the real index present.
- **Workflow for index questions:** screen a candidate with HypoPG (partial, multi-column and INCLUDE definitions all work), force both plans with pg_hint_plan to measure the one the planner did not pick, then build the index for real and measure it in an E1/E9-style run that includes the write cost (WAL, HOT updates, bloat). Neither tool sees write cost, which is what automatic advisors also miss.

### pg_qualstats (reject, unchanged)
- **What it showed:** the claim query produced zero rows, because the tool ignores `IS NULL` / `IS NOT NULL` filters. It did record `next_retry_at <= now()` and the cleanup's `processed_on_utc <` filter, with estimate-error ratios. EXPLAIN (ANALYZE) already shows those estimates for each plan node.
- **Index advisor:** it suggested `btree(id)`, which duplicates the primary key, and `btree(processed_on_utc)`, which only restates that cleanup does a sequential scan.
- **Setup that worked:** the PGDG apt package `postgresql-17-pg-qualstats` 2.1.4, `shared_preload_libraries`, and `sample_rate=1`. The default setting samples almost nothing in a short run. Install the package before preloading it, or the server won't start. Overhead was smaller than run-to-run noise.
- **Why not:** it can't see our main predicates, and what it does see, EXPLAIN already shows.
- Sources: https://github.com/powa-team/pg_qualstats · https://raw.githubusercontent.com/powa-team/pg_qualstats/master/doc/README.md · https://raw.githubusercontent.com/powa-team/pg_qualstats/master/CHANGELOG · https://apt.postgresql.org · https://powa.readthedocs.io/en/latest/components/stats_extensions/pg_qualstats.html

### dexter + HypoPG (reject, unchanged)
- **What it showed:** with no indexes on the test table, it suggested full single-column indexes on `occurred_on_utc`, `next_retry_at` and `processed_on_utc`, never our partial indexes. With our indexes in place it reported "No new indexes found" and "Low initial cost".
- **Why the suggestions are harmful:** an index on `processed_on_utc` covers a column that every completion UPDATE writes. That would lose HOT updates and add write amplification.
- **Setup that worked:** `postgres:17` plus the apt package `postgresql-17-hypopg`, then the `ankane/dexter` container (0.6.3) with `--stdin --input-format sql`. Without `--input-format sql` it silently processes 0 queries. It is read-only and adds no runtime overhead.
- **Why not:** it ignores write cost, WAL, bloat and lock contention. If we need what-if index tests, call HypoPG directly (`hypopg_create_index` plus EXPLAIN); that needs only the apt package. Don't recommend dexter to users, because it pushes them toward harmful indexes on the outbox table.
- Sources: https://github.com/ankane/dexter · https://raw.githubusercontent.com/ankane/dexter/master/CHANGELOG.md · https://hub.docker.com/r/ankane/dexter · https://github.com/HypoPG/hypopg

### pg_flame (reject, unchanged)
- **What it showed:** it rendered flame graphs for claim, completion and cleanup. For completion and cleanup, time inside subqueries and CTEs is counted twice: the cleanup total showed 2.253 ms against a real 1.725 ms. The time shown per node is inclusive time, not self time. It drops the WAL fields, has no way to compare two runs side by side, and loads its scripts from CDNs, so it doesn't render offline.
- **Setup that worked:** `go build` from master inside `golang:1.23`, then pipe the output of `EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)` into `pg_flame`. No server change is needed.
- **Why not:** our plans have at most about 11 nodes, so the text plan is clearer, and pg_flame gets the timings wrong. The last commit was in January 2020. For a plan picture in docs or a PR, use pev2 instead, which is maintained and ships as a single offline HTML file.
- Sources: https://github.com/mgartner/pg_flame · https://github.com/mgartner/pg_flame/releases · https://api.github.com/repos/mgartner/pg_flame/releases/latest · https://api.github.com/repos/mgartner/pg_flame/issues?state=open · https://github.com/dalibo/pev2 · https://api.github.com/repos/dalibo/pev2/releases/latest · https://api.github.com/repos/dalibo/pev2/contents/src/components

### pg_ivm (reject, unchanged)
- **What it showed:** two incrementally maintained views (a status count, and the oldest pending row with a count) stayed exact through insert, claim, complete, dead-letter and cleanup. They added 16 triggers to the base table, and every writing transaction held an exclusive lock on each view until commit.
- **Measured cost:** with 16 concurrent writers, inserts dropped from 4158 to 275 tps, and WAL went from about 345 B to about 1.7 KB per row. With a single client, insert latency rose from 0.94 ms to 1.42 ms.
- **Setup that worked:** the PGDG apt package `postgresql-17-pg-ivm` 1.17, `CREATE EXTENSION`, then `pgivm.create_immv(...)`. No preload or restart is needed.
- **Why not:** pending, oldest-pending and dead-letter gauges can be slightly stale, so sampling them with a cheap query on an interval is better. For user docs, add one line: don't put IMMVs or other trigger-maintained aggregates on `outbox_messages`.
- Sources: https://github.com/sraoss/pg_ivm · https://github.com/sraoss/pg_ivm/blob/main/README.md · https://api.github.com/repos/sraoss/pg_ivm/releases · https://apt.postgresql.org
