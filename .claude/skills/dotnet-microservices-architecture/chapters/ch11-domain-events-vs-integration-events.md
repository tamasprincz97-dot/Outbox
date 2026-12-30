# Chapter 11: [Containerized] Domain Events — Design, Dispatch, and the Bridge to Integration Events

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 6 ("Domain events: Design and implementation"). Depth: study.*

## Core Idea
Use domain events to make cross-aggregate side effects explicit inside one microservice: aggregates add events to a list, the unit of work dispatches them via MediatR (eShop: right *before* `SaveChanges`, so all side effects share one transaction), and application-layer handlers update other aggregates or record integration events that leave the service only after commit.

## Frameworks Introduced
- **Domain event vs integration event**:
  - Semantically the same (a past fact), implemented differently.
  - Domain event: in-process, same BC, dispatched by an in-memory mediator, may be sync or async, may run *inside* the originating transaction.
  - Integration event: cross-process, always async, published *only after the originating transaction commits* — otherwise "it's as if the operation never happened."
- **Command → aggregate → domain events → handlers flow** (the book's segregation recipe):
  1. Send a command (`CreateOrderCommand`).
  2. Command handler executes a *single aggregate's* transaction; the aggregate optionally raises domain events (`OrderStartedDomainEvent`).
  3. Handlers (open-ended number) run side effects: verify/create buyer + payment method; create integration event for the event bus; notifications; etc.
  - Benefit: Open/Closed and SRP — new rules = new handlers, no edits to working code. Example rule "customer spends > $6,000 → 10% off and email" is a couple of handlers.
- **Deferred raise-and-dispatch** (Jimmy Bogard's "better domain events pattern"): `Entity.AddDomainEvent` only appends to a list; dispatch happens in `SaveEntitiesAsync`. Static `DomainEvents.Raise` (Udi Dahan's original) dispatches immediately and hurts testing/debugging.
- **Dispatch timing decision**:
  - *Before commit* (eShop): side effects in the same DbContext/transaction (scoped lifetime); failure rolls everything back. Simplest with EF Core + relational DB.
  - *After commit*: separate transactions; scalable, fewer locks, but you must detect inconsistencies and run compensating actions (e.g., store domain events in tables, batch-compare with aggregate state).
- **One transaction per aggregate vs one per command**: Evans/Vernon — rules spanning aggregates are eventually consistent; if a rule always needs atomicity across aggregates, reconsider aggregate boundaries. Bogard — side effects of the same command may share one logical transaction. Both valid; let domain experts and scalability needs decide.
- **Handlers live in the application layer** (they use repositories); domain layer only raises. Commands are processed exactly once by one handler; a domain event goes to zero..N handlers.

## Key Concepts
- **`INotification` / `INotificationHandler<T>`** (MediatR): domain event marker and handler interface; registration acts as subscription.
- **`OrderStartedDomainEvent`**: raised by the `Order` constructor; carries user, card data, and the `Order`.
- **`ValidateOrAddBuyerAggregateWhenOrderStartedDomainEventHandler`**: creates/updates `Buyer`, verifies or adds `PaymentMethod`, then records `OrderStatusChangedToSubmittedIntegrationEvent`.
- **`DispatchDomainEventsAsync`**: mediator extension collecting events from tracked entities, clearing them, publishing each.
- **Past-tense naming**: `OrderStartedDomainEvent`, `OrderShippedDomainEvent`.
- **Immutability**: read-only properties (use private setters only if serialized through a queue).
- **Compensatory actions**: corrective steps when after-commit side effects fail.

## Mental Models
- Think of domain events as **in-process, intra-BC integration events**; the same reasoning about consistency applies at a smaller scale.
- Use **domain-event handler → integration event** as the standard bridge: domain handler adds the integration event to the outbox (`AddAndSaveEventAsync`) within the transaction; publishing happens after commit.
- Use **before-commit dispatch** when correctness beats scale; switch to after-commit + compensation when lock contention matters.
- If you need atomic changes across aggregates all the time, **your aggregate is probably too small**.

## Anti-patterns
- **Publishing integration events from inside the domain or before commit**: phantom events on rollback.
- **Immediate static dispatch** of domain events: side-effect logic fires mid-method; hard to test.
- **Coding side effects inline in the command handler with `new`**: violates Open/Closed and SRP; handler grows forever.
- **After-commit async domain events without compensation planning**: silent inconsistencies between aggregates.

## Code Examples
```csharp
// OrderingContext : DbContext, IUnitOfWork
public async Task<bool> SaveEntitiesAsync(CancellationToken ct = default)
{
    // A) dispatch BEFORE commit: handlers' changes join this transaction (eShop choice)
    // B) dispatch AFTER commit: separate transactions -> eventual consistency + compensation
    await _mediator.DispatchDomainEventsAsync(this);
    await base.SaveChangesAsync(ct);
    return true;
}

static class MediatorExtension
{
    public static async Task DispatchDomainEventsAsync(this IMediator mediator, OrderingContext ctx)
    {
        var entities = ctx.ChangeTracker.Entries<Entity>()
            .Where(e => e.Entity.DomainEvents?.Any() == true).Select(e => e.Entity).ToList();
        var events = entities.SelectMany(e => e.DomainEvents).ToList();
        entities.ForEach(e => e.ClearDomainEvents());
        foreach (var domainEvent in events) await mediator.Publish(domainEvent);
    }
}
```
- **What it demonstrates**: deferred dispatch inside the unit of work (extension body reconstructed from the reference repo).

## Reference Tables

| | Domain event | Integration event |
|---|---|---|
| Scope | same microservice / BC | other microservices, external apps |
| Transport | in-memory mediator (MediatR) | event bus / broker |
| Timing | before or after commit | strictly after commit |
| Sync/async | either | always async |
| Delivery concerns | transaction scope | outbox, idempotency, dedup |
| Handler location | application layer | receiving service's application layer |

| Dispatch timing | Consistency | Cost |
|---|---|---|
| Before SaveChanges | atomic across aggregates | locks, larger transactions |
| After SaveChanges | eventual across aggregates | compensation logic, inconsistency detection |

## Worked Example
**Placing an order inside Ordering (one command, two aggregates, one outbound event).**
1. `CreateOrderCommandHandler` records `OrderStartedIntegrationEvent(userId)` in the event log (Basket will clear the cart), builds `Address`, constructs `Order` and adds items.
2. `Order`'s constructor calls `AddOrderStartedDomainEvent(...)` → `OrderStartedDomainEvent` appended to `DomainEvents`.
3. Handler calls `_orderRepository.Add(order)` then `UnitOfWork.SaveEntitiesAsync()`.
4. `SaveEntitiesAsync` dispatches `OrderStartedDomainEvent` *before* commit → `ValidateOrAddBuyerAggregateWhenOrderStartedDomainEventHandler`:
   - finds or creates `Buyer(userId, userName)`;
   - `buyer.VerifyOrAddPaymentMethod(...)` (raises `BuyerAndPaymentMethodVerifiedDomainEvent`, whose handler sets the order's buyer and payment method IDs);
   - records `OrderStatusChangedToSubmittedIntegrationEvent(orderId, "submitted", buyerName)` in the event log.
5. `base.SaveChangesAsync` commits Order, Buyer, PaymentMethod, and both log rows in one transaction (wrapped by the MediatR transaction behavior — ch13).
6. After commit, pending log rows for this transaction are published to the event bus.
- Failure: any exception in step 4 rolls back the order too — no orphan order without a buyer, no event announcing a non-existent order.

## Key Takeaways
1. Raise domain events from aggregates; handle them in the application layer.
2. Dispatch deferred, inside the unit of work; eShop dispatches before commit for single-transaction simplicity.
3. Integration events are produced by domain-event handlers into the outbox and published only after commit.
4. Choose before- vs after-commit dispatch deliberately; after-commit needs compensation.
5. Add business rules by adding handlers, not by editing existing handlers.

## Connects To
- **ch07**: event log and atomic publishing used by the bridge.
- **ch10**: aggregates raising events; `Entity.DomainEvents`.
- **ch12**: unit of work and DbContext lifetime (scoped) enabling shared transactions.
- **ch13**: MediatR commands and the transaction behavior.
