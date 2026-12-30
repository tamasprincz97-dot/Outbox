# Chapter 26: GiST
*PostgreSQL 14 Internals, pages 444–471*

## Core Idea
GiST (Generalized Search Tree) is a balanced-tree framework in which the operator class, not the access method, defines how data is grouped: every entry holds a predicate, an inner predicate is the union of its children's predicates, and a search may descend into several subtrees.

## Mechanisms

### Structure
- A leaf entry holds a predicate that the indexed key satisfies plus a heap TID; the key itself may or may not be stored.
- An inner entry holds a predicate covering every value in its subtree (the union of child predicates) and a child pointer.
- GiST handles page layout, locking and WAL; an operator class only supplies about a dozen support functions that contain most of the indexing logic. This makes GiST a framework for new access methods: R-trees for geometry, RD-trees for sets, signature trees for any type.
- No metapage: page 0 is always the root. When the root splits, the old root moves to another page and the new root takes page 0.

### Search
- The **consistency function** (support function 1) is called on each entry: for an inner entry, "must I descend?"; for a leaf, "does this key match?".
- Several children can be consistent, so GiST may scan several subtrees (unlike a B-tree, which picks exactly one), especially when predicates overlap.
- Search is depth-first, so the first rows come back quickly.

### Insertion and split
- Insert must choose exactly one subtree: the **penalty function** (5) picks the child whose predicate grows least (for an R-tree, the smallest bounding-box area increase).
- A full page splits: **picksplit** (6) distributes entries between the old and new page, aiming at small, minimally overlapping boxes and an even spread; **union** (2) builds the new parent predicate. **same** (7) compares two keys.
- Predicates widen as values are added and narrow only on a page split or a full rebuild, so **frequent updates degrade a GiST index** over time.

### Nearest-neighbour (k-NN) search
- Ordering operators (`amoppurpose = 'o'`, for example `<->`) return a distance and are used in `ORDER BY ... LIMIT k`. They need the **distance function** (support function 8) and give the index the `distance_orderable` property.
- For leaves the function returns the exact distance; for inner entries it must return a value not larger than the distance to any child (it may underestimate, which costs extra page visits but never correctness).
- Children are visited in order of increasing distance; an index scan returns rows one at a time and can stop after `LIMIT` rows. Plan shape: `Index Scan ... Order By: (col <-> value)`.
- NULL distances are returned last.

### Signature trees (RD-tree for tsvector)
- An RD-tree ("Russian Doll") uses a bounding set instead of a bounding box. Listing all elements does not fit pages, so `tsvector_ops` stores a **signature**: each lexeme hashes to one bit, a document's signature is the OR of its lexemes' bits.
- Entries are small and fixed-size, but hash collisions cause false positives (never false negatives), every row is rechecked, and index-only scans are impossible (`returnable = f`).
- Default signature is 124 bytes (992 bits). Since v. 13, `tsvector_ops(siglen = N)` raises it up to about 2000 bytes. Values smaller than about 1/16 of a page (about 500 bytes) are stored as-is in leaf pages instead of signatures.

### Exclusion constraints
- An exclusion constraint forbids two rows whose fields match under an operator. The access method must have `can_exclude`, the operator must belong to its operator class, and it must be commutative.
- B-tree and hash allow only `=` (equivalent to unique). GiST adds overlap `&&` and adjacency `-|-` (ranges).
- `btree_gist` supplies GiST classes for ordinal types (so a constraint can combine `&&` on geometry with `!=` or `=` on text). B-tree remains much faster for ordinal comparisons, so use `btree_gist` only when a GiST index is needed anyway.
- Creating the constraint creates its GiST index automatically (here over an expression).

### NULLs
NULLs are allowed (`search_nulls = t`) but handled poorly: they do not enlarge bounding boxes, are inserted into random subtrees, and a search for them scans the whole tree.

## Key Concepts
- **Consistency function**: decides whether an entry's predicate can match the query condition.
- **Penalty function**: insertion cost of putting a value under a given entry.
- **Picksplit**: divides entries of a full page between two pages.
- **Distance function**: lower-bound distance from an entry to a value, enabling k-NN.
- **R-tree**: GiST layout using bounding boxes (bounding segments for ranges).
- **RD-tree / signature tree**: GiST layout using bounding sets, compressed as bit signatures.
- **Search vs ordering operator**: `amoppurpose` `s` returns boolean, `o` returns a distance for `ORDER BY`.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `fillfactor` (GiST index) | 90 | Page fill at build; lower values give a deeper tree |
| `siglen` (`tsvector_ops` opclass parameter) | 124 bytes | Signature size; larger means fewer false positives and a bigger index (v. 13) |

## Diagnostics
- `gist_page_items(get_raw_page('idx', 0), 'idx')` (pageinspect, v. 14): root entries; keys of inner pages are displayed as points, so decode raw data or use the external `gevel` extension.
- Support functions and operators of a class: query `pg_amproc` / `pg_amop` joined to `pg_opclass` for `amname = 'gist'`; `amoppurpose` shows `s` or `o`.
- `EXPLAIN (analyze)`: `Rows Removed by Index Recheck` measures signature false positives. In the book's 356,125-message mail archive, the query `tsv @@ to_tsquery('magic & value')` returns 898 rows; the default signature causes 7,859 recheck removals with a 127 MB index, and `siglen=248` causes 2,060 with a 139 MB index.
- Properties: `can_order f`, `can_unique f`, `can_multi_col t`, `can_exclude t`, `can_include t` (v. 12); `clusterable t`, `index_scan t`, `bitmap_scan t`, `backward_scan f`; `returnable` and `distance_orderable` depend on the operator class (`point_ops`: both true; range `tsrange`: returnable only; `tsvector_ops`: neither).

## Anti-patterns
- **GiST for ordinal comparisons via btree_gist without another reason**: B-tree is much more efficient, especially for ranges.
- **Heavy update churn on a GiST index**: predicates only widen, so search precision degrades until splits or `REINDEX`.
- **Indexing an expression whose recheck is expensive**: GiST signature classes recheck every row, so the expression (for example `to_tsvector`) is recomputed per row; a stored generated column avoids that.
- **Searching for NULLs through GiST**: they are scattered across the tree.

## Key Takeaways
1. Use GiST for overlap, containment, adjacency, nearest-neighbour and exclusion constraints beyond equality.
2. Always name the operator class: it decides `returnable`, `distance_orderable` and precision.
3. Tune `siglen` against `Rows Removed by Index Recheck` and index size for signature classes.
4. Expect degradation under frequent updates; rebuild when recheck counts or scanned pages grow.
5. Use `btree_gist` only to combine ordinal columns into an index or constraint that needs GiST for another column.

## Connects To
- **Ch 19**: index properties (p. 322, p. 327) and exclusion constraints.
- **Ch 24, 25**: equality-only exclusion with hash and B-tree (p. 419).
- **Ch 27**: SP-GiST, the non-balanced space-partitioning alternative.
- **Ch 28**: GIN, the usual alternative for full-text search (p. 493) and trigrams (p. 507).
- **Ch 29**: Bloom-style signatures reappear in BRIN bloom classes (p. 536).
