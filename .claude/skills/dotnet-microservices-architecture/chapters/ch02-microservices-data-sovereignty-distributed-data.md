# Chapter 2: [Containerized] Microservice Architecture, Data Sovereignty, and Distributed Data Challenges

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 3 (first half). Depth: study.*

## Core Idea
Each microservice owns its data and logic privately; because no ACID transaction can span services, any business process that crosses services must be built on eventual consistency carried by asynchronous events, and boundaries should be drawn by DDD Bounded Contexts so such cross-service processes are rare.

## Frameworks Introduced
- **Container design principles**: one container = one process (the Dockerfile ENTRYPOINT); when the process ends, the container ends and the orchestrator replaces it.
  - How: keep containers stateless; put business data in remote stores (SQL, Cosmos DB, Redis, Azure Storage); use Docker volumes only for logs/temp files, never business data, since orchestrators move containers between hosts.
- **Data sovereignty per microservice** ("database per service"): data is reachable only via the owning service's API (REST/gRPC) or its messages (AMQP).
  - When: always in a microservice architecture.
  - Consequence: no cross-service joins, no foreign keys, no distributed transactions → eventual consistency.
- **Bounded Context ↔ microservice**: a BC (DDD) owns one model and one ubiquitous language; start with one service per BC. A BC may be several physical services sharing data; one physical service should not span BCs.
- **Logical vs physical architecture**: a "business microservice" is logical; it may map to several deployable processes (e.g., Catalog Web API + Catalog Search sharing a model) that scale separately.
- **The four distributed-data challenges** (the chapter's backbone):
  1. *Defining boundaries* — find decoupled islands of data and differing business language (user vs customer vs buyer). Use Context Mapping; accept different names for the same identity.
  2. *Queries spanning services* — API Gateway aggregation (beware choke points; use per-slice gateways), GraphQL Federation, CQRS read tables / Materialized View (denormalized, updated by events, eventually consistent), "cold data" exports to a reporting store. Constant cross-service aggregation is a smell: maybe merge services.
  3. *Consistency across services* — never include another service's tables in your transaction (not even reads). Use eventual consistency via integration events and pub/sub. CAP: most microservice systems choose availability over strong consistency; 2PC is against microservice principles and unsupported by most NoSQL stores.
  4. *Communication across boundaries* — avoid chains of synchronous HTTP calls between services; prefer asynchronous messaging, or async HTTP polling decoupled from the original request.
- **Why sync HTTP chains fail**: blocking and low performance (latency compounds), coupling (services must know each other), and cascading failure (one down service fails the whole chain; retries/circuit breakers get harder with chain length). "A chain of HTTP calls is a distributed monolith."

## Key Concepts
- **Data sovereignty**: each microservice is the single owner and writer of its data.
- **Polyglot persistence**: each service picks the store that suits it (SQL, NoSQL, cache).
- **Eventual consistency**: replicas/copies across services converge after events propagate; reads may briefly be stale.
- **Materialized View / read table**: precomputed, denormalized query store fed by events.
- **Context Map**: explicit map of BCs and their integration contracts.
- **Shared identity**: the same real-world ID (UserId) appears as User, Buyer, Payer, Customer with different attributes in different BCs.
- **Partial failure**: some services down while others are up; the system must keep working.

## Mental Models
- Use **"autonomy over reuse"**: duplicated, service-specific shapes of an entity beat a shared mega-table.
- Think of a monolith's ACID transaction across Product and Basket tables as **the thing you lose**; replace it with "Catalog publishes `ProductPriceChangedIntegrationEvent`, Basket reacts."
- Use **cohesion as the sizing rule**: size is irrelevant; few strong relationships between models and rare cross-model merges mean the boundary is right.
- Think of **Conway's law in both directions**: boundaries may need to shape the organization, not only mirror it.

## Anti-patterns
- **Shared database across services**: schema changes require lock-step deployments; autonomy dies.
- **Reaching into another service's tables** (even read-only queries): hidden coupling.
- **Distributed transactions / 2PC across services**: availability and scalability killer; NoSQL stores lack support.
- **Chatty client-to-many-services calls for one screen**: aggregate via gateway or read model.
- **Long synchronous HTTP call chains**: distributed monolith with compounded latency and cascading failure.
- **Business data in Docker volumes / container filesystem**: lost or stranded when containers move.

## Reference Tables

| Cross-service query need | Recommended approach | Cost |
|---|---|---|
| Simple screen aggregation | API Gateway / BFF aggregator | Gateway can become choke point |
| Already on GraphQL | GraphQL Federation (supergraph) | Federation tooling |
| High-performance, complex reads | CQRS read table / Materialized View | Extra code, eventual consistency |
| Reports, analytics, non-real-time | "Cold data" export to warehouse | Latency; not a source of truth |

| Container storage option | Use for |
|---|---|
| Docker volume | logs, temp files (host-local, survives container) |
| Bind mount | dev only; security risk |
| tmpfs | in-memory temp, non-persistent |
| Remote DB / cache / Azure Storage | business data |

## Worked Example
**Catalog price change propagating to Basket (eShopOnContainers).**
- Situation: Catalog owns `CatalogItem.Price`; Basket stores items with the price captured when added. A price changes.
- Monolith reflex: one ACID transaction updating `Product` and `BasketItem` tables. Forbidden here — Basket's data belongs to Basket.
- Microservice design:
  1. Catalog updates the price in its own database.
  2. In the same local transaction it records a `ProductPriceChangedIntegrationEvent(productId, newPrice, oldPrice)` (see ch07 for atomicity).
  3. The event is published to the event bus (RabbitMQ / Azure Service Bus).
  4. Basket's handler finds baskets containing `productId`, updates their item price, and flags the change so the UI can warn the user.
- Result: for a short window a basket shows the old price — the accepted cost of eventual consistency. If Basket is down, the event waits in the broker; Catalog stays available.
- Design test: if many operations needed such cross-service sync, revisit boundaries (merge services) instead of adding more events.

```csharp
// Catalog side: change local state, then announce the fact (not a command)
public record ProductPriceChangedIntegrationEvent(
    int ProductId, decimal NewPrice, decimal OldPrice) : IntegrationEvent;

// Basket side: react within its own boundary
public class ProductPriceChangedIntegrationEventHandler
    : IIntegrationEventHandler<ProductPriceChangedIntegrationEvent>
{
    private readonly IBasketRepository _repo;
    public ProductPriceChangedIntegrationEventHandler(IBasketRepository repo) => _repo = repo;

    public async Task Handle(ProductPriceChangedIntegrationEvent e)
    {
        foreach (var id in await _repo.GetUsers())
        {
            var basket = await _repo.GetBasket(id);
            var items = basket?.Items?.Where(i => int.Parse(i.ProductId) == e.ProductId) ?? [];
            foreach (var item in items.Where(i => i.UnitPrice != e.NewPrice))
            { item.OldUnitPrice = item.UnitPrice; item.UnitPrice = e.NewPrice; }
            await _repo.UpdateBasket(basket);
        }
    }
}
```
- **What it demonstrates**: consistency by reaction to a published fact (condensed from the book's Basket handler); the `UnitPrice != NewPrice` guard means re-delivery of the same event is harmless (set-to-value, not add-delta).

## Key Takeaways
1. Each microservice owns its data; access it only through the owner's API or events.
2. Cross-service business processes require eventual consistency via integration events; there is no cross-service ACID.
3. Draw service boundaries along Bounded Contexts; tolerate different shapes of the same identity.
4. Solve cross-service queries with gateways, read models (CQRS/Materialized View), or cold-data reporting — not joins.
5. Avoid synchronous HTTP chains between services; integrate asynchronously.
6. Frequent cross-service aggregation or synchronization is a boundary smell.

## Connects To
- **ch03**: communication styles and asynchronous event-driven integration.
- **ch06–ch07**: implementing integration events, the event bus, atomic publishing.
- **ch19**: [Cloud Native] database-per-service, distributed transactions, Saga pattern.
- **CAP theorem / BASE**: theoretical basis for choosing availability over strong consistency.
