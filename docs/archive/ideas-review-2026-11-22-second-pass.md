> **Archived 2026-12-02.** Copied from `docs/performance/ideas-review-2026-11-22-second-pass.md` at commit `3ace9ba`, branch origin/feat/health-checks (head b78c7f6) and origin/bench/unmeasured-items-workstation-results (head b3797e5), identical on both, with `git show 3ace9ba:docs/performance/ideas-review-2026-11-22-second-pass.md`. Until this copy it existed only on unmerged branches. The text below is unchanged: it is a historical record, not current guidance, and its relative links may not resolve here.

# Second pass on 2026-11-22: probes and new ideas

This follows `ideas-review-2026-11-22.md`. It adds four ideas and one refuted idea, each with a probe where one was cheap.
Nothing here is implemented. Every number comes from a single probe run and is a lead, not a finding, until the owner
measures it.

## Host and method

- AMD Ryzen 9 9900X, 47 GB, Windows 11 Pro, Docker 29.5.3. The workstation was in use; a test run overlapped the WAL probe.
- PostgreSQL 17.11 (`postgres:17-alpine`) in a container made for the probe and removed after it. `shared_buffers` 1 GB,
  `synchronous_commit`, `fsync` and `full_page_writes` on. The WAL probe also set `max_wal_size` 8 GB and
  `checkpoint_timeout` 30 min, and ran `CHECKPOINT` before each arm.
- The shipped SingleTable schema: `outbox.outbox_messages`, its three partial indexes, primary key fillfactor 100.
  Autovacuum was off on the table, so the state between two vacuums is fixed and repeatable.
- Ids are uuids built from a counter, so they sort in insert order as time-ordered ids do. Payloads are 512 bytes, stored inline.
- One run per figure. Buffer counts from `EXPLAIN (ANALYZE, BUFFERS)` and WAL record sizes from `pg_get_wal_stats` are
  exact. Times are leads only.
- The SQL is in the appendix.

## 1. Bound the fresh claim by id, with an unbounded pass as the fallback

- **Files:**
  - Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs (FreshRead, both layouts)
  - Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxCommands.cs (the read command's parameters; the chained claim of the save command)
  - Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs (where the bound would live)
- **Kind:** server CPU and time per claim on the dispatch path. It also limits the damage of a pinned vacuum horizon.
- **What is wrong today:** the fresh claim is `ORDER BY id LIMIT $1` with no lower bound, so its index scan starts at the
  left edge of `IX_outbox_messages_fresh`. Completed rows keep their entries there until vacuum removes them. New ids go
  to the right edge, so nothing but vacuum ever cleans the left edge. Every claim walks through all of it.
  - The table's `autovacuum_vacuum_threshold = 1000` cannot make vacuum run more often than `autovacuum_naptime`
    (60 s by default, a cluster setting).
  - While any transaction holds the xmin horizon, the entries cannot even be marked dead, so every claim visits the
    heap for each of them. E2 showed that one stuck batch holds the horizon for up to `PublishBatchTimeout`; a long
    report query or an idle-in-transaction session in the same database does the same.
  - E5, which was meant to measure this, never produced data (experiments-2026-11-08.md, E5).
- **Probe.** `LIMIT 100`, the library's claim text, against the same claim with `AND id > <last completed id>`:

  | State | Unbounded claim | Bounded claim |
  |---|---|---|
  | 290,000 rows completed, no vacuum since | first claim 34.9 ms, 23,047 buffers; then 0.65 to 0.95 ms, 1,122 buffers in the index scan (1,222 in the statement) | 0.06 to 0.075 ms, 12 buffers in the index scan (112 in the statement) |
  | 100,000 rows completed while another transaction holds the horizon | 4.6 to 5.1 ms, 7,796 buffers in the index scan (7,994 in the statement), on every claim (first claim 11.5 ms) | 0.057 to 0.061 ms, 12 buffers in the index scan (210 in the statement) |
  | Right after `VACUUM` | 0.065 ms, 211 buffers | 0.063 ms, 211 buffers |

  The cost grows with the number of completions since the last vacuum, or since the horizon was pinned. Scaled from the
  probe (an extrapolation, not a measurement): about 2.8 µs per 1,000 unvacuumed completions with a free horizon, and
  about 50 µs per 1,000 with a pinned one. At 10,000 msg/s that is about 1.7 ms per claim just before a 60 s vacuum,
  and about 15 ms per claim at the end of a 30 s pin.
- **What to change:**
  - Give the fresh claim a second parameter, `AND id > $2`, in both layouts and in the chained claim.
  - The store keeps the bound: the highest id it has claimed. Every lane of the process shares it.
  - A read is unbounded (the zero uuid as `$2`) at the start of a drain, after any batch that released rows or ended
    without a save, after a bounded read that came back partial, and at least every N seconds of a continuous drain.
  - The contract of `IOutboxStore` does not change; the rule can live inside the store.
- **Why this is not the rejected watermark completion** (plan 2026-11-11, section 5). That idea replaced the per-row
  state with one offset row, and it loses a row whose id is below the offset and commits late. Here the row state
  stays as it is. The bound only lets a read skip rows that a later unbounded read will still see, so a late commit
  waits at most N seconds during a continuous drain, and not at all when the drain goes idle, because every commit
  signals the notifier and the next drain starts unbounded.
- **Side effects, not measured:**
  - Lanes of one process stop scanning each other's locked rows: today lane k steps over up to (k - 1) x BatchSize of them per claim.
  - Under partitioning, the bound lets the claim prune partitions; today each claim locks every partition (storage-layouts.md).
  - Rows of an unknown type no longer come straight back on the next read, which is the limit the `ponytail:` comment
    in `OutboxDispatcher` describes.
- **Risk:**
  - A late-committed row is published up to N seconds later than today during a backlog. Order across lanes is already not guaranteed.
  - Every path that releases rows must reset the bound: an outage, a host stop, a failed save, a publish deadline.
    A missed reset delays those rows until the next unbounded read; it does not lose them.
  - Another instance's bound is unknown, so its locked rows are still skipped as today.
  - Wire format, confirms and at-least-once delivery do not change.
- **Measurement:**
  - **Deterministic:** shared buffers hit per claim (`pg_stat_statements`: `shared_blks_hit / calls` of the claim), base against the change.
  - **E5 rerun:** sustained load with the default `autovacuum_naptime`, reading `outbox.read_duration` p50 and p99 and the buffers per claim over time.
  - **E2 arm:** `ConcurrentBatches` 4 with one lane stalled; msg/s and read p99 of the other lanes during the stall.
  - **Decision rule:** adopt when buffers per claim stay flat between vacuums and the E2 arm's healthy lanes keep their rate, with no change in the rows after a vacuum.
- **Without a code change:** a shorter `autovacuum_naptime` (5 to 15 s) on a database that holds an outbox shortens the
  first row of the table. It does nothing for the pinned horizon. not-measured-2026-11-12.md already lists it as unmeasured.

## 2. Profile the two unprofiled gaps before more micro work

- **Source:** sample-apps-2026-11-13.md:89-91. A one-message batch publishes in 3.3 ms against a broker floor of 0.64 ms,
  and saves in 2.1 ms against 0.41 ms for a single-row commit. Both are recorded as leads and were never profiled.
- **Why first:** the six ideas of `ideas-review-2026-11-22.md` came from reading code. Four of them save 80 to 330 B or
  tens of nanoseconds per message on a path that waits for round trips. These two gaps are 1.7 and 2.7 ms on the same path.
- **Observation, not a finding:** both gaps are of similar size, which fits one shared cause (a wake-up, the sample
  host's load, the network path) better than two separate ones. This is a guess until a trace shows it.
- **What to do:** on the worker of the sample, a 30 s `dotnet-trace` CPU sample at 100 orders/s; on PostgreSQL,
  `pg_stat_statements` for the save statement's server time. Server time against `outbox.save_duration` splits the save
  into server, network and client. The same split for the publish needs the broker's confirm latency.
- **Cost:** no library change.

## 3. Measure one row pair under Server GC

- **What is true today:** `Outbox.Gates`, E3, E4, E10, E12 and E15 set workstation GC in their project files, and the
  other harnesses use the console default, which is also workstation GC. An ASP.NET Core host uses Server GC by
  default; a Worker Service template does not turn it on (Microsoft Learn, "Worker services in .NET", template
  defaults; corrected 2026-11-22 after the external review), so a Worker host runs workstation GC unless the project
  or environment sets it. No measurement compares the two (micro-methodology-review-2026-11-16.md:199).
- **Why it matters:** much of the recent work lowers allocated bytes, and the comparison has an allocation gate. Under
  Server GC the gen0 budget is much larger, so the same bytes may cost less time, for this library and for the libraries
  it is compared with. Whether an allocation lead turns into msg/s in a production host is not known.
- **What to do:** run one end-to-end lane pair (base and pull request, or this library and one competitor) with
  `DOTNET_gcServer=1`, and once more with `DOTNET_GCDynamicAdaptationMode=0`. No code change.
- **Decision use:** if msg/s and p99 do not move between base and pull request while bytes per message drop, the
  remaining allocation items (ideas 5 and 6 of the first report, and N24) are worth their bytes only, and can wait.

## 4. Lead with a mixed result: mark as processed and drop the inline payload

- **Idea:** a completion mode between `MarkProcessed` and `DeleteMessage`: the save sets `processed_on_utc` and also
  `content = ''` for rows stored inline. The history row stays (id, type, times, correlation id, traceparent); the
  payload goes. No library feature reads the content of a processed row; replay reads dead letters only.
- **Probe.** 20,000 rows per arm in batches of 100, each batch one transaction: lock the rows as the claim does, apply
  the outcome, commit. `CHECKPOINT` before each arm.

  | Completion | WAL records, B/row | Full-page images, B/row | Heap growth for 20,000 rows |
  |---|---|---|---|
  | Mark (`processed_on_utc`) | 808 | 612 | 167.4 to 179.0 MB (+11.6) |
  | Mark and `content = ''` | 305 | 1,188 | 179.0 to 179.8 MB (+0.8) |
  | Delete | 109 | 582 | not read; a delete adds no tuple |

- **Reading:** WAL records fall by 62% and the heap file grows by 93% less in this sequence of arms (incremental file
  growth, not retained size: the arms ran one after another on different page states), so processed history costs about a tenth of the
  space. But the small new row versions went to pages that had not been written since the checkpoint, and their
  full-page images took the saving back: total WAL was about level in this probe (1,420 against 1,493 B/row). The
  fillfactor measurement ended the same way (experiments-2026-11-12-pr10.md). How it nets out depends on the
  checkpoint interval and on where the free space is.
- **Verdict:** not a recommendation. It is worth an E12 arm at 30 s and 5 min checkpoints only if the owner wants
  processed history without the payload. `DeleteInline` remains the cheaper completion.

## Observations from the WAL probe

Facts for the open decision on the default completion mode (plan 2026-11-14, O-1); none asks for a change.

- `MarkProcessed` wrote two `Heap/LOCK` records per row (39,345 for 20,000 rows), not one: the claim's, and a second
  one when the update put the new row version on another page. The earlier breakdown (764 B/row: LOCK 54, UPDATE 634,
  btree 72) counted one. The delete arm wrote 20,000.
- With primary key fillfactor 100, each completed row inserts a second entry for its id into a full leaf page. The
  primary key grew by 0.55 MB for 20,000 rows in both update arms (8.17 to 8.72 to 9.27 MB), which is one new page
  per leaf page of those rows: every such page split once. The pages stay half empty until retention deletes the rows.

## Refuted: save by ctid instead of by id

The claim could return `ctid`, and the save could use `WHERE ctid = ANY($1::tid[])`, a Tid Scan instead of 100 primary
key lookups. The rows are locked, so their ctid cannot change. Probe, 100 rows, two runs each:

| Statement | By id | By ctid |
|---|---|---|
| UPDATE (`processed_on_utc`) | 0.581, 0.612 ms; scan 204 buffers | 0.471, 0.621 ms; scan 100 buffers |
| DELETE | 0.088, 0.064 ms | 0.042, 0.071 ms |

The scan itself takes 0.03 to 0.06 ms by id and 0.02 to 0.035 ms by ctid. The saving is at most about 0.03 ms per
100-row batch, below what a run can show, and a partitioned table would also need `tableoid`. Do not propose it again.

## Appendix: probe SQL

Run with `psql` inside the container. `:floor` is the number of the last completed row.

```sql
CREATE SCHEMA outbox;
CREATE TABLE outbox.outbox_messages (
    id uuid NOT NULL, processed_on_utc timestamptz, next_retry_at timestamptz, failed_permanently_on_utc timestamptz,
    type_id integer NOT NULL, content_format smallint NOT NULL, content_encoding smallint NOT NULL,
    retry_count integer NOT NULL DEFAULT 0, error text, correlation_id uuid, traceparent text, content bytea NOT NULL,
    CONSTRAINT "PK_outbox_messages" PRIMARY KEY (id) WITH (fillfactor = 100)
) WITH (autovacuum_enabled = false, vacuum_truncate = false);
CREATE INDEX "IX_outbox_messages_due" ON outbox.outbox_messages (next_retry_at, id)
    WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL;
CREATE INDEX "IX_outbox_messages_fresh" ON outbox.outbox_messages (id)
    WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL;
CREATE INDEX "IX_outbox_messages_dead_letters" ON outbox.outbox_messages (failed_permanently_on_utc, id)
    WHERE failed_permanently_on_utc IS NOT NULL;

CREATE FUNCTION outbox.probe_id(g bigint) RETURNS uuid LANGUAGE sql IMMUTABLE RETURN lpad(to_hex(g), 32, '0')::uuid;
CREATE PROCEDURE outbox.probe_insert(lo bigint, hi bigint) LANGUAGE sql AS $$
    INSERT INTO outbox.outbox_messages (id, type_id, content_format, content_encoding, content)
    SELECT outbox.probe_id(g), 1, 0, 0, decode(repeat(md5(g::text), 32), 'hex') FROM generate_series(lo, hi) g
$$;
-- Completes in statements of 100 ids, one transaction each, as the save does.
CREATE PROCEDURE outbox.probe_complete(lo bigint, hi bigint) LANGUAGE plpgsql AS $$
BEGIN
    FOR b IN 0 .. (hi - lo) / 100 LOOP
        UPDATE outbox.outbox_messages SET processed_on_utc = clock_timestamp()
        WHERE id = ANY (ARRAY(SELECT outbox.probe_id(g) FROM generate_series(lo + b * 100, LEAST(lo + b * 100 + 99, hi)) g))
          AND processed_on_utc IS NULL;
        COMMIT;
    END LOOP;
END $$;
```

Claim probe:

1. `CALL outbox.probe_insert(1, 300000); VACUUM (ANALYZE) outbox.outbox_messages;`
2. `CALL outbox.probe_complete(1, 290000);` then the claim three times unbounded and twice bounded (`:floor` 290000),
   each as `BEGIN; EXPLAIN (ANALYZE, BUFFERS, COSTS OFF) <claim>; ROLLBACK;`.
3. `VACUUM`, `CALL outbox.probe_insert(300001, 600000)`, `VACUUM (ANALYZE)`, and the claims again.
4. In a second session: `BEGIN; SELECT txid_current(); SELECT pg_sleep(40);`. Then
   `CALL outbox.probe_complete(290001, 390000);` and the claims again (`:floor` 390000).

The claim is the library's `FreshRead` for SingleTable with `LIMIT 100`; the bounded form adds
`AND id > outbox.probe_id(:floor)` before `ORDER BY`.

WAL probe, per arm (`mark` on rows 1 to 20,000, `strip` on 100,001 to 120,000, `delete` on 200,001 to 220,000), after
`CREATE EXTENSION pg_walinspect` and step 1 above:

```sql
CREATE PROCEDURE outbox.probe_dispatch(lo bigint, hi bigint, mode text) LANGUAGE plpgsql AS $$
DECLARE ids uuid[];
BEGIN
    FOR b IN 0 .. (hi - lo) / 100 LOOP
        SELECT array_agg(id) INTO ids FROM (SELECT id FROM outbox.outbox_messages
            WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL
              AND id >= outbox.probe_id(lo + b * 100) AND id <= outbox.probe_id(LEAST(lo + b * 100 + 99, hi))
            ORDER BY id LIMIT 100 FOR NO KEY UPDATE SKIP LOCKED) s;
        IF mode = 'mark' THEN
            UPDATE outbox.outbox_messages SET processed_on_utc = clock_timestamp() WHERE id = ANY(ids) AND processed_on_utc IS NULL;
        ELSIF mode = 'strip' THEN
            UPDATE outbox.outbox_messages SET processed_on_utc = clock_timestamp(), content = ''::bytea
            WHERE id = ANY(ids) AND processed_on_utc IS NULL;
        ELSE
            DELETE FROM outbox.outbox_messages WHERE id = ANY(ids) AND processed_on_utc IS NULL;
        END IF;
        COMMIT;
    END LOOP;
END $$;

CHECKPOINT;
SELECT pg_current_wal_insert_lsn() AS a \gset
CALL outbox.probe_dispatch(1, 20000, 'mark');
SELECT pg_current_wal_insert_lsn() AS b \gset
SELECT sum(record_size) / 20000.0, sum(fpi_size) / 20000.0 FROM pg_get_wal_stats(:'a', :'b', true);
```

The ctid probe takes 100 fresh rows' `id` and `ctid` into two arrays and runs the two UPDATE and the two DELETE forms
inside `BEGIN; EXPLAIN (ANALYZE, BUFFERS, COSTS OFF) ...; ROLLBACK;`.
