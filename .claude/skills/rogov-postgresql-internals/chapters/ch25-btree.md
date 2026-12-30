# Chapter 25: B-tree
*PostgreSQL 14 Internals, pages 421–443*

## Core Idea
A B-tree is a balanced, bushy, ordered tree of pages whose leaf entries point to heap tuples; it is the only access method that both orders data and enforces uniqueness, and in PostgreSQL its pages split but never merge, so every split is permanent.

## Mechanisms

### Structure
- Each node is one page; the page size sets the node capacity, often hundreds of entries. Inner entries hold a key and a pointer to a child page; leaf entries hold a key and a TID.
- **Balanced**: all leaves sit at the same depth, so every value costs the same number of page reads. **Bushy**: high fan-out keeps depth small even for very large tables.
- Data is sorted (ascending or descending) within each page and across each level. Pages of the same level form a **bidirectional list**, at every level, not only the leaves. A range or ordered scan walks the list sideways without returning to the root, and any node can be split because its neighbours are linked.
- Since v. 12 the TID is part of the index key, so entries are unique even when key values repeat; strictly the order is "non-descending".

### Metapage and root
Page zero is the **metapage**. Because splits can move the root to a different page, every search starts by reading the root page ID from the metapage. Levels are numbered from the leaves, zero-based; `bt_metap` shows `root` and `level`. In the book's example, `bookings_pkey` has its root at page 290 and level 2 (three levels).

### High key
Every page except the rightmost one on its level carries a **high key**, guaranteed not smaller than any key on the page. It is stored as the first item on the page (item offset 1) rather than last, so it does not have to move when the page contents change. On the rightmost page item 1 is an ordinary entry. Inner pages also omit the leftmost key (it is redundant: the first child covers everything below the next key), which shows up in `bt_page_items` as item with an empty `data`.

### Search by equality
1. Read the root from the metapage.
2. In each inner page, pick the entry K(i) with K(i) <= value < K(i+1) and descend into its child.
3. Repeat to a leaf; locate the entry by binary search.
4. Continue to the right while entries still match: even a unique index can hold several matching entries (row versions, see below), and duplicates may spill into the next leaf page.
Concurrent processes may split pages and change the structure during a search; the algorithms are built to minimize locking, and the chapter does not detail them.

### Search by inequality and range
- `col <= x` / `col >= x`: find `x` as for equality, then walk the leaf list in the required direction to the end of the tree. For `<` and `>` the first found value is excluded.
- `x1 <= col <= x2`: find `x1`, then walk right until passing `x2`.

### Insertion and page split
- The insert position is fixed by key order.
- If the target leaf has no room, the page is **split**: some entries move to a new page, and a pointer to the new page is inserted into the parent. The parent may overflow and split too; if the root splits, a new root is created above and the tree grows one level. Because fan-out is large, depth rarely grows.
- **Pages never merge** in PostgreSQL's implementation, even when vacuum leaves them nearly empty. This is a PostgreSQL limitation, not a property of B-trees.
- Therefore, before splitting a full leaf, the access method first tries to free space by **pruning** redundant entries (pointers to dead tuples) and then by **deduplication**; only if both fail does it split.

### Deduplication (v. 13)
- Duplicate keys pointing to different heap tuples are collapsed into one entry holding the key and a **posting list** of TIDs. This can shrink an index significantly.
- It matters for unique indexes too: under MVCC an index references every row version, so a unique key that is updated without HOT accumulates duplicates. HOT updates avoid that bloat when they apply; when they do not, deduplication buys time for vacuum to remove dead versions and averts extra splits.
- **Lazy trigger**: deduplication runs only when a leaf page lacks room for one more tuple. Then page pruning and deduplication try to free space and prevent the split.
- If duplicates are rare, turn it off with the index storage parameter `deduplicate_items`.
- Requirements: equality must be decidable by binary comparison of the internal representation. Not supported for `float`/`double precision` (two zeros), `numeric` (same value in different scales) and therefore `jsonb`, text with nondeterministic collations, composite types, ranges, arrays, and any index declared with `INCLUDE`.
- Check support with `bt_metap(...).allequalimage`.

### Suffix truncation of inner entries (v. 12)
- Inner entries only steer the descent, so in multicolumn indexes trailing key attributes are dropped when they are not needed to separate subtrees. This happens when a leaf page splits and the parent receives a new pointer.
- Truncation is per whole attribute: an attribute is kept entirely or dropped; prefix truncation within an attribute is not implemented.
- Leaf entries always keep all key attributes and `INCLUDE` columns (needed for index-only scans); only high keys may be partial.
- Keeping inner pages compact matters because search cost depends on tree depth.

### Operator class
- A btree operator class defines five strategies: 1 `<`, 2 `<=`, 3 `=`, 4 `>=`, 5 `>`. Operator names are arbitrary; the strategy number gives them meaning.
- Support function 1 is mandatory: return 1, -1 or 0 for greater, less, equal. Other support functions are optional and improve performance.
- The same ordering serves sorting, grouping and merge joins. Declaring the equality operator with `MERGES` enables merge joins for the type.
- A type can have several orderings; the class marked `DEFAULT FOR TYPE` is used for new indexes and `ORDER BY`. An operator class can be written in SQL or PL/pgSQL (slow, but it works).

### Multicolumn order
- Entries sort by the first column, then the second, and so on. Efficient search needs conditions on a contiguous leading prefix of columns (first; first two; a range on the first and third ...). Other conditions only filter entries already fetched.
- A condition only on the second column forces either a full scan of the table or, if the planner chooses the index, a traversal of all index entries; EXPLAIN does not reveal that the index condition is used only as a filter.
- **Skip Scan** (several descents, one per distinct leading value) is not implemented in PG14.
- Sort direction: a single-column index can be scanned either way (`Index Scan Backward`). In a multicolumn index the declared `ASC`/`DESC` combination matters: `(a, b)` serves `ORDER BY a, b` and `ORDER BY a DESC, b DESC`, but `ORDER BY a ASC, b DESC` gets only a partial order and an `Incremental Sort` with `Presorted Key: a`.

### NULLs
- By default NULLs sort as "greater" than all values: at the right end for `ASC`, the left end for `DESC`. `NULLS FIRST` / `NULLS LAST` change that.
- An `ORDER BY` whose NULLS placement differs from the index cannot use it and falls back to a sort; an index declared with matching `NULLS FIRST` and directions is used directly.
- B-tree columns report `search_nulls = t`: `IS NULL` conditions can use the index.

### Uniqueness and exclusion
- `can_unique` is true; B-tree is the only access method with both ordering and uniqueness.
- Exclusion constraints are formally supported but only with equality, which duplicates a unique constraint; prefer a real unique constraint.

### Covering indexes
`can_include` is true: B-tree indexes can carry extra `INCLUDE` columns that do not take part in search but are returned by index-only scans. They are stored in leaf entries only and disable deduplication for that index.

### What causes B-tree bloat
- Splits are irreversible; pages emptied by vacuum are never merged.
- Every row version gets its own index entry unless the update is HOT, so frequent non-HOT updates on indexed columns multiply entries, even in unique indexes.
- Mitigations within the chapter: HOT updates, on-insert pruning of dead entries, and deduplication, all of which run before a split.

## Key Concepts
- **Metapage**: page 0, stores the current root page and tree depth.
- **High key**: upper bound of a page's keys, stored as item 1 on every non-rightmost page.
- **Page split**: moving part of a full page to a new page and adding a pointer to the parent; never undone.
- **Deduplication**: collapsing equal keys into one entry with a TID posting list, triggered only when a leaf is full.
- **Posting list (`tids`)**: the TID array of a deduplicated entry; single-TID entries show `htid`.
- **allequalimage**: metapage flag that says whether the index can deduplicate.
- **Suffix truncation**: dropping trailing key attributes from inner entries and high keys.
- **Strategy number**: the 1–5 code that gives a btree operator its meaning.
- **Incremental Sort**: a sort that finishes ordering data already sorted by a leading key.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `deduplicate_items` (index storage parameter) | on (implied: the book only says it can be turned off) | Whether leaf deduplication runs when a page fills up |

## Diagnostics
`pageinspect` functions:
```sql
SELECT root, level, allequalimage FROM bt_metap('bookings_pkey');
SELECT itemoffset, ctid, htid, tids, data FROM bt_page_items('bookings_pkey', 290);
```
- `bt_metap`: root page, depth (`level`), deduplication capability (`allequalimage`).
- `bt_page_items`: on inner pages `ctid` is the child page (`(block,1)`); item 1 is the high key on non-rightmost pages; an entry with empty `data` is the omitted leftmost key. On leaf pages `ctid`/`htid` is the heap TID and `tids` is the posting list of a deduplicated entry. `data` is raw bytes; the book decodes short text keys with an ad hoc PL/pgSQL function.

Property functions:
```sql
SELECT p.name, pg_index_column_has_property('flights_pkey', 1, p.name)
FROM unnest(array['asc','desc','nulls_first','nulls_last','orderable',
  'distance_orderable','returnable','search_array','search_nulls']) p(name);
```
B-tree: all of `can_order`, `can_unique`, `can_multi_col`, `can_exclude`, `can_include` true; `clusterable`, `index_scan`, `bitmap_scan`, `backward_scan` true; `distance_orderable` false (no ordering operators); `search_array` and `returnable` true.

EXPLAIN signals: `Index Scan Backward` (reverse order from the bidirectional list), `Incremental Sort ... Presorted Key` (partially matching multicolumn order), a full `Seq Scan` with `Filter` on a non-leading column.

## Worked Example
Search for booking `E2D725` in `bookings_pkey` (three levels, root page 290):
- Root page 290 has 21 entries; item 1 has no key. `E2CB14 <= E2D725 < EF6FEA` selects item 19, child page 5135.
- Page 5135 starts with the high key `EF6FEA` as item 1; `E2D71D <= E2D725 < E2E2F4` selects item 3, child page 5133.
- Leaf page 5133: item 1 is the high key `E2E2F4`; item 3 is `E2D725` with heap TID `(11919,77)`.
- `SELECT * FROM bookings WHERE ctid = '(11919,77)'` returns the row. The whole descent is what `Index Scan using bookings_pkey` does: three index pages plus one heap page.

Deduplication: on `tickets(book_ref)`, `allequalimage = t`, and a leaf page mixes single-TID entries with entries such as `000010` -> `{(3648,56),(3648,57)}`.

## Anti-patterns
- **Wrong column order in a multicolumn index**: a condition on a non-leading column cannot narrow the search; the index is either skipped or fully traversed, and EXPLAIN hides the latter.
- **Mixed sort directions not declared in the index**: `ORDER BY a, b DESC` on an `(a, b)` index needs an extra sort.
- **Equality exclusion constraint on a B-tree**: use a unique constraint instead.
- **Expecting an index to shrink after mass deletes**: split pages never merge.
- **Relying on deduplication with INCLUDE, numeric, jsonb, float, arrays, ranges or composite keys**: it is not supported there.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- A queue keyed by a monotonically increasing id always inserts at the right edge, so splits concentrate on the rightmost leaf; once consumed rows are deleted, the left part of the index keeps its pages because splits are never undone.
- Status updates on indexed columns that cannot be HOT add one index entry per row version; deduplication in a unique index only buys time until vacuum removes the dead versions.
- An `INCLUDE` covering index on the claim path gives index-only scans but loses deduplication; weigh this against version churn.
- Put the column the claim query filters by equality first and the ordering column next, so the claim is a prefix-plus-range scan returned in index order without a sort.
- `ON CONFLICT DO NOTHING` deduplication needs a B-tree unique index; no other access method offers `can_unique`.

## Key Takeaways
1. Choose B-tree for equality, range, ordering, uniqueness and covering needs; it is the only method that orders and enforces uniqueness.
2. Order multicolumn keys so queries constrain a contiguous leading prefix; there is no skip scan in PG14.
3. Declare `DESC` / `NULLS FIRST` in the index when queries mix directions.
4. Keep updates HOT where possible: every non-HOT version adds an index entry, and leaf splits are permanent.
5. Check `allequalimage` before counting on deduplication; disable it with `deduplicate_items = off` when keys are nearly unique.
6. Use `bt_metap` and `bt_page_items` to see depth, high keys, truncated inner keys and posting lists.

## Connects To
- **Ch 5**: page pruning (p. 101) and HOT updates (p. 92) remove or avoid entries before a split.
- **Ch 19, 20**: access method properties (p. 322), unique and exclusion constraints (p. 325), index-only scans.
- **Ch 23**: sorting, Incremental Sort (p. 399), merge joins (p. 387) use B-tree operator classes.
- **Ch 24**: hash, the equality-only alternative.
