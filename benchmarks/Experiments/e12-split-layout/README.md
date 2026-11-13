# E12: split layout against single table

Questions (design `docs/design/2026-11-09-storage-layouts.md` §7 and REVISIONS 4-7):

- Should `Split` (immutable `outbox_message_records` + mutable `outbox_message_state`) become the default, and for which payload sizes and completion modes is it recommended?
- Under Split, does `DeleteState` beat `MarkProcessed`? Are `fillfactor` or `lz4` worth documenting?
- Does id-range partitioning (REVISION 4) pay off, which `MaxPartitions` default is safe, and does the `SET LOCAL plan_cache_mode` prefix stay?
- Does the two-partition pending/processed table (REVISION 7, `L1-LP`) beat both layouts without moved-row failures?

Every rule is fixed before the data and applied mechanically in `results.md` (PASS, FAIL or insufficient per clause).

## How an arm runs

- **Real registrations, no prototype SQL.** `AddNpgsqlOutboxServices` (array writer unless a cell names `batch`, `copy` or `ef`), `AddOutboxStorageLayout`, `AddOutboxCompletion`, and `AddOutboxPartitioning(interval, ahead, runCleanupService: false)` for the `-P` arms. The real dispatcher (Pooled connections, batch 100) publishes to an in-process publisher that fails the cell's share of publish attempts.
- **Arms differ only by DDL on a fresh database.** Each cell is `CREATE DATABASE e12_cell TEMPLATE e12_<layout>_tpl`. The templates are rebuilt at start by `MigrateAsync` on `OutboxDbContext` / `OutboxSplitDbContext`, plus the extensions `pg_walinspect`, `pg_stat_statements`, `pgstattuple` and `pg_buffercache`. The arm then applies its `ALTER TABLE`, `CREATE TRIGGER`, `OutboxPartitioning.EnableSql` or the L1-LP DDL.
- **Two harness hooks.** The store the registration builds is wrapped in a timing decorator (reads, saves, purges and their exceptions). Two internal switches are set on it: `GenericPlans` for `-gen`, and, for `L1-LP`, the store's cached table mode is pinned to plain, so retention runs the library's row purge instead of REVISION 4's range-partition maintenance.
- **Producer.** Open loop at a fixed rate: 2,000 msg/s up to 4 KiB and for profile M, 500 msg/s at 16 and 64 KiB. Commits of 10 messages (`--per-commit`), UUIDv7 ids, at most 32 commits in flight. `producer_behind_end` in runs.csv shows when the rate was not kept.
- **Phases of one run:**
  1. Warm-up.
  2. Measured window.
  3. Settle: the producer stops, the dispatcher drains and stops.
  4. Drain: a backlog (`--drain` messages) is written with no dispatcher running, then a fresh dispatcher drains it (`drain_msg_s`).
- **Retention.** The harness calls `IOutboxRetention.PurgeAsync` every 30 s (every 10 s for `-P`) with 60 s processed retention, 60 s failed retention (300 s for `-DL`) and 300 s inbox retention.
- **Shared options.** `OutboxProcessorFrequencySeconds = 1`, `MaxIdClockSkew = 5 s`, `MaxIdAge = 30 s` for `-P`, and `RetryIntervals = [1 s]` (`[1 s, 1 s]` for `-DL`). The `-P` values pass the production partitioning validator unchanged.
- **Ledger.** Every committed id is checked:
  - lost = committed, never published and not dead-lettered;
  - duplicates are explained only by messages of batches whose save failed;
  - foreign = published ids this run never committed.

## Arms

| arm | what | origin |
|---|---|---|
| L1-U, L1-D | SingleTable, MarkProcessed / DeleteMessage | §7 |
| S-U, S-D | Split, MarkProcessed / DeleteMessage | §7 |
| S-DS | Split, DeleteState | REVISION 6 |
| L1-UF | L1-U + `outbox_messages` fillfactor 50 | §7 |
| L1-UF60, L1-UF70 | L1-U + fillfactor 60 and 70, at 256 B, 1 KiB and profile M (the sweep of plan 2026-11-11 item A2; select with `--arms L1-U,L1-UF,L1-UF60,L1-UF70`) | 2026-11-11 |
| S-UF | S-U + `outbox_message_state` fillfactor 70 | REVISION 6 |
| L1-T | L1-U + `toast_tuple_target = 128`, content `STORAGE EXTERNAL` (4 KiB JSON) | §7 |
| L1-U-lz4, S-U-lz4 | content `COMPRESSION lz4` on the table holding it | REVISION 6 |
| L1-U-IC, S-U-IC | `vacuum_index_cleanup = on` on the churn table (N11) | REVISION 5 |
| L1-U-P, S-U-P, S-DS-P, L1-D-P, S-D-P | partitioned, Interval 15 s, Ahead 9 (14 partitions) | REVISION 4 / 6 |
| L1-U-P25, S-U-P25 / -P38 | Interval 8 s, Ahead 16 / Interval 5 s, Ahead 25 | REVISION 4 |
| L1-U-P-gen, S-U-P-gen | -P without `SET LOCAL plan_cache_mode` | REVISION 4 |
| L1-U-P-DL, S-U-P-DL (and non-P L1-U-DL, S-U-DL) | 5% (full: also 20%) failures on every attempt, MaxRetries 2, FailedRetention 300 s | REVISION 4 |
| L1-LP | SingleTable re-created `PARTITION BY LIST ((processed_on_utc IS NULL))`, pending and processed partitions, PK per partition, ConcurrentBatches 1, 4 and 8 | REVISION 7 |
| S-UE (full only) | S-U + a statement trigger deleting the record once its state row is processed | §7 (was S-UE-noFK) |

Removed since the 2026-11-10 run: `S-DS`, `S-DS-P`, `L1-U-P-gen` and `S-U-P-gen`. The library no longer has the `DeleteState` completion mode or the generic-plans switch they set, so the rows above that name them describe that run, and the harness no longer builds them.

Not run (REVISION 6 item 8): `S-U-noFK`, `S-UE-noFK`'s FK part, and `L1-U-noTypeFK` / `S-U-noTypeFK`. The schema has no foreign keys and no processed index any more, so these arms would equal S-U and L1-U.

## Profiles

| profile | cells | timings | estimated |
|---|---|---|---|
| `--smoke` | L1-U and S-U at 1 KiB, plus the L1-LP DDL check | 1 rep, 5 s warm-up, 10 s window, 5k drain | about 1 min |
| `--profile standard` (default) | core arms (L1-U, L1-UF, L1-D, S-U, S-D, S-DS) at 256 B, 1 KiB, 4 KiB JSON, 64 KiB and profile M; L1-T at 4 KiB JSON; 5% retries at M for L1-U and S-U; S-UF, N11 and the partitioned arms at M; lz4 at 4 KiB JSON and M; L1-LP at M with ConcurrentBatches 1, 4 and 8 (and 5% at 8, 1 KiB at 8), with L1-U, S-U and S-DS at the same cells | 3 interleaved reps, 20 s warm-up, 60 s window, 20k drain | about 5 h (69 cells, 207 runs) |
| `--profile full` | §7's matrix: also 16 KiB JSON, 20% retries, the arms at every size their revision names, writers Batch, Copy and EF at 1 KiB, S-UE | 3 reps, 60 s warm-up, 180 s window, 50k drain | about 18 h |
| `--soak <minutes>` | profile M, one long window per arm (default L1-U, L1-D, S-U, S-DS, L1-U-IC, S-U-IC; choose with `--arms`); `--hold-snapshot` keeps a REPEATABLE READ snapshot open for the whole window (profile H) | 1 rep | minutes x arms |

Payload M is 80% 500 B, 18% 4 KB and 2% 64 KB of JSON text. The 256 B, 1 KiB and 64 KiB payloads are random bytes, which do not compress. Use `--dry-run` to list the cells and the estimate without running them.

Narrow any profile with `--arms a,b` and `--payloads 1k,M`. Other options:

- `--reps`, `--window`, `--warmup`, `--drain` and `--per-commit` override the profile's values.
- `--grid` (with `--arms` and `--payloads`) runs every named arm at every named payload, 0% retries, ConcurrentBatches 1, instead of the profile's cells. The fillfactor arms at 4 KiB and above and `S-UF` below profile M are only reachable this way.
- `--output <dir>` writes the results elsewhere (default `results/`).
- `--pg-container <name>` names the container that `environment.json` describes (default `outbox-comparisons-pg`).

## Run on the timed container

The design pins these settings for timed numbers:

- `shared_preload_libraries=pg_stat_statements`, `pg_stat_statements.track=all` and `track_io_timing=on`;
- `checkpoint_timeout=30s` (every window crosses several checkpoints) and `max_wal_size=4GB`;
- `wal_keep_size=4GB`, which the design does not pin: without it a checkpoint removes the window's WAL segments before `pg_get_wal_stats` reads them (SQLSTATE 58P01, "requested WAL segment has already been removed") and `wal_records.csv` stays empty, as in the 2026-11-10 run. It changes what is kept, not what is written;
- `wal_compression=off`, `wal_level=replica` and autovacuum on.

Give E12 a container of its own:

```
docker run -d --name outbox-e12-pg -p 127.0.0.1:55434:5432 -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare \
  postgres:17-alpine@sha256:266d3c257594e195b309ae9d1805e54c788f1d7b375f56bf6c367aac6c917e7b \
  -c shared_preload_libraries=pg_stat_statements -c pg_stat_statements.track=all -c track_io_timing=on \
  -c checkpoint_timeout=30s -c max_wal_size=4GB -c wal_keep_size=4GB -c wal_compression=off -c wal_level=replica
set OUTBOX_COMPARISON_CONNECTION=Host=127.0.0.1;Port=55434;Database=outbox_compare;Username=postgres;Password=outbox_compare
dotnet run -c Release --project benchmarks/Experiments/e12-split-layout -- --pg-container outbox-e12-pg
```

`PG_CHECKPOINT_TIMEOUT=30s docker compose -f benchmarks/compose.yml up -d pg` gives the shared benchmark server (`outbox-comparisons-pg`, 127.0.0.1:55432, the default connection) the design's 30-second checkpoints, so E12 needs no container of its own and no connection variable. `benchmarks/postgresql.conf` supplies `wal_keep_size=8GB`; its `max_wal_size=8GB` is listed as a mismatch and is never reached at 30 seconds. With `PG_CHECKPOINT_TIMEOUT=5min` and a window of 11 minutes or more (`--window 660`) the run shows the steady state; the 30-second pin is the worst case for full-page images. Start it again without the variable before a comparison run.

Started with `docker run` and no settings, the shared server runs with `checkpoint_timeout=300s`, `max_wal_size=1GB` and no `wal_keep_size`, which leaves `wal_records.csv` empty.

- **Mismatches are flagged.** `results.md` then lists them under "Server settings differ from design §7". `track_io_timing` is set per cell database either way.
- **Fixing them on a dedicated container.** `--apply-server-settings` sets them with `ALTER SYSTEM` and `pg_reload_conf()`. Never pass it against a shared server.
- **Concurrent use.** E12 takes an advisory lock, so two E12 runs cannot share a server. Other activity on the server adds to the WAL range; `foreign_active_max` in runs.csv shows it.

## Run in CI

The **Decision gates** workflow (`.latchkey/workflows/gates.yml`) has a job `e12`, started by hand with the input `e12` = `true` (and `gates` = `false` to run it alone) or on a pull request by a commit whose message has `[benchmark-e12]` on a line of its own (the `partitioning` preset). `ci/gates-e12.sh` does what the section above describes:

- **Its own server.** It starts `outbox-e12-pg` on 127.0.0.1:55434 from `benchmarks/postgresql.conf` (`shared_buffers` 1GB, as the shared benchmark server and the 2026-11-12 A2 lead) with the pinned settings above on the command line, `checkpoint_timeout` from the preset or the input `e12_checkpoint_timeout`, and the image from `e12_postgres`: `postgres:17.11-alpine` (default) or `postgres:18.6-alpine`, whose `initdb` turns data checksums on (more full-page images, A2's PostgreSQL 18 question). `max_wal_size` / `wal_keep_size` are the design's 4GB with 30 s checkpoints; with longer checkpoints they follow the largest payload (8GB as the lead, 16GB at `16kj`, 24GB / 32GB at `64k`), so checkpoints stay timed and `pg_get_wal_stats` still finds the window's WAL. `E12_MAX_WAL_SIZE` / `E12_WAL_KEEP_SIZE` (GB) override; the run is refused when the disk under Docker has less than `wal_keep_size` plus 10 GB free. The alpine images ship the four extensions. E12 creates them in its templates. PostgreSQL 18 moved `wal_sync` out of `pg_stat_wal`; `io.csv` reads that view through `to_jsonb` so the column's absence does not empty the file.
- **Separate cores.** On a `large` runner (8 vCPU, 4 cores x SMT) PostgreSQL gets the first two cores with their SMT siblings (`docker --cpuset-cpus`) and the harness the other two (`taskset`). The runners are KVM VMs with no hardware PMU, not bare metal.
- **Presets.** Inputs `e12_arms`, `e12_payloads`, `e12_reps`, `e12_window`, `e12_warmup` and `e12_drain` override them when not empty.

| preset | cells | timings | E12's estimate |
|---|---|---|---|
| `partitioning` | L1-U, L1-UF, L1-D, S-U, S-D, the four `-P` arms, P25 and P38, the `-DL` arms and their non-P twins at 5%, L1-LP at ConcurrentBatches 1, 4 and 8 (and 5% at 8) with L1-U and S-U at the same cells; all at profile M (the standard matrix narrowed) | 3 reps, 20 s warm-up, 60 s window, 20k drain, 30 s checkpoints | 29 cells, 87 runs, 2 h 09 min |
| `fillfactor` | `--grid` of L1-U, L1-UF, L1-UF60, L1-UF70 at one payload (`1k` unless `e12_payloads` names another) | 3 reps, 20 s warm-up, 660 s window, 20k drain, 5 min checkpoints | 4 cells, 12 runs, 2 h 17 min |
| `fillfactor-split` | `--grid` of S-U and S-UF at 1k and M | as `fillfactor` | 4 cells, 12 runs, 2 h 17 min |
| `custom` | the standard profile narrowed by `e12_arms` and `e12_payloads` | standard | depends |
| `smoke` | `--smoke` | about a minute | 2 cells |

- **Time limit.** A Latchkey job runs 180 minutes at most. The script refuses a run whose estimate plus 10% and 12 minutes of setup exceeds that, and stops E12 twelve minutes before the job's limit, counted from the script's start (the allowance covers the job's earlier steps, the kill grace and the upload), so the partial `results.md` is still uploaded. That is why A2 is cut into one payload per `fillfactor` run.
- **Output.** `results/e12/<preset>-pg<major>/` (E12's files, `cells.txt`, the server log), uploaded as the artifact `decision-gate-e12` (7 days); `results.md` is also printed to the job log.
- **Expected mismatch.** With 5-minute checkpoints `results.md` lists `checkpoint_timeout` under "Server settings differ from design §7". That is the A2 setting, not an error.
- **Window conditions.** `runs.csv` has `checkpoints_timed`, `checkpoints_requested` (forced by WAL volume) and `wal_records_missing` per run; `results.md` names every run with a requested checkpoint or no WAL record breakdown, since A2 rests on the five-minute interval and on the FPI split.
- **A2 gate.** `results.md` applies plan 2026-11-11 item A2's gate to ship (WAL/msg at least 25% below the control at 256 B and 1 KiB, claim p99 at most 1.1x, heap at the end at most 1.25x) to `L1-UF`, `L1-UF60`, `L1-UF70` (control `L1-U`) and `S-UF` (control `S-U`) at every payload that ran. The `fillfactor` preset runs one payload, so 256 B and 1 KiB come from two runs and the gate is read across them by hand.
- **Not the lead's machine.** The settings are the lead's; the host is a CI VM with separate cores, not the 2-vCPU host with a 2.5 GB memory limit the 2026-11-12 row ran on.
- **Rules that cannot be judged.** REVISION 4 rule 4 (`-gen`) has no arm any more and reads "insufficient". The REVISION 7 rule named S-DS; `results.md` now judges it against S-U, as `docs/storage-layouts.md` reads it.
- **Locally**, the same script: `E12_PRESET=smoke bash ci/gates-e12.sh`; `E12_DRY_RUN=1` lists the cells and the estimate and starts nothing.

## Run on the diagnostics image (soak and plan work, never timed numbers)

`Shared/pg-diagnostics` has pg_stat_monitor, HypoPG and pg_hint_plan, with pg_stat_statements and pg_stat_monitor preloaded. Its numbers are not compared with timed runs.

```
docker build -t outbox-pg-diagnostics benchmarks/Experiments/Shared/pg-diagnostics
docker run -d --name outbox-diagnostics-pg -p 127.0.0.1:55433:5432 -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare outbox-pg-diagnostics
set OUTBOX_COMPARISON_CONNECTION=Host=127.0.0.1;Port=55433;Database=outbox_compare;Username=postgres;Password=outbox_compare
dotnet run -c Release --project benchmarks/Experiments/e12-split-layout -- --soak 60 --pg-container outbox-diagnostics-pg --output benchmarks/Experiments/e12-split-layout/results-soak
dotnet run -c Release --project benchmarks/Experiments/e12-split-layout -- --soak 10 --hold-snapshot --arms L1-U,S-U,S-DS --output benchmarks/Experiments/e12-split-layout/results-soak-h
```

- **monitor.csv.** With pg_stat_monitor present, `statements.csv` gains a `monitor.csv` beside it: 60 s buckets, the drift of claim time and WAL per call as bloat builds.
- **auto_explain** is not preloaded by the image. Add `-c shared_preload_libraries=pg_stat_statements,pg_stat_monitor,pg_hint_plan,auto_explain -c auto_explain.log_min_duration=50ms -c auto_explain.log_analyze=on -c auto_explain.log_buffers=on -c auto_explain.log_wal=on` to `docker run` for plan outliers in the server log.
- **HypoPG and pg_hint_plan** what-ifs (NestLoop against HashJoin for the claim, a merged fresh+due index) are manual: use the plans in `results/plans/` as the starting point and build any winner for real before trusting it.

## Output (`results/`, or `--output`)

| file | content |
|---|---|
| `environment.json` | PostgreSQL version, container image digest and command, every `pg_settings` value, git head and dirty-file count, CPU, runtime, Npgsql, settings mismatches, the L1-LP DDL check |
| `runs.csv` | one row per run: every metric below |
| `wal_records.csv` | pg_walinspect `pg_get_wal_stats(per_record => true)` over the window: count, record bytes, FPI bytes per record type |
| `statements.csv` | pg_stat_statements of the cell database over the window (reset for that database only) |
| `relations.csv` | after the drain: pgstattuple of every heap and TOAST table (dead tuple bytes, free %), pgstatindex of every index (density, fragmentation, deleted pages), pg_stat_user_tables counters (inserts, updates, HOT updates, deletes, dead tuples, vacuum counts), partitions included |
| `timeseries.csv` | 1 Hz, long format: live and dead tuples and size per table, running vacuums and their phase, dispatch locks and fast-path locks, partitions, active backends of other databases, committed and received counts; every 10 s shared and dirty buffers per relation (pg_buffercache) |
| `io.csv` | window deltas of pg_stat_io, pg_stat_slru (MultiXact), pg_stat_wal, pg_stat_checkpointer and pg_stat_bgwriter |
| `plans/` | rep 1: `EXPLAIN (ANALYZE, BUFFERS, WAL, SETTINGS)` of both claims on the drain backlog, rolled back |
| `results.md` | per-cell medians [min-max] and every decision rule, applied |

**Main metrics in runs.csv:**

- `wal_bytes_per_msg`: all WAL in the window's LSN range per message written in it, also split into Heap INSERT, UPDATE, HOT_UPDATE, DELETE and LOCK, Heap2 PRUNE and VACUUM, Btree, MultiXact, Transaction and FPI.
- `claim_p50_ms` / `claim_p99_ms`: fresh `ReadBatchAsync` calls that returned rows. Also `save_p99_ms`, and `insert_p99_ms` (one commit).
- `insert_p99_maint_ms`: commits overlapping a PurgeAsync, the maintenance window.
- `e2e_p99_ms`: commit to publish. `drain_msg_s`.
- `size_end_bytes`: heap + TOAST + indexes after the drain. `autovacuum_s`: seconds with a vacuum running in the window.
- `lockmanager_share`: active dispatch-backend samples waiting on LWLock:LockManager, sampled every 5 ms. Also `idle_in_tx_share` and `max_xmin_age`.
- `alloc_bytes_per_msg`: process-wide `GC.GetTotalAllocatedBytes(true)` delta per message.
- The ledger counts: `lost`, `duplicates`, `duplicates_unexplained`, `foreign` and `dead_lettered`.
- Failures: `moved_row_failures` (SQLSTATE 40001 "already moved to another partition") with `moved_row_messages`, and `err_22012`.
- Partitioning: `partitions_created`, `partitions_dropped`, `partitions_max` and `partitions_expired_kept`.

## Decision rules (fixed before the data)

`results.md` applies all of them. The full text is in the design document.

- **§7 rule 1 (disqualification):** any loss, foreign id, pending row left, or unexplained duplicate.
- **§7 rule 2 (default switch):** S-U against the better of L1-U and L1-UF at profile M must meet all of:
  - WAL/msg at least 25% lower, with non-overlapping ranges;
  - drain at least 0.95x;
  - claim p99 at most 1.2x;
  - end-of-run size no larger;
  - WAL at 256 B no more than 10% worse.
- **§7 rule 3 (per size and mode):**
  - Split is recommended at <= 0.75 of SingleTable's WAL, with non-overlapping ranges;
  - SingleTable at >= 0.90;
  - "either" in between.
- **§7 rule 4:** L1-UF within 10% of S-U means a rerun at `wal_level=logical`.
- **§7 rule 5:** if S-D at 64 KiB spends more than 40% of its WAL on deletes plus prune and vacuum, Variant B is built.
- **§7 rule 7 (allocations):** S-U within 1% of L1-U.
- **REVISION 6:**
  - S-DS over S-U at >= 15% less WAL (non-overlapping) with claim p99 <= 1.1x;
  - fillfactor and lz4 are documented when they win >= 10% WAL or drain without raising claim p99 by more than 10%.
- **REVISION 4 (4.12):**
  - rules 1-2: partitioning is recommended per layout on WAL or on size and autovacuum time, with drain, claim, maintenance-insert and stall bounds;
  - rule 3: the `MaxPartitions` cap from P25 and P38;
  - rule 4: whether the plan_cache_mode prefix stays (`-gen`);
  - rule 5: the dead-letter partition share;
  - rule 6: D-P against D;
  - rule 7: allocations within 1%.
- **REVISION 7 (L1-LP, at profile M, ConcurrentBatches 8):** documented as an alternative only if all of these hold, otherwise recorded as rejected:
  - zero moved-row failures;
  - WAL/msg at least 15% lower than both L1-U and S-DS, with non-overlapping ranges;
  - claim p99 at most 1.1x S-DS.
  - S-DS's DeleteState mode is gone, so `results.md` uses S-U (Split's MarkProcessed) for the two S-DS clauses.

## Deviations from design §7

- **Arms.** REVISION 6 item 8 removes the FK and processed-index arms. S-UE survives (full profile only) as a trigger on state that deletes the record.
- **Autovacuum settings.** The churn table keeps the shipped REVISION 6 defaults (threshold 1000, no cost delay) instead of §7's threshold 2000. They are the same in every arm and recorded in relations.csv.
- **Plans.** Only the two claims are captured with EXPLAIN ANALYZE (on the drain backlog). The save statements need a live batch; statements.csv has their per-call WAL and buffers.
- **Variant B rule.** It reads WAL by record type, not by relation, so the delete and vacuum share is approximate.
- **Profile G** (256 KiB XML) is not implemented.
- **Standard profile duration.** It runs about 5 hours, not the 2.5 hours first targeted. Every group the plan names is in it, at profile M at least, and the core arms at five sizes. Cut it with `--arms` / `--payloads`; for example the §7 core alone (`--arms L1-U,L1-UF,L1-D,S-U,S-D,S-DS,L1-T`) is about 3 hours.

## Limits

- **One host.** The harness and PostgreSQL share it, and the publisher is in-process, so throughput is bounded by the database and the client, not a broker.
- **Server-wide WAL.** WAL is measured over the window's LSN range, so other databases' activity in that range is included.
- **Schema check skipped.** The startup schema check does not run: the decorated store is not an `NpgsqlOutboxStore`, so `OutboxSchemaCheck` skips itself.
- **Allocations.** They include the harness's own per-message ledger entries, which are the same in every arm.
- **Drain with retries.** With injected failures the drain ends at the last retried message, so `drain_msg_s` there includes the 1 s retry delay.
