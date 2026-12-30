# Chapter 15: Content delivery networks
*Understanding Distributed Systems, 2nd ed., pages 169–172*

## Core Idea
A CDN is an overlay network of geographically distributed caching reverse proxies. Its main value is the network substrate, not the cache: it routes around the latency and congestion blindness of the public internet.

## Frameworks and Mechanisms

### Request flow
Clients hit URLs that resolve to CDN servers. On a miss, the CDN server fetches from the origin using the original URL, caches the response, and returns it. Examples: AWS CloudFront, Akamai.

### Overlay network
- The internet's core routing protocol, BGP, costs paths by hop count, not by latency or congestion.
- Distance alone costs: a client on the other side of the world sees over 100 ms of response time from network latency (speed of light), plus a higher error rate over long public paths.
- Techniques the overlay uses:
  - **Clusters in many locations**, close to clients.
  - **Global DNS load balancing**: a DNS extension that infers client location from its IP and returns the closest clusters, also weighing congestion and cluster health.
  - **Servers at internet exchange points** where ISPs meet, so nearly the whole origin-to-client path runs on CDN links and the hops at both ends are short.
  - **Routing on live health data**: paths chosen for low latency and congestion.
  - **TCP optimizations**: pools of persistent connections between servers (no setup cost), optimal TCP window sizes for bandwidth.
- Works for uncacheable dynamic resources too: the CDN becomes the application's frontend and shields it from DDoS attacks.

### Caching layers
- **Edge clusters** at many locations form the top layer.
- Trade-off: more edge clusters serve more dispersed clients but lower the cache hit ratio, which raises origin load.
- Mitigation: one or more **intermediary caching clusters** in fewer locations that hold a larger fraction of the content; misses at the edge go there over the overlay instead of to the origin.
- **Within a cluster** content is partitioned across servers, because no single server can hold everything.

## Key Concepts
- **Overlay network**: a network built on top of the internet with its own routing.
- **Cache hit ratio**: likelihood of finding an object in the cache.
- **Global DNS load balancing**: location- and health-aware DNS resolution to the nearest cluster.
- **Internet exchange point**: where ISPs interconnect; prime CDN placement.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Response time from latency alone for a client across the world | over 100 ms | 170 |

## Anti-patterns
- **Treating a CDN as only a cache**: misses the routing and TCP gains that also speed up dynamic, uncacheable traffic.
- **Maximizing edge clusters without a middle tier**: hit ratio drops and origin load rises.

## Key Takeaways
1. Use a CDN for dynamic traffic as well as static: the overlay cuts round trips and absorbs DDoS.
2. When edge hit ratio falls, add an intermediary caching tier rather than more origin capacity.
3. Expect a CDN cluster to partition content; capacity per server is the limit.
4. Count physical distance in latency budgets: cross-world calls cost over 100 ms before any server work.

## Connects To
- **Ch 14**: a CDN is a managed set of reverse proxies.
- **Ch 16**: content partitioning inside a CDN cluster.
- **Ch 18**: global DNS load balancing is the one practical use of DNS load balancing.
- **Ch 20**: hit ratio drivers and cache policies.
