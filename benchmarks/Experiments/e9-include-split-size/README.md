# E9: covering index with the payload, split mutable columns, stored payload sizes

## Questions

**A. Does a covering pending index with the payload make the claim faster?**
Milan Jovanović, "Scaling the Outbox Pattern (2B+ messages per day)", 2024-10-12,
<https://www.milanjovanovic.tech/blog/scaling-the-outbox-pattern> (fetched 2026-11-09), adds

```sql
CREATE INDEX IF NOT EXISTS idx_outbox_messages_unprocessed
ON public.outbox_messages (occurred_on_utc, processed_on_utc)
INCLUDE (id, type, content)
WHERE processed_on_utc IS NULL;
```

and reports the claim query going from about 70 ms to about 1 ms. What the article shows:

- The query it EXPLAINs is `SELECT ... FROM outbox_messages WHERE processed_on_utc IS NULL ORDER BY occurred_on_utc LIMIT
  @BatchSize` (batch 1,000) **without** `FOR UPDATE`. Before the index: Limit over Gather Merge over Sort (top-N) over a
  Parallel Seq Scan, 124 ms. After: Limit over an Index Only Scan on `idx_outbox_messages_unprocessed`, `Heap Fetches: 0`,
  0.19 ms.
- `FOR UPDATE SKIP LOCKED` is added later, in the "Parallel Outbox Processing" section, for the five-worker runs; no plan
  or query time is given for the locked query.

So most of the measured gain comes from having *an* index whose order matches the `ORDER BY` (the baseline was a seq scan
+ sort), and the index-only part was measured on an unlocked query with a freshly all-visible table. The library already has
an ordered index: `IX_outbox_messages_pending (occurred_on_utc, id) WHERE processed_on_utc IS NULL AND
failed_permanently_on_utc IS NULL`. E9 measures what the INCLUDE adds on top of that:

- Does PostgreSQL pick an Index Only Scan for the claim, without and with `FOR UPDATE SKIP LOCKED`? Expectation to test: a
  row lock needs the heap tuple (the lock lives in the tuple header and LockRows needs its ctid), so the locked claim cannot be
  index-only, and without the lock an index-only scan needs all-visible pages, which an outbox queue head rarely has between
  vacuums.
- Which payload sizes fail with `index row size ... exceeds btree version 4 maximum 2704`, and at what compressed size? An index
  compresses large INCLUDE values but can never store them out of line.
- What does the wider index cost: index size, insert latency, WAL per insert and per dispatched message, claim buffers?

**B. Would moving the mutable columns to their own table help?**
A PostgreSQL UPDATE writes a whole new row version. Completing a message changes `processed_on_utc`, which is in the pending
index's predicate, so the update is never HOT: the full new tuple, including an inline payload, is written to the heap and to
WAL (the WAL record carries only the changed middle of the tuple only when the new version lands on the same page). Payloads
that are not inline do not move: when a row exceeds the TOAST threshold (~2 KB on 8 KiB pages) the payload is compressed and,
if still too large, stored out of line, and an UPDATE that does not change it copies only the 18-byte TOAST pointer. So the
split should help most for payloads that stay inline (up to about 2 KB, or larger ones that compress to under it), and little
for large ones. Its costs: a second heap insert, primary key and foreign key check per message, and a join in the claim.
The foreign key from `outbox_state` to `outbox_payloads` is checked with `SELECT ... FOR KEY SHARE` on the payload row on
every state insert: that writes a lock WAL record and sets xmax on the just-inserted payload tuple (dirtying its page again).
This is part of split's insert cost and is included in its insert WAL and latency.

**C. How big is a stored payload?**
For the library's serializers (SystemTextJsonOutboxSerializer, the MessagePack integration plain and with `useLz4: true`,
MemoryPackOutboxSerializer) on a realistic event, and for random bytes: `octet_length(content)` vs `pg_column_size(content)`,
whether PostgreSQL compressed it, whether it went out of line, and where compression starts.

## Method

Every Part A and Part B trial is a fresh child process; per repetition, all trials of both parts run in one shuffled order
(seed 20261109). Part C and the Part A probe measure sizes only, so they run once in the orchestrator. Environment (CPU, OS,
.NET, Npgsql, PostgreSQL version and settings including `default_toast_compression`, Docker limits, `pg_test_fsync`, git
commit) and every SQL statement go to `results/environment.json`. Database `outbox_e9_include_split_size` on the E1 server
(`OUTBOX_COMPARISON_CONNECTION`, default `127.0.0.1:55432`), migrated with the library's `OutboxDbContext`. The library's
`ReadSql` and `CompleteSql` are read from its constants by reflection.

### Part A: arms `current`, `include`, `include-small`

| Arm | Pending index (same predicate as the library) |
|---|---|
| current | library `IX_outbox_messages_pending (occurred_on_utc, id)` |
| include | `(occurred_on_utc, id) INCLUDE (type_id, retry_count, content)` |
| include-small | `(occurred_on_utc, id) INCLUDE (type_id, retry_count)` |

Payloads 150 B, 1, 2, 4, 8 KiB, each as JSON text (compressible) and random bytes (incompressible); the same bytes in every
row and arm.

1. **Probe**: insert one row per (arm, kind, size) and roll back. Records the error text (it contains the compressed index
   tuple size) and the TOAST-compressed size of the bytes. Failing combinations get no trials.
2. **Sizes (primary)**: seed a backlog (default 5,000 rows, same bytes in every arm), `VACUUM (ANALYZE)`, then record the
   pending index, heap and TOAST bytes per row, and how one sample row's content is stored (`pg_column_size`,
   `pg_column_compression`, `pg_column_toast_chunk_id IS NOT NULL` on PostgreSQL 17+: plain inline / compressed inline /
   toasted). This is the cross-arm size comparison; end-of-trial sizes (step 6) are secondary.
3. **Plans**: `EXPLAIN (ANALYZE, BUFFERS)` of four claim shapes (5 runs, each rolled back; first run and median kept):
   - `simple-nolock`, `simple-lock`: Milan's shape, `WHERE pending ORDER BY occurred_on_utc, id LIMIT 100`, selecting
     id, type_id, retry_count, content (he orders by `occurred_on_utc` alone). `include` covers it, so this is where an
     Index Only Scan is possible.
   - `lib-nolock`, `lib-lock`: the library's ReadSql. Its `next_retry_at IS NULL OR next_retry_at <= clock_timestamp()` filter
     needs a column none of the arms' indexes carries (the arm definitions follow the request), so it can never be index-only;
     it shows what the library would actually run.
   **Fresh** visibility map: freshly seeded and VACUUMed. **Stale**: the same, then complete the oldest `--churn` rows (the
   queue head, where every claim starts) and insert as many new ones, without VACUUM (autovacuum is off on the table for the
   trial), then `ANALYZE`.
   *Every shape gets its own table state*: before each (VM, shape) the table is TRUNCATEd and re-seeded (and re-churned for
   stale), so the shapes are independent. Without that, earlier shapes would change what later ones see: a plain index scan
   sets hint bits on heap tuples and kill bits (`kill_prior_tuple`) on dead index entries; an index-only scan does the same
   for every entry on a page that is not all-visible, because it then fetches the heap tuple (`index_fetch_heap`); and a
   `-lock` shape that is rolled back leaves an aborted xmax on every tuple it locked. Within one shape the first run is cold
   and runs 2-5 see what it set; the first-run columns show the cold cost.
4. **Steady drain** like E1: seed + churn as for stale, `VACUUM (ANALYZE)`, `CHECKPOINT`, 2 workers, batch 100: library
   ReadSql, CompleteSql, COMMIT, then refill as many rows. msg/s, read p50/p99 (client time of the claim incl. reading rows),
   sampled claim buffers (every 20th iteration of worker 0, rolled back), WAL B/msg total and non-FPI (incl. refill).
5. **Inserts**: `CHECKPOINT`, then `--inserts` single-row autocommit INSERTs on one connection: p50/p99 and WAL B/insert total
   and non-FPI.
6. Sizes at the end (secondary): index/heap/TOAST after drain and inserts (no VACUUM after the drain). They depend on how
   many messages each arm drained in its fixed time, so they are not a like-for-like comparison.

**WAL.** Every timed phase starts after a `CHECKPOINT`, so the first change to each page after it writes a full-page image
(FPI), and the arms touch very different numbers of pages (an `include` index entry is as wide as the payload). Each phase's
WAL is therefore split with `pg_walinspect` (`CREATE EXTENSION IF NOT EXISTS pg_walinspect`, then `pg_get_wal_stats(start,
end, false)` summed: `record_size` = record bytes without images, `fpi_size` = image bytes). "WAL" is the total (insert-LSN
difference), "non-FPI WAL" the record bytes. If the extension is not available, non-FPI is n/a and only the FPI *count* from
`pg_stat_wal.wal_fpi` deltas is recorded (`WalFpis*` in the CSVs; cluster-wide and only as fresh as the backends' last stats
flush, so approximate in either mode). `environment.json` records the pg_walinspect version; the summary names the source.

### Part B: `single` vs `split`

- `single`: the library table and indexes.
- `split`: `e9.outbox_payloads(id pk, occurred_on_utc, type_id fk, content)` immutable and
  `e9.outbox_state(id pk fk -> payloads, occurred_on_utc, processed_on_utc, error, retry_count, next_retry_at,
  failed_permanently_on_utc)` with the library's three partial indexes moved to the state table. **Ordering choice:**
  `occurred_on_utc` is duplicated into the state row (8 bytes) so the pending index orders exactly like the library's
  `(occurred_on_utc, id)`. Ordering by `id` alone would rely on time-ordered ids, which the library recommends
  (`Guid.CreateVersion7()`) but does not enforce, and would change ordering across producers within a millisecond.
- Claim: `FOR UPDATE OF s SKIP LOCKED` on the state rows joined to the payloads; complete: the library's CompleteSql on the
  state table only; producer: both INSERTs in one transaction (one batch round trip + COMMIT; single = one INSERT + COMMIT).
- JSON payloads 150 B, 1, 4, 16 KiB. Autovacuum off on the arm's tables for the trial.

Phases: (1) `CHECKPOINT`, 4 producers insert `--rows` messages, one transaction each: msg/s, p50/p99, WAL B/insert (total
and non-FPI), and how one sample payload is stored (as in Part A step 2; split: in `e9.outbox_payloads`); (2) EXPLAIN
(ANALYZE, BUFFERS) of the claim with the full backlog; (3) `CHECKPOINT`, 2 workers drain to empty: msg/s, read p50/p99, WAL
B/complete (total and non-FPI); (4) `CHECKPOINT`, producers and workers together for `--seconds-b`: completed and inserted
msg/s, insert and read p99, the raw WAL bytes with the inserted and completed counts, WAL per operation (bytes / (inserted +
completed)), total and non-FPI, and the backlog left. The inserted and completed counts differ (the backlog grows or
shrinks), so WAL per completed message alone would charge one side's inserts to the other; phases 1 and 3 give the insert and
complete costs separately. (5) dead tuples (pgstattuple, created if allowed; else `n_dead_tup`) and heap/TOAST/index sizes,
summed over the arm's tables with a per-table breakdown in `trials-b.csv`.

### Part C

A 24-member `OrderPlaced` event (Guids, strings, five decimals, DateTime, DateTimeOffset, enum, bool, string array and a nested
list of 8-member lines) with 1, 12 and 80 lines (notes of 0, 300, 1,500 chars), serialized by each serializer, plus random
bytes of the JSON length, each stored as one fresh pending row in `outbox.outbox_messages`. Then a sweep of JSON and random
contents from 1,824 to 2,208 B in 16 B steps to find the threshold. "If compressed" is measured by forcing the toaster on the
same bytes: a probe table with a 2,100-byte `STORAGE PLAIN` pad (rows over ~2 KB trigger the toaster), `toast_tuple_target =
128` and `content STORAGE MAIN` (compressed in place, out of line only past ~8 KB). pglz keeps a result only if it saves at
least 25 % and finds a match in the first 1 KiB, so random bytes stay uncompressed.

## How to run

Nothing else should use the machine or the PostgreSQL container during the run.

```
dotnet run -c Release --project benchmarks/Experiments/e9-include-split-size
```

Default ~20-30 minutes (Part C and the probe < 1 min; ~50 Part A trials, each re-seeding the backlog 10 times; 16 Part B
trials of ~15 s; the orchestrator prints an ETA, hh:mm:ss). Options:

| Option | Default | Meaning |
|---|---|---|
| `--parts` | `A,B,C` | which parts |
| `--reps-a`, `--reps-b` | 2, 2 | processes per arm and size |
| `--seconds-a` | 5 | Part A steady-drain seconds |
| `--seconds-b` | 6 | Part B end-to-end seconds |
| `--sizes-a` | `150,1024,2048,4096,8192` | Part A payload bytes |
| `--kinds` | `json,random` | Part A payload kinds |
| `--sizes-b` | `150,1024,4096,16384` | Part B payload bytes (JSON) |
| `--backlog`, `--churn` | 5000, 2000 | Part A seeded rows; rows completed and added for the stale phase |
| `--inserts` | 500 | Part A isolated inserts |
| `--rows` | 10000 | Part B messages per insert/drain phase |
| `--producers`, `--workers` | 4, 2 | connections |
| `--no-fsync-test` | | skip `pg_test_fsync` |
| `--results` | `results/` | output folder |

A confirmatory run: `-- --reps-a 3 --reps-b 3 --seconds-a 10 --seconds-b 10` (~40 min). Quick smoke test:
`-- --parts A,B --reps-a 1 --reps-b 1 --sizes-a 1024 --kinds json --sizes-b 1024 --rows 1000 --no-fsync-test`.

## Reading the results

`results/summary.md` has one table per question; cells are min / median / max across processes.

- **Part A, fit**: `include` with an error = that payload cannot be in the index at all. A JSON payload far above 2,704 B can
  still fit if it compresses below it; random bytes cannot.
- **Part A, plans**: look for `Index Only Scan` in the `simple-nolock` column of `include` and its heap fetches with a fresh vs
  stale visibility map, and at the `-lock` columns: if they show `Index Scan` (not index-only), the INCLUDE cannot help the
  claim the library and Milan's parallel version actually run. Buffers show the price of a wider index (more pages per 100
  entries, and every dead entry at the queue head is as wide as the payload).
- **The `-lock` shapes can never be an Index Only Scan** (LockRows needs the ctid junk column, so the heap is read whatever
  the index carries), and the Part A drain uses the library ReadSql (locked, with the `next_retry_at` filter), which no arm
  covers: the drain can only show the cost of the wider index, not a covering-scan benefit.
- **Part A, sizes**: index B/row fresh and its ratio to `current` are the size comparison (same rows and state in every arm);
  the end-of-trial KiB are secondary. Storage shows whether the payload is inline, compressed inline or toasted.
- **Part A, drain/insert**: compare `include` with `current` at the same kind and size: msg/s and read p99 (benefit, if any)
  against non-FPI WAL B/insert, insert p99, non-FPI WAL B/msg and index size (cost). The payload is written twice (heap +
  index) per insert. Total WAL also includes the full-page images, which differ by arm because the page counts differ.
- **Part B**: non-FPI WAL B/complete is where the split should win for payloads stored inline (plain or compressed: see the
  Storage column) and roughly tie for toasted ones, whose UPDATE copies only the TOAST pointer; non-FPI WAL B/insert, insert
  p99 and claim buffers show what it costs. Which sizes are inline is whatever Storage says, not assumed here. Dead tuple KiB
  shows how much space a completion leaves behind for VACUUM in each layout.
- **Part C**: `pg_column_size` below `Bytes` means PostgreSQL compressed the value; `Out of line = yes` means TOAST moved it
  to the TOAST table. Values below the threshold are stored as they are, even if highly compressible ("If compressed" shows what
  they would shrink to); MessagePack+LZ4 only compresses bodies of at least 1,024 B (its default `lz4MinBytes`).

Caveats: Docker on Windows; 2 repetitions by default, so min/max are the two values; autovacuum is off on the measured tables
during a trial (deterministic dead-tuple and visibility state, but not what a production table sees); WAL figures start after a
CHECKPOINT, so total WAL includes a full-page image for the first touch of each page, and that is *not* the same for every
arm (the arms touch different numbers of heap, TOAST and index pages): compare arms on non-FPI WAL, and read total WAL as the
right-after-checkpoint worst case. pg_walinspect reads WAL only up to the flush LSN, so a tail not yet flushed when a phase
ends is in the total but not in the non-FPI figure (negligible: every measured transaction commits synchronously).

Raw data: `trials-a.csv`, `plans-a.csv`, `probe-a.csv`, `trials-b.csv`, `part-c.csv`, `environment.json`, `plans/*.json`.
