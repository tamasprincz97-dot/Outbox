# Chapter 3: [Containerized] API Gateways, Communication Styles, and Asynchronous Messaging

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 3 (second half). Depth: study.*

## Core Idea
Use synchronous HTTP only at the edge (client → API Gateway → first-level service); integrate microservices with each other asynchronously — commands as single-receiver messages, facts as published integration events — and solve the "update my DB and publish the event atomically" problem explicitly (outbox, event sourcing, or log mining).

## Frameworks Introduced
- **Two axes of communication**:
  - Protocol: *synchronous* (HTTP — caller waits for the response, even if its thread is not blocked) vs *asynchronous* (AMQP — sender does not wait).
  - Receivers: *single receiver* (command; exactly one handler) vs *multiple receivers* (pub/sub event; zero to many subscribers; always async).
  - The axes matter less than the rule below.
- **The asynchronous integration rule**: a microservice must not depend on another internal microservice during its own request/response cycle — not even for queries.
  - How: (1) if another service must act, send a message or publish an integration event after replying; (2) if you need another service's data, replicate the attributes you need into your own DB via events (Ordering stores `Buyer`, not the Identity `User`); (3) async HTTP polling is acceptable — the protocol does not matter, the absence of synchronous dependency does.
- **"Smart endpoints and dumb pipes"**: lightweight brokers (RabbitMQ, Azure Service Bus) only move messages; business logic stays in the services. Big central ESBs and org-wide orchestrators are SOA anti-patterns.
- **API Gateway pattern** (vs direct client-to-microservice):
  - When: more than a handful of services, mobile/SPA clients, cross-cutting concerns (auth, SSL termination, rate limits).
  - How: reverse-proxy routing + optional request aggregation + gateway offloading; split into several **Backends for Frontends (BFF)** per client type/business area (eShopOnContainers: web-shopping, web-marketing, mobile-shopping, mobile-marketing).
  - Features: authN/authZ, service discovery integration, response caching, retry/circuit breaker/QoS, rate limiting, load balancing, logging/tracing/correlation, header/query/claims transformation, IP allowlisting.
  - Products: Azure API Management (thin, managed, analytics), Ocelot (lightweight .NET gateway, containerizable), others (Kong, Apigee, service-mesh ingress).
  - Drawbacks: couples to internal services ("the new ESB" risk), extra hop and possible single point of failure / bottleneck, development bottleneck if one team owns one gateway.
- **Resiliently publishing to the event bus** — four ways to make "update state + publish event" atomic:
  1. Transactional (DTC) queue like MSMQ — legacy.
  2. Transaction log mining.
  3. Full Event Sourcing (the event store is the state).
  4. **Outbox pattern** — a transactional DB table used as a message queue, read by an event-creator/publisher component. eShopOnContainers implements a variant: the `IntegrationEventLog` table (ch07).
- **API versioning**: additive changes stay compatible; breaking changes need side-by-side versions (version in URL or header); MediatR handlers can isolate versioned implementations; hypermedia is the REST ideal.
- **Service registry / discovery**: services addressed by stable names; orchestrators (Kubernetes/AKS) provide registration and server-side discovery.
- **Composite UI / micro-frontends**: services can own UI fragments; eShopOnContainers deliberately keeps a monolithic UI.

## Key Concepts
- **Command (message)**: request for one specific receiver to do something; may be rejected.
- **Integration event**: notification that something already happened in a service's domain; any number of subscribers.
- **Event bus**: abstraction (subscribe/unsubscribe/publish) over a broker.
- **Eventually consistent transaction**: a chain of local transactions, each publishing the event that triggers the next step.
- **Idempotent receiver**: processes a re-delivered message with no extra effect — required because cloud retries can send a message more than once.
- **BFF**: gateway tailored to one client type.
- **Gateway aggregation / routing / offloading**: the three gateway sub-patterns.

## Mental Models
- Use **HTTP for queries from clients, messaging for updates between services**.
- Think of an integration event as a **past-tense fact**, a command as an **imperative request** — the choice determines coupling direction.
- Use **pub/sub to honor the open/closed principle**: new subscribers without touching the publisher.
- Make **eventual consistency explicit to users and business owners** — don't fake immediacy with SignalR/polling tricks; agree on it.

## Anti-patterns
- **Converting in-process calls 1:1 into RPC calls**: chatty, fragile (fallacies of distributed computing).
- **Mixing message-based flows with synchronous HTTP mid-process**: once in a messaging process, stay there.
- **One giant gateway owned by one team**: monolithic choke point; split by BFF/business area.
- **Business logic in the broker/ESB**: smart pipes recreate SOA problems.
- **Publishing an event outside the transaction that changed state**: crash between the two loses or fabricates events.

## Reference Tables

| | Single receiver | Multiple receivers |
|---|---|---|
| Synchronous | HTTP/REST, gRPC request | — |
| Asynchronous | Command message on a queue | Pub/sub integration events (topic/exchange) |

| Messaging tier | Examples | Use when |
|---|---|---|
| Transport/broker | RabbitMQ, Azure Service Bus | PoC/dev (RabbitMQ in Docker); hyper-scale production (ASB) |
| Service bus framework | NServiceBus, MassTransit, Brighter | production needs: sagas, retries, outbox, dedup out of the box |
| Hand-rolled on broker | eShopOnContainers EventBus | learning; usually too costly for enterprise production |

## Worked Example
**Ordering needs buyer data and must notify others — sync vs async design.**
- Naive design: on `POST /orders`, Ordering calls Identity (`GET /users/{id}`), Basket (`DELETE /basket`), Catalog (`GET /items`) synchronously. Latency = sum of calls; any service down → order fails.
- Book's design:
  1. Client calls Ordering (through the gateway) with everything needed; Ordering keeps its own `Buyer` copy, created/updated from events, so no Identity call.
  2. Ordering persists the order in a local transaction and stores `OrderStartedIntegrationEvent` in its event log in the same transaction.
  3. It returns `200/202` immediately.
  4. Publisher pushes the event; Basket subscribes and deletes the basket; other subscribers do their part.
  5. Each subscriber may publish further events (e.g., stock confirmation), forming an eventually consistent business transaction.
- Outcome: Ordering stays available when Basket is down; Basket catches up when it restarts because the broker retains the message.

```csharp
// Edge: synchronous; internal: asynchronous via event bus
[HttpPost]
public async Task<IActionResult> CreateOrder([FromBody] CreateOrderCommand cmd,
    [FromHeader(Name = "x-requestid")] string requestId)
{
    if (!Guid.TryParse(requestId, out var id)) return BadRequest();
    var ok = await _mediator.Send(new IdentifiedCommand<CreateOrderCommand, bool>(cmd, id));
    return ok ? Ok() : BadRequest();   // no calls to other services here
}
```
- **What it demonstrates**: the edge request finishes without calling other microservices; downstream work flows through events produced by the command handler (ch13).

## Key Takeaways
1. Synchronous HTTP: client → gateway → first-level service only.
2. Never wait on another microservice inside a request; replicate needed data via events.
3. Use commands (one receiver) vs integration events (many receivers) deliberately.
4. Prefer several BFF gateways over one monolithic gateway; consider Azure API Management for production.
5. Solve atomic publish explicitly — outbox/event log, event sourcing, or log mining; never "save then publish" naively.
6. Assume duplicate delivery; design idempotent receivers.
7. For production messaging, evaluate NServiceBus/MassTransit/Brighter over a hand-rolled bus.

## Connects To
- **ch06**: event bus abstraction and RabbitMQ implementation.
- **ch07**: IntegrationEventLog (outbox-like), idempotency, deduplication.
- **ch08**: Ocelot gateway implementation.
- **ch18**: [Cloud Native] queues, topics, Azure Service Bus, Event Grid, gRPC.
- **Fallacies of distributed computing**: why naive RPC fails.
