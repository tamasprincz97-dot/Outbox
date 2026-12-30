# Chapter 14: HTTP caching
*Understanding Distributed Systems, 2nd ed., pages 157–167*

## Core Idea
Scale starts with three orthogonal patterns: functional decomposition, partitioning and replication. The cheapest first step is to let clients cache static resources with HTTP headers, then move that cache server side with a reverse proxy, because the read path dwarfs the write path.

## Frameworks and Mechanisms

### Part III framing: scale up versus scale out
- **Scale up**: more cores, disks (RAID), NICs, SSDs for random access latency, memory against page faults. Works only if the application can use the hardware (more cores do nothing for a single-threaded app), and ends at a hard physical limit.
- **Scale out**: distribute across nodes. More complex, pays off long term. First move in the running example: put the database on its own machine so server and database stop competing for resources.
- **The three patterns** used throughout Part III, combinable:
  - **Functional decomposition**: split into components with one well-defined responsibility each.
  - **Partitioning**: split data into partitions spread over nodes.
  - **Replication** (horizontal scaling): copy functionality or data across nodes.

### Client-side HTTP caching
- Applies only to safe methods that do not change server state (GET, HEAD).
- First access: the local cache misses, fetches from the origin. The server marks the resource cacheable with `Cache-Control` (TTL) and `ETag` (version id). The cache stores it. The `Age` header holds the seconds the object has been in a cache.
- Later access while **fresh**: served locally, no network call. Reads are therefore not strongly consistent: the server may have changed the resource meanwhile.
- Access when **stale**: the cache sends a conditional GET (`If-None-Match` with the stale ETag). The server returns the new version, or `304 Not Modified`.
- Client caching is an instance of the replication pattern.

### Immutable static resources
- Make static resources immutable and cache them "forever" (the HTTP maximum is a year). To change one, publish it under a new URL so clients must fetch it.
- Bonus: atomic multi-resource updates. A new HTML index references new JS/CSS bundle URLs, so a client sees the old site or the new one, never a mix.

### CQRS view of caching
Treat the read path (GET) differently from the write path (POST, PUT, DELETE) because reads are expected to outnumber writes by orders of magnitude. That split is Command Query Responsibility Segregation (CQRS), itself a case of functional decomposition.

### Reverse proxy
- A server-side proxy that intercepts all client traffic and is indistinguishable from the server, so clients do not know an intermediary exists.
- As a shared cache it cuts origin load far more than any client cache.
- Other uses as a middleman: authenticate requests, compress responses, rate-limit by IP or user, load-balance across servers.
- NGINX and HAProxy are common choices; many of these uses are commoditized by managed services, which is why the next step is a CDN instead of a self-built server-side cache.

## Key Concepts
- **Static resource**: data that usually does not change between requests (JS, CSS); cacheable.
- **Dynamic resource**: generated per request (a user's profile JSON).
- **Fresh / stale**: within or past the TTL from `Cache-Control`.
- **ETag**: version identifier used in conditional requests.
- **Conditional request**: `If-None-Match` revalidation that can end in `304 Not Modified`.
- **Reverse proxy**: transparent server-side intermediary.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Share of people online in 1996 | 1% | 157 |
| Share of people online today | over 65% | 157 |
| Maximum cache lifetime for an immutable resource | a maximum length of a year | 165 |
| Revalidation reply when unchanged | 304 Not Modified | 165 |

## Anti-patterns
- **Scaling up as the long-term plan**: hits a hard physical limit; extra hardware is useless if the app cannot use it.
- **Mutating a static resource in place**: clients keep stale copies until TTL; change the URL instead.
- **Assuming cached reads are current**: a fresh entry can still be outdated on the server.

## Key Takeaways
1. Before adding servers, push static resources to client caches with `Cache-Control` and `ETag`.
2. Version static asset URLs and cache them for the maximum; let the index file switch versions atomically.
3. Accept that HTTP caching gives up strong read consistency; decide that explicitly.
4. Put a shared cache (reverse proxy, or better a managed CDN) in front of the origin.
5. Classify every scaling move as decomposition, partitioning or replication.

## Connects To
- **Ch 15**: a CDN is a managed, geographically distributed set of reverse proxies.
- **Ch 18**: reverse proxies as L7 load balancers.
- **Ch 20**: general caching policies; HTTP caching is an inline cache.
- **Ch 22**: CQRS reappears in the file-store buffer between control and data planes.
