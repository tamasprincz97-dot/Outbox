# Chapter 8: External API patterns

## Core Idea
Don't let external clients call fine-grained services directly. Put an **API gateway** (p. 259) in front of them as the single entry point: it routes requests, composes responses, translates protocols, and runs edge functions. When one shared gateway becomes an ownership bottleneck, split it into one gateway per client type (**Backends for frontends**, p. 265).

## Frameworks Introduced
- **API gateway pattern** (p. 259): a service that is the entry point into the application for external API clients. It is a Facade over the internal architecture.
  - When to use: almost always for clients outside the firewall (mobile, browser JavaScript, third parties). Server-side web apps on the LAN can call services directly.
  - How: (1) **request routing** through a routing map (method + path → service URL), like a reverse proxy, routing on **HTTP method** as well as path when commands and CQRS queries live in different services; (2) **API composition** for coarse-grained endpoints like `getOrderDetails()`; (3) **protocol translation** (external REST/WebSockets ↔ internal gRPC/AMQP); (4) **client-specific APIs** instead of one-size-fits-all; (5) **edge functions**: authentication, authorization, rate limiting, caching, metrics collection, request logging.
  - Architecture: two layers. The **API layer** holds one module per client (Mobile API, Browser API, Public API). The **common layer** holds shared edge functions.
  - Ownership (the Netflix model): client teams own their API modules; a gateway team owns the common layer and operations. The deployment pipeline must be fully automated, or client teams queue behind the gateway team.
- **Backends for frontends (BFF)** (p. 265): a separate API gateway per client type (originated with Phil Calçado at SoundCloud).
  - When to use: when several teams contribute to one gateway codebase and ownership is unclear ("if you build it, you own it").
  - How: each client team builds and runs its own gateway. Keep one technology stack and share the common layer as a library maintained by the gateway team.
  - Benefits: clear ownership; isolation (one misbehaving API can't take down others); per-API observability and scaling; faster startup.
- **Edge-function placement**: (a) in backend services — fine for caching, metrics, perhaps authorization; (b) in a dedicated **edge service** upstream of the gateway — separates concerns and centralizes auth across many gateways, at the cost of an extra hop; (c) in the gateway itself — the usual choice (one less hop, fewer moving parts). Authenticate at the edge before requests reach services.
- **API gateway design issues**: performance and scalability (sync vs non-blocking I/O); maintainable composition with **reactive abstractions**; partial failure through **Circuit breaker** (Ch 3); being a "good citizen" (service discovery, observability patterns).

## Key Concepts
- **One-size-fits-all (OSFA) API**: a single API for every client. Netflix abandoned it because device needs vary too much.
- **Edge function**: request processing done at the edge of the application (auth, rate limiting, etc.).
- **Edge service**: a dedicated component, upstream of the gateway, that runs edge functions.
- **Reactive abstraction**: CompletableFuture, Project Reactor `Mono`, RxJava `Observable`, JavaScript promises/RxJS. They let you write declarative concurrent composition without callback hell.
- **Graph-based API**: the server exposes a graph schema (types, fields, relationships); clients query exactly the nodes and fields they need (GraphQL, Netflix Falcor).
- **Resolver function** (GraphQL): maps a schema field to a data source. Its parameters are `(object, args, context)`, and it returns a promise. The engine resolves recursively from the top-level query.
- **DataLoader**: per-request batching + caching that turns N resolver calls (e.g., N restaurant lookups) into one batch call. Create it per request so different users' data never mixes.

## Mental Models
- Think of the API gateway as an OO Facade for the whole system: it hides decomposition so you can split or merge services without breaking clients.
- Use client-direct calls only for trusted LAN clients that are updated in lockstep with the backend (server-side web apps).
- Treat a third-party API as a long-term contract: give it a separate team and expect to keep old versions "possibly forever."
- Use GraphQL when many diverse clients need different projections of the same data. It is like letting clients query a database instead of writing a stored procedure per screen.
- Non-blocking I/O helps I/O-bound gateway logic (Netflix Zuul 2: +25% throughput, −25% CPU for routing) but does nothing for CPU-bound logic (decryption, compression).

## Anti-patterns
- **Mobile client as API composer**: chatty calls over a network roughly 100x slower than a LAN, poor UX, battery drain, and client code tied to the service decomposition. App-store rollouts take days and users may never upgrade.
- **Exposing client-unfriendly protocols** (gRPC, AMQP) through the firewall.
- **Central gateway team as gatekeeper**: recreates the SOA/ESB bottleneck.
- **Sequential composition of independent calls** (Listing 8.1): response time is the sum of all calls.
- **Callback-based concurrency** (`ExecutorService` plus callbacks): turns into callback hell for mixed parallel and sequential calls.
- **Path-only routing** (Netflix Zuul 1): can't send `GET /orders` to a query service and `POST /orders` to Order Service, so it breaks CQRS.

## Code Examples
Reactive API composition with optional providers (Listing 8.4, Spring WebFlux; the PDF lost the indentation, restored here):
```java
public Mono<ServerResponse> getOrderDetails(ServerRequest serverRequest) {
  String orderId = serverRequest.pathVariable("orderId");
  Mono<OrderInfo> orderInfo = orderService.findOrderById(orderId);
  Mono<Optional<TicketInfo>> ticketInfo = kitchenService
      .findTicketByOrderId(orderId)
      .map(Optional::of)
      .onErrorReturn(Optional.empty());      // optional: degrade, don't fail
  Mono<Optional<DeliveryInfo>> deliveryInfo = deliveryService
      .findDeliveryByOrderId(orderId)
      .map(Optional::of).onErrorReturn(Optional.empty());
  Mono<Optional<BillInfo>> billInfo = accountingService
      .findBillByOrderId(orderId)
      .map(Optional::of).onErrorReturn(Optional.empty());
  Mono<Tuple4<OrderInfo, Optional<TicketInfo>, Optional<DeliveryInfo>,
              Optional<BillInfo>>> combined =
      Mono.when(orderInfo, ticketInfo, deliveryInfo, billInfo);
  Mono<OrderDetails> orderDetails = combined.map(OrderDetails::makeOrderDetails);
  return orderDetails.flatMap(od -> ServerResponse.ok()
      .contentType(MediaType.APPLICATION_JSON).body(fromObject(od)));
}
```
- **What it demonstrates**: parallel fan-out; only Order Service is mandatory, and the other providers degrade to `Optional.empty()` for availability. The C# equivalent is `Task.WhenAll` with try/catch around each optional call, or YARP plus a custom endpoint.

## Reference Tables
**Implementation options (Section 8.3)**

| Option | Routing | API composition | Edge functions | Notes |
|---|---|---|---|---|
| AWS API Gateway | Method + resource | No | Auth | Hosted, auto-scaled; HTTP/JSON only; server-side discovery only. Good if no composition is needed |
| AWS Application Load Balancer | Basic path rules | No | No | No method-based routing, so it doesn't qualify as an API gateway |
| Kong / Traefik | Method, headers, path | No | Plugins (Kong); service-registry integration (Traefik) | You install and operate it |
| Netflix Zuul (Spring Cloud Zuul) | Path only | Via Spring MVC controllers | Filters | Can't support CQRS method routing |
| Spring Cloud Gateway | Any attribute (method, headers, path) | Yes (WebFlux handlers + Mono) | Yes | Author's pick. Reactive (Spring 5, Project Reactor) |
| GraphQL (Apollo + Express) | Schema queries | Yes (resolvers) | Add (e.g., Passport) | Client-chosen projections; batch with DataLoader |

**Sync vs non-blocking I/O in the gateway**

| | Synchronous (thread per connection) | Non-blocking (event loop) |
|---|---|---|
| Programming model | Simple | Callback-based, harder to debug; handlers must return quickly |
| Scalability | Limited by OS threads | High |
| Examples | Java EE servlets | Netty, Vert.x, Spring Reactor, Undertow, NodeJS |

## Worked Example
**FTGO mobile "View Order" screen**

- *Direct-call design*: the app calls `getOrder()` on Order Service, `getTicket()` on Kitchen Service, `getDelivery()` on Delivery Service and `getBill()` on Accounting Service over the mobile network. That is four round-trips, composition code in the app, and the app is coupled to the decomposition.
- *Gateway design*: the app makes one call, `GET /orders/{orderId}`, to the FTGO API gateway, which fans out over the LAN.
- *Spring Cloud Gateway structure*: `ApiGatewayApplication` (main) → `OrderConfiguration` holding
  - `orderProxyRouting` — paths `/orders` and `/orders/*` go to `orderDestinations.orderServiceUrl` by default;
  - `orderHandlerRouting` — overrides `GET /orders/{orderId}` with `OrderHandlers::getOrderDetails`;
  - `orderHandlers` — injected with the remote proxies `OrderService`, `KitchenService`, `DeliveryService`, `AccountingService`, each using a reactive `WebClient` and returning a `Mono`.
- *Externalized configuration*: `OrderDestinations` (`@ConfigurationProperties(prefix="order.destinations")`) reads the URL from a properties file or the environment variable `ORDER_DESTINATIONS_ORDER_SERVICE_URL`.
- *GraphQL alternative*: the schema has types `Consumer`, `Order`, `Restaurant`, `DeliveryInfo` and a `Query` with `orders(consumerId)`, `order(orderId)`, `consumer(consumerId)`. A query `consumer(consumerId:1){ orders { orderId, restaurant{id}, deliveryInfo{estimatedDeliveryTime} } }` executes `resolveConsumer` → `resolveConsumerOrders` (from Order History Service) → `resolveOrderRestaurant` and `resolveOrderDeliveryInfo` for each order. DataLoader batches the N restaurant lookups.

## Saga Relevance
- For commands that start a saga (e.g., `POST /orders` → Create Order Saga), the gateway should just route to the owning service. It returns quickly with the order in `APPROVAL_PENDING`, and the client polls or subscribes for the outcome. Don't put saga orchestration in the gateway.
- Route GET and POST separately so saga-facing commands reach the command service and status queries can reach a CQRS view (Ch 7).

## Key Takeaways
1. Use an API gateway for every out-of-firewall client; give each client type its own API module or its own gateway (BFF).
2. Let client teams own their API code; automate the gateway's deployment pipeline completely.
3. Compose in parallel with a reactive or async abstraction; mark non-critical providers optional; wrap every call in a circuit breaker.
4. Off-the-shelf gateways rarely do API composition. If you need it, build on a gateway framework (Spring Cloud Gateway; in .NET, YARP or Ocelot plus custom endpoints) or use GraphQL.
5. Authenticate at the edge (the gateway) and pass identity downstream (Ch 11).

## Connects To
- **Ch 3**: Circuit breaker, service discovery, IPC protocols.
- **Ch 7**: API composition pattern; CQRS needs method-based routing.
- **Ch 11**: the API gateway's role in security (Access token pattern); observability.
- **Ch 12**: deploying the gateway on Kubernetes (NodePort service).
- **Facade pattern (GoF)**: the gateway is a system-level Facade.
