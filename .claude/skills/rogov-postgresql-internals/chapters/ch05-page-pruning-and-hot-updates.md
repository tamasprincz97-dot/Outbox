# Chapter 5: Page Pruning and HOT Updates
*PostgreSQL 14 Internals, pages 92–101*

## Core Idea
PostgreSQL cleans a single heap page opportunistically, during ordinary reads and updates, and avoids new index entries when an update touches no indexed column (HOT). Both are cheap because they never leave one page; both are limited for the same reason.

## Mechanisms

### Page pruning (heap)
- **Trigger.** Pruning runs while a heap page is being read or updated (`heap_page_prune_opt`), when either:
  1. the previous `UPDATE` on this page did not find room for the new tuple in the same page (recorded in the page header), or
  2. the page holds more data than the `fillfactor` storage parameter allows.
- **What it removes.** Tuples that cannot be visible in any snapshot anymore, that is, beyond the database horizon. Nothing else.
- **Steps.** Remove the outdated tuples; move the surviving tuples toward the end of the page so all free space becomes one contiguous chunk (no fragmentation); rewrite the line pointers accordingly; set the pointers of pruned tuples to `dead`.
- **Why pointers stay.** Indexes, which live in other pages, may still reference the pruned tuples. The pointer must remain until vacuum removes the index entries.
- **What it does not do.** It never refreshes the visibility map or the free space map. The recovered space is therefore available to updates on this page, not to inserts that find pages through the FSM.
- **Cost and side effect.** Very fast, because it is confined to one page. Since pruning can happen on read, any `SELECT` may modify (dirty) pages, in addition to deferred hint-bit setting.

### fillfactor
- `INSERT` adds a row to a page only while the page is filled to less than `fillfactor` percent. The rest is reserved for `UPDATE`.
- Default 100: no space reserved.
- Exceeding fillfactor is one of the two pruning triggers, so a page that inserts filled to the threshold is pruned on its next access.

### Dead index pointers (kill on scan)
- When an index scan follows an index entry to a heap pointer with `dead` status, the tuple does not exist and is ignored. The server also marks the index entry as dead so later scans skip the heap visit (`index_fetch_heap`).
- It also marks entries dead when the heap tuple is still `normal` but already beyond the database horizon.
- The `dead` flag is visible through `bt_page_items` (v. 13).

### HOT updates (Heap-Only Tuple)
- **Problem.** Without HOT, every new row version needs a new entry in every index on the table, even if no indexed column changed, and indexes accumulate references to historic versions. Cost grows with the number of indexes.
- **Condition.** The update modifies no column that is part of any index, and the new version fits in the same page.
- **How.** The index keeps one entry per row, pointing at the first version. Later versions in the same page are linked by `ctid` in the tuple headers.
  - **Heap Hot Updated** bit: set on a version that has a HOT successor; the executor must follow the ctid chain.
  - **Heap Only Tuple** bit: set on a version no index references.
- **Read path.** An index scan that reaches a version marked Heap Hot Updated walks the chain; every fetched version is visibility-checked. The walk never leaves the page, so it costs no extra page reads.
- Why indexed columns break it: an index would have to reference a tuple in the middle of the chain.

### Pruning of HOT chains
- The chain head must stay where the index points. PostgreSQL uses dual addressing: the head line pointer becomes `redirect to N`, where N is the tuple that currently starts the live part of the chain.
- Intermediate pruned tuples get `unused` pointers (not `dead`), because no index can reference them. They are immediately reusable.
- So a HOT-updated row can be updated indefinitely in one page with constant index size, as long as pruning keeps reclaiming space.

### HOT chain split
- If the page has no room for the new version and pruning frees nothing (for example because a snapshot holds the horizon), the new version goes to another page.
- The old version's `t_ctid` points to the new page, but Heap Hot Updated is not set on it, so the link is not followed. Instead a new index entry is added for the new version, which starts its own HOT chain. The index now has two entries for one logical row.

### Index page pruning (B-tree)
- Indexes prune too, one index page at a time, when an insert is about to split a leaf page. Pruning can defer the split.
- Why it matters: split pages are never merged back, so a bloated index cannot shrink even after most data is deleted.
- Two kinds of entries are removable:
  1. **Simple deletion**: entries already tagged dead (by index scans).
  2. **Bottom-up deletion** (v. 14): if none are tagged dead, check entries that reference different versions of the same row (copies created for MVCC by non-HOT updates). This needs heap visibility checks, so only these "promising" entries are checked. It is still cheaper than an extra page split.

## Key Concepts
- **Page pruning**: removal of tuples beyond the database horizon within one heap page during normal access, leaving their pointers as `dead`.
- **fillfactor**: storage parameter; the fill percentage above which `INSERT` will not use a page, leaving the remainder for updates.
- **Database horizon**: the boundary behind which a tuple is invisible to every snapshot and can be removed.
- **HOT update**: an update that creates no index entries because no indexed column changed and the new version fits in the same page.
- **HOT chain**: versions in one page linked by ctid, reachable from a single index entry.
- **Heap Hot Updated bit**: tuple has a HOT successor; follow ctid (`t_infomask2 & 16384`).
- **Heap Only Tuple bit**: tuple is not referenced by any index (`t_infomask2 & 32768`).
- **Redirect pointer**: a line pointer kept at the chain head after pruning that points to the current first tuple of the chain.
- **Line pointer states**: `normal` (1), `redirect` (2), `dead` (3, tuple gone but indexes may still point here), `unused` (0, free to reuse).
- **HOT chain split**: chain cut when the page is full; the new version gets its own index entry.
- **Bottom-up deletion**: v. 14 B-tree pruning of obsolete versions of the same row before a page split.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `fillfactor` (table storage parameter) | 100 | Percentage to which `INSERT` fills a page; the rest is reserved for updates and makes HOT updates fit |

## Diagnostics
- Heap page contents with HOT bits (pageinspect):
  ```sql
  SELECT lp, lp_flags, t_xmin, t_xmax, t_ctid,
         (t_infomask2 & 16384) > 0 AS hhu,   -- Heap Hot Updated
         (t_infomask2 & 32768) > 0 AS hot    -- Heap Only Tuple
  FROM heap_page_items(get_raw_page('hot', 0));
  ```
  `lp_flags`: 0 unused, 1 normal, 2 redirect (target in `lp_off`), 3 dead. Look for long chains, redirects, and versions whose `t_ctid` points to another page without the hhu bit (a split).
- Page fill: `SELECT upper, pagesize FROM page_header(get_raw_page('hot',0));` Used space is `pagesize - upper`; compare it to `fillfactor` × pagesize to predict pruning on the next access.
- Index entries and dead flags (v. 13 for `dead`):
  ```sql
  SELECT itemoffset, htid, dead FROM bt_page_items('hot_id', 1);
  ```
  Page 0 is the metapage. Several entries for one logical row mean non-HOT updates or chain splits.
- Run an index scan (`EXPLAIN (analyze, costs off, timing off, summary off) SELECT ...`) and re-read `bt_page_items` to see entries flipped to `dead = t`.

## Worked Example
Table `hot(id integer, s char(2000)) WITH (fillfactor = 75)`, one index on `id`, one on `s`. Each tuple takes 2004 bytes plus a 24-byte header, so four fit in a page but only three may be inserted under 75 %.

1. Insert one row and update `s` three times: four tuples (0,1)–(0,4); `pagesize - upper` exceeds 6144 bytes (75 % of 8192).
2. The next update triggers pruning: (0,1)–(0,3) become `dead`, (0,4) stays, the new version lands in (0,5). Both indexes still hold five entries, because `s` is indexed and every update was non-HOT.
3. An index scan on `id = 1` marks entries 1–4 dead in the index (4 because its tuple is beyond the horizon though still `normal`).
4. Drop the index on `s`, truncate, repeat: now updates are HOT. The `id` index has a single entry (0,1); the heap has a chain (0,1)→(0,2)→(0,3)→(0,4).
5. The next update prunes the chain: (0,1) becomes `redirect to 4`, (0,2) and (0,3) become `unused`, the new version reuses (0,2). Further updates keep cycling with the index still at one entry.
6. With a concurrent `REPEATABLE READ` snapshot open, pruning frees nothing; the page fills and the next version goes to (1,1). The index gains a second entry, (1,1): a chain split.

Conclusion: HOT plus pruning keeps a frequently updated row in one page with one index entry, but only while no indexed column changes, space is available, and the horizon is not held.

## Anti-patterns
- **Indexing frequently updated columns**: every update then adds entries to all indexes and accumulates historic references; each extra index makes it worse.
- **Default fillfactor 100 on tables whose unindexed columns change often**: there is no reserved space, so HOT versions often do not fit; lower fillfactor instead, accepting a physically larger table.
- **Long-lived snapshots during heavy updates**: pruning cannot remove anything, HOT chains split into other pages, and indexes grow.
- **Expecting pruning to make space for inserts**: pruning does not update the FSM, so inserts do not learn about the freed space.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- A status or attempt-count update after publishing is HOT only if that column is in no index; an index (or partial index predicate column) on the status column makes every claim/complete update a non-HOT update across all indexes.
- A fillfactor below 100 on an outbox table that is updated in place gives the post-publish version room on the same page.
- Claim queries are `SELECT`s that may prune and dirty pages; expect write I/O from readers.
- A long transaction anywhere in the database stops pruning on the hot tail of the queue and causes chain splits, so index size grows with throughput instead of row count.
- Delete-after-publish leaves `dead` pointers and index entries that only vacuum (Ch 6) clears; bottom-up deletion helps only for duplicate versions, kill-on-scan for scanned entries.

## Key Takeaways
1. Keep columns that change on every update out of indexes when you want HOT updates.
2. Lower `fillfactor` for tables with frequent in-place updates of unindexed columns; measure the size cost.
3. Verify HOT with `heap_page_items` (hhu/hot bits, redirects) and duplicate entries in `bt_page_items`.
4. Treat any long-held snapshot as a pruning blocker: it causes chain splits and index growth.
5. Remember that pruning frees space only for updates in the same page and leaves dead pointers for vacuum.

## Connects To
- **Ch 4**: snapshots and the database horizon decide what pruning may remove.
- **Ch 3**: page layout, line pointers, hint bits and the `heap_page` helpers used here.
- **Ch 6**: vacuum removes the dead pointers and index entries that pruning leaves.
- **Ch 8**: bloat and fillfactor-aware rebuilds.
