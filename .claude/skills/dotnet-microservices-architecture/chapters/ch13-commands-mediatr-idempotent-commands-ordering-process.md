# Chapter 13: [Containerized] Application Layer — Commands, MediatR Pipeline, Idempotent IdentifiedCommand, and the Ordering Process

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 6 ("Design the microservice application layer and Web API" → "Apply cross-cutting concerns … Behaviors in MediatR"). The end-to-end Ordering state machine below is reconstructed from the eShopOnContainers reference code the book excerpts (grace period, `IdentifiedCommand`, status integration events). Depth: study.*

## Core Idea
Every state change enters the Ordering microservice as an immutable command, routed by MediatR through cross-cutting behaviors (logging, validation, transaction) to exactly one handler that drives one aggregate; commands arriving via messages are wrapped in `IdentifiedCommand<T,R>` keyed by a request ID so duplicates are ignored — and a chain of such commands, triggered by integration events, forms the choreographed order process (grace period → stock confirmation → payment).

## Frameworks Introduced
- **Command semantics**:
  - Imperative name (`CreateOrderCommand`), request not fact, may be rejected.
  - Processed **exactly once by one receiver** — you *send* commands, you *publish* events.
  - Immutable DTO with only the data needed (no OrderId on create); private setters + `[DataMember]` (or `[JsonConstructor]`) when serialized.
  - Can come from UI (HTTP) or from a **process manager** directing an aggregate.
- **Command handler responsibilities** (book's list): receive command → validate/authorize → resolve aggregate via repository → call aggregate methods (domain events raised internally) → persist via UoW → after successful transaction, raise integration events. Domain logic stays in the domain.
- **Invoking handlers — three options**: direct call from controller (too coupled); in-memory **Mediator** (recommended; eShop uses MediatR); **message queue** between controller and handler (for buffering/hyper-scale; must design result reporting — "never fire-and-forget commands").
- **Greg Young's point**: "an asynchronous command doesn't exist; it's actually another event" — async commands make failure reporting hard; use them only when scale demands, with a separate failure-reporting system.
- **MediatR pipeline behaviors** (`IPipelineBehavior<TRequest,TResponse>`): explicit, debuggable AOP. eShop: `LoggingBehavior`, `ValidatorBehavior` (FluentValidation `AbstractValidator<CreateOrderCommand>`; throws `OrderingDomainException`), and in the repo a `TransactionBehavior` (begin tx → handler → commit → publish pending integration events for that transaction ID).
- **Idempotent commands with `IdentifiedCommand<T,R>`**:
  1. Envelope = business command + `Guid Id` (the request ID from `x-requestid` header or from the integration event's `RequestId`).
  2. `IdentifiedCommandHandler` asks `IRequestManager.ExistAsync(id)`; if found → `CreateResultForDuplicateRequest()` (default `R`, override per command, e.g., `true`).
  3. Else `CreateRequestForCommandAsync<T>(id)` (row in `requests` table) and `_mediator.Send(message.Command)`.
  - Registration via Autofac `AsClosedTypesOf(typeof(IRequestHandler<,>))`, or `AddMediatR` with the built-in container.
- **The Ordering process (choreographed saga in eShopOnContainers)** — see Worked Example.

## Key Concepts
- **`IRequest<R>` / `IRequestHandler<TReq,R>`**: MediatR command contracts.
- **`IMediator.Send`** (one handler) vs **`Publish`** (many notification handlers).
- **`IdentifiedCommand<T,R>`** / **`IdentifiedCommandHandler<T,R>`**: dedup envelope and handler.
- **`IRequestManager`** / **`RequestManager`**: `ExistAsync(Guid)`, `CreateRequestForCommandAsync<T>(Guid)` over the `ClientRequest` table.
- **`UserCheckoutAcceptedIntegrationEvent`**: Basket → Ordering; carries basket, address, card data, and `RequestId`.
- **`OrderStatus`** enumeration: Submitted(1), AwaitingValidation(2), StockConfirmed(3), Paid(4), Shipped(5), Cancelled(6).
- **Process manager**: component directing aggregates through a multi-step process by sending commands.

## Mental Models
- Think of **`IdentifiedCommand` as an application-level idempotency key**, the in-service equivalent of an HTTP `Idempotency-Key` header.
- Use **"every integration-event handler that changes state sends an `IdentifiedCommand` keyed by the event ID"** to make the whole choreography duplicate-tolerant.
- Think of **aggregate status guards as the saga's local state machine**: illegal transitions (pay an order that isn't stock-confirmed) are rejected by the domain, which also absorbs out-of-order or duplicate events.
- Order steps so the **irreversible/compensable work comes last**: eShop decrements stock only *after* payment, so a payment failure needs no stock compensation — just cancel the order.

## Anti-patterns
- **Fire-and-forget commands** without a way to report outcome.
- **Async commands by default**: complexity without need.
- **Dedup table written in a separate transaction from the business change**: crash between them → the command is marked done but never applied (eShop's `RequestManager` saves the request row before running the handler; harden this by committing both together).
- **Swallowing exceptions as `default(R)`** (as the sample's `catch { return default; }` does) without logging/telemetry.
- **Business logic in handlers instead of aggregates**.

## Code Examples
```csharp
public class IdentifiedCommandHandler<T, R> : IRequestHandler<IdentifiedCommand<T, R>, R>
    where T : IRequest<R>
{
    private readonly IMediator _mediator;
    private readonly IRequestManager _requestManager;
    public IdentifiedCommandHandler(IMediator m, IRequestManager rm) => (_mediator, _requestManager) = (m, rm);

    protected virtual R CreateResultForDuplicateRequest() => default!;

    public async Task<R> Handle(IdentifiedCommand<T, R> message, CancellationToken ct)
    {
        if (await _requestManager.ExistAsync(message.Id))
            return CreateResultForDuplicateRequest();          // duplicate: no side effects

        await _requestManager.CreateRequestForCommandAsync<T>(message.Id);
        return await _mediator.Send(message.Command, ct);       // run the real handler once
    }
}
```
- **What it demonstrates**: condensed core of eShop's idempotent command envelope (logging and the command-type switch omitted).

## Reference Tables

| Command | Trigger (integration event) | Aggregate method | Allowed from |
|---|---|---|---|
| `CreateOrderCommand` | `UserCheckoutAcceptedIntegrationEvent` (Basket) | `new Order(...)`, `AddOrderItem` | — → Submitted |
| `SetAwaitingValidationOrderStatusCommand` | `GracePeriodConfirmedIntegrationEvent` (background task) | `SetAwaitingValidationStatus()` | Submitted |
| `SetStockConfirmedOrderStatusCommand` | `OrderStockConfirmedIntegrationEvent` (Catalog) | `SetStockConfirmedStatus()` | AwaitingValidation |
| `SetStockRejectedOrderStatusCommand` | `OrderStockRejectedIntegrationEvent` (Catalog) | `SetCancelledStatusWhenStockIsRejected(items)` | AwaitingValidation → Cancelled |
| `SetPaidOrderStatusCommand` | `OrderPaymentSucceededIntegrationEvent` (Payment) | `SetPaidStatus()` | StockConfirmed |
| `CancelOrderCommand` | `OrderPaymentFailedIntegrationEvent` or user | `SetCancelledStatus()` | any except Paid/Shipped |
| `ShipOrderCommand` | user/admin HTTP | `SetShippedStatus()` | Paid |

## Worked Example
**The eShopOnContainers order process as a choreographed saga.**
1. **Checkout** — Basket publishes `UserCheckoutAcceptedIntegrationEvent{RequestId, basket, address, card}`.
2. **Create** — Ordering's handler sends `IdentifiedCommand<CreateOrderCommand,bool>(cmd, @event.RequestId)`. Order is *Submitted*; outbox gets `OrderStartedIntegrationEvent` (Basket deletes the cart) and `OrderStatusChangedToSubmittedIntegrationEvent` (SignalR hub notifies the UI). Duplicate checkout events are swallowed by the `requests` table.
3. **Grace period** — `GracePeriodManagerService` (separate background host) finds Submitted orders older than `GracePeriodTime` and publishes `GracePeriodConfirmedIntegrationEvent(orderId)`. During the window the user can still cancel (`CancelOrderCommand`).
4. **Stock validation** — Ordering → `SetAwaitingValidationOrderStatusCommand` → *AwaitingValidation*; domain-event handler publishes `OrderStatusChangedToAwaitingValidationIntegrationEvent(orderId, orderStockItems)`. Catalog checks `AvailableStock` per item and replies `OrderStockConfirmedIntegrationEvent` or `OrderStockRejectedIntegrationEvent(orderId, items with HasStock flags)`.
5. **Branch** — rejected → *Cancelled* with a description listing out-of-stock products (end). Confirmed → *StockConfirmed* → publish `OrderStatusChangedToStockConfirmedIntegrationEvent`.
6. **Payment** — Payment.API (simulated by config) publishes `OrderPaymentSucceededIntegrationEvent` or `OrderPaymentFailedIntegrationEvent`.
7. **Completion** — succeeded → *Paid* → publish `OrderStatusChangedToPaidIntegrationEvent(orderId, items)` → Catalog *now* decrements stock. Failed → `CancelOrderCommand` → *Cancelled*; no stock compensation needed because nothing was reserved.
8. **Ship** — `ShipOrderCommand` → *Shipped*.
- Saga analysis: no orchestrator; Order status is the saga state; each step is a local transaction + outbox event; idempotency by `IdentifiedCommand` + status guards. Known gap: stock is *checked*, not *reserved*, so two orders can both pass validation and oversell — a real system would reserve stock at step 4 and release it as a compensating action on payment failure or cancellation.

## Key Takeaways
1. Commands are immutable, single-receiver, and go through MediatR to one handler that drives one aggregate.
2. Put logging, validation, and transactions in pipeline behaviors; publish integration events after commit.
3. Wrap message-triggered commands in `IdentifiedCommand` keyed by the incoming event/request ID.
4. Guard every status transition in the aggregate; it is your saga's safety net against duplicates and reordering.
5. Order saga steps so compensable or irreversible work happens last; check vs reserve is a deliberate trade-off.
6. Prefer synchronous in-process command handling unless scale forces queues; never fire-and-forget.

## Connects To
- **ch07**: outbox/event log published by the transaction behavior.
- **ch08**: `GracePeriodManagerService` timer step.
- **ch11**: domain events that produce the status integration events.
- **ch19**: [Cloud Native] Saga pattern, choreography vs orchestration, compensating transactions.
