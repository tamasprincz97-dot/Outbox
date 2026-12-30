# Chapter 9: Buffer Cache
*PostgreSQL 14 Internals, pages 147–163*

## Core Idea
All relation page access goes through a shared array of buffers, found by a hash table and evicted by a clock sweep driven by usage counts; bulk operations are confined to small buffer rings so one-time data does not flush the hot set.

## Mechanisms

### Buffer and buffer header
- The buffer cache lives in shared memory and takes most of it. It is an array of buffers; each holds one data page plus a header.
- The header records: the page's physical location (file ID, fork, block number), the dirty flag, the usage count, and the pin count (reference count).
- A process asks the buffer manager for a page and gets a buffer ID. It reads and modifies the page in place in the cache. While a cached page is used, no file operation happens.
- The same caching scheme, in simpler form, backs subtransactions, CLOG and WAL buffers.
- PostgreSQL uses buffered OS file I/O, not direct I/O, so pages are cached twice (buffer cache and OS cache). From PostgreSQL's side a "read" is a request to the OS; it cannot tell whether the OS served it from RAM or disk.

### Lookup (cache hit)
1. The buffer manager hashes (relation file ID, fork type, block number) and looks it up in a hash table (extendible, collisions resolved by chaining).
2. On a hit it pins the buffer (increments the pin count) and returns the ID. No I/O.
3. Each pin also increments the usage count.
- The hash table cannot list all buffers of one relation. DROP, TRUNCATE and vacuum's table truncation must therefore find a relation's buffers the hard way (DropRelFileNodeBuffers).

### Pins
- A pinned buffer (pin count > 0) is in use: its page cannot be replaced and no radical changes to its contents are allowed. New tuples can still appear in it (invisible by visibility rules). Several processes can pin one buffer.
- A cursor keeps its current page pinned until it moves to another page or closes.
- A process that cannot use a pinned buffer usually skips it: VACUUM reports "Skipped 1 page due to buffer pins".
- When the specific buffer is needed (vacuum with freezing), the process queues for exclusive access (LockBufferForCleanup) and waits.
- Page modifications are protected by the same pinning mechanism.

### Cache miss and eviction (clock sweep)
1. No hash entry: a buffer is assigned and pinned immediately, the page is read in, the hash table updated.
2. Buffer choice: after server start, empty buffers sit on a free list and are taken first. A buffer returns to the free list only when its page disappears without replacement (DROP, TRUNCATE, vacuum truncation).
3. With no free buffers, the clock hand walks the buffers, decrementing each usage count by one. The first unpinned buffer with usage count 0 is the victim.
4. Usage count is capped at 5 so the hand does not need many laps.
5. The victim's hash entry is removed. If it is dirty, the buffer manager must write it to disk first; the requesting backend waits for that write.
6. The new page is read (buffered I/O), the hash table updated, the buffer pinned, usage count set to 1.
- Net effect: frequently used pages survive longer; least recently used pages go first.
- Reading a page can dirty it (hint bits set on first read): EXPLAIN shows `read=1 dirtied=1`.
- Pages stay dirty in cache for a while; PostgreSQL does no immediate writes on modification.

### Bulk eviction: buffer rings
- Bulk operations use a small buffer ring and evict only within it. Buffers join the ring one by one from the normal cache; then the ring reuses them in turn.
- Ring buffers remain normal cache buffers. If the next ring buffer is pinned or has usage count > 1, it is detached from the ring and replaced.
- Three strategies:
  - **Bulk reads**: sequential scans of tables larger than 1/4 of the buffer cache. Ring = 256 kB (32 pages). It never writes a dirty page to free a buffer; it drops that buffer from the ring and takes another, so reads do not wait for writes. A second scan of the same table joins the existing ring (synchronized scan, syncscan.c) and later returns to the part it skipped.
  - **Bulk writes**: COPY FROM, CREATE TABLE AS SELECT, CREATE MATERIALIZED VIEW, table-rewriting ALTER TABLE. Ring = 16 MB (2048 pages) by default, never more than 1/8 of the buffer cache.
  - **Vacuuming**: full table scan by vacuum that ignores the visibility map. Ring = 256 kB (32 pages).
- Rings fail to protect the cache when UPDATE or DELETE touch many rows: the scan uses bulk reads, but pages keep getting dirtied, so the ring is useless.
- Index scans never use a ring; TOAST is always read through an index, so large toasted reads bypass rings too.

### Local cache (temporary tables)
- Temporary tables use the owning backend's local buffer cache, not shared buffers.
- Same mechanics: hash lookup, standard eviction (no buffer rings), pins. Simpler: no memory-structure locks and no fault tolerance.
- Allocated on demand, capped per session by temp_buffers.
- EXPLAIN shows `local hit=` instead of `shared hit=`.
- temp_file_limit is unrelated: it limits query spill files, not temporary tables.

### Cache warming (pg_prewarm, v. 11 for autoprewarm)
- `pg_prewarm('tbl')` loads a relation into the buffer cache (or only the OS cache).
- With `pg_prewarm` in shared_preload_libraries and pg_prewarm.autoprewarm on, an autoprewarm leader dumps the list of cached pages to `PGDATA/autoprewarm.blocks` every pg_prewarm.autoprewarm_interval (uses a max_parallel_processes slot, per the source). After restart the leader reads the file, sorts pages by database, orders them for sequential reads, and hands them to an autoprewarm worker.
- `autoprewarm_dump_now()` forces the dump; it counts all used buffers, not one table.

## Key Concepts
- **Buffer**: a shared-memory slot holding one page plus a header.
- **Dirty page**: a cached page modified but not yet written to disk.
- **Pin**: a reference count on a buffer; nonzero forbids eviction and radical page changes.
- **Usage count**: per-buffer counter, +1 per pin, −1 per clock-hand pass, capped at 5; 0 and unpinned means evictable.
- **Clock sweep**: the eviction algorithm that walks buffers decrementing usage counts until it finds an unpinned zero-count buffer.
- **Buffer ring**: a small fixed set of buffers that a bulk operation recycles, isolating its eviction from the rest of the cache.
- **Local cache**: the per-backend buffer cache for temporary tables.
- **Hot page**: in the author's analysis query, a cached page with usage count > 1.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| shared_buffers | 128MB (16,384 pages of 8 kB) | Buffer cache size; allocated at server start. Default is known to be low; typical start is 1/4 of RAM, then adjust by experiment |
| temp_buffers | 8MB | Max local cache per session for temporary tables |
| track_io_timing | off | Adds I/O timing to statistics views |
| pg_prewarm.autoprewarm | on | Start the autoprewarm leader (needs shared_preload_libraries) |
| pg_prewarm.autoprewarm_interval | 300s | How often the cached-page list is dumped |

Hard-coded: usage count cap 5; bulk-read ring 256 kB, triggered above 1/4 of cache; bulk-write ring 16 MB, max 1/8 of cache; vacuum ring 256 kB.

## Diagnostics
- `CREATE EXTENSION pg_buffercache;` then filter `pg_buffercache` by `relfilenode = pg_relation_filenode(rel)`. Columns: `bufferid`, `relforknumber` (0 main, 1 fsm, 2 vm), `relblocknumber`, `isdirty`, `usagecount`, `pinning_backends`.
- Usage distribution: `SELECT usagecount, count(*) FROM pg_buffercache GROUP BY usagecount;` NULL usage count = free buffer.
- Per-relation share of cache and hot fraction: join `pg_buffercache` to `pg_class` on `pg_relation_filenode(c.oid) = b.relfilenode`, restrict `reldatabase` to 0 and the current database, compute `8192*count(*)/pg_table_size(c.oid)` overall and `FILTER (WHERE usagecount > 1)`.
- Rules for pg_buffercache: repeat queries (figures fluctuate); do not run them non-stop, because the extension briefly locks the buffers it views.
- `EXPLAIN (analyze, buffers)`: `shared hit` (found in cache), `read` (requested from the OS), `dirtied`; `local` for temp tables. Planning buffers are listed separately.
- `pg_statio_all_tables.heap_blks_read / heap_blks_hit` (similar views for indexes and sequences); I/O time only with track_io_timing.
- `VACUUM VERBOSE` reports pages skipped due to buffer pins.

## Worked Example
Table `big` with fillfactor 10 and char(1000) rows so each row fills a page: 4,097 pages, just over 1/4 of a 16,384-page cache. After restart, `SELECT id FROM big` (seq scan) leaves exactly 32 of its pages in `pg_buffercache`: the bulk-read ring. `SELECT * FROM big ORDER BY id` (index scan) uses no ring, so afterwards all 4,097 heap pages and all 14 index pages are cached. The per-relation query then shows `big` 100% cached but only 1% hot: fully resident, barely used.

## Anti-patterns
- **Keeping shared_buffers at the default**: 128MB is known to be low; actively used pages then evict each other and cause excess I/O.
- **Growing shared_buffers without measuring**: RAM is scarce and a larger cache costs more to maintain; the right size depends on hot-set size and workload, found by experiment on a production-like system.
- **Polling pg_buffercache continuously**: it locks buffers briefly on each read.
- **Assuming a cache miss means disk I/O**: the OS cache may serve it; PostgreSQL cannot distinguish.
- **Relying on buffer rings for mass UPDATE/DELETE**: constantly dirtied pages make the ring ineffective.
- **Holding cursors or long scans open on pages others must clean**: pins make vacuum skip the page, or make freeze-vacuum wait.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- A small, constantly inserted and updated queue table keeps its pages pinned and hot (high usage counts), so it stays cached; its pages are rarely clean at eviction time, which makes background writing (Ch 10) matter for backend latency.
- Index-driven claim queries (`ORDER BY id LIMIT n`) bypass buffer rings and pull every touched page into shared cache; a sequential scan of a large backlog over 1/4 of shared_buffers would use only a 32-page ring.
- Long-held pins from an open cursor or slow publish loop on a claimed page make vacuum skip that page, delaying cleanup of dead claimed rows.
- Using temporary tables for staging batches keeps them out of shared buffers and out of WAL, but capped by temp_buffers per session.
- Use `pg_buffercache` on the outbox relfilenode plus `EXPLAIN (analyze, buffers)` on the claim query to check `read` vs `hit` and `dirtied` per batch.

## Key Takeaways
1. Read `EXPLAIN (analyze, buffers)` for `shared hit/read/dirtied` before tuning anything cache-related.
2. Start shared_buffers at about 1/4 of RAM and adjust by measured experiment; changing it needs a server restart.
3. Expect large sequential scans (> 1/4 cache) and COPY to stay within rings; expect index scans and mass UPDATE/DELETE to churn the whole cache.
4. A dirty victim buffer forces the backend to write it before reading; keep bgwriter and checkpointer ahead (Ch 10).
5. Use pg_prewarm or autoprewarm when restart warm-up time is unacceptable.
6. Temporary tables live in temp_buffers (8MB per session), not shared buffers.

## Connects To
- **Ch 10**: WAL must reach disk before a dirty buffer is written; checkpointer and bgwriter write dirty buffers so backends do not have to.
- **Ch 11**: hint bits that dirty pages on read become FPIs when checksums or wal_log_hints are on.
- **Part I, vacuum and freezing (p. 123)**: buffer pins make vacuum skip pages or wait for a cleanup lock.
- **Part III, locks on memory structures (p. 241)**: pins combine with buffer locks.
