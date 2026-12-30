# Chapter 14: Wolverine.HTTP Endpoint Model

## Core Idea
`WolverineFx.Http` is an *alternative* to Minimal API/MVC where an endpoint is a plain (usually static) method decorated with `[WolverineGet/Post/...]`. Wolverine code-generates the `RequestDelegate` using the same pipeline as message handlers: method-injected services, outbox/transactional middleware, cascading messages, and OpenAPI metadata inferred from the signature. It is optional: the cheaper adoption path for an existing Minimal API app is `IMessageBus.InvokeAsync` from the current endpoints (see "Mental Models").

## Frameworks Introduced
- **Endpoint class + verb attribute** - use for new HTTP surface. `builder.Services.AddWolverineHttp()` (mandatory; throws at startup if missing), then `app.MapWolverineEndpoints()` after `builder.Host.UseWolverine()`.
- **Mediator shortcuts** - `app.MapPostToWolverine<TCmd>("/route")`, `MapPostToWolverine<TCmd,TResp>`, `MapPut/DeleteToWolverine`: Minimal-API routes that call the handler with no IoC lookups. Returns 200 (not 201). MassTransit analogue: `IRequestClient<T>` called from a controller.
- **Forwarding endpoints** - `opts.SendMessage<T>("/orders/create", chain => ...)` / `opts.PublishMessage<T>(...)`: body is deserialized and handed to the bus, response is empty 202.
- **Hybrid handler/endpoint** - a method matching handler naming plus a `[WolverinePost]` is both; scope middleware with `[WolverineBefore(MiddlewareScoping.HttpEndpoints|MessageHandlers)]`. An `HttpContext` param is null when run as a handler.
- **Compound endpoint** - `Load/LoadAsync`, `Validate/ValidateAsync`, `Before/BeforeAsync` methods on the endpoint class run before the main method; their return values feed its parameters (see Worked Example).

## Key Concepts
- **Discovery** - public concrete types suffixed `Endpoint(s)` or any public class with a verb-attributed method, in the entry assembly, `[assembly: WolverineModule]` assemblies, or `opts.Discovery.IncludeAssembly(...)`. Prefer the `Endpoint` suffix to avoid accidental handler discovery.
- **Verb attributes** - `[WolverineGet|Post|Put|Delete|Patch|Options|Head]` plus `[WolverineQuery]` (HTTP QUERY with a body; omitted from OpenAPI 3.1).
- **Request vs resource type** - request = JSON body type, resource = what is returned (`Task<T>`/`ValueTask<T>` unwrapped).
- **First tuple item is the response**; remaining tuple items are cascading return values (messages, `MartenOps` side effects, `OutgoingMessages`).
- **`[EmptyResponse]`** - ignore return values as body, answer 204.
- **`WolverineContinue`** - `WolverineContinue.Result()` / `NoProblems` / `null` mean "keep going" from a before-method; anything else is executed and stops the chain.
- **`[Required]`** - on a loaded-entity parameter: null from `Load` yields 404 and adds 404 to OpenAPI.
- **`HttpChain`** - config-time model of an endpoint (middleware, postprocessors, metadata); target of `Configure(HttpChain)` and policies.

## Mental Models
- Use Wolverine.HTTP when endpoints must write to the DB *and* publish messages atomically: depending on `IMessageBus` + a persistence session enrolls the outbox for you. In plain Minimal API you own the outbox mechanics.
- Use `IMessageBus.InvokeAsync` from existing Minimal API routes when you want to keep current routing, Asp.Versioning and auth untouched and push logic into handlers.
- Choose cascading return values (`(Resp, Evt)` tuple, `OutgoingMessages`) over injecting `IMessageBus` when you want a pure, unit-testable function.
- Isolate any non-trivial endpoint in its own class; several trivial ones can share a class.

## Anti-patterns
- A handler-looking method name plus a route attribute that takes route/query/`HttpContext` params: handler-side codegen errors. Use `Endpoint` naming.
- Returning an `int` that is not a valid HTTP status code (browsers can hang).
- `[NoContentIfMissing]` on POST/PUT: rejected at bootstrap (turns failures into success).
- Assuming `?page=abc` fails: `RejectUnparseableQueryValues` defaults to **false**; the parameter silently gets `default`. Set it `true` (400 ProblemDetails) in a payment API.
- Simultaneous first requests with runtime codegen: use pre-generated code or `opts.WarmUpRoutes = RouteWarmup.Eager`.

## Code Examples
```cs
// Bootstrap
builder.Host.UseWolverine(o => o.Policies.AutoApplyTransactions());
builder.Services.AddWolverineHttp();
app.MapWolverineEndpoints(opts => opts.RoutePrefix("api"));   // also [RoutePrefix] attr, per-namespace prefix
```
```cs
// 201 + cascading event; first tuple item is the HTTP response
public record TodoCreationResponse(int Id) : CreationResponse("/todoitems/" + Id);
[WolverinePost("/todoitems")]
public static (TodoCreationResponse, TodoCreated) Post(CreateTodo cmd, IDocumentSession s) { ... }
```
```cs
[WolverineGet("/api/orders/{id}/age")]
public static TimeSpan Age([Entity] Order order, DateTimeOffset now) => now - order.PlacedAt; // 'now' = UTC clock, by name
```

## Reference Tables
Parameter sourcing (precedence order): `[FromServices]` -> `IMessageBus` -> `HttpContext`/`HttpRequest`/`HttpResponse`/`CancellationToken`/`ClaimsPrincipal` -> name matches route arg -> `DateTime(Offset) now` -> `[FromHeader]` -> simple types = query string -> first complex type = JSON body -> else IoC service. `[NotBody]` forces IoC; `[FromBody]` forces body (needed if the body type is also registered in DI on non-GET). Custom: `opts.AddParameterHandlingStrategy<T>()` (`IParameterStrategy`).

| Return type | Status | Body |
|---|---|---|
| `void`/`Task` | 200 (204 with `[EmptyResponse]`) | empty |
| `string` | 200 | text/plain |
| `int` | value | empty |
| `IResult` | varies | executed |
| `CreationResponse` / `AcceptResponse` | 201 / 202 | JSON + `location` header |
| other | 200 | JSON |
| null resource | 404 (or 204 via `[NoContentIfMissing]` / `opts.OnMissingResponseBody`) | empty |

Route args: primitives, Guid, DateTime(Offset), DateOnly, and any type with `TryParse` (Vogen/StronglyTypedId). Unparseable route value -> 404. Name match is case-sensitive.

## Worked Example
Block a payment partner; 404 when missing, 400 when invalid, event cascaded, outbox-safe:
```cs
public static class BlockPartnerEndpoint
{
    public static Task<Partner?> LoadAsync(string code, IQuerySession s) => s.LoadAsync<Partner>(code);
    public static ProblemDetails Validate(BlockPartner cmd, Partner? p) =>
        p is null || !p.IsActive ? new ProblemDetails { Status = 400, Detail = "Not blockable" }
                                 : WolverineContinue.NoProblems;
    [WolverinePost("/partners/{code}/block"), EmptyResponse]
    public static PartnerBlocked Post(string code, BlockPartner cmd, [Required] Partner? p)
        => new(p!.Code);   // cascades through the outbox; whole thing is one transaction
}
```
(Persistence calls shown with Marten per the docs; with EF Core use a `DbContext` parameter instead.)

## Key Takeaways
1. Add `AddWolverineHttp()` + `MapWolverineEndpoints()`; Wolverine.HTTP coexists with Minimal API/MVC in one app.
2. The signature drives binding, status codes and OpenAPI; avoid boilerplate attributes.
3. Tuple returns separate "HTTP response" from "side effects".
4. Load/Validate/Before methods give a pure-function endpoint with early exit via `IResult`/`ProblemDetails`/`[Required]`.
5. Harden defaults for payments: `RejectUnparseableQueryValues = true`, beware null-to-204.
6. Not required for migration: `bus.InvokeAsync(cmd)` inside existing Minimal API endpoints works but loses outbox auto-enrollment and the codegen performance shortcuts.

## Connects To
ch15 (middleware, validation, auth, versioning), ch16 (gRPC shares handlers); handler/middleware, outbox and persistence chapters; MassTransit consumers map to Wolverine handlers.

## Source pages
docs/guide/http/index.md, endpoints.md, integration.md, routing.md, mediator.md, messaging.md, querystring.md, as-parameters.md, middleware.md (Required inputs)
