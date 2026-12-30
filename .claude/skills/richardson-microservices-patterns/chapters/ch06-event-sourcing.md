# Chapter 6: Developing Business Logic with Event Sourcing

## Core Idea
**Event sourcing** persists each aggregate as a sequence of domain events and rebuilds state by replaying them, so publishing an event is no longer bolted on — it *is* the write. It gives reliable event publishing, full history, accurate audit logs and temporal queries, at the cost of a new programming model, event-schema evolution, tricky deletion, and the need for CQRS to query. Event sourcing is a natural fit for choreography sagas and can also implement orchestrators and participants — with care about atomicity when the event store can't share a transaction with the saga framework.

## Frameworks Introduced
- **Event sourcing (p. 184)**: persist an aggregate as a sequence of domain events that represent state changes.
  - When to use: event-driven microservices needing reliable event publication, audit/regulatory history, temporal queries; teams willing to accept the learning curve and CQRS for queries.
  - How (aggregate methods): split each command method into **`process(Command)`** — validates and returns events *without changing state* (throws if not allowed) — and one **`apply(Event)`** per event type — mutates state and **cannot fail** (the event already happened).
  - **Create**: default constructor -> `process()` -> `apply()` each new event -> save new events.
  - **Update**: load events -> default constructor -> `apply()` each loaded event (a fold/reduce) -> `process()` -> `apply()` new events -> save new events.
  - Why it works: every state change *must* emit an event, so events can't be forgotten.
  - Failure mode: aggregates bloated with code for old event versions; slow loads for long-lived aggregates; un-queryable store.
- **Optimistic locking in the event store**: each aggregate has a version read with its events; insert succeeds only if unchanged (use event count or an explicit version; Eventuate Local: `UPDATE entities SET entity_version = ? WHERE entity_type = ? and entity_id = ? and entity_version = ?`).
- **Publishing events from the event store**: the EVENTS table is a permanent outbox.
  - *Polling* pitfall: `WHERE event_id > lastSeen` **skips events** because transactions commit out of id order (txn A inserts 1010, txn B inserts 1020 and commits first). Fix: a `PUBLISHED` flag — select `PUBLISHED = 0 ORDER BY event_id`, publish, then set `PUBLISHED = 1`.
  - *Transaction log tailing*: guaranteed, more performant and scalable (Eventuate Local reads the MySQL binlog).
- **Snapshots**: periodically persist aggregate state; load latest snapshot + events after it. Simple aggregates: JSON; complex: **Memento** pattern.
- **Idempotent message processing with event sourcing**:
  - RDBMS event store: insert message id into PROCESSED_MESSAGES in the same transaction as the events.
  - NoSQL event store: store the message id **in the generated events**; duplicates detected by finding it among the aggregate's events. If processing emits no event, save a **pseudo event** just to record the id (consumers ignore it).
- **Upcasting**: transform old events to the latest schema when loaded (instead of in-situ migrations like Flyway), so application code only handles current versions.
- **GDPR erasure**: soft delete (deleted flag + Deleted event) for ordinary data; **encryption** with a per-user key in a separate table (delete key = forget); **pseudonymization** when PII would be an aggregate id (UUID token, mapping table row deleted on erasure).
- **Event store** = hybrid of database (insert/retrieve events by aggregate primary key) and message broker (subscribe to events). Options: Event Store (.NET, Greg Young), Lagom, Axon, Eventuate (SaaS / Local).
- **Sagas + event sourcing** (four scenarios): choreography; creating an orchestrator; event-sourced participant; event-sourced orchestrator (details below).

## Key Concepts
- **Events represent state changes**: an event E must contain all data needed so `apply(E)` moves state S -> S'. OrderCreated must carry full order details (minimal id-only events are no longer an option); OrderShipped can carry almost nothing.
- **Events are mandatory**: every state change, including creation, emits an event — stricter than Ch 5 where only consumer-relevant events were emitted.
- **Eventuate Local schema**: `events` (event_id, event_type, event_data, entity_type, entity_id, **triggering_event** for duplicate detection), `entities` (entity_type, entity_id, entity_version — optimistic locking), `snapshots` (…, entity_version, snapshot_type, snapshot_json, triggering_events).
- **Event relay**: standalone process that tails the binlog (acts as a MySQL replica), publishes inserts to a Kafka topic per aggregate type partitioned by aggregate id, and stores its binlog position in a Kafka topic to restart correctly.
- **Eventuate client framework**: `ReflectiveMutableCommandProcessingAggregate<A, Cmd>` (reflection dispatch to process/apply), `Command`/`Event` marker interfaces with per-aggregate base interfaces, `AggregateRepository` (`save`, `find`, `update`), `@EventSubscriber` (durable subscription id) + `@EventHandlerMethod`.
- **SagaReplyRequested pseudo event**: saved with the participant's real events; its handler sends the reply to the orchestrator's reply channel.
- **SagaCommandEvent**: event emitted by an event-sourced orchestrator for each command to send; a handler sends it, using the event id as the command message id.

## Mental Models
- Think of loading an aggregate as a **fold** over its events (like ORM hydration, but from events).
- Think of the event store as **database + broker in one**: saving is atomic publishing.
- Think of event sourcing as giving developers a **time machine**: unanticipated requirements (e.g., market to customers who added then removed a cart item) can be served from past events.
- Use **two-step "emit event, handler does side effect"** whenever an event store can't share a transaction with messaging: persist an intent event (SagaReplyRequested, SagaCommandEvent, OrderCreated-triggers-saga) and let an at-least-once handler perform the send; downstream dedup by message id.
- For saga ids created from events, derive the id deterministically: **aggregate id** (one saga per aggregate creation) or **event id** (many sagas per aggregate) — duplicate creation then fails on the unique key.

## Anti-patterns
- **Bolted-on event publishing** with traditional persistence: business logic still "works" when a developer forgets to publish.
- **Polling by `event_id > last`**: silently skips events committed out of order.
- **Folding every historic event version inside the aggregate**: use upcasters.
- **Hard-deleting events / PII as aggregate id**: breaks history or GDPR — use encryption and pseudonymization.
- **Querying the event store directly** (e.g., customers with exhausted credit): needs nested folds; NoSQL stores only support key lookup — use CQRS (Ch 7).
- **Using events for saga choreography in complex sagas**: events gain a dual purpose; aggregates must emit "error" events even without state change, and a participant that *fails to create* an aggregate has nothing to emit the error event — use orchestration.
- **Orchestrator subscribing to participants' aggregate events instead of replies**: no event when a command causes no state change, and orchestrator must treat event-sourced participants differently.

## Code Examples
process()/apply() split for revising an Order (Listing 6.2, Java, condensed):
```java
public class Order {
  public List<Event> process(ReviseOrder command) {   // decide, don't mutate
    OrderRevision orderRevision = command.getOrderRevision();
    switch (state) {
      case APPROVED:
        LineItemQuantityChange change =
            orderLineItems.lineItemQuantityChange(orderRevision);
        if (change.newOrderTotal.isGreaterThanOrEqual(orderMinimum)) { // sic: see note
          throw new OrderMinimumNotMetException();
        }
        return singletonList(new OrderRevisionProposed(orderRevision,
            change.currentOrderTotal, change.newOrderTotal));
      default:
        throw new UnsupportedStateTransitionException(state);
    }
  }
  public void apply(OrderRevisionProposed event) {    // mutate, never fail
    this.state = REVISION_PENDING;
  }
}
```
- **What it demonstrates**: commands produce events without side effects; `apply()` performs the state change and also sets the `REVISION_PENDING` semantic lock. Note: the book's minimum check reads inverted (it throws when the new total is *at or above* the minimum); the intent is to throw when below.

## Reference Tables
**Event schema evolution (Table 6.1)**

| Level | Change | Backward compatible |
|---|---|---|
| Schema | Define a new aggregate type | Yes |
| Schema | Remove / rename an aggregate type | No |
| Aggregate | Add a new event type | Yes |
| Aggregate | Remove / rename an event type | No |
| Event | Add a new field | Yes |
| Event | Delete / rename a field; change a field's type | No |

**Benefits vs drawbacks of event sourcing**

| Benefits | Drawbacks |
|---|---|
| Reliably publishes domain events (accurate audit log incl. user identity) | Different programming model, learning curve (mechanical rewrite) |
| Preserves aggregate history; temporal queries | Complexity of messaging (at-least-once; dedup via monotonically increasing event ids) |
| Mostly avoids O/R impedance mismatch | Evolving events (and snapshots) is tricky |
| "Time machine" for unanticipated requirements | Deleting data is tricky (GDPR) |
| | Querying the event store is challenging -> CQRS |

**Sagas with event sourcing: atomicity requirements**

| Role | Must atomically… | RDBMS event store | NoSQL event store |
|---|---|---|---|
| Saga creator (OrderService.createOrder) | create/update aggregate + create orchestrator | One ACID transaction: `orderRepository.save(...)` + `sagaManager.create(...)` | Event handler on OrderCreated creates the saga; saga id = aggregate id or event id for dedup |
| Orchestrator | consume reply, update state, send commands | Tram-style message table in same transaction | Persist SagaOrchestratorCreated/Updated + **SagaCommandEvent**; handler sends commands (id = event id) |
| Participant | consume command, dedup, update aggregate, send reply | Update event store inside Tram transaction | Message id stored in events (idempotency key); **SagaReplyRequested** pseudo event -> handler sends reply |

## Worked Example
**Event-sourced Accounting Service participating in Create Order Saga.**
1. CreateOrderSaga sends an `AuthorizeAccount` (AuthorizeCommand) to Accounting Service's command channel.
2. The Eventuate Saga `SagaCommandDispatcher` invokes `AccountingServiceCommandHandler.authorize(cm)`, which calls `accountRepository.update(orderId, command, replyingTo(cm).catching(AccountDisabledException.class, () -> withFailure(new AccountDisabledReply())).build())`.
3. Those UpdateOptions: (a) use the message id as an **idempotency key** stored in all generated events, so redelivery is ignored; (b) add a **SagaReplyRequestedEvent** pseudo event to the saved events; (c) map `AccountDisabledException` to a specific failure reply instead of the default.
4. The Account aggregate emits `AccountAuthorized` + `SagaReplyRequested`; both are saved atomically in the event store.
5. `SagaReplyRequestedEventHandler` receives the pseudo event and sends the reply to CreateOrderSaga's reply channel.
6. If the orchestrator itself is event sourced, it records the reply's message id in the events it emits (exactly-once reply processing) and emits a `SagaCommandEvent` for the next command (e.g., ApproveTicket), which a handler sends — duplicates carry the same id and are discarded by participants.

**Customer snapshot**: the Customer aggregate (info, credit limit, credit reservations) has a JSON snapshot as of event #103; loading = deserialize snapshot, then apply events #104–#106 (CreditReserved, AddressChanged, CreditReserved).

## Key Takeaways
1. Split aggregate behavior into `process(command) -> events` (validate, may throw) and `apply(event)` (mutate, never fails).
2. Events must carry enough data to reproduce the state change; every change emits one.
3. Use optimistic locking on aggregate version; snapshots for long-lived aggregates.
4. Publish from the event store via log tailing, or poll with a PUBLISHED flag — never `id > last`.
5. Handle evolution with upcasters; handle GDPR with per-user encryption keys and pseudonymized ids.
6. Make every handler idempotent; with NoSQL stores, keep message ids inside events (pseudo events when nothing changes).
7. Prefer orchestration for complex sagas; when the event store can't join the saga framework's transaction, use intent events (SagaReplyRequested, SagaCommandEvent) and event-triggered saga creation with deterministic saga ids.
8. Plan CQRS views (Ch 7) for any non-key query.

## Connects To
- **Ch 3**: outbox, polling publisher and log tailing — the event store reuses them with a permanent table.
- **Ch 4**: saga orchestration, participants, dedup; this chapter adapts them to event stores.
- **Ch 5**: aggregates and domain events; the Order state machine reappears as process/apply pairs.
- **Ch 7**: CQRS is required to query event-sourced data.
- **.NET** (not from the book): EventStoreDB (Greg Young's Event Store), Marten (PostgreSQL event store with projections and upcasting) are common event stores in C# stacks.
