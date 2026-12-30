# Chapter 5: Designing Business Logic in a Microservice Architecture

## Core Idea
Organize each service's complex business logic as a collection of DDD **Aggregates** — clusters of objects with explicit boundaries, referenced only via their root and by primary key from outside, with one transaction creating or updating one aggregate — and have aggregates emit **Domain events** on state changes, published transactionally. Aggregates fit the microservice transaction model exactly: anything wider than one aggregate becomes a saga.

## Frameworks Introduced
- **Transaction script (p. 149)**: organize business logic as procedural scripts, one per request type; behavior classes (OrderService) separate from state classes (Order data object) and DAOs.
  - When to use: simple business logic. Don't be ashamed of it.
  - Failure mode: grows into an unmaintainable mess as logic becomes complex.
- **Domain model (p. 150)**: organize business logic as an object model of small classes with state and behavior; service methods are thin and delegate to persistent domain objects.
  - When to use: anything but extremely simple logic.
  - Why it works: small classes mirroring the domain are easier to understand, test individually, and extend (Strategy, Template method).
- **DDD tactical building blocks**: **Entity** (persistent identity), **Value object** (equality by values, e.g., Money), **Factory** (complex creation logic, often a static method), **Repository** (persistence access), **Service** (logic not belonging to an entity or value object), and the neglected **Aggregate**.
- **Aggregate (p. 150)**: a cluster of domain objects within a boundary, treated as a unit — a root entity plus entities and value objects. Load/update/delete act on the whole aggregate; it is the **consistency boundary**; invariants are enforced by the root; concurrency is handled by locking the root (version number or DB lock).
  - **Rule #1 — Reference only the aggregate root**: outside classes may only hold/invoke the root; update only through root methods.
  - **Rule #2 — Inter-aggregate references must use primary keys** (`consumerId`, `restaurantId`), not object references. Loose coupling, no cross-service object references, simpler persistence (aggregate = storage unit; NoSQL-friendly; no lazy loading; easy sharding).
  - **Rule #3 — One transaction creates or updates one aggregate**: keeps transactions inside a service and fits NoSQL transaction models; multi-aggregate updates become sagas (each step touches exactly one aggregate). Within one service on an RDBMS you *may* "cheat" and update several aggregates in one transaction.
  - **Granularity**: as fine-grained as possible — updates to an aggregate are serialized, so small aggregates improve scalability and reduce user conflicts; enlarge only to make a specific update atomic.
- **Domain event (p. 160)**: an aggregate publishes a domain event when it's created or undergoes another significant change.
  - Uses: choreography-based sagas, updating replicas/CQRS views, webhooks/other apps, WebSocket/search-index updates, user notifications (email/SMS), monitoring, behavior analytics.
- **Event Storming** (workshop for discovering events/aggregates): (1) brainstorm domain events (orange) on a timeline; (2) identify triggers — user command (blue), external system (purple), another event, passage of time; (3) identify the aggregate (yellow) that consumes each command and emits the event. Also: "When X happens, do Y" requirements imply an event.
- **Generating events — split responsibility**: the aggregate generates events and returns them; the service (which has DI) publishes them. Two styles: (a) methods **return** `List<Event>` (author's preference; non-void methods return a result-plus-events wrapper such as `ResultWithDomainEvents`); (b) root **accumulates** events in a field via a superclass (`AbstractAggregateRoot.registerDomainEvent()`), retrieved by the service.

## Key Concepts
- **Invariant**: business rule that must always hold (e.g., order minimum).
- **Fuzzy boundaries**: traditional domain models don't say which objects belong to a business object, so partial updates can violate invariants.
- **Domain event shape**: past-participle class name (OrderCreated); properties are primitives or value objects; metadata (event id, timestamp, user) in a superclass or an **envelope** (`DomainEventEnvelope` with aggregateType, aggregateId, event).
- **Event enrichment**: include data consumers need (line items, restaurant name) so they needn't query back; trade-off: event classes become less stable as consumer needs change.
- **Type-safe event publisher**: `AbstractAggregateDomainEventPublisher<A, E>` subclassed per aggregate (TicketDomainEventPublisher) so a service can only publish that aggregate's event types.
- **Replica aggregate**: Order Service keeps a `Restaurant` aggregate, a partial replica of Restaurant Service data, updated from RestaurantMenuRevised events, to validate and price line items.
- **Pending states**: `APPROVAL_PENDING`, `REVISION_PENDING`, `CANCEL_PENDING` — the aggregate-level implementation of the semantic lock countermeasure (Ch 4).

## Mental Models
- Think of an aggregate as **the unit of transaction, consistency, persistence, and messaging**: one transaction, one aggregate, one stream of events.
- Use the aggregate's **state machine** to drive behavior: every method switches on `state`, transitions or throws `UnsupportedStateTransitionException`.
- For saga-driven aggregates, think of methods in **pairs/groups per saga**: one invoked at saga start (moves to *_PENDING), others at saga end (confirm -> target state, or reject -> revert/terminal state).
- Use the service class as the **transaction script around the aggregate**: load via repository -> call root method -> save -> publish returned events -> (if multi-service) create saga.
- A service that only participates in sagas (Kitchen) is simple; a service that initiates sagas (Order) has most methods create a saga rather than update the aggregate directly.

## Anti-patterns
- **Web of interconnected classes without boundaries**: partial updates break invariants (Sam and Mary example).
- **Object references between aggregates/services**: impossible across service boundaries; couples aggregates.
- **Aggregates calling messaging APIs directly**: aggregates can't use DI; mixes infrastructure into business logic.
- **Large aggregates (Order inside Consumer)**: serializes unrelated updates, causes user conflicts, and blocks decomposition into separate services.
- **Publishing events outside the DB transaction**: use transactional messaging (outbox).
- **Over-enriching events to satisfy every consumer**: unstable event schemas, ripple changes.

## Code Examples
Order aggregate methods used by the Create Order Saga (Listing 5.15, Java, condensed):
```java
public class Order { ...
  public static ResultWithDomainEvents<Order, OrderDomainEvent>
      createOrder(long consumerId, Restaurant restaurant,
                  List<OrderLineItem> orderLineItems) {
    Order order = new Order(consumerId, restaurant.getId(), orderLineItems);
    List<OrderDomainEvent> events = singletonList(new OrderCreatedEvent(
        new OrderDetails(consumerId, restaurant.getId(), orderLineItems,
                         order.getOrderTotal()),
        restaurant.getName()));                  // enriched event
    return new ResultWithDomainEvents<>(order, events);
  }
  public List<DomainEvent> noteApproved() {      // retriable saga step
    switch (state) {
      case APPROVAL_PENDING:
        this.state = APPROVED;
        return singletonList(new OrderAuthorized());
      default:
        throw new UnsupportedStateTransitionException(state);
    }
  }
  // noteRejected(): APPROVAL_PENDING -> REJECTED, returns OrderRejected
}
```
- **What it demonstrates**: factory returning aggregate + events, constructor sets the `APPROVAL_PENDING` semantic lock, state-guarded transitions invoked by the saga's final/compensating steps.

## Reference Tables
**Transaction script vs Domain model**

| | Transaction script | Domain model |
|---|---|---|
| Structure | Stateless service methods + data-only classes + DAOs | Small classes with private state and behavior; thin service |
| Best for | Simple logic | Complex logic |
| Weakness | Degrades as complexity grows | Needs aggregates (DDD) to work in microservices |

**Order aggregate state machine (Figure 5.14)**

| From | Operation / outcome | To |
|---|---|---|
| (new) | createOrder | APPROVAL_PENDING |
| APPROVAL_PENDING | authorized (noteApproved) | APPROVED |
| APPROVAL_PENDING | rejected (noteRejected) | REJECTED |
| APPROVED | revise | REVISION_PENDING |
| REVISION_PENDING | reviseConfirmed / reviseRejected | APPROVED |
| APPROVED | cancel | CANCEL_PENDING |
| CANCEL_PENDING | cancelConfirmed / cancelRejected | CANCELLED / APPROVED |

**Ticket (Kitchen Service) transitions**: static create() emits TicketCreatedEvent (Ch 4 names the initial state CREATE_PENDING; Listing 5.11's cancel() calls it CREATED); accept() records acceptTime/readyBy; preparing(): ACCEPTED -> PREPARING (order can no longer be changed); readyForPickup(); cancel(): CREATED or ACCEPTED -> CANCELLED, READY_FOR_PICKUP -> TicketCannotBeCancelledException.

**Service adapters**

| Service | Inbound adapters | Outbound adapters |
|---|---|---|
| Kitchen Service | REST API; KitchenServiceCommandHandler (saga commands); KitchenServiceEventConsumer (Restaurant events) | DB adapter (Ticket/Restaurant repositories); DomainEventPublishingAdapter |
| Order Service | REST API; OrderEventConsumer (Restaurant events -> replica); OrderCommandHandlers (saga commands); SagaReplyAdapter (saga reply channels) | DB adapter; DomainEventPublishingAdapter; OutboundCommandMessageAdapter (commands to participants) |

## Worked Example
**Why aggregates: the Sam-and-Mary order-minimum bug.** Sam and Mary share an order. Each loads the Order and its line items in one transaction, the UI checks the minimum, then each updates *one line item* in a second transaction guarded by an optimistic-lock version on the **line item**. Sam cuts samosas by $X, Mary cuts naan by $Y — each check passed, both updates succeed, and the order is now below the minimum. With an Order aggregate, both must call a method on the **root** (e.g., `revise()`), which checks the invariant against the whole aggregate and bumps the **root's** `@Version`, so the second update conflicts and is re-evaluated.

**Kitchen Service accept flow.** `KitchenService.accept(ticketId, readyBy)`: `ticketRepository.findById` -> `ticket.accept(readyBy)` returns `[TicketAcceptedEvent]` -> `TicketDomainEventPublisher.publish(ticket, events)` (outbox). Saga commands arrive at `KitchenServiceCommandHandler`: `CreateTicket` -> `kitchenService.createTicket(restaurantId, ticketId=orderId, details)` -> `withSuccess(new CreateTicketReply(ticketId))`, or `withFailure()` on `RestaurantDetailsVerificationException`; `ConfirmCreateTicket` and `CancelCreateTicket` similarly reply success. Note Ticket reuses the Order's id rather than generating its own.

**Order Service create and revise.** `createOrder()`: load `Restaurant` replica -> build line items -> `Order.createOrder(...)` -> save -> publish events -> `createOrderSagaManager.create(new CreateOrderSagaState(orderId, details))`. `reviseOrder()`: load Order -> create Revise Order Saga, which first calls `order.revise()` (checks minimum, -> REVISION_PENDING, emits OrderRevisionProposed), updates Kitchen and Accounting, then `confirmRevision()` applies delivery-info and quantity changes, -> APPROVED, emits OrderRevised.

## Key Takeaways
1. Use Transaction script for simple logic, Domain model + DDD aggregates for complex logic.
2. Identify aggregates, their boundaries and roots first; internal structure is secondary.
3. Obey the three rules: root-only references, ID references between aggregates, one aggregate per transaction.
4. Keep aggregates small; enlarge only when a specific update must be atomic.
5. Aggregates generate domain events; services publish them transactionally — return events from methods rather than injecting a publisher into the aggregate.
6. Encode saga participation as `*_PENDING` states plus start/confirm/reject methods on the aggregate.
7. Use Event Storming and "When X, do Y" requirements to discover events and aggregates.

## Connects To
- **Ch 2**: per-service domain models (Order/Ticket/Delivery) that remove the god class.
- **Ch 3**: transactional outbox and DomainEventDispatcher for publishing/consuming events.
- **Ch 4**: aggregates are saga steps; pending states are semantic locks; command handlers are saga participants.
- **Ch 6**: event sourcing makes events the source of truth instead of a bolt-on.
- **Ch 7**: enriched OrderCreated events feed Order History Service (CQRS).
- **DDD (Evans)**, **Patterns of Enterprise Application Architecture (Fowler)** — Transaction script, Domain model, Optimistic Offline Lock.
