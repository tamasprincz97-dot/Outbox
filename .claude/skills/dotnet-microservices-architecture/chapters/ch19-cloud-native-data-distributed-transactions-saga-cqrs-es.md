# Chapter 19: [Cloud Native] Cloud-Native Data Patterns — Database per Service, Materialized Views, Distributed Transactions and the Saga Pattern, CQRS, Event Sourcing, CAP

*Source: Architecting Cloud Native .NET Applications for Azure, ch. 5 (first half). The book's saga section is brief; the worked example reconstructs its Figure 5-5/5-6 scenario in detail and maps it onto eShop. Depth: study.*

## Core Idea
Database-per-microservice trades ACID transactions for autonomy, so cross-service reads use materialized views and cross-service writes become programmatic distributed transactions — Sagas: a sequence of local transactions where a failure triggers compensating transactions that semantically undo the earlier steps, coordinated either by choreography (events over topics) or orchestration (commands from a coordinator).

## Frameworks Introduced
- **Database per microservice — four benefits**: encapsulated domain data; schema evolves without impacting others; each store scales independently; a store failure doesn't directly take down other services. Enables **polyglot persistence** (Catalog relational, Basket key-value cache, Ordering document store for writes + denormalized key/value read store).
- **Cross-service queries**:
  - Direct HTTP → coupling; request/reply queues → correlation plumbing and the caller still waits.
  - **Materialized View pattern** (preferred): a local, denormalized read model of other services' data, synchronized via pub/sub events. Duplication is "an established practice, not an anti-pattern" — but **one and only one service owns a data set** (system of record).
- **Distributed transactions → the Saga pattern**:
  - Problem: e.g., five services must each commit a local transaction to "create an order"; no distributed transaction spans them.
  - How (book's definition): group local transactions programmatically, invoke sequentially; if any fails, abort and invoke **compensating transactions** that undo preceding local transactions and restore consistency.
  - Coordination styles: **choreographed** as a series of related events (foundation: Service Bus / Event Grid topics) or **orchestrated** as a set of related commands (foundation: the Service Aggregator pattern from ch18).
  - Consequence: move "from a world of immediate consistency to that of eventual consistency."
- **CQRS (high-volume variant)**: separate models *and tables/stores* for reads (denormalized, no joins/locks) and writes (normalized, consistent); writes publish events that update the read store — eventually consistent; reads and writes scale and are secured independently. Apply selectively; it adds complexity.
- **Event Sourcing**: append every change as an immutable event to an event store (the system of record); project current state into materialized views by replay; keeps full history; no updates/deletes → less contention. Candidate stores: Cosmos DB, MongoDB, Cassandra, CouchDB, RavenDB (dedicated stores like EventStoreDB also fit). Complexity and learning curve — use strategically.
- **CAP theorem** (+ PACELC): under partition choose consistency or availability; relational typically CA with replication/failover, NoSQL typically AP with tunable consistency (quorum, consensus). Business often values availability and scale over joins and referential integrity → use **Sagas, CQRS, and async messaging to embrace eventual consistency**.

## Key Concepts
- **Local transaction**: ACID transaction within one service's database.
- **Compensating transaction**: business operation that semantically reverses a committed step (refund payment, release stock, cancel order) — not a rollback; it is itself a new committed transaction and must be idempotent and retryable.
- **Choreography**: each service reacts to events and emits the next; no central coordinator.
- **Orchestration**: a coordinator (orchestrator / process manager) sends commands and tracks state.
- **Materialized view / read model**: denormalized local copy fed by events.
- **System of record**: the single owner of a data set.
- **Event store**: append-only log of domain events.

## Mental Models
- Think of a saga as **"commit forward, compensate backward"**: you never un-commit; you issue new transactions that undo business effects.
- Use **choreography for short, simple flows with few participants**; switch to **orchestration when the flow branches, has timeouts, or needs visibility** (the aggregator pattern grows into an orchestrator).
- Think of **saga steps by reversibility**: compensable steps first, the **pivot** (point of no return) next, retriable-only steps last — order steps to minimize what must be compensated.
- Use **semantic locks / pending states** (Order = Pending/AwaitingValidation) because sagas lack isolation: other transactions can see intermediate states.

## Anti-patterns
- **Two-phase commit across microservices** (also unsupported by most NoSQL stores).
- **Compensations that assume the original step happened** — a compensation can arrive for a step that never committed; it must be a safe no-op.
- **Non-idempotent compensations** — retries will double-refund.
- **Multiple writers to the same data set** — breaks the single system-of-record rule behind materialized views.
- **CQRS/ES everywhere** — apply only where volume or audit needs justify.

## Code Examples
```csharp
// Orchestrated saga: run steps forward; on failure, compensate completed steps in reverse
public sealed record SagaStep(string Name, Func<Task> Execute, Func<Task> Compensate);

public static async Task<bool> RunSagaAsync(IReadOnlyList<SagaStep> steps, ILogger log)
{
    var completed = new Stack<SagaStep>();
    foreach (var step in steps)
    {
        try { await step.Execute(); completed.Push(step); }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Step {Step} failed; compensating", step.Name);
            while (completed.TryPop(out var done))
                await done.Compensate();      // must be idempotent + retried until success
            return false;
        }
    }
    return true;
}
// In production, persist saga state after each step (outbox + state table) and drive
// steps by messages, not in-memory calls, so a crash resumes instead of forgetting.
```
- **What it demonstrates**: the book's saga definition (sequential local transactions, reverse-order compensation) in its minimal form; the comment names what production adds.

## Reference Tables

| | Choreography | Orchestration |
|---|---|---|
| Coordination | events on topics (Service Bus/Event Grid) | commands from an orchestrator (aggregator/process manager, Durable Functions) |
| Coupling | participants know events only | orchestrator knows participants |
| Visibility of state | spread across services | central saga state |
| Best for | few steps, linear flow | branching, timeouts, many participants |
| Risk | cyclic dependencies, hard to trace | orchestrator becomes a "god service" |

| Order-creation step (Fig. 5-5) | Local transaction | Compensating transaction |
|---|---|---|
| Ordering | create order (Pending) | cancel order |
| Payment | authorize/charge | refund/void authorization |
| Inventory | decrement/reserve stock | restock/release reservation |
| Shipping | create shipment | cancel shipment |
| Notification | send confirmation (not compensable) | send apology/correction email |

| Pattern | Solves | Cost |
|---|---|---|
| Materialized View | cross-service reads | duplication, sync lag |
| Saga | cross-service writes | compensation logic, no isolation |
| CQRS | read/write scale & shape | two models, eventual consistency |
| Event Sourcing | history, low contention | replay/projection complexity |

## Worked Example
**Book's failed order transaction (Figures 5-5, 5-6), traced as an orchestrated saga.**
1. Saga starts: Ordering creates `Order#42 (Pending)` — local tx 1.
2. Payment charges the card — local tx 2 succeeds.
3. Inventory "Update Inventory" fails (insufficient stock) — local tx 3 aborts.
4. Saga aborts and runs compensations in reverse for the *completed* steps:
   - Payment: refund the charge (compensates tx 2).
   - Ordering: set `Order#42 = Cancelled` with a reason (compensates tx 1).
   - (Book's figure also "adjusts inventory counts" — needed if Inventory had partially committed, e.g., some lines reserved.)
5. Each service is consistent again; the user is notified of cancellation.

**Same flow, choreographed (eShop style, see ch13):** `OrderStarted` → Inventory reserves → `StockReserved` → Payment charges → `PaymentSucceeded` → Ordering confirms. On `PaymentFailed`, Inventory listens and releases stock; Ordering cancels. eShop avoids the stock compensation entirely by *checking* stock before payment and *decrementing* only after `OrderStatusChangedToPaidIntegrationEvent` — trading oversell risk for fewer compensations.

**Choosing:** with 2–3 participants and a linear path, choreography over Service Bus topics is fine. With timeouts (grace period, payment deadline), retries, branches, and support staff asking "where is order 42?", an orchestrator persisting saga state (or Durable Functions / a workflow engine / MassTransit state machine / NServiceBus saga / Dapr Workflow) is easier to reason about.

## Key Takeaways
1. One database per service; one owner per data set.
2. Read across services with materialized views fed by events, not synchronous calls.
3. Write across services with sagas: local transactions + compensating transactions.
4. Compensations are new, idempotent, retryable business transactions — design them per step.
5. Choreograph simple flows with topics; orchestrate complex ones with commands and persisted state.
6. Order steps to minimize compensation; use pending states to cope with lack of isolation.
7. Reach for CQRS/Event Sourcing only where volume, contention, or audit needs justify them.

## Connects To
- **ch02**: distributed data challenges (containerized book).
- **ch07**: outbox (IntegrationEventLog) — every saga step must publish atomically.
- **ch13**: eShop's choreographed order saga and idempotent commands.
- **ch18**: topics (choreography) and aggregator (orchestration foundation).
- **Garcia-Molina & Salem, "Sagas" (1987)**: origin of the pattern.
