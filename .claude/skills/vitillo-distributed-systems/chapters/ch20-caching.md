# Chapter 20: Caching
*Understanding Distributed Systems, 2nd ed., pages 209–214*

## Core Idea
A cache is a best-effort, disposable buffer of origin responses that pays off only with a high hit ratio. It is an optimization: the origin must survive the cache missing, emptying or going down, at the cost of being slower.

## Frameworks and Mechanisms

### Hit ratio drivers
Fewer cacheable objects, more repeated access to the same objects, and a larger cache all raise the hit ratio. The higher in the call stack the cache sits, the more downstream resources it saves (hence client HTTP caching first).

### Miss handling policies
- **Side cache**: on "object-not-found" the application reads the origin and updates the cache; the application treats it as a key-value store.
- **Inline cache**: the cache fetches from the origin on the application's behalf; the application only talks to the cache (HTTP caching is an example).

### Eviction and expiration
- **Eviction policy** when capacity is reached, e.g. least recently used (LRU).
- **Expiration policy**, e.g. TTL. Longer TTL: higher hit ratio, more stale and inconsistent data.
- **Lazy expiry**: expire on next request rather than immediately. Preferable for resilience: if the origin is down, return the expired object instead of an error.
- TTL is a workaround for cache invalidation, which is very hard: a cached query result would need invalidating whenever any of the possibly thousands of records it touched changes.

### Local (in-process) cache
In-memory hash table or embedded store such as RocksDB.
- Each client's cache is independent, so objects are duplicated: with 1GB per client, the total cache is 1 GB no matter how many clients.
- Clients can see different versions of the same object.
- Origin requests grow with the number of clients. Restarts, new clients, or a suddenly popular object cause a **thundering herd** against the origin.
- **Request coalescing**: at most one outstanding request per client for a given object.

### External cache
A dedicated, usually in-memory caching service (Redis, Memcached, managed on AWS and Azure).
- Scales throughput and size with replication and partitioning (Redis partitions across nodes and replicates each partition leader-follower).
- One version per object (if not replicated), fewer consistency issues; origin requests do not grow with client count.
- Costs: another service to operate, a network hop of latency, and the load only shifts to the cache, which must be scaled out. When rebalancing, move or drop as little as possible; consistent hashing or similar limits shuffling and hit-ratio loss.
- **Outage hazard**: bypassing a down cache can flood an origin not sized for it and cascade. Defend with an in-process cache as backup, and make the origin shed load.

## Key Concepts
- **Hit ratio**: fraction of requests served from cache.
- **Side cache / inline cache**: application-driven versus cache-driven fill.
- **Thundering herd**: a spike of origin requests from empty or cold caches.
- **Request coalescing**: one in-flight fetch per object per client.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Local cache per client example; total stays | 1GB / 1 GB | 211 |
| Coalescing limit | at most one outstanding request per client | 212 |

## Anti-patterns
- **Origin that only survives because of the cache**: not a scalable architecture; an access-pattern change or cache outage takes it down.
- **Falling back straight to the origin when the external cache is down**: cascading failure.
- **Eager expiry that turns an origin outage into errors**: serve stale instead.
- **Rebalancing an external cache with modulo placement**: hit ratio collapses.

## Key Takeaways
1. Size the origin to survive without the cache; treat the cache as speed, not capacity.
2. Serve expired entries when the origin fails.
3. Coalesce concurrent fetches of the same key to blunt thundering herds.
4. Prefer an external cache when many clients duplicate data or overload the origin; back it with a small in-process cache.
5. Use consistent hashing when scaling the cache cluster.

## Connects To
- **Ch 14**: HTTP caching as an inline cache higher in the stack.
- **Ch 16**: consistent hashing for cache partitioning.
- **Ch 19**: the data store the cache fronts.
- **Ch 22**: thundering herd against a control plane on mass restart.
- **Resiliency part of the book**: load shedding at the origin.
