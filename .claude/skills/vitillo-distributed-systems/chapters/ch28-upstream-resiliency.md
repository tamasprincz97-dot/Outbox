# Chapter 28: Upstream resiliency
*Understanding Distributed Systems, 2nd ed., pages 279–291*

## Core Idea
A server cannot control how many requests it receives, so it must protect itself from upstream pressure: shed load locally when at capacity, level load through a queue when clients can wait, rate-limit by global per-key quotas, and design for constant work so the system behaves the same under stress as on average.

## Frameworks and Mechanisms
**Load shedding.** The OS per-port connection queue rejects new connections when full, but under extreme load a server usually crawls to a halt first (memory, threads, sockets, files run out) and response time grows until it is unavailable.
- Detect: a counter of concurrent in-flight requests (increment on arrival, decrement on response) compared with a threshold approximating capacity.
- Act: fail fast with 503 (Service Unavailable).
- Choose what to reject: low-priority requests only, or the oldest first, since those will time out and be retried anyway.
- Limit: rejection is not free (TLS handshake, reading the request), so if load keeps growing the cost of rejecting eventually degrades the server.

**Load leveling.** When clients do not expect a prompt response, put a messaging channel between clients and the service. The channel decouples incoming load from capacity so the service processes at its own pace. Good for short-lived spikes; if the service never catches up, a large backlog builds (Ch 23).
- Neither shedding nor leveling adds capacity; combine them with **autoscaling** that detects the service running hot and scales it out.

**Rate limiting (throttling).** Reject a request when a quota is exceeded: requests or bytes per time interval, per user, API key or IP.
- Respond with 429 (Too Many Requests), details of which quota was exhausted and by how much, optionally a Retry-After header.
- Protects against non-malicious users monopolising the service by mistake and against client bugs that hammer it; enforces pricing tiers (users pay proportionally to usage).
- Only partial DDoS protection: throttled clients can keep sending, and each rejection still costs a TLS connection and reading part of the request to get the key. The only true protection against DDoS is economies of scale: one large shared gateway in front of many services, whose cost is amortised across them.
- **Load shedding vs rate limiting**: shedding decides on the **local** state of a process (its concurrent requests); rate limiting decides on the **global** state (total requests for an API key across all instances), so it needs coordination.

**Single-process rate limiter: sliding window over buckets.**
1. Naive: a doubly-linked list of request timestamps per key, purged of entries older than the window; memory grows with request count. Too expensive.
2. Bucket time into fixed intervals (e.g., 1 minute), each holding a counter; a request increments the bucket its timestamp falls in.
3. A sliding window of the quota's length moves across buckets in real time. Requests in the window = weighted sum of the overlapping buckets' counters, each weighted by its overlap fraction. An approximation; finer buckets (30-second instead of 1-minute) reduce the error.
4. Keep only as many buckets as the window can overlap: 1-minute window over 1-minute buckets overlaps at most 2, so two counters per API key.

**Distributed rate limiter.**
- Needs a shared data store holding the two counters per key. Read-modify-write from several processes loses updates; wrapping it in a transaction is correct but slow, makes the store scale linearly with requests, and makes the store a hard dependency.
- Fixes: use an atomic get-and-increment (or emulate it with compare-and-swap), much faster than transactions; batch bucket updates in memory and flush asynchronously, trading accuracy for far less load on the store.
- If the store is unreachable (CAP: choose availability), keep serving requests based on the last state read rather than rejecting; an application of static stability.

**Constant work.** Multi-modal behaviour (different modes under overload, config changes, faults) triggers rare bugs, conflicts with happy-path mechanisms and invalidates operators' mental models; minimise the number of modes. Simple key-value stores are favoured over relational databases in data planes because hidden query optimizations give relational databases many modes, while key-value stores behave predictably.
- Goal: the worst case equals the average case; do the same work per unit time under high load as under average load. If behaviour varies under stress, it should get better (antifragile), not worse. Antifragile differs from resilient: resilient keeps operating under extreme load, antifragile performs better.
- Example: a control plane holds per-user settings (e.g., rate-limit quotas) for an API gateway data plane. Pushing each change as a separate message makes data-plane work proportional to change count, so a mass change (all quotas changed by a business decision) floods every data-plane instance. Instead, the control plane periodically dumps the settings of all users, changed or not, to a highly available file store (S3, Azure Storage), and data-plane instances periodically read the dump in bulk.
- Extreme form: pre-allocate empty configuration slots for the maximum number of users so propagation work stays the same as users grow and the system can be stress-tested at its permanent shape; fits cellular architectures with a fixed maximum cell size.
- Benefits: reliable and predictable updates, simpler to implement correctly than change-only propagation, self-healing (a corrupted dump is fixed by the next one; a bad global update is reverted by writing a new dump and waiting). Cost: more expensive than doing only the necessary work, often worth it.

**Part IV summary ("cruel math").** As components and operations grow, failures grow; anything that can happen will happen. When a failure mode cannot be designed away (e.g., with constant work), reduce its blast radius and stop cracks propagating between components.

## Key Concepts
- **Load shedding**: rejecting excess requests based on a process's local load.
- **Load leveling**: buffering requests in a messaging channel so the service consumes at its own pace.
- **Rate limiting / throttling**: rejecting requests that exceed a quota tracked across the system.
- **Sliding window**: interval of quota length moved across time buckets, summing weighted counters.
- **Multi-modal behavior**: an application behaving differently under overload, config changes or faults.
- **Constant work pattern**: keeping the work per unit time the same regardless of load or change volume.
- **Antifragile**: a system that performs better, not worse, under stress.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Overload rejection status code | 503 | 280 |
| Example quota per API key | 10 requests per second | 281 |
| Example incoming rate | 12 requests per second | 281 |
| Resulting rejections | 2 requests per second | 281 |
| Quota exceeded status code | 429 | 282 |
| Single-process example quota | 2 requests per minute | 283 |
| Example request timestamp | 12.00.18 | 283 |
| Finer bucket size to reduce error | 30-second | 285 |
| Buckets a 1-minute window overlaps | at most 2 buckets | 285 |
| Memory per API key | two counters per API key | 285 |

## Worked Example
*The quota figures are the book's; the two-bucket weighting arithmetic is worked out here from the book's description.*

Quota 10 requests per second per API key; a key sends on average 12 requests per second; on average 2 requests per second are rejected with 429. Implementation for a per-minute quota: a request at 12.00.18 increments bucket "12.00"; the sliding 1-minute window ending now overlaps the current and previous bucket; count = current counter + previous counter weighted by the fraction of the previous bucket still inside the window; reject if above quota. Across instances, keep the two counters per key in a shared store, update with atomic increments batched in memory, and on store outage keep using the last read values.

## Anti-patterns
- **Treating load shedding as unlimited protection**: rejections still cost TLS and parsing; growth beyond that needs scale-out.
- **Load leveling a service that never catches up**: the backlog grows without bound.
- **Rate limiting as a DDoS defense**: only reduces impact; use a large shared gateway.
- **Transactional read-modify-write per request for distributed counters**: slow, scales linearly with traffic, hard dependency.
- **Failing closed when the rate-limit store is down**: rejecting traffic because of the limiter can damage the business.
- **Per-change propagation from control plane to data plane**: work spikes with change volume; dump everything periodically instead.

## Key Takeaways
1. Track in-flight requests and fail fast with 503 above a capacity threshold; prefer dropping low-priority or oldest requests.
2. Use a queue when callers can wait, and pair it with autoscaling.
3. Return 429 with quota details and Retry-After; implement quotas with a weighted sliding window over two buckets.
4. Distribute counters with atomic increments, batched asynchronous flushes, and fail-open on last-known state.
5. Minimise operational modes; prefer constant work (periodic full dumps, pre-allocated slots) over change-proportional work.

## Connects To
- **Ch 18**: health checks as an earlier upstream protection.
- **Ch 22**: control plane / data plane, static stability, config propagation.
- **Ch 23**: backlogs in messaging channels.
- **Ch 24**: load pressure as a failure cause.
- **Ch 26**: cells with fixed maximum size suit pre-allocated constant work.
- **Ch 27**: the client side of overload: backoff, jitter, circuit breakers.
- **Ch 32**: traces used for resource attribution feed rate limiting and billing.
