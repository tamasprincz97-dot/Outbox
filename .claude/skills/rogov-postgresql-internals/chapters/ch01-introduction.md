# Chapter 1: Introduction
*PostgreSQL 14 Internals, pages 20–36*

## Core Idea
A PostgreSQL instance serves a cluster of databases whose relations live on disk as per-fork files split into 8 kB pages, read through a shared buffer cache by one backend process per connection. Oversized values go to a TOAST table; every other mechanism in the book builds on this layout.

## Mechanisms

### Cluster, catalog, schemas, tablespaces
- `initdb` creates PGDATA with `template0` (never modified; used for logical restore or a different encoding), `template1` (template for new databases) and `postgres`.
- System catalog tables start with `pg_`; column names carry a three-letter prefix (`datname`). The primary key column is `oid`, a 32-bit counter shared across catalog tables; on wraparound it restarts, and uniqueness is checked against the table's unique index (`GetNewOidWithIndex`).
- Predefined schemas: `public`, `pg_catalog`, `information_schema`, `pg_toast`, `pg_temp` (alias for per-session `pg_temp_N`). `search_path` is implicitly extended with `pg_catalog` and, if needed, `pg_temp`.
- Tablespaces define physical layout: `pg_default` = `PGDATA/base`, `pg_global` = `PGDATA/global` (cluster-wide catalog). Custom tablespaces are symlinks in `PGDATA/pg_tblspc`. Logical structure (database, schema) and physical layout are independent.

### Relations, files and forks
- Tables, indexes, sequences, materialized views and views are all "relations" (`pg_class`, columns prefixed `rel`).
- Each relation has several forks; each fork starts as one file named by `relfilenode`, plus a suffix. A file grows to 1 GB, then a new segment (`.1`, `.2`) starts (build-time `--with-segsize`).
- All files of one tablespace+database share one directory; too many files in one directory can hurt the file system.
- Forks:
  - **main**: the data (absent for views).
  - **init** (`_init`): only for unlogged tables and their indexes. Unlogged changes skip WAL (much faster), but on recovery all forks are deleted and main is overwritten by the init fork (empty table).
  - **free space map** (`_fsm`): tracks free space per page, organized as a tree of at least three pages; created lazily (e.g., by `VACUUM`). For indexes it tracks only fully emptied pages, since index rows cannot go into arbitrary pages.
  - **visibility map** (`_vm`): tables only, two bits per page. Bit 1: page holds only up-to-date versions (vacuum skips it; index-only scans skip the visibility check). Bit 2 (v. 9.6): page holds only frozen versions ("freeze map").

### Pages
- Every file is split into pages (blocks), normally 8 kB, configurable up to 32 kB only at build time (`--with-blocksize`). One instance uses one page size.
- Pages are read into the buffer cache, modified there, and flushed later.

### TOAST
- A row must fit in one page. TOAST (The Oversized Attributes Storage Technique) compresses long values, slices them into chunks in a separate table, or both.
- A TOAST table is created up front if any column is potentially long (e.g., `numeric`, `text`), even if no long value is ever stored. Indexes get compression only, which limits indexable key size.
- Strategies (`pg_attribute.attstorage`): `plain` (p, no TOAST), `extended` (x, compress and move), `external` (e, move uncompressed), `main` (m, compress first, move only if compression did not help).
- Algorithm, triggered when a row exceeds about a quarter of the page (2000 bytes, overridable per table by `toast_tuple_target`, v. 11); stops as soon as the row fits:
  1. external/extended attributes, longest first: compress extended ones; move to TOAST immediately any value that alone still exceeds the threshold (external: no compression).
  2. Move remaining external/extended attributes one by one.
  3. Compress `main` attributes in place.
  4. Move `main` attributes to TOAST.
- TOAST table: `pg_toast.pg_toast_<oid>` with columns `chunk_id`, `chunk_seq`, `chunk_data`, plus a primary key index on `(chunk_id, chunk_seq)` always used for access. Chunks are `plain` (no second-level TOAST). Chunk size is chosen so four rows fit on a TOAST page (about 1996 bytes in the example).
- A table with TOAST has at least eight fork files: three for the table, three for the TOAST table, two for its index.
- TOAST is not read if the query does not touch the long column. Since v. 13, reading the first part of a long value reads only the needed chunks, even if compressed.

### Processes and memory
- `postmaster` (the `postgres` process) starts first, forks all others and restarts any failed process, or the whole server if shared data may be damaged.
- Background processes: startup (recovery), autovacuum, wal writer, checkpointer, writer (background writer), stats collector, wal sender, wal receiver.
- Shared memory, allocated by postmaster, holds the buffer cache and other buffers; it is statically sized (cannot be resized on the fly). The OS cache is not bypassed, so data is cached twice. WAL makes recovery possible after losing RAM contents.

### Client-server protocol
- postmaster spawns one backend per connection; a connection is bound to one database and one role; authentication happens at connect.
- Costs of many connections: per-process memory (catalog cache, prepared statements, intermediate results); expensive setup for short connections; longer process-list scans that run very often, so throughput can fall as clients grow.
- No built-in pooler; use PgBouncer, Odyssey or an application-side pool. With pooling a backend runs transactions of different clients, so only transaction-local resources are safe to use.
- Queries arrive as text; the backend parses, optimizes, executes and returns results.

## Key Concepts
- **PGDATA**: the directory holding all files of a cluster; all internal paths are relative to it.
- **Relation**: any object made of rows (table, index, sequence, materialized view) or view; catalogued in `pg_class`.
- **Fork**: a per-relation file set holding one kind of data (main, init, fsm, vm).
- **relfilenode**: the numeric file name of the main fork, stored in `pg_class`.
- **Segment**: a 1 GB piece of a fork file.
- **Page (block)**: the minimum unit of I/O, normally 8 kB.
- **TOAST**: storage of oversized attributes by compression and/or slicing into a separate table.
- **Freeze map**: the second visibility-map bit, set for pages with only frozen tuples.
- **Backend**: the server process serving one client session.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `toast_tuple_target` (table storage parameter) | 2000 bytes | Row size above which TOAST is applied |
| page size (`--with-blocksize`) | 8 kB (max 32 kB, build time) | Unit of I/O |
| segment size (`--with-segsize`) | 1 GB (build time) | Max size of one fork file |

## Diagnostics
- `SELECT pg_relation_filepath('t');` returns `base/<db oid>/<relfilenode>`.
- `SELECT size FROM pg_stat_file('<PGDATA>/base/16384/16385_fsm');` checks fork sizes (`_init`, `_fsm`, `_vm`).
- Column TOAST strategy: `SELECT attname, attstorage FROM pg_attribute WHERE attrelid = 't'::regclass AND attnum > 0;`
- TOAST table of a relation: `SELECT reltoastrelid::regclass FROM pg_class WHERE relname = 't';`, then `SELECT chunk_id, chunk_seq, length(chunk_data) FROM pg_toast.pg_toast_<oid>;`

## Worked Example
Unlogged table `t(a integer, b numeric, c text, d json)`: strategies are plain, main, extended, extended. `UPDATE t SET c = repeat('A',5000)` leaves the TOAST table empty: LZ compression makes the value fit. 5000 random letters cannot compress, so the value is stored as three chunks (1996, 1996, 1008 bytes) under one `chunk_id`. `ALTER TABLE t ALTER COLUMN d SET STORAGE external` skips futile compression for incompressible data.

## Anti-patterns
- **`SELECT *` in production**: it forces detoasting of long columns the query does not need.
- **Bulky, rarely transactional data in PostgreSQL** (scanned documents): compression, slicing and reassembly cost a lot of resources; files outside the database are cheaper, at the price of consistency guarantees.
- **Many short-lived connections without a pooler**: process spawn, local caching and process-list scans dominate.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- A JSON/text payload column above about 2000 bytes after compression goes to TOAST; a claim query that does not select the payload avoids reading TOAST.
- For pre-compressed payloads (e.g., Zstd bytes), `SET STORAGE external` avoids a futile compression attempt.
- With a transaction pooler, session-level state (prepared statements, advisory locks held across transactions) is unsafe; keep everything transaction-local.

## Key Takeaways
1. Expect at least three files per table and eight with TOAST; partitioning multiplies them in one directory.
2. Select only the columns you need so long values are not detoasted.
3. Use `external` storage for incompressible data.
4. Pool connections; a backend per client costs memory and scan time.
5. Unlogged tables are faster but come back empty after a crash.

## Connects To
- **Ch 3**: page and tuple layout inside the main fork.
- **Ch 4**: ProcArray and snapshots that the visibility map shortcut avoids.
- **Ch 2**: isolation built on top of these pages.
