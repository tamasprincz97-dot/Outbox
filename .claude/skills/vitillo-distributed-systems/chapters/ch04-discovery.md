# Chapter 4: Discovery
*Understanding Distributed Systems, 2nd ed., pages 49–52*

## Core Idea
DNS is a distributed, hierarchical and eventually consistent key-value store that maps names to IP addresses. Caching at every level makes it fast. The cost is a TTL trade-off and a risk that DNS becomes a single point of failure. Serving stale entries when the name server is down, which is static stability, would make it far more robust.

## Frameworks and Mechanisms

**DNS resolution (for example `www.example.com` in a browser).**
1. The browser checks its local cache. On a miss, it sends the query to a **DNS resolver**, usually run by the ISP.
2. The resolver resolves the name **iteratively** for its clients. It checks its own cache, and on a miss it asks a **root name server**.
3. The root name server maps the top-level domain (`.com`) to the TLD name server.
4. The resolver asks the **TLD name server** about `example.com`.
5. The TLD server returns the **authoritative name server** for the domain.
6. The resolver asks the authoritative server for `www.example.com` and gets the IP address. A delegated subdomain (`news.example.com`) costs one more request to the subdomain's name server.

In the worst case this takes several round trips. The only address a resolver needs to start is that of a root name server. Browser, OS and resolver all cache, because the mapping changes rarely and the name servers could not handle the global load otherwise.

**Transport.** The original DNS sends plain text, mostly over UDP for efficiency. Anyone watching can snoop on it, so the industry has mostly moved to secure options such as DNS over TLS.

**TTL trade-off.** Every record has a time to live that tells caches how long it is valid. A long TTL means many clients see a change late. A short TTL means more load on the name servers and a higher average response time, because clients resolve more often. Clients do not always honour the TTL. Some keep connecting to the old address long after it expired.

**DNS as a single point of failure.** If the name server is down, clients cannot find your IP address and cannot connect. The shorter the TTL, the more clients an outage affects. Such outages can be massive (the DDoS attack on Dyn).

**Static stability.** A system should keep working while a dependency is impaired. Applied to DNS, caches should serve stale entries when they cannot reach a name server, instead of treating TTLs as "time bombs". Entries rarely change, so a stale answer is much more robust than no answer.

## Key Concepts
- **DNS resolver**: resolves names iteratively for clients and caches the results. Usually run by the ISP.
- **Root name server**: maps a TLD to its TLD name server.
- **TLD name server**: maps a domain to its authoritative name server.
- **Authoritative name server**: returns the address of a hostname in its domain, or delegates a subdomain.
- **TTL**: how long a cache may keep a record.
- **Static stability**: keeping the system working when a dependency is impaired.
- **Eventual consistency**: updates spread through caches over time, so clients can see old values for a while.

## Anti-patterns
- **Assuming a DNS change takes effect at TTL expiry**: some clients ignore TTLs and keep using the old address.
- **Very short TTLs**: they load the name servers, raise latency, and increase the blast radius of a name server outage.
- **Caches that drop expired entries when the name server is unreachable**: this turns a name server outage into a full outage.
- **Plain-text DNS**: it can be snooped. Use DNS over TLS.

## Key Takeaways
1. Pick TTLs deliberately. Long ones slow propagation. Short ones add load and latency and make outages hurt more.
2. Plan migrations for clients that keep resolving to the old address past the TTL.
3. Treat DNS as a critical dependency and a possible single point of failure.
4. Design clients and caches to be statically stable, so they serve the last known good value when a dependency is down.

## Connects To
- **Ch 2, 3**: the resolved address is used to open a TCP and then a TLS connection.
- **Ch 5**: the hostname is part of every API URL.
- **Ch 1**: DNS is an example of a resiliency trade-off at internet scale.
