# Chapter 18: Network load balancing
*Understanding Distributed Systems, 2nd ed., pages 187–197*

## Core Idea
A stateless service scales out by putting a pool of servers behind a load balancer, which also raises availability by removing faulty servers. The balancer can work at DNS, transport (L4) or application (L7) level, or be pushed into clients as sidecars; each trades throughput, features and operational cost.

## Frameworks and Mechanisms

### Why it works
State lives in dedicated services (database, file store), so app servers are interchangeable. Rule of thumb: keep applications stateless and push state to services built by teams experienced at it. Scaling stateful services needs replication and coordination, which adds complexity and can bottleneck.

### Theoretical availability of a pool
`availability = 1 − product of the servers' failure rates`. Two servers at 99% give `1 − (0.01 · 0.01) = 0.9999`: the nines of independent servers add up; linear servers buy exponential availability. Only theoretical: failed servers are not removed immediately, failures are not always independent, and the survivors may degrade under the shifted load.

### Load balancing algorithms
Round-robin, consistent hashing, or load-aware.
- **Delayed load metrics oscillate**: a new server reporting load 0 gets hammered until the next sample, then reports overload and gets nothing; it alternates between very busy and idle.
- Random assignment without load data distributes better than stale load data.
- **Power of two random choices**: pick two servers at random, send to the less loaded. Combines load metrics with randomness and works well in practice.

### Service discovery
- Static config file of IPs: painful to keep current.
- Coordination service (etcd, Zookeeper): servers register with a TTL; unregister or TTL expiry removes them. Dynamic add and remove is what autoscaling builds on.

### Health checks
- **Passive**: the balancer observes live traffic; unreachable, timed out, or non-retriable status (e.g., 503) takes the server out.
- **Active**: the balancer polls a health endpoint; 200 means can serve, 5xx means overloaded, a timeout counts as an error. The handler can just return 200 (degraded servers time out anyway) or compare local metrics (CPU, free memory, concurrent requests) to thresholds.
- **Danger**: a bad threshold or bug fails every server and a naive balancer empties the pool. A smart balancer notices a large fraction unhealthy, treats the checks as unreliable and ignores them.
- **Zero-downtime deploys**: a rolling set of servers report unavailable, in-flight requests drain, then they restart on the new version.

### Watchdog
A background thread monitors a health metric (e.g., free physical memory). When it breaches a threshold for some time, the watchdog crashes or restarts the server. Lets a system self-heal from rare degraded modes (slow memory leak leading to swapping) without bespoke recovery logic, and buys operators time for root cause. Test and monitor it: a bug restarts servers continuously. Strong against gray failures.

### Implementations
- **DNS load balancing**: list server IPs in the DNS record (round-robin DNS). Not failure resilient: DNS keeps serving a dead IP, and fixes propagate slowly because records are cached. Used in practice only for global DNS load balancing across regions.
- **Transport layer (L4)**: NICs mapped to virtual IPs (VIPs), each with a server pool; clients see only the VIP. Per new TCP connection the balancer picks a server, then shuffles packets for that connection. The connection tuple (source IP/port, destination IP/port) is hashed, e.g. with consistent hashing, to limit disruption when the pool changes. Packets are address-translated (NAT) in both directions. **Direct server return** lets servers answer clients directly, since outbound volume is larger. Scale the balancer out with **Anycast plus ECMP**: instances announce the same Anycast VIP with identical BGP weight; routers use equal-cost multi-path routing (consistent hashing) so a connection's packets reach the same instance. Very fast, but blind to content: no TLS termination. Managed: AWS Network Load Balancer, Azure Load Balancer.
- **Application layer (L7)**: an HTTP reverse proxy with two TCP connections (client to balancer, balancer to server). It demultiplexes individual HTTP requests on a shared connection, which matters with HTTP/2 multiplexed streams of unequal cost. Can rate-limit on headers, terminate TLS, and do **sticky sessions** (cookie mapped to a server via consistent hashing, so servers cache session data in memory). Sticky sessions can create hotspots. Lower throughput than L4, so put L7 behind L4; L4 better absorbs DDoS such as SYN floods.
- **Sidecar / service mesh**: for internal clients, proxy all of a client's traffic through a co-located process acting as an L7 balancer that can also rate-limit, authenticate and monitor. Removes the dedicated balancer (a single point of failure to scale and run) but needs a control plane to manage the sidecars. Common sidecars: NGINX, HAProxy, Envoy.

## Key Concepts
- **VIP**: virtual IP exposed by the balancer, backed by a pool.
- **Direct server return**: responses bypass the balancer.
- **Anycast / ECMP**: shared IP across instances, equal-cost path hashing.
- **Sticky session**: requests of one logical session pinned to one server.
- **Gray failure**: a degraded but not dead server; the watchdog's target.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Per-server availability in example | 99% | 188 |
| Pool of two, theoretical availability | 99.99% | 188 |
| Formula | 1 −(0.01 ⋅0.01) = 0.9999 | 188 |
| Passive check trigger status example | 503 | 190 |
| Active check healthy / overloaded | 200 (OK) / 5xx | 190 |

## Anti-patterns
- **Balancing on cached load metrics alone**: oscillation; use two random choices.
- **Health checks that can fail everywhere at once**: can empty the pool; fail open when most servers look unhealthy.
- **DNS as a failover balancer**: cached records keep sending traffic to dead servers.
- **Untested watchdog**: continuous restarts.
- **Sticky sessions for uneven workloads**: hotspots.

## Key Takeaways
1. Keep services stateless so a balancer can scale and heal them.
2. Use power of two random choices when load data is delayed.
3. Make the balancer fail open when health checks condemn most of the pool.
4. Add a watchdog that restarts servers stuck in rare degraded states.
5. Layer L7 behind L4; use sidecars internally when you can afford the control plane.

## Connects To
- **Ch 15**: global DNS load balancing.
- **Ch 16**: consistent hashing for connection and session assignment.
- **Ch 22**: sidecars need a control plane; availability products of hard dependencies.
- **Ch 19**: read replicas behind a load balancer.
