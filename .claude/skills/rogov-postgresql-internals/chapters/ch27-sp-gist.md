# Chapter 27: SP-GiST
*PostgreSQL 14 Internals, pages 472–491*

## Core Idea
SP-GiST (Space-Partitioned GiST) recursively splits a search space into non-overlapping regions, producing non-balanced trees such as quadtrees, k-D trees and radix trees; the framework packs many small nodes into each page and the operator class supplies the partitioning logic.

## Mechanisms

### Structure
- Inner nodes hold a **prefix** (a value that holds for all children, the analogue of the GiST predicate) and pointers to children, which may carry **labels**. Leaf entries hold the indexed value (or part of it) and a TID.
- Regions do not overlap, so trees are non-balanced, with few branches and large depth (a quadtree node has at most four children, a k-D node two). Search time varies with branch depth.
- Like GiST, the framework handles concurrency, locks and WAL; the operator class carries most of the logic. Indexed values, prefixes and labels may have different types.

### Page layout
- No one-to-one mapping between nodes and pages: many small inner nodes share an inner page; leaves go to separate leaf pages.
- All leaf entries under one inner node sit together in a single page as a list. When the page cannot take another entry, the list moves to another page or the page splits; a list never spans pages.
- To pack densely, backends keep adding nodes to the same pages until full. Backends cache the last-used page numbers and periodically save them in page 0, the **metapage**.
- Fixed page roles: page 0 metapage, page 1 root of the main tree, page 2 root of a separate tree for NULLs. The metapage does not point to the root.
- `pageinspect` has no SP-GiST functions; the external `gevel` extension can inspect it.

### Search
Depth-first from the root. The **inner_consistent** function evaluates prefixes and labels and returns the set of children worth descending into (without descending itself); **leaf_consistent** checks leaf values. Because regions do not overlap, fewer branches qualify than in GiST, but range search is still much less efficient than in a B-tree, which descends once to a boundary and walks the leaf list.

### Insertion
The **choose** function decides at each inner node: send the value into an existing child, create a new child, or split the node when the value does not match its prefix (radix trees). If the chosen leaf page overflows, **picksplit** creates a new inner node and redistributes leaves (for quadtrees, the new centroid is the average of the points' coordinates).

### Operator class functions
Mandatory: 1 `config` (reports class info), 2 `choose`, 3 `picksplit`, 4 `inner_consistent`, 5 `leaf_consistent`. Others are optional.

### Built-in partitioning schemes
- **Quadtree** (`quad_point_ops`, default for points): the centroid splits the plane into four quadrants; points on a boundary go to the lower-numbered quadrant. No labels; a fixed array of four child pointers. Supports the same strategies as GiST point_ops plus `<->` (k-NN since v. 12).
- **k-D tree** (`kd_point_ops`): alternately split by a Y then X coordinate into two halves until each part fits one page; prefixes are real numbers.
- **Radix tree** (`text_ops`): the prefix is a common string prefix; child pointers are labelled by the next byte; leaves store only suffixes, and the full value is reconstructed during descent. This can be much more compact than a B-tree. Index-only scans still work (`returnable = t`). Operators: byte-wise `~<~ ~<=~ ~>=~ ~>~` (collation-ignoring, usable for `LIKE 'abc%'`), `=`, character-wise `< <= >= >`, and `^@` (prefix search, v. 11). Inserting a value that diverges inside a prefix splits the inner node.
- Others: `box_ops` (rectangles as 4-D points, 16 partitions), `poly_ops` (v. 11, fuzzy: bounding boxes with heap recheck), `range_ops` (range as a 2-D point: lower bound on X, upper on Y), `inet_ops` (radix tree).

### NULLs and lossy classes
NULLs are supported and stored in their own tree (root on page 2). Since v. 11 an operator class need not store full values in leaves and can recheck against the table instead, which allows large values such as PostGIS geometries.

## Key Concepts
- **Prefix**: inner-node value that constrains all children (a centroid, a coordinate, a string prefix).
- **Label**: tag on a child pointer (quadrant number, next byte).
- **Non-balanced tree**: branch depth depends on data density.
- **choose / picksplit**: insertion functions that route a value or split an overflowing leaf list.
- **inner_consistent / leaf_consistent**: search functions for inner nodes and leaves.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `fillfactor` (SP-GiST index) | 80 | Page fill; a low value makes the tree deeper |

## Diagnostics
- Support functions and operators: `pg_amproc` / `pg_amop` joined to `pg_opclass` with `amname = 'spgist'`.
- Properties: `can_order f`, `can_unique f`, `can_multi_col f`, `can_exclude t`, `can_include t` (v. 14); `clusterable f`, `index_scan t`, `bitmap_scan t`, `backward_scan f`; `orderable f`, `search_array f`, `search_nulls t`; `returnable` / `distance_orderable` per class (`quad_point_ops` both t; `text_ops` returnable only).
- EXPLAIN of `LIKE 'IVAN%'` on an SP-GiST text index shows `Index Cond: (col ~>=~ 'IVAN' AND col ~<~ 'IVAO')` plus a `Filter`; `^@` shows a plain `Index Cond`.

## Anti-patterns
- **Character comparison operators `>=`/`<` with a non-C collation on an SP-GiST text index**: the index works on bytes, so it becomes virtually useless; use `^@` or the tilde operators.
- **Range scans on ordinal data with SP-GiST**: a B-tree handles them far more efficiently.
- **Multicolumn keys or ordering needs**: not supported.

## Key Takeaways
1. Use SP-GiST for data that partitions into non-overlapping regions: points, prefix-heavy strings, IP addresses, ranges, heavily overlapping geometries.
2. Use `^@` for prefix search on text with SP-GiST.
3. Choose between GiST and SP-GiST by data shape; measure both on the real data.
4. Expect single-column indexes only, no clustering and no backward scans.

## Connects To
- **Ch 26**: GiST, the balanced counterpart with overlapping predicates (p. 449, p. 451).
- **Ch 25**: B-tree and `text_pattern_ops` (p. 317) for ordinal and prefix search.
- **Ch 19**: index properties and operator classes.
