# Chapter 1: Philosophy & Getting Started

## Core Idea
Wolverine is a command-execution and message-handling toolkit: one pipeline usable as an in-process mediator, a local message bus, a full async messaging framework (RabbitMQ etc.), or (via `WolverineFx.Http`) an ASP.NET Core endpoint provider. Instead of forcing `IConsumer<T>`-style interfaces on you, it **generates adapter code around plain methods by convention**, so handlers are low-ceremony, often static, often pure functions. Docs described here track Wolverine 6.x.

## Key Concepts
- **Message** - any public .NET type (record/class); "command" vs "event" is only a role, Wolverine treats them identically.
- **Handler** - a public method whose first parameter is the message; found by naming convention, no interface/attribute needed.
- **`IMessageBus`** - the scoped entry point for everything at runtime (invoke, send, publish, schedule). Registered by `UseWolverine()`.
- **Envelope** - Wolverine's wrapper holding the message plus metadata (id, correlation, destination, attempts, tenant...).
- **Transport / Endpoint** - integration with an external broker (RabbitMQ, SQS, ASB...) / one configured queue, exchange or topic; endpoints are Inline, Buffered, or Durable (ch04).
- **Node / Agent** - a running app instance / a stateful background task Wolverine places on exactly one node (needs a durable message store).
- **Message store / Durability agent** - DB storage behind the transactional inbox/outbox, plus the background service that recovers it.
- **Generic Host citizen** - bootstraps via `UseWolverine()`/`AddWolverine()`, uses `ILogger`, `IConfiguration`, hosted services; the DI container is plain `ServiceProvider`.

## Frameworks Introduced
**Four usage modes of one pipeline**
1. Inline mediator: `await bus.InvokeAsync(cmd)` (runs handler in the current thread, with OTel, logging, inline retries, cascading messages published only after success).
2. Local queue bus: `bus.PublishAsync(msg)` with in-memory (optionally durable) queues.
3. Broker messaging: subscriptions/listeners to RabbitMQ and others, with competing consumers.
4. HTTP endpoints via `WolverineFx.Http` (separate chapter group).

**Bootstrapping (minimal)**
```bash
dotnet add package WolverineFx
```
```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWolverine(opts => { /* single WolverineOptions object */ });
var app = builder.Build();
app.MapPost("/issues/create", (CreateIssue body, IMessageBus bus) => bus.InvokeAsync(body));
// Unlocks describe / codegen / check-env / storage / resources commands
return await app.RunJasperFxCommands(args);
```
Headless worker: `Host.CreateDefaultBuilder(args).UseWolverine(...).RunJasperFxCommands(args)`; or `HostApplicationBuilder` (`builder.UseWolverine`), or just `services.AddWolverine()`. Split config with `services.ConfigureWolverine(w => ...)` or `IWolverineExtension` (ch04).

## Mental Models
- Use **method injection** (extra handler params resolved from DI) over constructor injection: less allocation, and Wolverine can inline the service into generated code.
- Use **`InvokeAsync`** when the caller needs the work done (or a typed reply) now; use **`PublishAsync`/cascading messages** for everything else.
- "The fastest IoC container is no IoC container": Wolverine reads your registrations at startup and emits constructor calls instead of resolving at runtime.
- Message = small immutable contract; handler = decision logic; infrastructure effects = return values (ch02/ch03).

## Anti-patterns (from Best Practices)
- Publishing from deep inside the call stack via an injected `IMessageBus`: make all side effects visible from the root handler (return them; see ch02).
- Deep service layers and repository wrappers over `DbContext`/`IDocumentSession`: they hide round-trips. Keep call stacks short; the slice owns its data access.
- Wrapping Wolverine in your own abstraction (same advice MassTransit/NServiceBus give): you lose features, gain nothing.
- Swallowing exceptions or silently `return`ing on guard failure: message consumed, nothing logged. Throw a specific exception and map it with error policies (ch03).
- Resolving `IMessageBus`/`IMessageContext` from a scoped `IServiceProvider` or lambda registration: yields a different object than the current message's context (wrong TenantId, outbox, correlation). Take it as a method/ctor argument.
- Opaque lambda registrations (`AddScoped<T>(sp => ...)`) for services handlers use: in 6.0 this throws `InvalidServiceLocationException` at startup (ch04).
- Result<T>-returning handlers chained via mediator calls for railway programming: chatty and noisy; use `Validate`/`Load` methods + `HandlerContinuation` instead (ch03).

## Code Examples
```csharp
public record CreateIssue(Guid OriginatorId, string Title, string Description);

public class CreateIssueHandler(IssueRepository repo)   // ctor injection also fine
{
    // Returned IssueCreated is "cascaded": published after success
    public IssueCreated Handle(CreateIssue command) { /* store */ return new IssueCreated(id); }
}

public static class IssueCreatedHandler               // static = no per-message alloc
{
    public static async Task Handle(IssueCreated created, IssueRepository repo) { /* email */ }
}
```
Take the bus as a method argument when needed:
```csharp
public static async Task HandleAsync(ReindexCatalog cmd, IMessageBus bus)
    => await bus.PublishAsync(new ProductUpdated(Guid.NewGuid()));
```

## Reference Tables
| MassTransit | Wolverine |
|---|---|
| `IConsumer<T>.Consume(ConsumeContext<T>)` | any `Handle(T msg, ...)` method found by convention |
| `IPublishEndpoint` / `ISendEndpointProvider` | `IMessageBus.PublishAsync` / `SendAsync` |
| `IRequestClient<T>` / `IMediator` | `bus.InvokeAsync<TResponse>(msg)` |
| `ConsumeContext` | `IMessageContext` / `Envelope` as handler params |
| Filters / `UseMessageRetry` | Middleware, policies, `OnException()` rules (ch03) |
| `AddMassTransitTestHarness` | Tracked sessions (ch05) |

Terminology note: Wolverine's envelope ids use MassTransit's `NewId` by default; prefer `opts.EnvelopeIdGeneration = EnvelopeIdGeneration.GuidV7` in containers/K8s to avoid duplicate ids.

## Worked Example
Quickstart flow: `POST /issues/create` -> `bus.InvokeAsync(CreateIssue)` -> `CreateIssueHandler.Handle` stores the issue and returns `IssueCreated` -> after success Wolverine publishes it to an in-memory local queue -> `IssueCreatedHandler` sends the email on a background thread with its own retry loop. Zero registration of handlers.

## Key Takeaways
1. One `UseWolverine()` call + convention discovery replaces consumer registration.
2. Wolverine does not differentiate commands and events; naming idiom (imperative vs past tense) is for humans.
3. `IMessageBus` is scoped per message; obtain it via parameters, not the service locator.
4. End `Program.cs` with `RunJasperFxCommands(args)` to get the diagnostics CLI.
5. Prefer concrete DI registrations and static handlers; avoid abstracting Wolverine.
6. For migrating from MediatR, see `introduction/from-mediatr.md` (covered elsewhere).

## Connects To
ch02 (messages/handlers), ch03 (middleware/error handling), ch04 (codegen, CLI), ch05 (testing); migration chapters for MassTransit and MediatR.

## Source pages
- docs/introduction/what-is-wolverine.md
- docs/introduction/getting-started.md
- docs/introduction/best-practices.md
- docs/introduction/from-mediatr.md (reference only)
- docs/guide/basics.md
- docs/guide/configuration.md
- docs/guide/messages.md (Envelope ID Generation)
