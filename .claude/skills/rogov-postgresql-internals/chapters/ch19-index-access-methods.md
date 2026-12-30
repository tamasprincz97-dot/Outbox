# Chapter 19: Index Access Methods
*PostgreSQL 14 Internals, pages 313–329*

## Core Idea
Every index type plugs into a common indexing engine through a handler that declares its properties; an index helps a condition only if the condition has the form "indexed-column operator expression" and the operator belongs to the column's operator class.

## Mechanisms

**Indexes and extensibility.** Built-in access methods (`pg_am`, `amtype = 'i'`): btree, hash, gist, gin, spgist, brin. New methods can be added as extensions without modifying the core (v. 9.6); `bloom` ships in the standard modules. All indexes map keys to heap tuples via six-byte tuple IDs (TIDs). Indexes are auxiliary (can be dropped and rebuilt from the heap) and also enforce some integrity constraints.

**Common indexing engine.** Takes TIDs returned by an access method and: reads the heap tuples, checks visibility against the snapshot, and rechecks conditions when the method's evaluation is indecisive. It also tells the optimizer each method's properties (can it return ordered data, can it return first rows immediately) and answers creation-time questions (multicolumn? unique?).

**What an access method implements.** Building indexes and inserting/deleting entries; distributing entries between pages (then handled by the buffer cache); vacuuming; locking for concurrent correctness; WAL generation; key search; index scan cost estimation.

**Operator classes.** A set of operators and support functions an access method applies to one data type (`pg_opclass`). The split of logic between method and class varies: B-tree hardwires its logic; other methods provide a framework and leave details to classes. One type often has several classes; one is the default (`opcdefault`). `CREATE INDEX ON aircrafts(model, range)` expands to `USING btree (model text_ops, range int4_ops)`.
- **Strategies**: operator semantics are identified by strategy numbers (`amopstrategy`), not names. B-tree requires five: 1 `<`, 2 `<=`, 3 `=`, 4 `>=`, 5 `>`.
- **Support functions** (`pg_amproc`): B-tree defines five; only #1 (compare two values, e.g. `bttextcmp`) is mandatory. `text_ops` also has 2 `bttextsortsupport` and 4 `btvarstrequalimage`.
- **text_pattern_ops**: tilde operators (`~<~`, `~>=~` ...) compare bitwise, ignoring collation. With a non-C collation (e.g. `en_US.UTF-8`) a regular `text_ops` index cannot serve `LIKE 'ELENA%'`; a `text_pattern_ops` index can, by rewriting it to `~>=~ 'ELENA' AND ~<~ 'ELENB'` and rechecking the original LIKE as a filter.

**When an index can serve a condition** (`match_clause_to_indexcol`):
1. The condition is "indexed-column operator expression" (or the reverse, if the operator has a commutator; at execution the column is put on the left).
2. The operator belongs to the operator class of that column in the index.
A function applied to the column (`initcap(passenger_name) = ...`) defeats a plain index; use an **expression index**. Index expressions may depend only on the heap tuple's values, not other data or settings such as locale: all functions must be IMMUTABLE and really behave so, or index and heap scans can return different results.

**Operator families** (`pg_opfamily`). Every class belongs to a family that groups classes handling similar types the same way: `integer_ops` = `int2_ops`, `int4_ops`, `int8_ops`; `datetime_ops` = `date_ops`, `timestamptz_ops`, `timestamp_ops`. A family includes cross-type operators (e.g. `<(integer,bigint)`), so the planner can use an index for mixed-type conditions without casts.

**Indexing engine interface** (v. 9.6). `pg_am.amhandler` (`bthandler`, `hashhandler`, `gisthandler`, `ginhandler`, `spghandler`, `brinhandler`) fills the interface structure with task functions (e.g. scan and return TIDs) and properties. Properties come at three levels; access-method and index level are currently always identical for a given method.

**Access method properties** (v. 11; `pg_indexam_has_property`):
- `can_order`: returns sorted data; only B-tree. Lets `ORDER BY` skip a Sort node.
- `can_unique`: supports unique and primary key constraints; only B-tree. A constraint is the rule; the index is the mechanism. Partitioned tables have no global indexes, but a unique constraint that includes the partition key is enforced by per-partition unique indexes.
- `can_multi_col`: multicolumn indexes. For B-tree, search is efficient when conditions cover a leading range of the index columns; conditions on other columns only filter returned rows.
- `can_exclude`: EXCLUDE constraints, which need an operator class containing the constraint's operator (usually `&&`). With `=` it means uniqueness, but unlike UNIQUE it cannot be referenced by foreign keys or used in `ON CONFLICT`.
- `can_include` (v. 11): non-key `INCLUDE` columns make a covering index; a unique index stays unique on its key columns and serves the included columns without heap access (Index Only Scan).

**Index-level properties** (`pg_index_has_property`): `clusterable` (CLUSTER supported), `index_scan` (returns TIDs one by one; some methods cannot), `bitmap_scan` (returns a bitmap of all TIDs at once), `backward_scan` (reverse of creation order; only meaningful with index scans).

**Column-level properties** (`pg_index_column_has_property`):
- `asc`, `desc`, `nulls_first`, `nulls_last`: storage order; B-tree only.
- `orderable`: values can be sorted for `ORDER BY`; B-tree only.
- `distance_orderable`: ordering operators returning a distance, e.g. `ORDER BY coordinates <-> point(...) LIMIT 3` on a GiST index.
- `returnable`: index-only scans possible; not for indexes that store hash codes, which also cannot `INCLUDE`.
- `search_array`: `= ANY(array)` natively; the planner turns `IN (list)` into an array scan. Without it the executor may iterate several times.
- `search_nulls`: `IS [NOT] NULL` search; NULLs are usually indexed, which also allows covering use without filters, at the cost of size.

**Partial indexes.** `CREATE INDEX ... WHERE <condition>` (any condition using immutable functions). Smaller, and updated only when the modified row is in the index. Provided by the indexing engine, so available for every method. Properties like predicate-lock support or CONCURRENTLY are not part of the property interface; they live in the method's code.

## Key Concepts
- **TID**: six-byte tuple ID pointing from an index entry to a heap tuple.
- **Indexing engine**: shared layer that fetches heap tuples by TID, checks visibility and rechecks conditions.
- **Operator class**: operators plus support functions binding an access method to a data type.
- **Operator family**: group of operator classes with shared semantics across related types.
- **Strategy number**: the access method's meaning of an operator (B-tree 1..5 = `<` .. `>`).
- **Support function**: auxiliary function an access method calls (B-tree #1 compares).
- **Expression index**: index over an immutable expression instead of a column.
- **Covering index**: index whose INCLUDE columns let a query avoid the heap.
- **Partial index**: index over rows matching a WHERE predicate.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `lc_collate` | (database setting; en_US.UTF-8 in example) | Non-C collation blocks `LIKE` prefix search on `text_ops` indexes |
| Default access method for CREATE INDEX | btree | Used when `USING` is omitted |

## Diagnostics
- `SELECT amname, amhandler FROM pg_am WHERE amtype = 'i';`
- Classes for a type: `SELECT opcname, opcdefault FROM pg_am am JOIN pg_opclass opc ON opcmethod = am.oid WHERE amname = 'btree' AND opcintype = 'text'::regtype;`
- Operators by strategy: join `pg_am`, `pg_opfamily`, `pg_opclass`, `pg_amop` and read `amopstrategy`, `amopopr::regoperator`; support functions via `pg_amproc` (`amprocnum`, `amproc::regproc`).
- `pg_indexam_has_property(am_oid, 'can_unique')`, `pg_index_has_property('idx', 'bitmap_scan')`, `pg_index_column_has_property('idx', 1, 'returnable')`.
- In EXPLAIN, check whether the predicate appears as `Index Cond` (used by the index) or only as `Filter` (applied after fetching).

## Worked Example
With `lc_collate = en_US.UTF-8`, `CREATE INDEX ON tickets(passenger_name)` leaves `WHERE passenger_name LIKE 'ELENA%'` as a Seq Scan with `Filter: (passenger_name ~~ 'ELENA%')`. Adding `CREATE INDEX ... ON tickets(passenger_name text_pattern_ops)` produces a Bitmap Index Scan with `Index Cond: (passenger_name ~>=~ 'ELENA' AND passenger_name ~<~ 'ELENB')` and the LIKE kept as a recheck Filter. Meanwhile `'ELENA BELOVA' = passenger_name` uses the regular index (equality is its own commutator), but `initcap(passenger_name) = 'Elena Belova'` needs an expression index on `(initcap(passenger_name))`.

## Anti-patterns
- **Wrapping the indexed column in a function**: the index cannot be used; index the expression instead.
- **Non-immutable functions in index expressions or predicates**: index and heap scans may disagree.
- **Expecting a text_ops index to serve LIKE prefixes under a non-C collation**: use `text_pattern_ops`.
- **Relying on an exclusion constraint for ON CONFLICT or foreign keys**: only UNIQUE constraints qualify.
- **Filtering on non-leading columns of a B-tree multicolumn index**: they only filter, they do not narrow the search.
- **Indexing rows you never search for**: a partial index is smaller and cheaper to maintain.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- `INSERT ... ON CONFLICT DO NOTHING` for inbox dedup needs a UNIQUE constraint or unique index (B-tree), not an exclusion constraint.
- On a partitioned inbox, global uniqueness of a message id is only enforceable if the unique key includes the partition key.
- A partial index such as `WHERE` status is pending keeps the claim index small and is not updated for rows outside the predicate, cutting maintenance for already-published rows.
- Put the equality columns of the claim predicate first in a multicolumn B-tree, then the ordering column, so the condition is an Index Cond and the order comes from `can_order` without a Sort.
- `INCLUDE` columns can let a claim or status query run as an Index Only Scan.

## Key Takeaways
1. Write predicates as bare `column op value` so they become `Index Cond`.
2. Check operator class membership when an index is ignored; pick a non-default class (e.g. `text_pattern_ops`) when needed.
3. Use expression indexes with immutable functions for function predicates.
4. Use partial indexes to skip rows you never query and reduce write cost.
5. Use `INCLUDE` for covering unique indexes.
6. Query the property functions to learn what an index type can do before designing around it.

## Connects To
- **Ch 17**: expression index statistics; `correlation` for scan costing.
- **Ch 18**: sequential scan as the alternative to index access.
- **Ch 16**: plan choice between access paths.
