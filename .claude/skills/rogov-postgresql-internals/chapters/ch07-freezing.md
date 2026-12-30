# Chapter 7: Freezing
*PostgreSQL 14 Internals, pages 123–134*

## Core Idea
Transaction IDs are 32 bits and wrap around, so vacuum must mark old tuples as frozen (visible to everyone regardless of xmin) before their xmin could appear to be in the future. Four age thresholds decide when vacuum freezes lazily, aggressively, by force, and in failsafe mode.

## Mechanisms

### Transaction ID wraparound
- An xid is 32 bits (about four billion). At 1,000 transactions per second (excluding virtual ones) it is exhausted in about six weeks.
- 64-bit xids would add 8 bytes to a tuple header that already holds xmin and xmax (at least 24 bytes aligned). `FullTransactionId` (32-bit epoch + xid) exists but only internally; it never reaches data pages.
- Xids are compared by **age** in modular 32-bit arithmetic (`TransactionIdPrecedes`: subtract, compare with zero): "precedes/older" and "follows/younger", not less/greater.
- Picture a clock face: for each transaction, half the circle ahead is future, half behind is past. An old transaction eventually falls into the future half of new transactions; then its changes would become invisible to them. Freezing prevents this.

### Tuple freezing
- Vacuum finds tuples beyond the database horizon (visible in all snapshots) and freezes them. Visibility rules then ignore xmin, so the xid can be reused.
- Since 9.4 freezing does not overwrite xmin: the frozen state is both hint bits set, committed and aborted (`t_infomask & (256+512) = 256+512`). The original xid stays for debugging. Older clusters may still contain `FrozenTransactionId = 2` in xmin, even after upgrade.
- xmax does not take part in freezing: a tuple with xmax is outdated and is removed by vacuum once xmax is beyond the horizon.

### Freeze map
- The visibility map has a second bit, **all_frozen** (v. 9.6). Pages with all tuples frozen are skipped even by aggressive vacuum.
- It also gives fault tolerance: an interrupted aggressive vacuum does not revisit already frozen pages.

### Four thresholds (all are transaction ages)
1. **`vacuum_freeze_min_age`** (50 million): minimal xmin age for a tuple to be frozen when vacuum processes its page. Low values waste effort freezing versions of "hot" rows that will be replaced soon. Routine vacuum still skips all-visible pages, so their old tuples are not frozen by it.
2. **`vacuum_freeze_table_age`** (150 million): when `age(pg_class.relfrozenxid)` exceeds it, vacuum runs **aggressively**: it ignores the visibility map (but uses the freeze map) and can freeze any page. Afterwards `relfrozenxid` advances, since no older unfrozen xmin remains. With defaults, aggressive freezing of every table recurs every `vacuum_freeze_table_age − vacuum_freeze_min_age` = 100 million transactions.
3. **`autovacuum_freeze_max_age`** (200 million): autovacuum is **forced** in aggressive mode, even when autovacuum is off, if some unfrozen xid in the database could exceed this age (`SetTransactionIdLimit`). The decision uses the oldest `relfrozenxid` of all tables, stored as `pg_database.datfrozenxid`. The maximum allowed value is 2 billion (a bit under half the circle); the default is ten times smaller because a large value risks failing to freeze in time, after which the server must stop to prevent wraparound and an administrator has to restart it. It also bounds CLOG size: CLOG before the oldest `datfrozenxid` in the cluster is removed by autovacuum (`vac_truncate_clog`). Changing it requires a restart. Covers inactive databases such as `template0` and systems where vacuum never runs.
4. **`vacuum_failsafe_age`** (1.6 billion, v. 14): if an unfrozen xid could exceed this age, autovacuum enters **failsafe** mode (`lazy_check_wraparound_failsafe`): it ignores `autovacuum_vacuum_cost_delay` (`vacuum_cost_delay`) and stops vacuuming indexes to freeze heap tuples as fast as possible. Must be higher than `autovacuum_freeze_max_age`.

Per-table overrides are storage parameters whose names all start with `autovacuum_`: `autovacuum_freeze_min_age`, `autovacuum_freeze_table_age`, `autovacuum_freeze_max_age`, plus `toast.` variants.

### Manual freezing
- **`VACUUM FREEZE`**: freezes all tuples regardless of age, as with `vacuum_freeze_min_age = 0`.
- **`VACUUM (freeze, index_cleanup false)`** (v. 12), or the `vacuum_index_cleanup` storage parameter: freeze fast without index vacuuming, as failsafe does. Not for regular use: dead tuples are then not cleaned up properly.
- **`COPY ... WITH FREEZE`**: freezes rows at load time. Allowed only if the table was created or truncated in the same transaction, which takes an exclusive lock. It can still break isolation: a Repeatable Read transaction whose snapshot predates the load, and which had not touched the table, sees the new rows. Acceptable for occasional loads.
- Since v. 14, `COPY FREEZE` also sets the visibility map (all_visible and all_frozen) and the page header flag, so vacuum never needs to visit the loaded pages while data is unchanged. Not for TOAST tables: oversized values force vacuum to rewrite the whole TOAST table to set the attributes.

## Key Concepts
- **Transaction ID wraparound**: the 32-bit xid counter restarting, which would make old xids look like future ones.
- **Transaction age**: number of transactions since a given xid; `age(xid)`.
- **Freezing**: marking a tuple visible in all snapshots so its xmin is ignored and can be reused.
- **Frozen hint bits**: committed + aborted bits both set on xmin.
- **FrozenTransactionId**: xid 2, the pre-9.4 representation of frozen xmin.
- **Freeze map (all_frozen)**: visibility-map bit meaning every tuple in the page is frozen.
- **relfrozenxid**: per-table xid older than any unfrozen xmin in the table.
- **datfrozenxid**: per-database minimum of `relfrozenxid`; drives forced autovacuum and CLOG truncation.
- **Aggressive vacuum**: scans pages that may contain unfrozen IDs, including all-visible pages, and can skip all-frozen pages. It freezes eligible old IDs. Logged as "aggressively vacuuming".
- **Forced autovacuum**: aggressive autovacuum started regardless of settings when wraparound risk exceeds `autovacuum_freeze_max_age`.
- **Failsafe mode**: v. 14 emergency vacuum with no throttling and no index vacuuming.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `vacuum_freeze_min_age` | 50 million | Minimum xmin age to freeze a tuple |
| `vacuum_freeze_table_age` | 150 million | `relfrozenxid` age that makes vacuum aggressive |
| `autovacuum_freeze_max_age` | 200 million | Age that forces aggressive autovacuum; max 2 billion; restart required |
| `vacuum_failsafe_age` | 1.6 billion | Age that switches vacuum to failsafe mode (v. 14) |
| `autovacuum_freeze_min_age` etc. (storage) | — | Per-table overrides of the three freeze ages, plus `toast.` variants |
| `vacuum_index_cleanup` (storage) | — | Disable index vacuuming per table |

## Diagnostics
- Table freeze age: `SELECT relfrozenxid, age(relfrozenxid) FROM pg_class WHERE relname = 't';` compare with `vacuum_freeze_table_age` and `autovacuum_freeze_max_age`.
- Database freeze age: `SELECT datname, datfrozenxid, age(datfrozenxid) FROM pg_database;`
- Visibility and freeze bits per page (pg_visibility):
  ```sql
  SELECT g.blkno, v.all_visible, v.all_frozen
  FROM generate_series(0,1) g(blkno), pg_visibility_map('t', g.blkno) v;
  ```
- Tuple-level frozen state and age (pageinspect): from `heap_page_items(get_raw_page('t', n))` show `t_xmin`, `age(t_xmin)`, and frozen when `(t_infomask & 768) = 768`.
- `VACUUM VERBOSE` prints "aggressively vacuuming" for an aggressive run and "N frozen pages" skipped.

## Worked Example
Table `tfreeze(id integer, s char(300)) WITH (fillfactor = 10, autovacuum_enabled = off)`, two tuples per page, 100 rows in 50 pages.
1. `VACUUM`: pages 0 and 1 are `all_visible = t`, `all_frozen = f`; all xmin ages are 1.
2. `vacuum_freeze_min_age = 1`, update the row with id = 1. Page 0 loses its visibility bit. `VACUUM` freezes the old-enough tuple (0,2) in page 0 (xmin shows `f`), prunes (0,1) into a redirect, and leaves page 1 untouched because it is all-visible. Page 1's tuples remain unfrozen.
3. `vacuum_freeze_table_age = 4` (≥ `age(relfrozenxid)`): `VACUUM VERBOSE` reports "aggressively vacuuming", scans 50 of 50 pages, freezes the tuples in page 1, and `relfrozenxid` moves from 854 to 857 (age 1). Page 1 becomes all_frozen; page 0 does not, because tuple (0,3) is too young.

Conclusion: routine vacuum freezes only pages it visits for other reasons; aggressive vacuum is what reaches all-visible pages and advances `relfrozenxid`.

## Anti-patterns
- **Disabling autovacuum and never running VACUUM**: freezing then happens only by forced autovacuum.
- **Raising `autovacuum_freeze_max_age` far above the default**: risks not freezing in time; the server then stops and needs an administrator's restart.
- **Very low `vacuum_freeze_min_age`**: freezes versions of hot rows that will soon be replaced.
- **Very high `vacuum_freeze_min_age`**: narrows the gap to `vacuum_freeze_table_age`, so aggressive whole-table freezing comes more often.
- **Routine `index_cleanup false`**: vacuum stops doing its main job of cleaning dead tuples.
- **Using `COPY FREEZE` while concurrent Repeatable Read readers need isolation**: they can see rows loaded after their snapshot.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- Every outbox insert and every claim/complete transaction consumes an xid, so a high-throughput queue drives the xid clock and the forced-autovacuum schedule for the whole cluster.
- Rows deleted shortly after publishing never need freezing; long-retained rows (dead-letter, archive, inbox dedup keys) do, and an insert-only dedup table relies on the insert-triggered autovacuum (Ch 6) and aggressive runs to freeze.
- Track `age(relfrozenxid)` for the inbox/dedup table and its partitions, not only for the hot outbox table.
- A partition that is filled once and never changed again could be loaded with `COPY FREEZE` in the creating transaction so vacuum never revisits it.

## Key Takeaways
1. Monitor `age(datfrozenxid)` and `age(relfrozenxid)` against 150 million (aggressive) and 200 million (forced).
2. Let routine autovacuum, including the v. 13 insert trigger, keep freezing incremental so forced runs find little to do.
3. Keep `autovacuum_freeze_max_age` near its default; it also bounds CLOG size.
4. In an emergency, run `VACUUM (freeze, index_cleanup false)`; v. 14 failsafe does this automatically at 1.6 billion.
5. Load static data with `COPY ... WITH FREEZE` in the same transaction as `CREATE`/`TRUNCATE` to skip later freeze work.

## Connects To
- **Ch 3**: tuple header, xmin/xmax and hint bits that encode the frozen state; CLOG.
- **Ch 4**: the database horizon decides which tuples can be frozen.
- **Ch 6**: vacuum and autovacuum perform freezing; insert-triggered vacuum.
- **Ch 8**: VACUUM FULL freezes tuples during the rebuild.
