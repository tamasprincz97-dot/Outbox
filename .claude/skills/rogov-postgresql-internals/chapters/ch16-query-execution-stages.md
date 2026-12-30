# Chapter 16: Query Execution Stages
*PostgreSQL 14 Internals, pages 251–270*

## Core Idea
Every query is parsed, rewritten, planned and executed; the extended protocol lets a backend keep the parse tree (and possibly the plan) between executions, and the cost-based planner is only as good as its cardinality estimates.

## Mechanisms

**Simple query protocol.** The client sends query text and receives the whole result at once, however many rows it has (`exec_simple_query`). Every command, even a repeated one, goes through all four stages.

**Parsing.** The lexer (Flex) splits text into lexemes; the parser (Bison) checks them against the grammar and builds a parse tree in backend memory. Semantic analysis then looks up the referenced objects and checks permissions in the system catalog, adding references to objects and data types. An RTE (range table entry) is any row set: table, subquery, join result.

**Transformation (rewrite).** Operates on the parse tree, not on text. Uses: substituting a view name with the subtree of its base query; row-level security; SEARCH and CYCLE clauses of recursive queries (v. 14); user rewrite rules. Rules are powerful but hard to debug; triggers are usually safer and easier.

**Planning.** The plan tree holds physical operations. The planner is cost-based: it estimates the resources (I/O, CPU) of candidate plans, normalizes them to a cost, and picks the cheapest. The plan space grows exponentially with the number of joined tables, so the search uses dynamic programming plus heuristics. The planner may drop tables not needed for the result (in the example, `pg_tablespace` vanished from the plan of the `pg_tables` view).

- **Join-order control.** CTEs (v. 12) can be optimized separately; `MATERIALIZED` guarantees it. Subqueries inside non-SQL functions are always optimized separately (SQL functions can sometimes be inlined). The planner flattens explicit `JOIN` trees into flat lists only if the result has at most `join_collapse_limit` elements; `from_collapse_limit` does the same for subqueries in `FROM`. With `join_collapse_limit = 1` the written JOIN order is preserved. `FULL OUTER JOIN` operands are never collapsed.
- **Genetic query optimization.** If `geqo` is on and a level has more than `geqo_threshold` elements, the genetic algorithm is used: much faster, no optimality guarantee. Avoid it by reducing the number of elements to optimize.
- **Startup vs total cost.** Startup cost is the price of preparing a node (not exactly the cost of the first row); total cost includes fetching the whole result. Without a cursor the planner minimizes total cost. With a cursor (`DECLARE` or PL/pgSQL) it minimizes `startup + cursor_tuple_fraction * (total - startup)`.
- **Cardinality estimation.** Recursive: node cardinality = input cardinality of children x selectivity of the node. Selectivity is in [0, 1]; smaller means more selective. Combined predicates assume independence: `sel(x and y) = sel(x)*sel(y)`, `sel(x or y) = sel(x) + sel(y) - sel(x)*sel(y)`; correlated predicates are misestimated. Join cardinality = Cartesian product cardinality x join-condition selectivity. There are no statistics on join results, only on tables, so an error at a low node propagates up to the whole plan.
- **Cost estimation.** Also recursive: sum of child costs plus the node's own cost from its mathematical model using its estimated cardinality. Nodes with no prerequisites have zero startup cost; a sort must consume all input first, so its startup cost is above zero. Costs only compare plans of the same query under the same conditions; comparing costs of different queries is meaningless.

**Execution.** The executor opens a portal (query state) whose tree mirrors the plan. Execution starts at the root, which pulls rows from children like an assembly line. Pipelined nodes (Nested Loop) pass a row up immediately and pause until the parent asks again, so `LIMIT` stops work early. Blocking nodes (Sort) must hold data: each gets a `work_mem` chunk, spilling to temporary files when it overflows. A plan can have several such nodes, each with its own `work_mem`; total query memory is not limited.

**Extended query protocol.** Gives control over the separate stages at the protocol level, instead of SQL `PREPARE`/`EXECUTE` and `DECLARE`/`FETCH` (which make the client manage names and add parsing overhead on the server).
- **Preparation**: parse and transform once, keep the parse tree in backend memory. No global query cache: each backend parses its own queries, which avoids lock contention on a shared cache.
- **Parameter binding**: bound values cannot modify the built parse tree, so SQL injection is impossible.
- **Planning**: custom plans use the actual parameter values; a generic plan ignores them and is cached with the parse tree. A query with no parameters can use a generic plan without loss.
- **Five-execution rule**: the first five executions of a parameterized prepared statement always get custom plans and the planner averages their costs. From the sixth on, if the generic plan is cheaper than the average custom plan (counting that custom plans must be rebuilt each time), it keeps the generic plan and skips planning (`choose_custom_plan`, `cached_plan_cost`). Risks: the first custom plans may be unrepresentative, and it compares estimates, not actual costs.
- **plan_cache_mode** (v. 12) overrides the choice, forcing either the generic plan or a custom one (`force_custom_plan`).
- **Getting results**: rows can be fetched in batches. Throughput depends heavily on batch size, with diminishing returns: 1 vs 10 rows per round trip differs enormously, 100 vs 1000 much less.

## Key Concepts
- **Parse tree**: the abstract syntax tree of the query in backend memory; reflects syntax, not execution order.
- **Range table entry (RTE)**: any set of rows the query operates on (table, subquery, join result).
- **Plan tree**: tree of physical operations with estimated cost and rows per node.
- **Selectivity**: fraction of input rows that remain at a node's output.
- **Cardinality**: estimated number of rows a node produces.
- **Startup cost**: cost paid before a node can start producing output.
- **Portal**: the executor's in-memory object holding the state of a running query.
- **Generic plan**: a cached plan built without regard to parameter values.
- **Custom plan**: a plan built for the actual bound parameter values.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `join_collapse_limit` | 8 | Max list size when flattening explicit JOINs; 1 keeps written order |
| `from_collapse_limit` | 8 | Same for subqueries in FROM |
| `geqo` | on | Enables genetic query optimization |
| `geqo_threshold` | 12 | Elements at one level above which GEQO is used |
| `cursor_tuple_fraction` | 0.1 | Fraction of rows a cursor plan is optimized for |
| `work_mem` | 4MB | Memory per blocking node before spilling to temp files |
| `plan_cache_mode` | auto | auto, or force a custom (`force_custom_plan`) or the generic plan (v. 12) |
| `debug_print_parse`, `debug_print_rewritten`, `debug_print_plan` | not given | When enabled, dump the trees into the server log |

## Diagnostics
- `EXPLAIN <query>`: plan nodes with `cost=startup..total rows= width=`.
- `EXPLAIN EXECUTE stmt(args)`: a literal in the filter means a custom plan; `$1` means the generic plan is in use.
- `SELECT name, statement, parameter_types, generic_plans, custom_plans FROM pg_prepared_statements;` shows named statements of the current session only, with plan-choice counters (v. 14). Unnamed protocol-level and PL/pgSQL statements, and other sessions' statements, are not listed.

## Worked Example
`PREPARE plane(text) AS SELECT * FROM aircrafts WHERE aircraft_code = $1;` executed five times with different codes: `EXPLAIN EXECUTE plane('319')` shows `Filter: ((aircraft_code)::text = '319'::text)`, a custom plan. After the fifth execution, `EXPLAIN EXECUTE plane('321')` shows `Filter: ((aircraft_code)::text = $1)`: same cost, but planning is skipped. With `SET plan_cache_mode = 'force_custom_plan'` the literal reappears. `pg_prepared_statements` then reports `generic_plans = 1, custom_plans = 6`. Contrast: on `bookings(total_amount)`, `> 1000000` picks a Bitmap Heap Scan (4395 rows est.) while `> 100` picks a Seq Scan (2111110 rows): parameter values can change the optimal plan, which is exactly what a generic plan ignores.

## Anti-patterns
- **Comparing costs across different queries**: costs exist only to rank plans of one query; refreshed statistics may raise the cost while making the plan better.
- **Relying on rewrite rules**: hard to understand and debug; use triggers.
- **Letting join lists exceed geqo_threshold**: the genetic algorithm gives no optimality guarantee.
- **Trusting the automatic generic-plan switch for skewed parameters**: the first five custom plans may mislead it, and it compares estimates only.
- **Assuming work_mem caps a query**: each blocking node gets its own `work_mem`; total memory is unlimited.
- **Fetching rows one at a time**: round-trip overhead dominates; batch.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- A claim query like `... WHERE status = $1 ORDER BY id LIMIT $2 FOR NO KEY UPDATE SKIP LOCKED` run as a prepared statement switches to a generic plan after five executions if its estimate looks no worse; check `EXPLAIN EXECUTE` for `$1` and `pg_prepared_statements.generic_plans`.
- If the queue's backlog size swings (empty vs millions of rows), a generic plan may be wrong for one regime; `plan_cache_mode = force_custom_plan` per session is the lever.
- `LIMIT` on a pipelined plan stops the scan early; a Sort node above the scan does not, because it must read all input first.
- Use the extended protocol (driver prepared statements) for the hot insert/claim/update statements: parsing is per backend and never shared.

## Key Takeaways
1. Read `EXPLAIN EXECUTE` for `$n` to know whether a generic plan is running.
2. Set `plan_cache_mode` when the five-execution heuristic picks the wrong plan for skewed data.
3. Most bad plans come from wrong cardinality; fix statistics before tuning costs.
4. Keep joins at one level under `geqo_threshold`; use `join_collapse_limit = 1` or `MATERIALIZED` CTEs to pin order.
5. Budget memory as `work_mem` times the number of sort/hash nodes times concurrent queries.
6. Fetch large results in batches of hundreds of rows, not one by one.

## Connects To
- **Ch 17**: the statistics behind cardinality and selectivity estimates.
- **Ch 18**: cost formulas for sequential scans and parallel plans.
- **Ch 19**: index access methods the planner chooses between.
