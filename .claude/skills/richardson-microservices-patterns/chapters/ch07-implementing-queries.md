# Chapter 7: Implementing queries in a microservice architecture

## Core Idea
Database-per-service makes multi-service reads hard: you cannot run a distributed SQL join without breaking encapsulation. Use **API composition** (p. 223) by default — query each owning service and combine the results — and reach for **CQRS** (p. 228) only when composition would need large in-memory joins, the owner's database can't serve the query efficiently, or the query belongs in a different service.

## Frameworks Introduced
- **API composition pattern** (p. 223): implement a query by invoking the services that own the data and combining the results.
  - When to use: primary-key or foreign-key equi-joins where each provider exposes a lookup by the same ID (e.g., `findOrder(orderId)`).
  - How: (1) identify the **provider services** that own the fragments; (2) pick the **API composer** — a client (only if on the same LAN), the API gateway (if the query is part of the external API), or a standalone service (if used internally by several services or the logic is too complex for the gateway); (3) call independent providers **in parallel** using a reactive abstraction (CompletableFuture, RxJava; in .NET, `Task.WhenAll`); call dependent ones sequentially; (4) join in memory by ID; (5) degrade gracefully: return cached data or partial results when a provider is down.
  - Failure mode: availability multiplies down — 4 providers + composer at 99.5% each gives 99.5%^5 ≈ 97.5%. And results can be transactionally inconsistent.
- **Command query responsibility segregation (CQRS)** (p. 228): maintain one or more read-only view databases, kept up to date by subscribing to domain events published by the command side.
  - When to use: (a) multi-service queries with filtering/sorting on attributes not every provider stores (`findOrderHistory()`); (b) single-service queries the owner's datastore can't do well (geospatial `findAvailableRestaurants()`); (c) separation of concerns — a high-volume, critical query shouldn't be owned by the team that owns the data; (d) any event-sourced app (an event store only supports PK lookups, so it "invariably uses CQRS").
  - How: split the persistent model into a **command side** (create/update/delete + simple PK queries, publishes events via Eventuate Tram or event sourcing) and a **query side** (event handlers → view DB → query API). Can live inside a service or as a standalone **query-only service** (e.g., Order History Service).
  - Failure mode: replication lag — a client that writes then immediately reads may not see its own write.
- **CQRS view module design** (Fig 7.10): a view DB plus three submodules — **event handlers**, **query API**, **data access (DAO)**. Four design decisions: choose datastore & schema; make updates idempotent and concurrency-safe; build/rebuild views efficiently; help clients cope with lag.

## Key Concepts
- **API composer / provider service**: the composer implements the query; providers each own part of the data.
- **Query-only (query-side) service**: a service whose API has only queries, backed by a view it maintains from other services' events.
- **Replication lag**: delay between the command side publishing an event and the view reflecting it.
- **Idempotent event handler**: handling a duplicate event yields a correct result (possibly temporarily stale). Non-idempotent handlers (e.g., increment balance) must record processed event IDs.
- **max(eventId) tracking**: with monotonically increasing event IDs, store only the highest event ID per `[aggregateType, aggregateId]` in the view record rather than every processed ID.
- **Consistency token**: command returns the ID of the published event; query rejects/flags if the view hasn't yet applied that event.
- **Incremental view building**: periodically snapshot each aggregate from previous snapshot + newer events; build new views from snapshots + subsequent events. Archived events (e.g., in S3, processed with Spark) are needed because brokers don't retain events forever.

## Mental Models
- Think of CQRS as the event-driven generalization of "RDBMS as system of record + Elasticsearch for text search," extended to any datastore and updated in near real time.
- Use API composition whenever possible; use CQRS only when you must.
- Think of a NoSQL store as a good fit for a CQRS view: the view uses only simple transactions and a fixed set of queries, so NoSQL's weaknesses don't bite.
- Treat the view's primary key as the update path: event handlers update by PK; if an event lacks the PK (e.g., `DeliveryPickedUp` has only `deliveryId`), you need a secondary index or FK→PK mapping.

## Anti-patterns
- **Distributed query across service databases**: violates encapsulation even if technically possible.
- **API composer as query engine**: in-memory joins of large datasets (fetching all of a consumer's deliveries and charges to filter by keyword) duplicate an RDBMS executor — inefficient, and not business logic.
- **N+1 provider calls**: fetching orders one by one from providers without a bulk-fetch API.
- **Read-modify-write view updates without locking**: concurrent handlers for `Order*` and `Delivery*` events on the same record lose updates. Use optimistic/pessimistic locking, or better, attribute-level updates that don't read first.
- **Rebuilding a view from the broker alone**: RabbitMQ deletes consumed messages; Kafka retention is finite.

## Code Examples
Duplicate-event guard on a DynamoDB view update (Listing 7.4 plus the condition expression from 7.4.2). The PDF conversion stripped the original indentation, so it is restored here:
```java
// Condition added by SourceEvent.addDuplicateDetection(spec):
//   attribute_not_exists(«aggregateType»«aggregateId»)
//   OR «aggregateType»«aggregateId» < :eventId
private boolean idempotentUpdate(UpdateItemSpec spec,
                                 Optional<SourceEvent> eventSource) {
  try {
    table.updateItem(eventSource.map(es -> es.addDuplicateDetection(spec))
                                .orElse(spec));
    return true;
  } catch (ConditionalCheckFailedException e) {
    // Duplicate event: do nothing
    return false;
  }
}
```
- **What it demonstrates**: idempotency without a read. Each event handler does an attribute-level `UpdateItem` (no lost updates), conditioned on the event ID being newer than the last one seen from that aggregate instance.

## Reference Tables
**Table 7.1 Query-side view stores**

| If you need | Use | Example |
|---|---|---|
| PK-based lookup of JSON objects | Document store (MongoDB, DynamoDB) or key-value store (Redis) | Order history as one MongoDB document per customer |
| Query-based lookup of JSON objects | Document store (MongoDB, DynamoDB) | Customer view |
| Text queries | Text search engine (Elasticsearch) | Per-order Elasticsearch document for order search |
| Graph queries | Graph DB (Neo4j) | Fraud detection graph of customers and orders |
| Traditional SQL reporting/BI | RDBMS | Standard business reports and analytics |

**API composition vs CQRS**

| | API composition | CQRS |
|---|---|---|
| Complexity | Simple, intuitive | Extra services, datastores, event handlers |
| Consistency | Can return inconsistent data across providers | Eventually consistent (replication lag) |
| Availability | Falls with every provider involved | View answers queries alone |
| Efficiency | Poor for large in-memory joins | Pre-joined, query-optimized |
| Default? | Yes — whenever possible | Only when you must |

## Worked Example
**FTGO Order History Service (CQRS view on DynamoDB)**

1. *Problem*: `findOrderHistory(consumerId, pagination, filter{maxAge, status, keywords})`. Delivery and Accounting Services don't store menu items; Kitchen and Delivery Services can't sort by creation date. API composition would mean fetching everything and joining in memory.
2. *Service*: a standalone query service subscribing to Order, Ticket, Delivery and Accounting events. It also serves `findOrder()` at no extra cost. Modules: `OrderHistoryEventHandlers` (one-line methods calling the DAO, e.g., `handleDeliveryPickedUp` → `dao.notePickedUp(orderId, sourceEvent)`), the `OrderHistoryQuery` API, and `OrderHistoryDataAccess` (the DAO).
3. *Table* `ftgo-order-history`: one item per Order, PK = `orderId`; `lineItems` stored as a list of maps; tokenized restaurant name and menu items stored in a set-valued `keywords` attribute.
4. *Index*: global secondary index `ftgo-order-history-by-consumer-id-and-creation-time` with partition key `consumerId`, sort key `orderCreationTime`, and non-key attributes (`orderId`, `status`) projected for filtering.
5. *Query*: range condition on the sort key for max age; filter expression `orderStatus = :orderStatus` and `contains(keywords, :kw1) OR contains(keywords, :kw2)`; `ScanIndexForward(false)`.
6. *Pagination*: DynamoDB has no offset paging, so the service serializes `LastEvaluatedKey` into an **opaque pagination token**. The client sends it back and the DAO uses it as `exclusiveStartKey`.
7. *Writes*: `UpdateItem` (sets only the attributes an event affects, creates the item if missing) instead of `PutItem` (whole-item replace, risks lost updates).
8. *Duplicates*: each item carries attributes like `Delivery3949384394-039434903: <maxEventId>`; the conditional update drops stale or duplicate events.

## Saga Relevance (for a C#/.NET saga example)
- Sagas lack isolation, so an API composer can observe a saga mid-flight. The book's example is an Order already `CANCELLED` while its Ticket isn't cancelled yet. The composer must reconcile this or show it to the user. Expose semantic-lock states (`APPROVAL_PENDING`, `CANCEL_PENDING`) in read models instead of hiding them.
- Saga participants already publish domain events (`OrderCreated`, `TicketAccepted`…), and these are the natural feed for a CQRS view of saga/order status. Use the transactional outbox (Ch 3) so view events are as reliable as saga messages.
- After a saga-starting command such as `POST /orders`, the client hits replication lag. Return the order ID and an event or version token, and have the UI poll or update its local model rather than query the view immediately.
- In .NET: compose with `Task.WhenAll`; implement view handlers with MassTransit/Wolverine consumers. Make them idempotent with a `ProcessedEvents` table written in the same EF Core transaction (SQL) or a per-aggregate max-event-ID column (NoSQL).

## Key Takeaways
1. Start with API composition; call providers in parallel; plan for partial results and cached fallbacks.
2. Switch to CQRS when a query needs filtering, sorting or joining across services, a specialized store (geo, text, graph), or a different owning team.
3. Every CQRS event handler must be idempotent. Track processed event IDs atomically with the view update (same SQL transaction, or inside the NoSQL record).
4. Prefer attribute-level, no-read updates to avoid concurrency bugs when one view joins events from several aggregate types.
5. Design for rebuilds from day one: archived events plus incremental snapshots.
6. Give clients a way to handle lag: version/event tokens, polling, or client-side model updates from the command response.

## Connects To
- **Ch 3**: idempotent message handlers, transactional outbox, availability arithmetic.
- **Ch 4**: sagas and their lack of isolation explain why composed reads can be inconsistent.
- **Ch 6**: event sourcing needs CQRS for anything beyond PK queries.
- **Ch 8**: the API gateway and Backends for frontends as API composer; reactive composition.
- **Polyglot persistence / materialized views**: CQRS views are event-maintained materialized views.
