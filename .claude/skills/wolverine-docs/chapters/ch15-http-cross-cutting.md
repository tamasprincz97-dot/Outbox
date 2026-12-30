# Chapter 15: Wolverine.HTTP Cross-Cutting Concerns

## Core Idea
Everything cross-cutting in Wolverine.HTTP is expressed as generated-in middleware (`Before`/`After`/`Finally`/`OnException` methods, `IHttpPolicy`, `HttpChain` configuration) plus normal ASP.NET Core pieces (`[Authorize]`, OpenAPI, output cache, rate limiting). Wolverine endpoints are real ASP.NET Core endpoints, so ASP.NET middleware (mTLS, auth, Asp.Versioning) keeps working in front of them.

## Frameworks Introduced
- **HTTP middleware** - methods named `Before`, `BeforeAsync`, `After`, `Finally`, `Load`, `Validate`; apply via implied class methods, `[Middleware(typeof(X))]`, `opts.AddMiddleware(typeof(X), chain => filter)`, or `Configure(HttpChain)`. Before-methods may return `IResult` (stops unless `WolverineContinue`), `ProblemDetails`, or null.
- **`IHttpPolicy`** - `Apply(IReadOnlyList<HttpChain>, GenerationRules, IServiceContainer)`; register `opts.AddPolicy<T>()`. Lambda form: `opts.ConfigureEndpoints(chain => ...)`. `IResourceWriterPolicy` customizes writing of the primary result.
- **Validation** - hand-written `ProblemDetails` before-method; `opts.UseDataAnnotationsValidationProblemDetailMiddleware()`; `opts.UseFluentValidationProblemDetailMiddleware()` (package `WolverineFx.Http.FluentValidation`, plus `UseFluentValidation()` from `WolverineFx.FluentValidation`). Failures -> 400 `application/problem+json`. A ProblemDetails before-method also adds OpenAPI 400 metadata (override with `[ProducesResponseType(typeof(ProblemDetails), 418)]`).
- **`OnException`/`OnExceptionAsync`** - first param is the exception type; returns `ProblemDetails`/`IResult`; exception is swallowed after handling; most-derived match wins; `Finally` still runs; register globally with `opts.AddMiddleware(typeof(GlobalExceptionMiddleware))`. Built-ins exist for concurrency conflict -> 409 and unknown tenant -> 404 (6.39).
- **Idempotency keys** - `[Deduplicated]` on an endpoint; requires `Durability.MessageDeduplicationMode`; reads the `Idempotency-Key` header; repeat -> 409 ProblemDetails (`DuplicateStatusCode` per endpoint, `opts.DefaultDuplicateStatusCode` globally; any 2xx = bare status), missing key -> 400. Relevant to payment-create POSTs.
- **API versioning** - native `opts.UseApiVersioning(v => ...)` (URL-segment only, needs just `Asp.Versioning.Abstractions` 10.x, rewrites `/orders` -> `/v1/orders`, supports `[ApiVersion]`, `[MapToApiVersion]`, `[ApiVersionNeutral]`, `v.Sunset(..)`/`v.Deprecate(..)` with RFC 8594/9745 headers, `UnversionedPolicy.PassThrough`) **or** the bridge `WolverineFx.Http.AspVersioning` with `opts.UseAspVersioning()`, which delegates to your own `AddApiVersioning(...)` (header/query/media-type readers). Using both throws.

## Key Concepts
- **Auth** - `[Authorize]`/`[AllowAnonymous]` work; `opts.RequireAuthorizeOnAll()` = `ConfigureEndpoints(e => e.RequireAuthorization())`. `opts.EnableRelayOfUserName = true` (in `UseWolverine`) relays `ClaimsPrincipal.Identity.Name` to `IMessageContext.UserName`, outgoing envelopes, Marten `LastModifiedBy`, and OTel `enduser.id`.
- **Scoped services** - default is an isolated scope when service location is needed; `opts.ServiceProviderSource = ServiceProviderSource.FromHttpContextRequestServices` or `opts.SourceServiceFromHttpContext<T>()` shares services populated by ASP.NET middleware.
- **Correlation id** - `RequestIdPolicy` copies `X-Correlation-ID` to the message context for endpoints using the bus; `opts.ApplyCorrelationIdHeaderToAllEndpoints = true` extends it to every endpoint.
- **Multi-tenancy** - `opts.TenantId.IsRequestHeaderValue/IsClaimTypeNamed/IsQueryStringValue/IsRouteArgumentNamed/IsSubDomainName/DefaultIs/DetectWith<T>()` (fall-through, first hit wins); `AssertExists()` rejects a missing tenant; the string sets `MessageContext.TenantId` and picks the Marten session. Tenant ids are strings; no built-in EF Core tenancy. Beware: ASP.NET scoped-DI tenancy tricks do not flow into Wolverine's own scope.
- **OpenAPI** - inferred: JSON bodies, text/plain strings, 200/500/(404); extend with ASP.NET attributes (`[Tags]`, `[ProducesResponseType]`), `chain.Metadata.Add/Finally(...)`, `IEndpointMetadataProvider`; a Swashbuckle `IOperationFilter` can read `HttpChain`; also works with `Microsoft.AspNetCore.OpenApi`, NSwag, Scalar.
- **Other built-ins** - content negotiation, output caching and rate limiting via ASP.NET attributes or `ConfigureEndpoints`, antiforgery (auto on form endpoints), multipart and streaming uploads, SSE/streaming responses, `[FromHeader]`, System.Text.Json (default) or Newtonsoft.
- **HTTP messaging transport** - Wolverine-to-Wolverine messages over HTTP with durable outbox and WAN patterns (not needed when RabbitMQ is the transport).
- **Endpoint testing** - Alba `Scenario(...)` plus `TrackedHttpCall` to assert published messages.

## Mental Models
- Use a `Validate` method returning `ProblemDetails` when the check needs the loaded entity; use FluentValidation middleware for request-shape-only rules.
- Use native versioning for lowest overhead with URL segments; use the bridge when migrating existing Asp.Versioning. The payment app already uses Asp.Versioning with Minimal APIs, so existing Minimal API routes stay versioned by it; only new Wolverine endpoints need either option.
- Use `[Deduplicated]` for client-retried POSTs; at-least-once inbound message dedup (e.g. GIRO redelivery) is a handler-side idempotency concern.

## Anti-patterns
- Smuggling state through the ASP.NET scoped container and expecting Wolverine to see it (opt in knowingly).
- Mixing `UseApiVersioning` and `UseAspVersioning`.
- Returning the request type from externally registered middleware (only class-local `Before` may replace an immutable request).
- IoC-heavy FluentValidators (force service location); write `ValidateAsync` on the endpoint instead.
- `ExtensionDiscovery.ManualOnly` without `opts.UseFluentValidationProblemDetail()`.

## Code Examples
```cs
app.MapWolverineEndpoints(opts =>
{
    opts.RequireAuthorizeOnAll();
    opts.UseFluentValidationProblemDetailMiddleware();
    opts.RejectUnparseableQueryValues = true;
    opts.TenantId.IsClaimTypeNamed("tenant");
    opts.TenantId.AssertExists();
    opts.UseApiVersioning(v => v.UnversionedPolicy = UnversionedPolicy.PassThrough);
    opts.AddMiddleware(typeof(GlobalExceptionMiddleware));
    opts.ConfigureEndpoints(c => c.WithMetadata(new CustomMetadata()));
});
```
```cs
public static class StampEndpoint {            // replaces the immutable body before the main method
    public static StampedRequest Before(StampedRequest r) => r with { StampedBy = "sync" };
}
```

## Worked Example
Payment-create endpoint: authorization + idempotency + validation + cascaded event:
```cs
[Authorize, Deduplicated]
[WolverinePost("/v1/payments")]
public static (CreationResponse, PaymentRequested) Post(CreatePayment cmd, PaymentsDbContext db) { ... }
```
Request flow: ASP.NET auth/mTLS -> Wolverine tenant detection -> idempotency claim -> FluentValidation (400 ProblemDetails) -> main method -> transaction commit -> outbox flush.

## Key Takeaways
1. All Wolverine HTTP middleware is codegen-woven; short-circuit with `IResult`/`ProblemDetails`/null.
2. Use `IHttpPolicy`/`ConfigureEndpoints` for conventions across endpoints.
3. ProblemDetails is the common error currency (validation, exceptions, idempotency).
4. `[Authorize]` and ASP.NET middleware (mTLS, Asp.Versioning) coexist unchanged.
5. Versioning is native or via the Asp.Versioning bridge, never both.
6. Opt-in flags matter: user-name relay, correlation-id-for-all, strict query parsing.

## Connects To
ch14 (endpoint model), ch16 (gRPC mirrors tenancy, idempotency, validation); idempotency/durability, multi-tenancy and handler middleware chapters.

## Source pages
docs/guide/http/middleware.md, policies.md, problemdetails.md, validation.md, fluentvalidation.md, exception-handling.md, security.md, multi-tenancy.md, metadata.md, versioning.md, deduplication.md, integration.md, conneg.md, json.md, output-caching.md, rate-limiting.md, antiforgery.md, files.md, streaming.md, transport.md, integration-testing.md
