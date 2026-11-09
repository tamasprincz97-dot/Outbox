# Monitoring and troubleshooting

Everything here is optional. The library never calls an extension, and the queries in sections 1-3 work on every PostgreSQL provider without one. The tool choices behind this page are in [the tooling evaluation](reviews/2026-11-09-postgres-tooling.md).

## 0. What the library reports itself

- `outbox.oldest_pending_age` (seconds): age of the oldest message that could be dispatched now, meaning fresh rows plus retries already due. Rows still waiting for a retry delay do not count. A value that keeps growing means dispatch is stuck or too slow.
- `outbox.unknown_type` (counter): rows this process released without spending a retry because it does not know their type id. They stay pending for a process (for example a newer version) that knows the type.
- Logs for broker outages, recoveries, failed drains and cleanup runs.

## 1. Long transactions holding back VACUUM

A dispatch batch keeps its transaction open while it publishes, for up to `PublishBatchTimeout` (30 s by default) when the broker stalls. While a transaction is open, VACUUM cannot remove rows that died after it started, in any table of the database.

```sql
SELECT pid, application_name, state,
       now() - xact_start AS xact_age,
       age(backend_xmin)  AS xmin_age,
       wait_event_type, wait_event, left(query, 80) AS query
FROM pg_stat_activity
WHERE backend_xmin IS NOT NULL
ORDER BY age(backend_xmin) DESC;
```

`UseOutboxDispatchSettings` sets `Application Name=outbox-dispatcher` when none is set, so dispatch sessions are easy to find. Keep `idle_in_transaction_session_timeout` above `PublishBatchTimeout`, or the server ends the transaction and its messages are published again.

## 2. Dead tuples and autovacuum

```sql
SELECT relname, n_live_tup, n_dead_tup, n_tup_upd, n_tup_hot_upd, n_tup_del,
       last_autovacuum, last_autoanalyze, autovacuum_count
FROM pg_stat_user_tables
WHERE schemaname = 'outbox';
```

The outbox table churns: every message is inserted, updated (or deleted with `AddOutboxDeleteOnComplete`) and later deleted by cleanup. If `n_dead_tup` keeps climbing between autovacuum runs, tune autovacuum for this table only:

```sql
ALTER TABLE outbox.outbox_messages SET (
  autovacuum_vacuum_scale_factor = 0,      -- vacuum by a fixed number of dead rows, not a share of the table
  autovacuum_vacuum_threshold    = 10000,  -- example; pick it from your message rate
  autovacuum_analyze_scale_factor = 0.05
);
```

The numbers are examples, not measured recommendations (experiment E5 still needs a rerun). Autovacuum cannot help while a long transaction from section 1 pins the horizon.

## 3. Pending work by lane

```sql
SELECT count(*) FILTER (WHERE next_retry_at IS NULL)                              AS fresh,
       count(*) FILTER (WHERE next_retry_at IS NOT NULL AND next_retry_at <= now()) AS retries_due,
       count(*) FILTER (WHERE next_retry_at > now())                               AS retries_waiting
FROM outbox.outbox_messages
WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL;

SELECT count(*) AS dead_letters FROM outbox.outbox_messages WHERE failed_permanently_on_utc IS NOT NULL;
```

This counts rows, so run it ad hoc, not on a tight schedule against a large backlog. For a continuous signal use `outbox.oldest_pending_age`.

## 4. Per-statement cost with pg_stat_statements

Offered by RDS, Aurora, Azure Flexible Server, Cloud SQL and Neon, and enabled by default on Supabase. It needs `shared_preload_libraries`, and reading other users' query text needs `pg_read_all_stats`.

```sql
SELECT calls, round(mean_exec_time::numeric, 2) AS mean_ms, rows,
       shared_blks_dirtied, wal_records, wal_fpi, wal_bytes, left(query, 100) AS query
FROM pg_stat_statements
WHERE query ILIKE '%outbox.%'
ORDER BY total_exec_time DESC;
```

The claim, retry claim, completion, retry update and cleanup each appear as one entry, whatever the batch size. WAL written by VACUUM is not charged to any statement. On Neon the statistics reset when the compute suspends.

## 5. Bloat with pgstattuple

```sql
SELECT * FROM pgstattuple('outbox.outbox_messages');
SELECT * FROM pgstatindex('outbox."IX_outbox_messages_fresh"');
SELECT * FROM pgstatindex('outbox."IX_outbox_messages_due"');
```

Each call reads every page of the relation, so run it by hand, never on a schedule against a large bloated table.

## 6. Slow plans with auto_explain

Available on RDS, Aurora, Azure (through `shared_preload_libraries`) and Cloud SQL (`cloudsql.enable_auto_explain`). Not available on Neon. For the claim, check that the plan uses `IX_outbox_messages_fresh` or `IX_outbox_messages_due`. A plan that walks the table instead usually means stale statistics or heavy bloat. To read a JSON plan, use [pev2](https://github.com/dalibo/pev2) offline as one HTML file rather than pasting it into a public site.

## 7. Removing bloat after an incident

Only after the cause has gone (a stalled broker, a stuck transaction):

1. Confirm the bloat with pgstattuple (section 5).
2. If only indexes are bloated: `REINDEX INDEX CONCURRENTLY outbox."IX_outbox_messages_fresh";` and the same for the others.
3. If the table itself is bloated: [pg_repack](https://github.com/reorg/pg_repack) (RDS, Aurora, Azure, Cloud SQL, Supabase) or [pg_squeeze](https://github.com/cybertec-postgresql/pg_squeeze) (Cloud SQL, Azure). Both need about twice the table's disk space while they run.

Bloat comes back if the cause in section 1 is still there.

## 8. Things not to do on the outbox tables

- Do not add triggers, incrementally maintained views (pg_ivm) or other trigger-kept counters to `outbox_messages`. Every insert and update pays for them. With pg_ivm, measured insert throughput fell from 4,158 to 275 per second with 16 writers.
- Do not follow automatic index advisors (dexter, pg_qualstats) for these tables. They suggest full indexes on `processed_on_utc` or `next_retry_at`, columns that every completion or retry writes. Such indexes stop HOT updates and add write cost, and the advisors cannot see the partial indexes the claims rely on.
- Do not shard `outbox_messages` with Citus. Keep it local, or co-located with the business tables it is written with. Citus allows `FOR UPDATE` only in single-shard queries.
