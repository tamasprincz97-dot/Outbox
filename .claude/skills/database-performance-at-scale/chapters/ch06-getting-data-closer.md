# Chapter 6: Getting Data Closer
*Database Performance at Scale, pages 129–149*

## Core Idea
Move computation to the data (user-defined functions and especially aggregates) when it shrinks what crosses the network or can be computed once for many users, and move data toward users (edge, with CRDTs for coordination-free convergence) when distance dominates latency; both cost server resources, safety and predictability.

## Frameworks and Mechanisms

### Databases as compute engines
Data locality is the holy grail: the less data moves, the more time goes to useful work and the lower the bandwidth cost (including ingress/egress charges). Database nodes usually have lots of RAM, fast I/O and strong CPUs. Naming used here: "functions" are scalar functions, "aggregates" are aggregate functions; a "procedure" is a function with side effects and no result.

**Four UDF strategies** (flexibility, developer experience and security risk all rise down the list):
1. Hardcoded native functions, composable but not extensible (cast, concat, hash).
2. A vendor-locked custom scripting language.
3. One general-purpose embeddable language (Lisp, Lua, ChaiScript, Squirrel, WebAssembly).
4. A variety of pluggable embeddable languages (Apache Cassandra: Java, its native language, JavaScript, and pluggable backends). The most flexible, and the one most likely to earn its own CVE (Cassandra UDF example: CVE-2021-44521).

**When to push computation to the server** (otherwise computing client-side scales best, because the cluster is not loaded):
- The server can cache the result and serve it to tens of thousands of users who ask for the same thing.
- Results are much smaller than inputs (for example returning only text lengths).
- Housekeeping, such as deleting data older than a week, without shipping rows to clients.
- The CPU instruction cache stays hot with the per-row opcodes.
- The computation needs server-held secrets (cryptographic private keys).
- Raw data cannot legally leave (GDPR); return encrypted or obfuscated results.
Scalar functions in row-oriented (SQL) databases are usually invoked once per row.

### Determinism
Idempotence enables speculative requests, so make UDFs deterministic: output depends only on the arguments. `now()` is the classic non-deterministic function. Pass timestamps and random seeds as parameters instead of reading clocks or runtime entropy, and mark the function deterministic if possible.

### UDF latency risks
Embedded languages are usually Turing-complete; an undetected infinite loop works as a denial of service, and even well-meant code can burn CPU and memory. Treat every UDF as a potential **noisy neighbor** and limit its resources as much as possible:
- Often a hard limit on memory and CPU time is enough.
- Otherwise use finer tools: split execution into small time slices, or assign priorities to UDFs.
- Metering example: Wasmtime **fuel**, a synthetic unit tracking how fast an instance uses resources. When fuel runs out, the runtime either refills it and continues, or treats the quota as reached and terminates the task (details below).

### JIT
Interpreted (Lua) or bytecode (WebAssembly) UDFs can be JIT-compiled to machine code. It is not free: a UDF that runs in under a millisecond can trigger recompilation with a CPU and memory spike and a multi-millisecond stall, which shows up as tail latency. Enable or disable JIT deliberately.

### User-defined aggregates (UDA)
The main payoff of UDFs. Example: 1TB of rows summed by a thousand users client-side means a petabyte over the network and the same expensive computation a thousand times. Server-side (and cached) it runs once. Built-in aggregates (COUNT, MAX, MIN, SUM, AVG, GROUP BY) are native, optimized and secure: prefer them, and reach for UDAs only for what they cannot express.

**Components**:
- **Initial value**: COUNT starts at 0; AVG starts at (count 0, sum 0).
- **State transition function**: called per value, returns the new state (COUNT: +1; AVG: add to sum, +1 to count).
- **Final function** (optional; identity when absent): turns the state into the result (AVG: sum/count, guarding against division by zero).
- **Reduce function** (optional, matters for distributed databases): combines two partial states into one, so the aggregate can run on many nodes concurrently, map-reduce style, with massive gains. For AVG with state (n, s): (n1, s1) + (n2, s2) → (n1+n2, s1+s2). Not always possible: if the state transition function is not commutative, distributing partial computations may give a wrong result.

UDA support is not standardized. PostgreSQL also supports "moving" aggregates through `msfunc`, `minvfunc`, `mstype` and `minitcond`.

**Distributed UDA (ScyllaDB `REDUCEFUNC`)**: (1) split the domain and have several servers aggregate their parts, (2) combine partial states with the reduce function, (3) return the final result. This can cut execution time by orders of magnitude compared with one large query on a single server. A custom aggregate with a reduce function may beat a built-in that lacks one; ScyllaDB's built-ins have reduce functions, other databases may not.

### WebAssembly for UDFs
Wasm is a binary executable format built for embedding. The name is a misnomer: it is a general-purpose language that has become the default choice for embedding. Open source with a thriving community, portable, sandboxed by default, close to native CPU speed. Runtimes: Wasmtime (Rust, fast and secure, backed by the Bytecode Alliance), Wasmer.io (Rust; maintains the WAPM package manager), WasmEdge (C++, edge-focused), V8 (Google's JavaScript runtime with Wasm support). The spec still changes quickly.

**Wasmtime fuel**: each execution unit gets a fuel budget; each bytecode instruction costs one unit (some flow-control instructions such as branches excluded). When it runs out, the unit yields and is either terminated or refuelled and resumed. Combined with Wasmtime's optional async interface, this bounds both total CPU time per call and how often a call yields the CPU, which keeps latency low and predictable. Portability also makes Wasm a way to ship computation closer to users.

### Edge computing
Here "edge" means servers closer to users (a local datacenter in Warsaw instead of a cloud region in Frankfurt), not IoT devices. Shorter physical distance means lower latency, but a cluster spread over many locations pays for it:
- Cloud vendors charge for cross-region traffic, so moving large data between regions is costly.
- Customer-grade latency between North America and Europe is hundreds of milliseconds (unless you pay for Hibernia Express, sub-60ms), and nodes fall out of sync easily.
- Distributed consensus needs at least two round trips, so a few round trips can exceed the one-second comfort zone.
- Packet loss is much more frequent across regions, which disturbs failure detection.
Drivers for edge-friendly databases must pick the closest region whenever possible to minimize latency and the chance of failure.

### CRDTs (conflict-free replicated data types)
Properties: replicas accept updates independently without coordination; an algorithm resolves concurrent conflicting writes automatically; replicas may differ but are guaranteed to converge. They pair naturally with edge deployments.
- **G-Counter**: one counter per node; merge = element-wise max; value = sum.
- **PN-Counter**: two G-Counters (increments, decrements); value = positive minus negative.
- **G-Set**: grow-only set, merge = union. G-Map: entries can never be removed.
- **LWW-Set/Map**: an "added" G-Set and a "removed" G-Set with timestamps; an element exists if its add timestamp is later than its remove timestamp, or it was never removed.
Cassandra and ScyllaDB use last-write-wins conflict resolution, and their counters are based on the PN-Counter idea.

## Key Concepts
- **Data locality**: processing data where it is stored to avoid moving it.
- **Scalar UDF**: a user function invoked per row, returning one value.
- **Procedure**: a UDF with side effects and no return value.
- **Deterministic function**: its output depends only on its arguments.
- **Fuel (Wasmtime)**: an instruction budget that forces a running function to yield or stop.
- **Reduce function**: merges two partial aggregate states, which lets an aggregate run in parallel.
- **CRDT**: a replicated structure that converges without coordination.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Housekeeping example | deleting data older than a week | 131 |
| JIT risk | less than a millisecond to run | 134 |
| add_inverse(5, 7) | 0.34285714285 | 134 |
| Client-side aggregation example | 1TB worth of database rows | 137 |
| Traffic for a thousand users | a petabyte of data | 137 |
| alternative_avg over (3), (5), (9) | 5.666666666666667 | 141 |
| Wasmtime fuel cost | one unit of fuel on each WebAssembly bytecode instruction | 146 |
| Submarine link (Hibernia Express) | sub-60ms latency | 147 |
| North America–Europe latency | hundreds of milliseconds | 147 |
| Round trips for distributed consensus | at least two | 147 |
| Latency comfort zone | one second | 147 |

## Diagnostics and Procedures
**UDF best practices**
1. Compare query latency with the UDF against computing client-side.
2. Test scaling: watch server CPU with thousands of users requesting the computation.
3. Optimize and benchmark the UDF itself; it runs on the fast path.
4. Handle errors and edge cases so the UDF cannot disrupt the database.
5. Prefer built-in functions.
6. Keep UDFs small and modular; document them.

**UDA best practices**
1. Use built-in aggregates if they can express it, or benchmark the custom one against them.
2. Check whether the database can distribute the UDA (reduce function) or cache its intermediate results.
3. Load-test before production.
4. Measure cluster-wide impact: aggregates cost like full table scans and must not break other workloads' quality of service.

## Worked Example
Custom AVG in PostgreSQL. State `integer[]` = {sum, count}, `initcond = '{0, 0}'`.
```sql
CREATE FUNCTION accumulate(integer[], integer) RETURNS integer[]
  AS 'select array[$1[1] + $2, $1[2] + 1];' LANGUAGE SQL IMMUTABLE RETURNS NULL ON NULL INPUT;
CREATE FUNCTION divide(integer[]) RETURNS float8
  AS 'select case when $1[2]=0 then 0 else $1[1]::float/$1[2] end;' LANGUAGE SQL IMMUTABLE RETURNS NULL ON NULL INPUT;
CREATE AGGREGATE alternative_avg(integer)
  (sfunc = accumulate, stype = integer[], finalfunc = divide, initcond = '{0, 0}');
```
Over rows 3, 5, 9: built-in `AVG` gives 5.6666666666666667 and `alternative_avg` gives 5.666666666666667. The ScyllaDB version is the same in Lua with `tuple<bigint, int>` state plus `REDUCEFUNC reduce` (element-wise sum of two states), which lets it run across nodes. In production, use the built-in.

Counter-example for offloading: Cassandra's Java `add_inverse(val1, val2)` (1/val1 + 1/val2; the null handling, `RETURNS NULL ON NULL INPUT` or `CALLED ON NULL INPUT`, must be declared; a zero argument returns NaN, a valid choice because Cassandra's type system already handles NaN, as it does positive and negative infinity) is too cheap to be worth running server-side, where a sandboxed UDF runtime may have to be initialized first.

## Anti-patterns
- **Offloading trivial scalar functions**: runtime initialization costs more than client-side math.
- **Non-deterministic UDFs** (`now()`, internal randomness): break safe speculative execution.
- **Unbounded user code**: infinite loops or heavy UDFs act as a DoS on shared nodes.
- **JIT left on by default**: recompilation spikes show up in tail latency.
- **Reimplementing built-in aggregates** in production.
- **Running aggregates without checking cluster-wide impact**: they cost like full scans.

## Key Takeaways
1. Push work to the server when it shrinks the result, is shared across users, needs server-side secrets, or keeps regulated data in place.
2. Make UDFs deterministic: pass time and seeds in as arguments.
3. Bound UDF execution (fuel, yields) and decide on JIT explicitly.
4. Prefer built-in aggregates; for custom ones, supply a reduce function so they can be distributed.
5. At the edge, route to the closest region and expect eventual consistency (CRDT/LWW semantics).

## Connects To
- **Ch 5**: idempotence and speculative retries; drivers picking the closest region.
- **Ch 7**: infrastructure and deployment models, the next step after using database capabilities.
- **Ch 8**: multi-region replication and latency to users.
