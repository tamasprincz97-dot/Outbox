# Chapter 3: Pages and Tuples
*PostgreSQL 14 Internals, pages 62–79*

## Core Idea
A heap page holds row versions (tuples) reached through item pointers; each tuple carries xmin, xmax, infomask hint bits and ctid, and every INSERT, DELETE, UPDATE and ROLLBACK is just a change to these fields plus a status bit in CLOG. Nothing is physically undone, so dead versions accumulate until vacuum.

## Mechanisms

### Page layout
- Low addresses to high: page header (fixed, 24 bytes; holds checksum and part sizes), array of item pointers, free space, items (tuples), special space.
- `lower` marks the end of the pointer array, `upper` the start of the tuples, `special` the start of special space. Example empty-ish heap page: `lower 152, upper 6904, special 8192, pagesize 8192`.
- Special space is zero-sized in heap pages; some indexes use it. B-tree page 0 is a metapage.
- Free space is always one contiguous chunk (`PageRepairFragmentation`), tracked in the free space map.

### Item pointers and TIDs
- A TID is 6 bytes: main-fork page number plus pointer number. Indexes reference tuples by TID.
- Indirect addressing: the TID names a pointer, the pointer holds the tuple's offset, so tuples can move inside the page without breaking index references.
- Each pointer is 4 bytes: offset, length, status bits. `lp_flags`: 0 unused, 1 normal, 2 redirect, 3 dead.

### Row version (tuple) header
- Fields: `xmin`, `xmax` (transaction IDs), `infomask` (information bits), `ctid` (pointer to the next, newer version of the same row; points to itself for the latest), null bitmap.
- At least 23 bytes per tuple, more with the null bitmap and alignment padding (24 in the examples). In narrow tables metadata can exceed the data.
- On-disk layout equals in-memory layout, so data files are platform-specific (byte order, alignment).
- **Alignment padding**: `(boolean, integer, boolean, integer)` gives a 40-byte tuple; reordering to `(integer, integer, boolean, boolean)` gives 34. Putting fixed-length NOT NULL columns first also lets the offsets be cached (`heap_deform_tuple`).

### Infomask hint bits (values for `t_infomask`)
| Bit | Value | Meaning |
|---|---|---|
| xmin_committed | 256 | xmin transaction known committed |
| xmin_aborted | 512 | xmin transaction known aborted |
| xmax_committed | 1024 | xmax transaction known committed |
| xmax_aborted | 2048 | xmax transaction known aborted (or xmax unused) |

### Insert
- New pointer + tuple; `xmin` = inserting xid, `xmax` = 0 with `xmax_aborted` set (0 is a dummy meaning "not deleted"; an aborted transaction leaves no trace, so it is treated as never having happened). No xmin hint bits while the inserter is active.

### Commit and hint bits
- Commit sets the committed bit for the xid in **CLOG** (`PGDATA/pg_xact`, renamed from `pg_clog` in v. 10; two bits per transaction, accessed through shared-memory buffers).
- A reader that meets a tuple without hint bits asks: is xmin still running? (**ProcArray**, the shared-memory list of active processes and their transactions). If finished, committed or aborted? (CLOG). It then writes the result into the tuple as hint bits so later readers skip both checks.
- The committing transaction does not set hint bits: it does not know at write time whether it will commit, and at commit it would have to track and possibly re-read every changed page.
- Cost: any reader, even a plain `SELECT`, can set hint bits and so dirty pages in the buffer cache.

### Delete
- Sets `xmax` to the deleter's xid and clears `xmax_aborted`. While that transaction is active, xmax works as a row lock: another updater or deleter waits for it to finish.

### Abort
- Sets the aborted bit in CLOG; as fast as commit. No data is rolled back: the changes stay in the page. The next reader sets `xmax_aborted` (or `xmin_aborted`), and the stale xid is ignored.

### Update
- Delete plus insert: old tuple gets `xmax` = updater's xid (overwriting an aborted xmax, hint bit cleared), a new tuple gets `xmin` = the same xid. The page keeps both versions.

### Indexes
- Index tuples have no xmin/xmax; one entry per row version, so an index points to every version. Visibility is resolved in the heap unless the page is all-visible in the visibility map. After one update the B-tree holds entries for both `(0,1)` and `(0,2)`.

### TOAST versioning
- TOAST rows are never updated, only inserted or deleted. An update of the main row that does not change a toasted value reuses the existing chunks; only changing the long value creates new chunks.

### Virtual transactions
- A transaction gets a **virtual XID** (backend process ID + sequence number) first; no inter-process synchronization, very fast; RAM only, never written to pages. A real xid is assigned only when it first modifies data. Saves xids for read-only work.

### Subtransactions
- Savepoints, PL/pgSQL exception blocks and some other cases create subtransactions with their own xids (larger than the parent's), so parts of a transaction can be undone without physical rollback.
- Status goes to CLOG; a committed subtransaction gets both committed and aborted bits at once; the final outcome follows the parent. Parent links live in `PGDATA/pg_subtrans`, accessed through CLOG-like shared buffers.
- `pg_current_xact_id()` returns the parent's xid, not the subtransaction's.
- Example: insert (782), `SAVEPOINT sp`, insert (783), `ROLLBACK TO sp`, insert (784): after commit the page shows `782 c`, `783 a`, `784 c`; the rolled-back tuple remains in the page.

### Errors and atomicity
- After an error inside a transaction, every further command fails (`current transaction is aborted, commands ignored until end of transaction block`) and `COMMIT` reports `ROLLBACK`, because the failed statement's partial changes are physically in the pages (one row already updated by xid 785).
- psql `\set ON_ERROR_ROLLBACK on` wraps each command in an implicit savepoint; off by default because savepoints carry significant overhead even if never rolled back to.

## Key Concepts
- **Tuple**: a table row version or an index entry.
- **Heap**: PostgreSQL's term for a table.
- **TID / ctid**: (page number, pointer number) address of a tuple; in the header, ctid points to the next version.
- **xmin / xmax**: xids of the transactions that created and deleted the version.
- **Hint bits**: infomask bits caching the commit/abort status of xmin and xmax.
- **CLOG (pg_xact)**: per-xid committed/aborted bits.
- **ProcArray**: shared-memory list of active processes and their current transactions.
- **Virtual XID**: in-memory transaction ID for transactions that have not modified data.
- **Subtransaction**: separately-statused part of a transaction with its own xid.
- **xact / XID / TXID**: names for a transaction and its ID.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| psql `ON_ERROR_ROLLBACK` | off | Implicit savepoint before each psql command |

## Diagnostics
- `CREATE EXTENSION pageinspect;`
- Page header: `SELECT lower, upper, special, pagesize FROM page_header(get_raw_page('accounts',0));`
- Tuples: `SELECT lp, lp_flags, lp_len, t_xmin, t_xmax, t_ctid, t_infomask FROM heap_page_items(get_raw_page('t',0));` Decode hint bits with `(t_infomask & 256) > 0` etc., or `heap_tuple_infomask_flags` (v. 13).
- B-tree entries: `SELECT itemoffset, htid FROM bt_page_items('t_s_idx',1);` (`ctid` before v. 13).
- Pseudocolumns without pageinspect: `SELECT xmin, xmax, ctid, * FROM t;`
- Current xid: `pg_current_xact_id()` (`txid_current()` before v. 13); without forcing assignment: `pg_current_xact_id_if_assigned()` (empty for a virtual transaction).
- A `heap_page(relname, pageno)` helper returning ctid, state, `xmin`+`c/a`, `xmax`+`c/a` is used in later chapters.

## Worked Example
Table `t(id identity, s text)` with an index on `s`. Insert in xid 776: `(0,1) normal 776 | 0 a`. Commit: page unchanged. First `SELECT * FROM t` sets the hint: `776 c | 0 a`. `DELETE` in 777: `776 c | 777`. `ROLLBACK`, then a read: `776 c | 777 a`. `UPDATE` in 778: `(0,1) 776 c | 778` and `(0,2) 778 | 0 a`; the index has entries for both `(0,2)` and `(0,1)`. Conclusion: every operation is header edits plus CLOG bits; old versions and their index entries stay until vacuum.

## Anti-patterns
- **Column order that forces padding** (alternating 1-byte and 4/8-byte types): wastes bytes on every tuple.
- **Savepoints per statement by habit** (e.g., `ON_ERROR_ROLLBACK`, client libraries emulating it): each creates a subtransaction with real overhead.
- **Deleting `pg_xact`/`pg_clog` as "logs"**: it is transaction status, not a log; this is why it was renamed.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- Each processed-message `UPDATE` writes a new tuple and a new entry in every index; a `DELETE` only sets xmax. Both leave dead versions until vacuum.
- The first reader after a large commit sets hint bits and dirties pages; a dispatcher scanning freshly inserted rows pays that write cost.
- A batch that wraps each message in a savepoint (or PL/pgSQL exception block) assigns one subtransaction xid per message.
- Narrow outbox rows carry 23+ bytes of header each; column order affects padding on every row.

## Key Takeaways
1. Read tuple state with `pageinspect` (`heap_page_items`, `t_infomask & 256/512/1024/2048`) when diagnosing visibility or bloat.
2. Expect the first read after a write to dirty pages via hint bits.
3. Treat UPDATE as delete+insert in the heap and every index.
4. Avoid gratuitous savepoints and exception blocks in hot paths.
5. Order columns fixed-length and NOT NULL first, widest alignment first.

## Connects To
- **Ch 4**: snapshots decide visibility from xmin, xmax and hint bits.
- **Ch 2**: xmax as row lock explains RC waits and RR serialization failures.
- **Ch 1**: visibility map and free space map forks referenced by pages.
