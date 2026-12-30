# Chapter 3: Middleware, Compound Handlers, Side Effects, Validation & Error Handling

## Core Idea
Wolverine weaves middleware directly into generated handler code (no allocation-heavy "Russian doll"), applied selectively per handler or message type. Cross-cutting concerns become `Before`/`Load`/`Validate`/`After`/`Finally` methods, so the main handler stays a pure "happy path". Failures are governed declaratively by `OnException` policies, not try/catch.

## Frameworks Introduced
**1. Compound handlers (A-Frame)**: split a handler into `LoadAsync` (fetch data), `Validate` (decide continue), `Handle` (pure logic). Return values from "before" methods become arguments to later methods.
```csharp
public static class ShipOrderHandler
{
    public static async Task<(Order, Customer)> LoadAsync(ShipOrder cmd, IDocumentSession s) { ... }
    public static IEnumerable<object> Handle(ShipOrder cmd, Order order, Customer c) { yield return new MailOvernight(order.Id); }
}
```
Caveat: `Before/Load/Validate` apply to every message type on that class; use separate classes per message if types differ.

**2. Conventional middleware**: class with methods named below, registered by policy, `[Middleware(typeof(X))]` (method or class level), or `ForMessagesOfType<IAccountCommand>().AddMiddleware(typeof(X))`.
**3. Policies**: `IHandlerPolicy.Apply(IReadOnlyList<HandlerChain> chains, ...)`, `opts.Policies.Add<T>()`, `opts.Policies.AddMiddleware<T>(chain => filter)`, `chain.Middleware.Add(frame)`, per-class `public static void Configure(HandlerChain chain)`, custom `ModifyChainAttribute`/`ModifyHandlerChainAttribute`. Use sparingly.
**4. Side effects**: return `ISideEffect` implementers (concrete type) with `Execute/ExecuteAsync(services...)`; or storage actions `Storage.Insert/Update/Store/Delete/Nothing<T>()` (return `IStorageAction<T>`/`UnitOfWork<T>`) which auto-apply transactional middleware and call the right DbContext/session plus `SaveChangesAsync`. `[Entity]` loads an entity into a parameter (`OnMissing` = `Simple404` default, `ProblemDetailsWith400/404`, `EmptyContentWith204`, `ThrowException`; handlers just log and stop). `opts.EntityDefaults.OnMissing` sets the global default. EF Core uses `DbContext.FindAsync`.
**5. Validation**: `Validate/ValidateAsync` returning `IEnumerable<string>`/`string[]`/`ValidationOutcome` (logged as warnings, handler aborted), `RequirementResult(HandlerContinuation, string[])`, or `HandlerContinuation`; plus `opts.UseFluentValidation()` / DataAnnotations middleware (generated ahead of time; register validators as singletons so they inline).
**6. Error handling** (below).

## Key Concepts
- **`HandlerContinuation.Stop`/`Continue`** - returned (alone or in a tuple) from a before method to abort handling; generates `if (continuation == Stop) return;`.
- **Method name lifecycle** - Before: `Before(Async)`, `Load(Async)`, `Validate(Async)`; After: `After(Async)`, `PostProcess(Async)`; After commit: `AfterCommit(Async)` / `[WolverineAfterCommit]`; always: `Finally(Async)` (try/finally). Case-sensitive.
- **`After` runs BEFORE the commit** (it precedes `SaveChangesAsync`/outbox flush). Use `AfterCommit` for effects that need a durable write; `AfterCommit` does not run if the commit throws and runs after the outbox flush (cascade from the handler if a message must be atomic with the write).
- **Error rule** = scope (message type or global) + exception filter + action(s).
- **Fallthrough** - rules evaluate in order; put specific exceptions first.
- **Fault events** - `opts.PublishFaultEvents()` publishes `Fault<T>` (Message, Exception, Attempts, CorrelationId, TenantId...) once a message terminally fails (DLQ'd, optionally discarded).

## Reference Tables
| Failure action | Fluent API | Use when |
|---|---|---|
| Retry inline | `RetryTimes(n)`, `RetryNow` | brief transient glitch |
| Retry with cooldown | `RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), ...)` | exponential-ish backoff on DB/network |
| Schedule retry | `ScheduleRetry(1.Seconds(), 5.Seconds())` | longer delays (durable scheduling) |
| Requeue | `Requeue(maxAttempts)` | back of the queue |
| Discard | `Discard()` | message can never succeed |
| Dead letter | `MoveToErrorQueue()` (default after exhausting rules) | keep for human/replay |
| Pause listener | `Requeue().AndPauseProcessing(10.Minutes())` | dependency fully down |
| Circuit breaker | `listener.CircuitBreaker(cb => { MinimumThreshold, TrackingPeriod, FailurePercentageThreshold, PauseTime, Include<T>(), Exclude<T>() })` | high failure rate on one endpoint |
| Custom | `.And(async (_, ctx, _) => ...)`, `UserDefinedContinuation`, `CustomActionIndefinitely`, `DoThenRetry(fn, maxAttempts)`, `CompensatingAction<T>(..., InvokeResult.Stop)` | compensation / recovery |
| Jitter | `.WithFullJitter()` ([d,2d]), `.WithBoundedJitter(0.25)`, `.WithExponentialJitter()` | avoid thundering herd (additive only; one per rule) |

Attributes (per handler): `[RetryNow(typeof(SqlException), 50,100,250)]`, `[ScheduleRetry(typeof(IOException), 5)]`, `[RequeueOn]`, `[MoveToErrorQueueOn]`, `[MaximumAttempts(2)]`. Scope: attribute, `Configure(HandlerChain chain)` with `chain.OnException<T>()`, global `opts.Policies.OnException<T>()`, or an `IHandlerPolicy`. Filters: `.Or<T>(pred)`, `.OrInner<T>()`, `OnException<SocketException>(ex => ...)`. Prefer one style (attributes OR fluent).

Also on handlers: `opts.DefaultExecutionTimeout` (default 60s, via `CancellationToken`, throws `TaskCanceledException`), `[MessageTimeout(seconds)]`; `RateLimit` policy (`ForMessagesOfType<T>().RateLimit(RateLimit.PerMinute(900))`, re-queues and pauses the listener).

## Mental Models
- Transient/concurrency error -> RetryWithCooldown + jitter, then `Then.MoveToErrorQueue()`.
- Dependency outage -> Requeue + pause listener. Distressed endpoint -> circuit breaker. Poison message -> Discard or DLQ.
- Use `Validate()` methods for rules needing services/state; FluentValidation for reusable validators; never wrap returns in `Result<T>`.
- Business-failure reactions: an `OnException(VendorRefusedException ex, DoThing cmd)` method on the handler can return `OutgoingMessages` (swallows the exception, publishes e.g. `ThingFailed`) before policies apply.
- With `InvokeAsync`, only Retry and RetryWithCooldown apply automatically; opt other custom actions in via `InvokeResult.Stop/TryAgain`.

## Anti-patterns
- Catch-and-swallow or silent `return` on guard failure.
- Applying middleware broadly then filtering at runtime with reflection; filter at registration.
- Sending messages from middleware via `IMessageBus` in HTTP (use `ProblemDetails`).
- Using `After` for post-commit effects.
- Mixing global policies and attributes so heavily the effective rule is unclear (check with `dotnet run -- describe` -> "Wolverine Error Handling").

## Worked Example
```csharp
opts.Policies.OnException<TimeoutException>()
    .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds())
    .WithFullJitter().Then.MoveToErrorQueue();
opts.Policies.OnException<SystemIsCompletelyUnusableException>().Requeue().AndPauseProcessing(5.Minutes());
opts.Policies.OnException<InvalidMessageException>().Discard();
opts.ListenToRabbitQueue("incoming").CircuitBreaker(cb => { cb.MinimumThreshold = 10; cb.TrackingPeriod = 5.Minutes();
    cb.FailurePercentageThreshold = 10; cb.PauseTime = 1.Minutes(); });
opts.Policies.AddMiddleware<StopwatchMiddleware>(c => c.MessageType.IsInNamespace("MyApp.Messages.Important"));
```
Middleware `AccountLookupMiddleware.LoadAsync(IAccountCommand cmd, IDocumentSession s)` returns `(HandlerContinuation, Account?, OutgoingMessages)`; applied with `opts.Policies.ForMessagesOfType<IAccountCommand>().AddMiddleware(typeof(AccountLookupMiddleware))`.

## Key Takeaways
1. Compose handlers from `Load`/`Validate`/`Handle`; the last is a pure function.
2. `After` != after commit; use `AfterCommit`.
3. Classify errors, then pick one policy per class; dead-letter is the default end state.
4. Retry policies are the only ones auto-applied under `InvokeAsync`.
5. MassTransit mapping: `UseMessageRetry` -> `OnException().RetryWithCooldown`, `UseCircuitBreaker` -> `.CircuitBreaker`, consume filters -> middleware, `Fault<T>` -> `PublishFaultEvents()`.

## Connects To
ch02 (return values), ch04 (codegen preview shows woven middleware), ch05 (circuit breakers in tests), ch06+ durability/idempotency.

## Source pages
- docs/guide/handlers/middleware.md
- docs/guide/handlers/index.md (compound handlers, validation)
- docs/guide/handlers/side-effects.md
- docs/guide/handlers/persistence.md
- docs/guide/handlers/error-handling.md
- docs/guide/handlers/timeout.md, rate-limiting.md, fluent-validation.md, dataannotations-validation.md
- docs/tutorials/railway-programming.md
- docs/introduction/best-practices.md
