# Chapter 12: Sagas (Stateful Long-Running Workflows)

## Core Idea
A Wolverine **saga** is a long-running, multi-step process with state persisted between messages. You write a class inheriting `Wolverine.Saga` whose public members are both the persisted state and the message handlers; Wolverine generates the code to load state by id, call your method, then save or delete it, all inside the durable transaction. MassTransit equivalent: `MassTransitStateMachine<TInstance>` / `SagaStateMachineInstance` with `Initially/During/Finally`, `.Then(...)`, `.TransitionTo(...)`, `Schedule(...)`. Key difference: **no explicit state machine DSL, no Event/State declarations, no correlation expressions**; state transitions are just your own fields/enums and methods, correlation is by naming convention.

## Frameworks Introduced
- **Saga class**: `public class Order : Saga { public string? Id { get; set; } ... }` (also the handler type for all messages affecting it).
- **Method conventions** (each also with `Async` suffix): `Start`/`Starts`, `StartOrHandle`, `Handle`/`Handles`/`Consume`/`Orchestrate`, `NotFound`.
- **`MarkCompleted()`** deletes the saga state after the handler finishes.
- **`TimeoutMessage`** base type for scheduled timeouts: `record OrderTimeout(string Id) : TimeoutMessage(1.Minutes());`
- **Saga storage options** (pick by what you already use): EF Core `DbContext` mapping (ch11), Marten/Polecat/Fisher document (ch13), or **lightweight** JSON-in-a-table storage for PostgreSQL/SQL Server/MySQL/SQLite/Oracle.
- **`ResequencerSaga<T>`** with `SequencedMessage.Order` for out-of-order messages; scatter-gather and multiple-sagas-per-message patterns.

## Key Concepts
- **Saga identity**: resolved from the message in this order: member with `[SagaIdentity]`, or `[SagaIdentityFrom(nameof(...))]` on the parameter, then `{SagaTypeName}Id` (e.g. `OrderId`), then `SagaId`, then `Id`. For messages to an existing saga sent by Wolverine itself, the id also travels in the `SagaId` envelope header (so a `TimeoutMessage` needs no id field).
- **Start**: only called when the saga does not exist; may be `static` and return the new saga (optionally in a tuple with cascading messages). `Start` must set the saga's `Id`. Returning a saga object from any handler also starts one.
- **Handle**: only when the saga exists; must be an instance method (4.6+ asserts this). Only `Start*` and `NotFound*` may be static.
- **NotFound**: required to silently ignore messages for a missing/completed saga (even an empty method); otherwise `UnknownSagaException`.
- **`StartOrHandle`**: runs whether or not the saga exists.
- **Strong-typed ids**: record structs wrapping a Guid/string need a static `TryParse(string?, out T)`.
- **Optimistic concurrency**: implement `IRevisioned` (`Version` property) on EF Core / Marten sagas; lightweight storage throws `SagaConcurrencyException` by default.

## Mental Models
- Use a saga when you need state across multiple messages (payment authorize -> capture -> settle with timeout); use a plain handler returning cascading messages when each step is stateless.
- Treat the saga class as "the state record plus the transition table". Enum status field replaces MassTransit's `CurrentState`.
- Cascading messages (return values) are the way to do follow-up work; they are enrolled in the outbox with the saga save.

## Anti-patterns
- Calling `IMessageBus.InvokeAsync` inside a saga handler to hit the *same* saga (stale/missing data). Use cascading messages.
- Forgetting `NotFound` for timeouts: the timeout fires after completion and blows up the handler.
- Expecting automatic saga id tracking when *creating* a saga and publishing in the same step; embed the new id in the outgoing message bodies.
- Letting concurrent messages hit one saga with no strategy (the most common saga bug): use `IRevisioned` + retry, partitioned messaging, or both.
- Using `AddSagaType<T>()` to *choose* lightweight storage when a DbContext maps the type: EF Core still claims it. It only registers/migrates the lightweight table.
- Mixing `Handle` and `Consume` naming within one saga (allowed, discouraged).

## Code Examples
```csharp
public record StartOrder(string OrderId);
public record CompleteOrder(string Id);
public record OrderTimeout(string Id) : TimeoutMessage(1.Minutes());

public class Order : Saga
{
    public string? Id { get; set; }

    public static (Order, OrderTimeout) Start(StartOrder cmd) =>
        (new Order { Id = cmd.OrderId }, new OrderTimeout(cmd.OrderId));

    public void Handle(CompleteOrder cmd) => MarkCompleted();
    public void Handle(OrderTimeout t)    => MarkCompleted();

    // do-nothing is fine, but it must exist
    public static void NotFound(CompleteOrder cmd, ILogger<Order> log) =>
        log.LogInformation("Order {Id} already gone", cmd.Id);
}
```
EF Core storage needs nothing beyond mapping (primary key + enum conversion as normal):
```csharp
public DbSet<Order> Orders { get; set; }   // in a registered DbContext
modelBuilder.Entity<Order>(m => { m.ToTable("orders"); m.HasKey(x => x.Id); });
```
Concurrency safety net (EF Core / Marten):
```csharp
public class QuoteCollection : Saga, IRevisioned
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>()
             .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds());
}
// plus: opts.MessagePartitioning.UseInferredMessageGrouping();
```
Lightweight storage: `opts.AddSagaType<RedSaga>("red")` (optional; default table `{SagaClassName}_saga`, JSON via System.Text.Json).
Multiple saga types reacting to one message: `opts.MultipleHandlerBehavior = MultipleHandlerBehavior.Separated;` (default throws `InvalidSagaException` at startup).

## Reference Tables
| Method name | Runs when |
|---|---|
| `Start`, `StartAsync` | saga absent (and message carries the new id) |
| `StartOrHandle` | present or absent |
| `Handle` / `Consume` / `Orchestrate` | saga present |
| `NotFound` | saga absent and no `Start` for that message |

| Storage | Choose when | Notes |
|---|---|---|
| EF Core DbContext | you also write other entities in the same step, or want a flat table | EF claims type if mapped; supports `IRevisioned`; tenant-scoped loads if `ITenanted` |
| Lightweight (JSON in PG) | fastest setup, no ORM mapping | table per saga type in message-store DB; optimistic concurrency built-in |
| Marten/Polecat/Fisher | already event sourcing / document DB | precedence over lightweight; not used in this app |

Precedence when several are active: EF Core (only if a registered DbContext maps the saga type) > Marten > lightweight.

Concurrency strategy: `IRevisioned` + retry = good when conflicts are rare; partitioned sequential messaging (`UseInferredMessageGrouping()`) = recommended for scatter-gather and high-volume per-saga traffic; combine both for multi-node.

## MassTransit State Machine Comparison
| MassTransit | Wolverine |
|---|---|
| `Event<T>` + `CorrelateById` | naming convention / `[SagaIdentity]` |
| `Initially(When(E).Then().TransitionTo(S))` | `static Start(msg)` returning new saga |
| `During(State, When(E)...)` | instance `Handle(msg)`; guard on status field |
| `Finalize()` / `SetCompletedWhenFinalized()` | `MarkCompleted()` |
| `Schedule(...)` + `Schedule.Received` | cascade a `TimeoutMessage` subclass |
| `OnMissingInstance(x => x.Discard())` | `NotFound` method |
| Optimistic concurrency via `RowVersion` / `ISagaVersion` | `IRevisioned`, retry policy, partitioning |
| `MassTransit.EntityFrameworkCore` saga repo | EF `DbContext` mapping of the Saga type |

Migration note: you must hand-encode "which states accept which events"; unexpected messages in the wrong state need explicit guards in your handler (MassTransit ignores/fault by declaration). Saga state does not "sleep" in a state; there is no `Request/Response` sub-DSL (use cascading commands and correlated replies).

## Worked Example (payment settlement saga)
```csharp
public class PaymentSaga : Saga, IRevisioned
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public PaymentStatus Status { get; set; }

    public static (PaymentSaga, ReserveFunds, PaymentTimeout) Start(InitiatePayment cmd) =>
        (new PaymentSaga { Id = cmd.PaymentId, Status = PaymentStatus.Pending },
         new ReserveFunds(cmd.PaymentId, cmd.Amount),
         new PaymentTimeout(cmd.PaymentId));            // : TimeoutMessage(15.Minutes())

    public object[] Handle(FundsReserved e) { Status = PaymentStatus.Reserved; return [new SubmitToGiro(Id)]; }
    public void Handle(GiroAccepted e)      { Status = PaymentStatus.Settled;  MarkCompleted(); }
    public void Handle(PaymentTimeout t)    { if (Status != PaymentStatus.Settled) { Status = PaymentStatus.Expired; MarkCompleted(); } }
    public static void NotFound(PaymentTimeout t) { }
}
```
Identity: `PaymentId` on the messages matches the `{SagaTypeName}` + `Id` rule only if the saga type is named `Payment`; for `PaymentSaga` use `[SagaIdentity]` or a `SagaId`/`Id` member; `FundsReserved` replies need a `PaymentId` (or `SagaId`) member unless sent by Wolverine with the envelope header. With EF Core: map `PaymentSaga` in the payments DbContext, enable `AutoApplyTransactions()`, and the status update, the saga save/delete, and the outgoing `SubmitToGiro` commit in one transaction.

## Testing
Use `TrackedSession` (`host.InvokeMessageAndWaitAsync`, `tracked.Sent`, `tracked.Executed`), load state from real persistence, and `PlayScheduledMessagesAsync()` to fire timeouts; test `NotFound` by sending to a nonexistent id.

## Key Takeaways
- A saga is a class: state + `Start`/`Handle`/`NotFound` methods; `MarkCompleted()` deletes it.
- Always provide `NotFound` for messages that may arrive after completion (timeouts).
- Saga identity by convention (`{Saga}Id`, `SagaId`, `Id`) or `[SagaIdentity]`; header propagation covers Wolverine-to-Wolverine replies.
- Choose concurrency strategy deliberately: `IRevisioned` + retry, partitioning, or both.
- EF Core mapping beats lightweight when other writes share the transaction.

## Connects To
ch10 (scheduled/durable messages for timeouts), ch11 (EF Core storage, transactions), ch13 (Marten saga storage, event sourcing alternative).

## Source pages
guide/durability/sagas.md, guide/durability/efcore/sagas.md, guide/durability/marten/sagas.md, guide/durability/polecat/sagas.md
