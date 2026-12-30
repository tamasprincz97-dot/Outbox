# Chapter 17: Statistics
*PostgreSQL 14 Internals, pages 271–293*

## Core Idea
The planner estimates cardinality from relation-level statistics in `pg_class` and column-level statistics in `pg_statistic` (via `pg_stats`); where these assume independence or uniformity, extended statistics (`CREATE STATISTICS`) and expression-index statistics fill the gap.

## Mechanisms

**Basic (relation-level) statistics.** `pg_class` holds `reltuples` (tuples), `relpages` (pages) and `relallvisible` (pages marked in the visibility map). With no filter, `reltuples` is the cardinality estimate. Collected by ANALYZE (manual or automatic); also computed by VACUUM FULL, CLUSTER, CREATE INDEX, REINDEX, and refined by VACUUM. `relallvisible` feeds index-only scan costing and is updated by VACUUM, not ANALYZE.
- **Never analyzed**: `reltuples = -1` (v. 14) distinguishes "not analyzed" from "really empty". The planner then assumes 10 pages and derives rows from a row width approximated from column types (410 rows for the example table).
- **Size scaling**: if the actual file size differs from `relpages`, the planner scales `reltuples` assuming constant density: `reltuples * (pg_relation_size / 8192) / relpages`. This tracks growth between analyses but not deletions (file size does not shrink).

**Sampling.** ANALYZE samples `300 x default_statistics_target` random rows from the same number of random pages, independent of table size, because required sample size barely depends on data volume. Large tables are therefore estimated, not counted; accuracy within an order of magnitude is usually enough.

**NULL fraction.** `null_frac` per column. `IS NULL` selectivity = `null_frac`; estimated rows = `reltuples * null_frac`.

**Distinct values.** `n_distinct`; if negative, its absolute value is the fraction of distinct values (-1 = all unique; -3 = each value appears in three rows on average). Fractions are used when the estimated distinct count exceeds 10% of rows. For `column = expression` whose value is unknown at plan time (e.g. an InitPlan result `$0`), the planner assumes uniformity: rows = `reltuples / n_distinct` (`var_eq_non_const`). Override a bad estimate with `ALTER TABLE ... ALTER COLUMN ... SET (n_distinct = ...)`.

**Most common values (MCV).** `most_common_vals` and `most_common_freqs`. For `column = const` found in the list, selectivity is its frequency (`var_eq_const`). For `column < value`, the frequencies of all smaller MCVs are summed (`scalarineqsel`). Array size is capped by `default_statistics_target`; raise it per column with `ALTER TABLE ... ALTER COLUMN ... SET STATISTICS ...` (also raises that table's sample). Values over 1 kB are excluded from analysis.

**Histogram.** When values are too many for the MCV list, `histogram_bounds` stores bucket boundaries with roughly equal population per bucket; each bucket holds `1/number of buckets` of the non-MCV, non-NULL rows. MCVs and NULLs are excluded. Range selectivity = (matching MCV frequencies) + (1 - total MCV frequency - null_frac) x (matching buckets / number of buckets), with linear interpolation inside a partly matching bucket (`ineq_histogram_selectivity`). Bucket count is also capped by `default_statistics_target`.

**Non-scalar types.** `most_common_elems` / `most_common_elem_freqs` for arrays and tsvector; `elem_count_histogram` (distinct elements per value) for arrays only. Range types get histograms of length and of lower/upper bounds, not shown in `pg_stats`; multiranges too (v. 14).

**Average width.** `avg_width` estimates memory for sorting and hashing.

**Correlation.** `correlation` between physical order and logical (`<`) order: near 1 ascending, near -1 descending, near 0 chaotic. Not collected for types without `<`/`>` (e.g. point). Used to cost index scans.

**Expression statistics.** Column statistics apply only when one side of the comparison is the bare column. `function(column) = const` gets a fixed selectivity of 0.5% (`eqsel`). Two fixes:
- **Extended expression statistics** (v. 14): `CREATE STATISTICS name ON (expr) FROM t;` then ANALYZE. The query must use exactly the same expression form. Size via `ALTER STATISTICS ... SET STATISTICS n` (v. 13). Metadata in `pg_statistic_ext`, data in `pg_statistic_ext_data` (split v. 12 for access control); view in `pg_stats_ext_exprs`.
- **Expression index statistics**: gathered automatically when the index is created, like a table's; query `pg_stats` with the index name as `tablename`. Adjust with `ALTER INDEX idx ALTER COLUMN <attname> SET STATISTICS n` (v. 11), finding the attname in `pg_attribute`. Convenient when the index is needed anyway.

**Multivariate statistics** (all created with `CREATE STATISTICS`, collected at next ANALYZE):
- **Functional dependencies** (`dependencies`, v. 10): fixes underestimates from the AND-independence assumption when one column determines another. Stored as degrees from 0 to 1 keyed by attribute numbers, e.g. `{"2 => 5": 1.000000, "5 => 2": 0.010200}`.
- **Multivariate n_distinct** (`ndistinct`, v. 10): number of distinct combinations; fixes GROUP BY/DISTINCT estimates on several columns.
- **Multivariate MCV lists** (`mcv`, v. 12): frequencies of specific value combinations, for non-uniform distributions where a dependency coefficient is not enough. Size defaults to `default_statistics_target` (the larger of it and any column-level setting); adjustable with `ALTER STATISTICS` (v. 13).
- Several types can be combined in one object; omitting the type collects all. More than two columns allowed; expressions allowed (v. 14).

## Key Concepts
- **reltuples / relpages / relallvisible**: row count, page count and all-visible page count in `pg_class`.
- **null_frac**: fraction of NULLs in a column.
- **n_distinct**: distinct count, or negative fraction of rows when above 10%.
- **MCV list**: most frequent values with their frequencies.
- **Histogram**: equal-population bucket bounds for values outside the MCV list.
- **correlation**: agreement of physical row order with sort order, from -1 to 1.
- **Extended statistics**: user-created statistics objects on expressions or column groups.
- **Functional dependency**: degree to which one column's values determine another's.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `default_statistics_target` | 100 | MCV list and histogram size; sample = 300 x this rows |
| `autovacuum_enabled` (table storage parameter) | — | Set false to control when autoanalyze runs (used in the demo) |
| Column `SET STATISTICS` | — | Per-column override of the target |
| Column `SET (n_distinct = ...)` | — | Override the distinct estimate |
| Fixed function-equality selectivity | 0.5% | Used for `f(col) = const` without expression statistics |
| Unanalyzed table assumption | 10 pages | Size assumed when `reltuples = -1` |

## Diagnostics
- `SELECT reltuples, relpages, relallvisible FROM pg_class WHERE relname = 't';`
- `SELECT null_frac, n_distinct, most_common_vals, most_common_freqs, histogram_bounds, avg_width, correlation FROM pg_stats WHERE tablename = 't' AND attname = 'c';`
- Reproduce an estimate by hand, e.g. `SELECT round(reltuples * s.null_frac) FROM pg_class JOIN pg_stats s ON s.tablename = relname WHERE ...;` and compare with `count(*)`.
- `SELECT dependencies, n_distinct FROM pg_stats_ext WHERE statistics_name = '...';`
- `pg_stats_ext_exprs` for expression statistics; `pg_mcv_list_items(stxdmcv)` over `pg_statistic_ext JOIN pg_statistic_ext_data` for multivariate MCV items.
- In EXPLAIN, compare `rows=` of a Bitmap Index Scan with the parent's after its Filter: a sharp drop on correlated columns signals the independence assumption.

## Worked Example
`flights` has 214,867 rows. `WHERE flight_no = 'PG0007' AND departure_airport = 'VKO'` really returns 396 rows but is estimated at 15: the index condition alone gives 276, then the airport filter multiplies by its own selectivity. Since the flight number determines the airport, `CREATE STATISTICS flights_dep(dependencies) ON flight_no, departure_airport FROM flights; ANALYZE flights;` raises the estimate to 277, and `pg_stats_ext` shows `"2 => 5": 1.0`. Likewise `SELECT DISTINCT departure_airport, arrival_airport` is estimated at 10,816 pairs (airports squared) versus 618 actual; an `ndistinct` statistic brings the estimate to exactly 618.

## Anti-patterns
- **Raising default_statistics_target blindly**: slows analysis and planning with no benefit unless plans improve.
- **Lowering the target toward zero**: speeds planning but risks bad plans; the savings are rarely justified.
- **Filtering on a function of a column without expression statistics**: fixed 0.5% estimate, off by an order of magnitude in the example (1074 vs about 1/12 of rows).
- **Writing the expression differently from CREATE STATISTICS**: the statistics are not applied.
- **Trusting size scaling after deletes**: the file does not shrink, so the estimate stays high until the next ANALYZE.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- A status column on an outbox table is skewed (few pending, many done): MCV frequencies drive the estimate, and a stale sample can say "pending is rare" when a backlog has built up; ANALYZE (or autoanalyze thresholds) matters for claim plans.
- A freshly created partition has `reltuples = -1` and is assumed to be 10 pages until analyzed.
- Insert-only growth is partly tracked by size scaling, but delete-after-publish is not: estimates stay inflated until ANALYZE.
- Correlated filters like `status` plus `partition key`/`created_at` are multiplied as independent; consider `dependencies` or `mcv` statistics if estimates are far off.
- Ever-increasing ids/timestamps give `correlation` near 1, which makes index range scans cheap in the planner's eyes.

## Key Takeaways
1. When an estimate is wrong, recompute it by hand from `pg_class` and `pg_stats` to find which statistic misleads.
2. For correlated predicates, create `dependencies` or `mcv` extended statistics; for multi-column GROUP BY, `ndistinct`.
3. For predicates on expressions, create expression statistics or an expression index and match the expression exactly.
4. Raise the statistics target per column, not globally, and only when it changes the plan.
5. Run VACUUM to refresh `relallvisible`; ANALYZE alone does not.
6. Fix a bad `n_distinct` with the column-level override.

## Connects To
- **Ch 16**: how selectivity and cardinality feed cost estimation.
- **Ch 18**: `reltuples`/`relpages` in sequential scan cost.
- **Ch 19**: `correlation` and `relallvisible` in index scan costing.
