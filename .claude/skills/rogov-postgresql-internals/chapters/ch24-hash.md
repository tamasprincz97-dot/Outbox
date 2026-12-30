# Chapter 24: Hash
*PostgreSQL 14 Internals, pages 411–420*

## Core Idea
A hash index is an on-disk hash table that maps the hash code of a key to TIDs; it serves only equality search, stores the 32-bit hash code instead of the key, and grows in doublings that it never gives back.

## Mechanisms

### Insertion and search
- On insert, the index computes the hash function of the key. PostgreSQL hash functions return 32-bit or 64-bit integers; the lowest bits select the bucket. The index stores the TID and the hash code, not the key, because small fixed-length values are easier to handle.
- On search, the index computes the hash code and the bucket number, then returns only the TIDs in that bucket whose hash code matches. Bucket elements are ordered by hash code, so a binary search finds them quickly.
- Because keys are not stored, hash collisions can return extra TIDs. The executor must recheck every result against the heap, and an index-only scan is impossible.

### Page types
Four kinds of pages:
- **metapage**: page zero, the "table of contents" (tuple count, fill factor estimate, masks, `spares`, bitmap pointers).
- **bucket pages**: one main page per bucket.
- **overflow pages**: chained to a bucket when its main page is full.
- **bitmap pages**: a bit array tracking freed overflow pages that can be reused.

A freshly created index on an analyzed empty table has four pages: metapage, two bucket pages, one bitmap page. Since v. 14, an index built on a never-analyzed table sizes its buckets as if the table had ten pages.

### Fill factor and ffactor
The metapage field `ffactor` is the estimated number of rows per bucket, computed from the block size and the index `fillfactor` (default 75). On an 8 kB page this gives 307. A higher fillfactor only works with perfectly uniform data and no collisions; in practice it raises the risk of overflow pages.

### Bucket split (dynamic expansion)
- The minimum is two buckets. When the row count exceeds `ffactor` times the number of buckets, one bucket is split into two. With two buckets and ffactor 307, the split happens on the 615th row.
- A split uses one more bit of the hash code, so only the two buckets involved are redistributed; all other buckets stay as they are.
- Physically the index doubles: new bucket pages are allocated as one contiguous chunk at each doubling, even though only one bucket is logically added. The OS sees growth in spurts while the hash table grows gradually.
- Since v. 10, starting from the tenth increase, pages are allocated in four equal batches instead of all at once, to soften the spurts.
- The bucket number comes from the hash bits under `highmask`; if that number exceeds `maxbucket`, the `lowmask` bits are used instead (for example, with maxbucket 2, a result of 3 falls back to bucket 1).
- Overflow and bitmap pages are inserted between bucket chunks. The metapage `spares` array counts the pages inserted after each chunk, so the block number of a bucket's main page is computed with simple arithmetic. The `mapp` array points to the bitmap pages.

### Skew and overflow
The worst case is a heavily repeated key: every copy hashes to the same bucket, so adding buckets does not help and the bucket grows a chain of overflow pages. Searching such a bucket touches several pages. Hash indexes perform best on uniformly distributed data.

### Space reclamation and the no-shrink rule
- Space held by dead tuple pointers is freed by page pruning (triggered when an insert finds a page completely full) or by routine vacuuming.
- A hash index never shrinks. Main bucket pages stay assigned to their bucket even when empty; cleared overflow pages are tracked in the bitmap and reused, possibly by another bucket. Only `REINDEX` or `VACUUM FULL` reduce the physical size.

### Operator class
The hash operator class maps a data type to its hash function (support function 1) and provides only the `=` operator. The same mapping is used by hash joins and hash grouping, which is why hash operator classes mattered even before hash indexes were reliable. The support functions (for example `hashtext`, `uuid_hash`, `hashint8`) return 32-bit integers and can be called directly.

### WAL logging
Before PostgreSQL 10, hash indexes were not WAL-logged: not crash-safe and not replicated, so they were not recommended. Since v. 10 they are logged.

## Key Concepts
- **Bucket**: the set of index entries whose hash code maps to one bucket number, stored in one main page plus any overflow pages.
- **ffactor**: the estimated rows per bucket derived from block size and fillfactor; exceeding it per bucket triggers a split.
- **maxbucket / highmask / lowmask**: metapage fields that determine how many hash bits address a bucket.
- **spares**: metapage array counting overflow and bitmap pages inserted after each doubling chunk.
- **Overflow page**: an extra page chained to a full bucket.
- **Recheck**: the heap-side comparison required because only hash codes are stored.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `fillfactor` (index storage parameter) | 75 | Target fill of bucket pages; sets `ffactor` (307 rows per bucket on 8 kB pages) |

## Diagnostics
Use `pageinspect` (hash functions available since v. 10):
```sql
SELECT page, hash_page_type(get_raw_page('t_n_idx', page))
FROM generate_series(0,6) page;               -- metapage / bucket / overflow / bitmap / unused

SELECT ntuples, ffactor, maxbucket, ovflpoint, highmask::bit(4), lowmask::bit(4), spares[2], mapp[1]
FROM hash_metapage_info(get_raw_page('t_n_idx', 0));

SELECT page, live_items, free_size, hasho_bucket
FROM (VALUES (1),(2),(4)) p(page), hash_page_stats(get_raw_page('t_n_idx', page));
```
Look for: overflow pages on one bucket (skew), `unused` pages (pre-allocated by the last doubling), `ntuples` versus `ffactor * (maxbucket+1)` to predict the next split.

Access method and column properties:
```sql
SELECT p.name, pg_indexam_has_property(a.oid, p.name)
FROM pg_am a, unnest(array['can_order','can_unique','can_multi_col','can_exclude','can_include']) p(name)
WHERE a.amname = 'hash';
```
Results: only `can_exclude` is true. Index-level: `index_scan`, `bitmap_scan`, `backward_scan` true, `clusterable` false. All column-level properties (`asc`, `orderable`, `returnable`, `search_nulls`, `search_array`, ...) are false.

EXPLAIN does not name the index type; a hash index shows up as an ordinary `Bitmap Index Scan` or `Index Scan` with a `Recheck Cond`.

## Worked Example
Table `t(n integer)`, analyzed while empty, hash index on `n`. Inserting 500 rows of `n = 0` puts every row into bucket 1: the main page holds 407 entries with 8 bytes free, and an overflow page (page 4) holds the remaining 93; bucket 0 stays empty. Adding 115 distinct values brings `ntuples` to 615, exceeding 2 x 307, so `maxbucket` becomes 2. The index jumps from five to seven pages: page 5 is bucket 2 and page 6 is `unused`, reserved for bucket 3. Conclusion: one duplicated key defeats bucket splitting, and file growth is stepwise.

## Anti-patterns
- **Hash index on a heavily repeated key**: all duplicates land in one bucket, splitting cannot spread them, and searches walk overflow chains.
- **Expecting the index to shrink after deletes**: pages are never returned to the OS; plan for `REINDEX`.
- **Using hash where ordering, uniqueness, multicolumn keys, INCLUDE, NULL search or index-only scans are needed**: none of these is supported.
- **Raising fillfactor on real data**: it increases the overflow risk unless the distribution is perfectly uniform.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- A hash index cannot back `ON CONFLICT DO NOTHING` deduplication through a unique constraint, since `can_unique` is false; an inbox dedup key needs a B-tree unique index (an exclusion constraint with `=` gives uniqueness semantics, but is not what `ON CONFLICT` on a unique index uses).
- A queue table whose rows are inserted and deleted continuously leaves a hash index at its peak size; the bucket pages are never released.
- A claim query that orders by id or time cannot use a hash index at all.

## Key Takeaways
1. Choose hash only for pure equality lookups on well-distributed keys where a smaller fixed-size entry matters.
2. Expect a recheck on every match and no index-only scans.
3. Watch for overflow pages with `hash_page_stats`; they signal skew that more buckets cannot fix.
4. Rebuild with `REINDEX` to reclaim space after large deletes; vacuum only makes space reusable.
5. Use an exclusion constraint `EXCLUDE USING hash (col WITH =)` if a hash-based uniqueness check is required.

## Connects To
- **Ch 19**: index access method properties and operator classes (`pg_indexam_has_property`, p. 315, p. 322).
- **Ch 22**: hash joins and grouping reuse the hash operator class support function (p. 367).
- **Ch 25**: B-tree is the alternative that supports ordering, uniqueness and multicolumn keys.
- **Ch 5, 6, 8**: page pruning and vacuuming free space in index pages; `VACUUM FULL` and `REINDEX` rebuild (p. 135).
