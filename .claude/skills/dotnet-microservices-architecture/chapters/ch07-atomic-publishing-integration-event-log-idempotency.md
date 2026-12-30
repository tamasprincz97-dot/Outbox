# Chapter 7: [Containerized] Atomic Publishing with the IntegrationEventLog, Idempotent Handlers, and Deduplication

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 5 ("Publishing events through the event bus" → "Deduplicating integration event messages") and ch. 7 ("Execution strategies and explicit transactions"). Depth: study.*

## Core Idea
"Save state, then publish" breaks if the process crashes between the two steps; make them atomic by writing the integration event into an `IntegrationEventLog` table in the *same local transaction* as the business change (an outbox-style "simplified event sourcing"), publish afterward and mark the entry published, and make every receiver idempotent because the same event can and will arrive more than once.

## Frameworks Introduced
- **The dual-write problem**: `SaveChangesAsync()` then `_eventBus.Publish()` — crash after the save loses the event; publish-then-crash-before-save fabricates one. Distributed transactions (DTC + MSMQ) "solve" it but violate CAP-driven availability choices.
- **Four remedies** (ranked by the book):
  1. *Full Event Sourcing* — arguably the best fit, but requires re-architecting around an event store.
  2. *Transaction log mining* — transparent, but couples you to the RDBMS log and low-level changes don't map to high-level events.
  3. *Outbox: transactional integration-event table* — the balanced choice; a "simplified ES" that stores only integration events with a state.
  4. *(Legacy) DTC transactional queues* — not recommended.
- **IntegrationEventLog algorithm** (book's step list):
  1. Begin a local DB transaction.
  2. Update domain entities and insert the event row (state "ready to publish") in the integration event table in the same DB.
  3. Commit → atomicity between state change and the *intent to publish*.
  4. Publish the event; in a separate local transaction mark it "published".
- **Two publishing variants**:
  - *Publish right after commit* (what eShopOnContainers does): the table is a tracking artifact; a missing "checker" worker should republish entries stuck in "ready to publish". eShop does **not** implement that checker — you must, in production.
  - *Table as queue* (true outbox relay): a separate worker/process polls the table, publishes, marks published. Single source of truth for outgoing events; more robust.
- **Resilient multi-DbContext transaction** (`ResilientTransaction`): when EF Core retry-on-failure is enabled, user-initiated `BeginTransaction` throws (`SqlServerRetryingExecutionStrategy does not support user initiated transactions`). Wrap the whole unit in `Database.CreateExecutionStrategy().ExecuteAsync(...)` so the transaction is retried as a unit; the event-log context joins the business context's `DbTransaction`.
- **Idempotency rules for receivers**:
  - Prefer *idempotent message design*: "set price to $25" (absolute) not "add $5" (delta).
  - Beware stale overwrites: even an idempotent "set" can overwrite a newer value if delivered late — carry version/timestamp or old value to detect it.
  - Give each event an identity (`IntegrationEvent.Id`) so receivers can record "already processed".
  - Some work is naturally idempotent (thumbnail generation); some is dangerous (charging a card) — guard those explicitly.
- **Deduplication at two levels** — "validations at both the transport level and the application level is your best bet":
  - *Transport*: broker features (Azure Service Bus duplicate detection by MessageId within a window; RabbitMQ `redelivered` flag).
  - *Application*: handler-level checks; eShop's Ordering wraps `CreateOrderCommand` in `IdentifiedCommand` keyed by the event's `RequestId` and records it in a `requests` table (ch13).
- **RabbitMQ redelivered flag rule**: if `redelivered` is *not* set, the message is guaranteed not to have been delivered before; if it *is* set, it may or may not have been processed — dedupe/idempotency check needed only then.

## Key Concepts
- **`IntegrationEventLogEntry`**: the outbox row (reference repo: `EventId`, `EventTypeName`, `Content` (JSON), `State`, `TimesSent`, `CreationTime`, `TransactionId`).
- **Event state** (reference repo `EventStateEnum`): `NotPublished`, `InProgress`, `Published`, `PublishedFailed`.
- **`IIntegrationEventLogService`**: `SaveEventAsync(evt, transaction)`, `MarkEventAsInProgressAsync`, `MarkEventAsPublishedAsync`, `MarkEventAsFailedAsync`, `RetrieveEventLogsPendingToPublishAsync(transactionId)`.
- **`IntegrationEventLogContext`**: separate DbContext mapping the log table into the *same database* as the business data.
- **`ResilientTransaction`**: helper running an explicit transaction inside an EF execution strategy.
- **Idempotent operation**: performing it N times has the same effect as once.
- **Duplicate detection**: discarding a message whose ID was already seen.

## Mental Models
- Think of the event log as **"an insurance policy"**: the event can be late, never lost.
- Use **at-least-once delivery + idempotent consumers = effectively-once processing**; never assume exactly-once from the broker.
- Think of **"ready to publish" rows as debt** — something (a worker) must pay them off; otherwise a crash leaves consumers permanently inconsistent.
- Use **absolute-state messages** where possible; use **processed-message tables** where not.

## Anti-patterns
- **`SaveChanges(); Publish();` with nothing in between**: lost events on crash (the book's own first sample, flagged as non-atomic).
- **DTC/2PC across DB and broker**: availability killer.
- **Publish-after-commit without a republisher**: stuck events (eShop's known gap).
- **Delta messages ("add $5")** processed by non-idempotent handlers.
- **Calling `BeginTransaction` under a retrying execution strategy** without `CreateExecutionStrategy`.
- **Relying only on broker dedup**: windows expire and app-level retries generate new message IDs.

## Code Examples
```csharp
public class ResilientTransaction
{
    private readonly DbContext _context;
    private ResilientTransaction(DbContext context) => _context = context;
    public static ResilientTransaction New(DbContext context) => new(context);

    public async Task ExecuteAsync(Func<Task> action)
    {
        var strategy = _context.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _context.Database.BeginTransactionAsync();
            await action();
            await tx.CommitAsync();
        });
    }
}
// CatalogIntegrationEventService
public Task SaveEventAndCatalogContextChangesAsync(IntegrationEvent evt) =>
    ResilientTransaction.New(_catalogContext).ExecuteAsync(async () =>
    {
        await _catalogContext.SaveChangesAsync();
        await _eventLogService.SaveEventAsync(evt,
            _catalogContext.Database.CurrentTransaction.GetDbTransaction());
    });
```
- **What it demonstrates**: business row + event row committed in one retryable local transaction across two DbContexts.

## Reference Tables

| Atomic-publish option | Pros | Cons |
|---|---|---|
| Full Event Sourcing | events are the state; history; natural publishing | rearchitecture, specialized store |
| Transaction log mining (CDC) | transparent to app code | coupled to DB log; low-level changes |
| Event log table, publish after commit (eShop) | simple, no extra process | needs a republish checker for stuck rows |
| Event log table as queue + worker (outbox relay) | single source of events; robust | extra worker, polling latency |
| DTC + MSMQ | "atomic" | legacy, hurts availability |

| Dedup level | Mechanism | Caveat |
|---|---|---|
| Transport | ASB duplicate detection (MessageId window), RabbitMQ `redelivered` | time-window limited; not end-to-end |
| Application | processed-ID table (`IdentifiedCommand` + `requests` table), natural keys, upserts | must commit with the business change |

## Worked Example
**Catalog price change, end to end, surviving failures.**
1. `UpdateProduct` detects `oldPrice != newPrice`, builds `ProductPriceChangedIntegrationEvent(id, newPrice, oldPrice)`.
2. `SaveEventAndCatalogContextChangesAsync(evt)`: inside `ResilientTransaction`, save `CatalogItem` and insert `IntegrationEventLogEntry{State=NotPublished}` in the same SQL transaction. If SQL has a transient fault, the execution strategy replays the whole delegate.
3. `PublishThroughEventBusAsync(evt)`: mark `InProgress` → `_eventBus.Publish(evt)` → mark `Published`; on exception mark `PublishedFailed`.
4. Failure analysis:
   - Crash before commit → nothing persisted, nothing published. Consistent.
   - Crash after commit, before publish → row remains `NotPublished`; a background republisher (you write it) sends it later. Consumers see the change late, not never.
   - Crash after publish, before marking → row stays `InProgress`; republisher sends it again → **duplicate** → Basket handler must be idempotent (its `UnitPrice != NewPrice` guard makes it so).
5. Basket receives possibly twice; second time no item changes. If a newer price event arrives first, a late old event could overwrite — compare against `OldPrice`/version if that matters.

## Key Takeaways
1. Never dual-write; persist the integration event in the same local transaction as the state change.
2. Something must republish unpublished/in-progress log rows — eShop omits it; production can't.
3. Under EF retry strategies, wrap explicit multi-context transactions in `CreateExecutionStrategy().ExecuteAsync`.
4. Treat delivery as at-least-once; make handlers idempotent or deduplicate by event/request ID.
5. Deduplicate at both transport and application level; app-level is the one you can trust.
6. Prefer absolute-value event payloads; guard against out-of-order stale updates.

## Connects To
- **ch06**: event bus mechanics.
- **ch13**: `IdentifiedCommand` + `IRequestManager` for idempotent command processing; Ordering's transaction behavior publishes after commit.
- **ch14**: EF Core connection resiliency.
- **ch19**: [Cloud Native] event sourcing and sagas.
- **Transactional Outbox (Richardson)**: the general pattern this implements.
