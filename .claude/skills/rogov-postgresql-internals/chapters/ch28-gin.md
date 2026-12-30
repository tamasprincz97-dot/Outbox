# Chapter 28: GIN
*PostgreSQL 14 Internals, pages 492–516*

## Core Idea
GIN (Generalized Inverted Index) indexes the elements of composite values (lexemes, array items, JSON keys and paths, trigrams) and maps each element to the sorted list of TIDs that contain it; searches are precise and fast, updates are expensive, so GIN defers them through a pending list.

## Mechanisms

### Structure
- The main structure is a B-tree of **elements**, each stored only once. Elements are never removed, even when their TID list empties, since they are likely to reappear.
- Each element points to its TIDs: a short **posting list** stored inline with the element, or, once the list exceeds the space an entry may take, a separate **posting tree** (itself a B-tree).
- Posting lists are sorted and **compressed**: each TID is stored as a variable-length difference from the previous one, so dense TIDs take little space.
- Differences from a B-tree: the leftmost inner key is not stored at all, the high key sits in its natural rightmost position, and same-level pages form a unidirectional list (GIN only scans forward).
- The metapage (page 0) holds statistics: `n_entries`, `n_entry_pages`, `n_data_pages`, and the pending list head, tail and sizes. Page type bits live in the page special space (`meta`, `data`, `leaf`, `compressed`; `data` pages belong to posting trees).
- A multicolumn GIN index does not store composite keys; each element carries its column number, so column order does not matter.

### Operator class functions
1 compare two elements (falls back to B-tree comparison for ordinary SQL types); 2 extract elements from an indexed value; 3 extract search keys from a query (and decide the search strategy); 4 consistent (exact knowledge of which keys are present); 5 optional partial-match comparison (prefix search such as `c:*`); 6 tri-consistent (decides when presence of some keys is still unknown). A class needs 4 or 6, not both, though having only one may cost efficiency.

### Search
1. Extract the search keys from the query.
2. If the query requires at least one key, collect the TIDs of each key from the element tree and merge the sorted streams into one list. If no key is required (for example, "does not contain X"), the whole index must be scanned, which is much more expensive; since v. 13, if the query has other keys, the index is scanned by those and the results rechecked, avoiding the full scan.
3. Call the consistency function per TID; it interprets AND/OR/NOT semantics and may ask for a heap recheck.

### Frequent and rare elements
GIN sorts the search keys by frequency, marks the rarest ones **mandatory** until the remaining keys alone can no longer satisfy the query, and treats the rest as optional. It walks the mandatory TIDs and, for optional keys, skips straight to TIDs not lower than the current one, skipping whole pages of a frequent element's posting tree. In the book's mail archive (`wrote` in 231,173 documents, `tattoo` in 2), `wrote & tattoo` runs in 0.631 ms, `tattoo` alone in 2.227 ms, and `wrote` alone in 343.556 ms.

### Insertion and fastupdate
- An element already present just gets the new TID in its posting list or tree; a list that grows too large becomes a posting tree; full pages split.
- One document contains many elements, so a single row insert or update modifies the index in many places: **GIN updates are slow**.
- **fastupdate** (index storage parameter, on by default) defers updates into an unordered **pending list** stored in separate pages outside the element tree. When the list reaches `gin_pending_list_limit` (default 4MB; also settable per index), it is merged into the tree in one batch. Batching saves work because documents share elements.
- Costs of fastupdate: every search must also scan the whole unordered pending list; insertion time becomes unpredictable, because any insert can trigger the expensive merge. Vacuuming of the index also performs the merge asynchronously, which partly smooths this out.
- Index build accumulates elements in `maintenance_work_mem` (default 64MB) and flushes when it fills; more memory means a faster build.

### Bitmap-only access
GIN returns only bitmaps (`index_scan = f`, `bitmap_scan = t`). Reason: if the pending list is merged into the tree during a scan, a TID could be seen twice; a bitmap simply sets the same bit twice. Consequences: `LIMIT` does not stop work early because the full bitmap is built first; no clustering, no backward scans, no exclusion constraints.

### gin_fuzzy_search_limit
When set (default 0, off), the index randomly drops TIDs to return roughly that many rows (727 and 791 rows for a limit of 1000 in the book). The planner ignores the setting in cost estimates, and results differ between runs.

### Operator classes covered
- `tsvector_ops`: `@@` for full-text search; prefix search via function 5. Positions are not indexed, so phrase search and ranking get no index help.
- `gin_trgm_ops` (pg_trgm): trigrams stored as integers; `%`, `%>`, `%>>` (similarity under a threshold), `LIKE`/`ILIKE`, regex `~`/`~*`, `=`. Always fuzzy, always rechecked.
- `array_ops`: `&&`, `@>`, `<@`, `=`; equality needs a recheck because the index cannot prove the array has no other elements.
- `jsonb_ops` (default): indexes every key, value and array element; supports `@>`, `?`, `?|`, `?&`, `@?`, `@@`.
- `jsonb_path_ops`: indexes hashes of root-to-value paths; supports only `@>`, `@?`, `@@`, but searches are far more precise. Choose it whenever its operators cover the queries.
- `btree_gin`: GIN classes for scalar types so they can join a multicolumn GIN index; B-tree is much better for plain comparisons.
- RUM (external extension): GIN without deferred updates, so it supports index scans and ordering operators and stores extra per-key data (lexeme positions) for phrase search and ranking; costs are slower updates, larger indexes, and generic WAL that is slower and bigger than built-in logging.

## Key Concepts
- **Element**: one indexed component of a composite value, stored once.
- **Posting list / posting tree**: inline compressed TID list, or a separate B-tree of TIDs when the list is too long.
- **Pending list**: unordered list of deferred insertions, merged into the tree when it reaches `gin_pending_list_limit` or during vacuum.
- **Mandatory / optional keys**: rare keys drive the scan; frequent ones are probed only at candidate TIDs.
- **Tri-consistent function**: consistency check that tolerates "maybe present" keys.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `fastupdate` (index storage parameter) | on | Defer inserts into the pending list |
| `gin_pending_list_limit` (GUC and index storage parameter) | 4MB | Pending list size that triggers a merge |
| `maintenance_work_mem` | 64MB | Memory for batching elements during index build |
| `gin_fuzzy_search_limit` | 0 (off) | Approximate cap on rows returned by a GIN scan |

## Diagnostics
```sql
SELECT * FROM gin_metapage_info(get_raw_page('mail_gin_idx', 0));   -- n_pending_pages, n_pending_tuples, n_entries, n_total_pages
SELECT flags, count(*) FROM generate_series(0, 22956) p,
  gin_page_opaque_info(get_raw_page('mail_gin_idx', p)) GROUP BY flags;
SELECT tids FROM gin_leafpage_items(get_raw_page('mail_gin_idx', 24));
SELECT word, ndoc FROM ts_stat('SELECT tsv FROM mail_messages') WHERE word IN ('wrote','tattoo');
```
- A large `n_pending_pages` / `n_pending_tuples` means every search also scans the pending list and a costly merge is coming.
- `EXPLAIN (analyze)`: `Rows Removed by Index Recheck` (482 for the array `=` example), and a `Bitmap Heap Scan` under `Limit` whose bitmap is still built in full.
- Properties: `can_multi_col t`; everything else at the access-method, index and column level false except `bitmap_scan t`.

## Anti-patterns
- **Expecting LIMIT to make a GIN query cheap**: the whole bitmap is built first.
- **GIN on heavily updated data with fastupdate on and no thought for the pending list**: searches slow down and some inserts pay for the merge. If updates dominate, GiST may be the better choice for full-text search.
- **Queries with only negative conditions**: they force a full index scan.
- **`jsonb_ops` when only `@>` / jsonpath are used**: `jsonb_path_ops` is more precise.
- **btree_gin for plain scalar searches**: B-tree is much more efficient.

## Key Takeaways
1. Use GIN for "contains element" queries on tsvector, arrays, jsonb and trigrams; it is more precise than GiST signatures.
2. Watch the pending list: `gin_metapage_info` shows it, vacuum merges it, `gin_pending_list_limit` bounds it, `fastupdate = off` removes it at the price of slower inserts.
3. Combine rare and frequent terms freely: GIN drives the scan from the rare ones.
4. Raise `maintenance_work_mem` to speed up GIN builds.
5. Prefer `jsonb_path_ops` when its three operators suffice.

## Connects To
- **Ch 25**: GIN's element and posting trees are simplified B-trees (p. 421, p. 426).
- **Ch 26**: GiST signature trees for the same full-text data (p. 463, p. 468); `btree_gist` (p. 459).
- **Ch 19, 20**: bitmap scans (p. 326) and index properties.
- **Ch 17**: element frequencies come from statistics (p. 283).
- **Ch 6**: vacuum merges the pending list (p. 233).
