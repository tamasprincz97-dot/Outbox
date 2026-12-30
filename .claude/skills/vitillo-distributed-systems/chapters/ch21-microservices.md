# Chapter 21: Microservices
*Understanding Distributed Systems, 2nd ed., pages 215–225*

## Core Idea
Splitting a monolith into independently deployable services scales development across teams, not throughput, and the complexity is worth it only when amortized over many teams. Start with a componentized monolith; add an API gateway as a facade once services exist.

## Frameworks and Mechanisms

### Why decompose
A growing monolith couples its components: nobody understands all of it, a change forces a full rebuild and deploy, a leak in one component hurts unrelated ones, and a rollback slows every developer. Services behind APIs create boundaries that are hard to violate. Small teams own a service each; communication overhead grows quadratically with team size, so small teams coordinate better and release on their own schedule. Each service may choose its stack and own data store. "Micro" is misleading: a service that does little adds only overhead; APIs should have a small surface and encapsulate significant functionality.

### Caveats
- **Tech stack**: free choice hurts mobility and multiplies shared libraries (logging per language). Encourage a recommended portfolio by giving it the best developer experience.
- **Communication**: remote calls are expensive and non-deterministic.
- **Coupling**: if a change in one service forces changes in others you get a **distributed monolith**: the downsides of a monolith, an order of magnitude more complex. Causes: fragile APIs, shared libraries updated in lockstep, static IPs for other services.
- **Resource provisioning**: needs a standard, automated way to create and configure machines and data stores.
- **Testing**: integration is much harder; subtle behaviors emerge only at production scale.
- **Operations**: needs common safe CI/CD and a good observability platform, since you cannot step through the whole system in a debugger.
- **Eventual consistency**: data spans stores; atomic, strongly consistent cross-store updates are slow, expensive and hard, so embrace eventual consistency.
- **Rule**: start with a monolith, componentize it (boundaries are easy to move), then peel off one service at a time when growing pains appear.

### API gateway
A reverse proxy that exposes a public API as a facade over internal services, so clients need not know internal DNS names or make many calls (costly on mobile battery). Public APIs must be maintained for a very long time.
- **Routing**: a routing map from public to internal endpoints lets internal APIs change without breaking clients.
- **Composition**: one higher-level call that queries several services and merges results. Availability falls as internal calls increase, and data may be inconsistent across services; the gateway must reconcile.
- **Translation**: between IPC mechanisms (REST to gRPC), and per-client APIs (desktop richer than mobile; mobile batched). **Graph-based APIs** (GraphQL): a schema of types, fields and relationships; clients query exactly what they need; the gateway translates to internal calls.
- **Cross-cutting concerns**: caching, rate-limiting, and authentication.

### Authentication and authorization
- Monolith: sessions. A random session ID is stored server side (memory or external store) and returned in a cookie; after login the principal's ID and roles go into the session.
- Microservices: **authenticate at the gateway** (single entry, centralizes mechanisms); **authorize in each service** (keeps domain logic out of the gateway).
- The gateway issues a **security token** passed along to internal services and their dependencies.
  - **Opaque token**: no content; validation requires a call to an auth service.
  - **Transparent token**: embeds the principal; no call, but harder to revoke when compromised. **JWT**: JSON with expiry, identity, roles, signed with a certificate the services trust.
- **API keys**: identify and limit a principal; common for public APIs.

### Gateway caveats
Coupled to every internal API, so it can become a development bottleneck; another service to run; must scale to the combined request rate. Worth it with many services and APIs. Build on NGINX or use Azure API Management or Amazon API Gateway.

## Key Concepts
- **Distributed monolith**: tightly coupled services; monolith pain plus distribution complexity.
- **API gateway**: public facade (reverse proxy) for internal services.
- **Principal**: a human or application issuing requests.
- **Opaque vs transparent token**: lookup-validated versus self-contained (JWT).

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Team communication overhead growth | grows quadratically | 217 |

## Anti-patterns
- **Microservices for a single team**: complexity without amortization.
- **Tiny services**: operational overhead with little encapsulated function.
- **Lockstep shared libraries, fragile APIs, static IPs**: distributed monolith.
- **Authorization logic in the gateway**: couples it to domain logic.
- **Deep composition in the gateway**: each extra internal call lowers availability.

## Key Takeaways
1. Decompose for team scale, not performance; start from a componentized monolith.
2. Test for coupling: a change that ripples across services means the boundary is wrong.
3. Authenticate at the gateway, authorize in the service, propagate a token.
4. Choose JWT to avoid an auth call per request, accepting slower revocation.
5. Expect eventual consistency once data is split across services.

## Connects To
- **Ch 22**: the gateway as a single point of failure and its control/data plane split.
- **Ch 23**: messaging decouples services.
- **Ch 18**: sidecars and service mesh for internal traffic.
- **Ch 14**: the gateway is a reverse proxy.
