# Chapter 29: BRIN
*PostgreSQL 14 Internals, pages 517–539*

## Core Idea
BRIN (Block Range Index) stores no TIDs, only a small summary per range of table pages, and uses it to skip ranges that cannot match; it is an accelerator for sequential scans of very large, append-mostly tables whose values are physically localized, trading precision for a tiny index.

## Mechanisms

### Ranges and summaries
- The table is divided into ranges of `pages_per_range` pages (default 128), fixed at index creation.
- Each range has one summary entry. For ordinal types (minmax classes) it is the minimum and maximum; other operator classes store other summaries (several intervals, a bounding box, a Bloom filter).
- A query skips every range guaranteed to have no match. All pages of the other ranges go into a **lossy bitmap**; every row on those pages is rechecked.
- Effective only when values stored near each other have similar summaries; for minmax, that means high **correlation** between physical position and value order. Each range acts like a virtual partition.

### Page layout
- Page 0: metapage (`pagesperrange`, `lastrevmappage`).
- Next pages: the **range map (revmap)**, an array of pointers to summary entries, indexed by range number. A NULL pointer means the range is not summarized yet.
- Then the summary pages. When the revmap outgrows its pages, it takes over the next page and the summary entries there move elsewhere; this is rare because a page holds many pointers.

### Search
The executor reads the revmap and each summary; the **consistency function** decides whether a range may match. Matching and non-summarized ranges are added to the bitmap. The heap is then read range by range, sequentially, with prefetching. Only bitmap scans exist.

### Value insertion
On insert, the range number is the heap page number divided by `pages_per_range`; the revmap locates the summary, and the **add_value** function widens it if needed. The widening happens in place when the page has room; otherwise a new entry is written and the revmap updated.

### Range summarization
- Ranges added after the index build are not summarized immediately unless `autosummarize` (default off) is on. Autosummarize can seriously slow batch loads.
- Unsummarized ranges are always scanned, so correctness holds; they are summarized by vacuum, or manually with `brin_summarize_new_values()` or `brin_summarize_range()`.
- Summarization does not lock the table against updates: a placeholder entry is inserted first, concurrent changes update the placeholder, and the **union** function merges it with the scanned summary.
- **Summaries only widen, never shrink.** `brin_desummarize_range()` resets one range, but nothing tells which ranges would benefit.

### Why updates and deletes destroy BRIN efficiency
Under MVCC an updated row's new version goes wherever there is free space, not where the old one was. Deletions plus vacuum free space in the middle of the table, and new rows land there. In the book's test, deleting 0.1% of rows at random (30,180), vacuuming, and inserting one new day (40,532 rows) widened the first range from less than a day to the whole year; efficiency collapsed for most queries. A lower `fillfactor` leaves room for updates but grows a huge table, and deletes still create holes.

### Operator class families
- **minmax** (26 classes): min and max; operators `< <= = >= >`; support functions opcinfo, add_value, consistent, union.
- **minmax-multi** (v. 14, 19 classes): several small intervals and points per range so that outliers do not stretch one interval; extra distance function to keep intervals short; parameter `values_per_range` (default 32; an interval counts as two values, a point as one). With `values_per_range = 16` it restored the original efficiency after the deletes; index size 656 kB versus 184 kB.
- **inclusion** (`box_inclusion_ops`, `inet_inclusion_ops`, `range_inclusion_ops`): bounding box of the range's values; GiST-like operators such as `<@`. No correlation statistic exists for these types, it is taken as zero in costing, so the planner usually avoids such indexes (the book needed `enable_seqscan = off`). The summary has the indexed type, so points need an expression such as `box(col)`.
- **bloom** (v. 14, 24 classes): a Bloom filter per range, for any type with equality and a hash function, including ordinal values that are localized but uncorrelated. Only `=` is supported. Parameters `n_distinct_per_range` (default -0.1; negative means a fraction of rows in the range; minimum 16) and `false_positive_rate` (default 0.01). Even a near-zero false-positive rate does not make the scan exact, because chosen ranges still contain non-matching rows.

### Multicolumn
A multicolumn BRIN index keeps a separate summary per column under one shared revmap; use it when one range size suits every column. Otherwise build separate BRIN indexes and let a `BitmapAnd` combine them.

## Key Concepts
- **Block range**: `pages_per_range` consecutive heap pages summarized by one entry.
- **Revmap**: array mapping range number to its summary entry.
- **Summarization**: computing a range's summary; asynchronous by default.
- **Lossy bitmap**: page-level bitmap; all rows on returned pages are rechecked.
- **Efficiency factor**: (table pages − pages read) / table pages for a query; always below 1. In the book, 1,561 of 528,417 pages read gives about 0.997.
- **Correlation**: `pg_stats.correlation`, the match between physical and logical order; the predictor of minmax efficiency.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `pages_per_range` (storage parameter) | 128 | Pages per summarized range; smaller is more precise and larger |
| `autosummarize` (storage parameter) | off | Summarize a new range as soon as it fills |
| `values_per_range` (minmax-multi opclass) | 32 | Max values (interval ends and points) per range summary |
| `n_distinct_per_range` (bloom opclass) | -0.1 | Expected distinct values per range (negative = fraction of rows; min 16) |
| `false_positive_rate` (bloom opclass) | 0.01 | Target Bloom filter false-positive probability |

## Diagnostics
```sql
SELECT pagesperrange, lastrevmappage FROM brin_metapage_info(get_raw_page('idx', 0));
SELECT * FROM brin_revmap_data(get_raw_page('idx', 1));                 -- NULL = unsummarized range
SELECT itemoffset, blknum, hasnulls, allnulls, value
FROM brin_page_items(get_raw_page('idx', 6), 'idx') ORDER BY blknum;   -- summary per range
SELECT attname, correlation, n_distinct FROM pg_stats WHERE tablename = 't';
```
- Pick minmax columns by `correlation` close to ±1 with enough distinct values (in the book, `scheduled_time` 0.9999949; low-cardinality columns such as `fare_conditions` with 3 values are not worth it).
- Size ranges from how many pages one query's values occupy: count `DISTINCT` page numbers per group (the book derives the page from `ctid` with a helper `tid2page`); a day spanned 1,192–1,512 pages, i.e. 9–12 default ranges.
- `EXPLAIN (analyze, buffers)`: `Heap Blocks: lossy=N`, `Rows Removed by Index Recheck`, and `Buffers` give the efficiency factor. Run it over many parameter values (EXPLAIN `format json` in a loop) and look at the distribution, not one value.
- Watch `value` in `brin_page_items` for ranges that have widened to the whole table.

## Worked Example
`flights_bi`: 30,517,076 rows, 4,129 MB, loaded in time order. A BRIN index on `scheduled_time` takes 184 kB; a B-tree on the same column takes 210 MB (about a thousand times more, even with deduplication). A one-day query returns 81,964 rows from `lossy=1536` heap blocks, removing 11,606 rows on recheck, with 25 index buffers. Range sizes 32, 128 and 512 pages give indexes of 529 kB, 184 kB and 72 kB, with efficiency high in all cases and rising as ranges shrink. A bloom index on the uncorrelated `flight_no` with 8-page ranges (3.7 MB) answers `flight_no = 'PG0001'` from 2,168 lossy blocks; 2- and 4-page ranges give 14.8 MB and 7.4 MB.

## Anti-patterns
- **BRIN on a table with updates and deletes**: new versions land in freed space anywhere, summaries widen and never shrink, and efficiency collapses.
- **Minmax on low-correlation columns**: every range matches; use a bloom class for equality or another index type.
- **Inclusion classes without correlation statistics**: the planner costs them as uncorrelated and usually ignores them.
- **autosummarize on batch-loaded warehouses**: it slows insertion; summarize via vacuum or `brin_summarize_new_values()` instead.
- **Expecting CLUSTER to fix order**: BRIN is not clusterable, and clustering a large table is costly anyway.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- An outbox table with time-ordered inserts has high correlation at first, but deleting or updating published rows frees space that later inserts reuse, which widens summaries permanently; minmax BRIN suits only insert-only tables or append-only partitions.
- For a partitioned queue whose old partitions become read-only, a BRIN on the time column of those partitions stays precise at a tiny size; a minmax-multi class tolerates a few outliers.
- BRIN gives only lossy bitmap scans, so it cannot serve an ordered `LIMIT` claim query; that still needs a B-tree.

## Key Takeaways
1. Use BRIN for huge, append-only tables whose column correlates with physical order.
2. Check `pg_stats.correlation` before choosing minmax; use bloom classes for equality on localized but uncorrelated values.
3. Tune `pages_per_range` from the pages one typical query touches; smaller ranges mean higher precision and a larger index.
4. Summarize new ranges through vacuum or `brin_summarize_new_values()`; unsummarized ranges are always scanned.
5. Switch to minmax-multi when a few outliers have stretched minmax ranges.
6. Measure the efficiency factor across many query parameters, not one.

## Connects To
- **Ch 17**: correlation (p. 284) and n_distinct semantics (p. 276).
- **Ch 20**: bitmap scans, lossy bitmaps and BitmapAnd (p. 340, p. 342, p. 343, p. 348).
- **Ch 6**: vacuum summarizes new ranges (p. 112).
- **Ch 3**: MVCC row versions land wherever free space exists (p. 66); main fork (p. 25).
- **Ch 26**: GiST predicates can shrink on split; BRIN summaries cannot (p. 445).
