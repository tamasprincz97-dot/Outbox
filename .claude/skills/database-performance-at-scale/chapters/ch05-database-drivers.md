# Chapter 5: Database Drivers
*Database Performance at Scale, pages 98–128*

## Core Idea
Drivers generate the traffic and its concurrency, so cluster health depends on how they time out, retry, page, route and pace requests; a driver that cooperates with the servers (shares timeouts, reads load signals, backs off) maximizes goodput, not raw throughput.

## Frameworks and Mechanisms

### Protocols and clients
Databases expose a protocol: PostgreSQL has its own binary format over TCP/IP, DynamoDB builds on HTTP (more verbose but more versatile), others use gRPC. Clients are the most numerous and most heterogeneous actors: local network or a distant Wi-Fi hotspot, microcontrollers with 1MiB of RAM or 128-core bare metal.

### Workload types (OLTP vs OLAP)
- **Interactive (OLTP)**: wants latency guarantees; a timely error beats a late correct answer. Concurrency is unbounded and outside the database's control (browser game: users leave after a few hundred milliseconds). The database may have to refuse some clients.
- **Batch (OLAP)**: per-request latency does not matter; steady progress with an error rate ideally of zero does. Example: a Spark job over terabytes on a few connections. Concurrency is predictable, so the database can apply **backpressure** (delay responses a little) and the job just slows to the database's pace.
- **Mixed**: trust the usual pattern, expect change.

### Throughput vs goodput
Goodput = useful data moved, excluding errors and redundant retries. A node that answers every request with an error shows stable throughput and zero value. Measure it: total throughput minus throughput spent sending errors.

### Load shedding (server-side overload protection)
Ignore "risky" requests or fail them early; most useful against unbounded interactive concurrency. Educated guesses:
- Shed if X requests are already in flight (X = estimated node maximum).
- Refuse if the request's estimated memory exceeds what is available now.
- Refuse with a probability once Y requests are in flight (Y = a percentage of the maximum), rising to 100 percent at a threshold.
- Refuse if the estimated execution time says it will time out anyway.
Shedding pays when dropping some requests lets more finish in time. Clients help by declaring how long a request stays valid (in high-frequency trading, more than a couple of milliseconds is as good as failed).

### Timeouts: client-side vs server-side
- **Client-side timeout**: the driver alone decides a response will not come (recipient dead or busy, network failure, stuck packets, bugs). Without it, one failed request holds a resource forever. The server may still be working and later send a stale response: **drivers must handle stray, expired responses correctly.**
- **Server-side timeout**: the node stops processing an expired request, frees resources for requests that can still succeed, and returns a "took too long" error. The driver should then ease pressure on that node or retry on one without recent timeouts.
- **Rule of thumb**: a server-side timeout must exist and be **strictly shorter** than the client-side one, with a margin for client/server clock skew and network latency. This keeps late responses from arriving at all (see the Worked Example for what a late response can do).

### Contextual awareness
- **Topology**: DynamoDB hides it behind one endpoint and balances, protects and retries itself. ScyllaDB, Cassandra and ArangoDB leave to the driver: connections per node, speculative retries, closing suspect connections. Topology comes by periodic fetch, server events, or both.
- **Schema caching**: lets the driver validate before sending; a stale cache makes queries fail "for no apparent reason". Refresh only as often as needed so metadata traffic never hurts users; tolerate clients with outdated schemas.
- **Load signals**: per-connection latency (average, 99th percentile, recent maximum); server cache state (full, warm, hot items); overload errors, timeout frequency, error rate, goodput per server. On overload symptoms, cut concurrency, retries and speculative requests.

### Request caching: prepared statements
Unprepared statement lifecycle: build query string, pack into a frame, send, server parses the header, parses the string, validates, decides the operation type, then executes. Parsing on every request adds up: 100 million operations at 50 microseconds of parsing each is over an hour of CPU time. Most traffic follows a few patterns (`INSERT INTO my_table(id, descr) VALUES (?, ?)`). Preparing it makes the server parse it once, keep an internal representation in memory and return an identifier (a 128-bit UUID in ScyllaDB). Later executions send only the identifier plus the values; **binding** the values replaces running the CQL parser, a significant speedup.

Cost: each prepared statement occupies server memory in a small cache. Preparing many one-off statements evicts the hot ones, and a naive LRU is vulnerable to this. Better eviction policies for unknown usage patterns:
- **LFU**: counts uses in a time window and keeps frequently used items.
- **LRU with two pools**: a probationary pool for new entries and a larger main pool for frequently used ones; one-off entries evict only from the probationary pool, which prevents thrashing.
Drivers and ORMs must not prepare too eagerly, especially automatically.

### Query locality and routing
- Clients declare a local datacenter; drivers send to nearby nodes when consistency allows (less transit time, fewer middlemen and failure points).
- **Naive client**: sends to any node (coordinator), which hashes the key, finds the owners and forwards the request: an extra hop.
- **Token-aware client** (token = hash value in Cassandra terms): each Cassandra/ScyllaDB table has a partitioner (hash function; default murmur3, a 64-bit hash, well distributed and cheap). The driver computes the token locally and sends to the owning node, saving at least one network round trip plus coordinator CPU.
- **Shard-aware client** (ScyllaDB): opens a separate connection per core of each node and sends straight to the owning CPU core; saves bandwidth and is friendly to CPU caches.

### Retries
**Error categories** (decide whether a retry makes sense at all):
1. Timeouts: read, write.
2. Temporary errors: node overload, dead target node, temporary schema mismatch.
3. Permanent errors: bad syntax, authentication error, insufficient permissions. Never retry these; it only wastes bandwidth and server resources.

**Idempotence**: an idempotent request applied multiple times gives the same result as applying it once. It matters because after a timeout or a dropped connection the driver cannot know if the server applied the request. Non-idempotent example: withdraw $100. Usually safe to retry:
1. Read-only requests.
2. Some compare-and-set conditionals ("bump by 1 if the value is 42"), but only if the value is never decremented. Counter-example: value 42; CAS sent and retried, then a decrement; arrivals CAS (43), decrement (42), retried CAS (43): the retry undid the decrement.
3. Requests with unique timestamps (wall clock or logical clock): the retry carries the original timestamp, so it only overwrites data with that timestamp, never newer data written in between.
Content analysis cannot reliably prove idempotence, so expose an explicit `set_idempotent()` in the driver API and retry only marked requests.

**Retry policy choices** (a retry policy's sole job is to analyze a failed query and return one of these decisions):
- **Do not retry**: the correct choice when the driver cannot tell whether the request failed or just timed out, for permanent errors, and under overload (it stops the loop of overload, refusals, more retries, more overload).
- **Retry on the same node**: good for timeouts of idempotent requests; the same node can probably resolve conflicts faster.
- **Retry on a different node**: when the previous node showed overload or a temporary I/O error.
- **Retry after a delay (backoff)**: when the whole cluster shows overload (high CPU, higher latency). Even a failed retry costs network, CPU and memory.
  - Constant: a fixed wait.
  - Linear: 1 s, then 2 s, and so on.
  - Exponential (the most common): multiply the delay by a constant, usually 2. The retry rate, and the pressure on the cluster, drops exponentially.

### Paging
Pages give the driver lower-latency chunks and the server smaller queries (cache, prioritization, memory). Interfaces: random access ("page 16") or forward-only; size in records, bytes, or fixed. **Readahead** (speculative prefetch) helps large consecutive reads and hurts small random ones, and unneeded pages distort metrics. Check for every driver:
1. Is a read paged or unpaged by default?
2. Default page size; configurable; units (bytes or records)?
3. Is readahead on by default; can it be turned off?
4. Can readahead be tuned (how many pages; when to start, for example after three consecutive reads)?
One unpaged response can be too big for both server and client; too-small pages add overhead (reading a billion records with a default page size of "1 row"). Be explicit.

### Concurrency
High concurrency is the only way to use a database fully, but it is not a silver bullet: too much overloads the system and ruins latency for other users (Ch 1, Ch 2).
- **Hardware**: an HDD had an effective concurrency of 1 (one actuator arm). SSDs read many offsets at once and cannot reach their rated speed without concurrent requests; with NVMe and Intel Optane, concurrency is a major benchmarking factor. NICs have multiple queues with receive-side scaling (RSS), with throughput measured in Tbps. io_uring (Linux) provides async I/O; some drivers already use it.
- **Software**: OS thread pools scale only so far; userspace "green threads" plus async I/O send thousands of requests in parallel without blocking the CPU. In Seastar (C++, future-promise) a green thread is a fiber of chained futures or C++ coroutines. Drivers should be async from day one.

### Selecting a driver
There is a lot of choice (PostgreSQL's docs list six drivers for C/C++ alone), from the vendor, other companies or individual contributors.
1. Clear, concise docs with working examples (worth more than front-page benchmarks).
2. Active maintenance: releases, bug and security fixes.
3. Async API: async used synchronously is easy, the reverse is not.
4. Test coverage: a driver bug can corrupt persisted data or overload a node through broken balancing or retries.
5. Database-specific optimizations: it gathers cluster context and cooperates.

## Key Concepts
- **Driver**: a language-level library over the wire protocol that handles connections, parsing, validation, handshakes, auth, timeouts and retries.
- **Stream ID** (CQL, Cassandra/ScyllaDB): per-connection request ID, a 16-bit integer with the first bit reserved, so 32768 in-flight requests per connection; drivers must reuse IDs.
- **Concurrency (book's definition)**: the number of operations performed at the same point in time.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Client spread | 1MiB of random access memory / 128-core bare metal machines | 98 |
| Interactive users tolerate waits up to | a few hundred milliseconds | 101 |
| HFT request validity | more than a couple of milliseconds | 104 |
| CQL stream IDs per connection | 32768 | 106 |
| Parsing cost example | 50 microseconds | 110 |
| Total for 100M unprepared ops | over an hour of CPU time | 110 |
| Prepared statement ID (ScyllaDB) | 128-bit UUID | 111 |
| murmur3 hash width | 64-bit hash value | 114 |
| HDD effective concurrency | effective concurrency of 1 | 123 |
| C/C++ drivers in PostgreSQL docs | six drivers | 126 |
| Linear backoff example | one second before the first attempt, two seconds before the second | 121 |
| Exponential backoff factor | Usually it just doubles | 121 |
| Readahead trigger example | at least three consecutive read requests | 122 |
| Too-fine paging example | default page size of "1 row" | 122 |

## Worked Example
**The CQL Python driver stream-ID bug (PYTHON-1286).** On a client-side timeout the driver treated the expired request's stream ID as immediately free to reuse. That holds if the server died, not if processing just ran long. The late response then arrived after a new request had taken the same ID, and the driver matched it to the new request. At best the data failed validation; at worst it looked valid while belonging to a different request (the kind of bug that lets people into other people's bank accounts). Conclusion: a server-side timeout strictly shorter than the client one removes late responses at the root, and a driver must never reuse an ID until it knows no response can still arrive.

## Anti-patterns
- **Client timeout without a shorter server timeout**: wasted server work and late responses (the bug above).
- **Retrying permanent errors, or non-idempotent requests after a timeout** (the $100 withdrawal applied twice).
- **Immediate retries under overload**: feed the refusal, retry, more load spiral.
- **ORM auto-prepare of every statement**: evicts hot entries from the server's small statement cache.
- **Implicit paging defaults**: huge unpaged responses, row-by-row pages, readahead on random reads.

## Key Takeaways
1. Measure goodput (total minus error throughput), not throughput.
2. Server timeout < client timeout, always, with a margin for skew and latency.
3. Retry only explicitly idempotent requests; under cluster-wide overload, back off exponentially or do not retry.

## Connects To
- **Ch 3**: the future-promise model and async I/O behind driver concurrency.
- **Ch 6**: UDF determinism builds on idempotence.
- **Ch 7**: remote-DC driver routing hurts latency; AZ-local routing saves cost.
- **Ch 8**: local-DC awareness, client-side load balancing.
