# Chapter 14: [Containerized] Implement Resilient Applications — Partial Failure, Retries, EF Core Resiliency, HttpClientFactory, Polly, Circuit Breaker

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 7. Depth: study.*

## Core Idea
Partial failure is guaranteed in distributed systems, so combine asynchronous integration (to stop ripple effects) with client-side defenses — timeouts, retries with exponential backoff + jitter, circuit breakers, bulkheads, fallbacks — implemented through `IHttpClientFactory` typed clients with Polly policies for HTTP and EF Core execution strategies for SQL.

## Frameworks Introduced
- **Why partial failures amplify**: blocked threads waiting on slow dependencies exhaust the thread pool → the whole app becomes unresponsive. Long sync HTTP chains multiply outbound calls (1:4 fan-out) and availability: 50 dependencies at 99.99% each ≈ hours of downtime per month.
- **Six strategies to handle partial failure** (book's list):
  1. *Asynchronous communication* between internal services (primary defense).
  2. *Retries with exponential backoff* — for transient faults (container moved, DB failover); without a circuit breaker they can DoS your own service.
  3. *Timeouts* — never block indefinitely.
  4. *Circuit Breaker* — trip after N failures, fail fast for a break period, then probe (half-open) and close on success.
  5. *Fallbacks* — cached/default data; suitable for queries, hard for commands.
  6. *Limit queued requests (Bulkhead)* — Polly Bulkhead Isolation (SemaphoreSlim throttle + queue) sheds load before failures accumulate; its fill level can drive autoscaling.
- **Retry vs Circuit Breaker**: retry assumes the operation will eventually succeed; breaker prevents operations likely to fail. Combine them, but the retry must stop when the breaker reports a non-transient fault (`BrokenCircuitException`).
- **Jitter**: add decorrelated jitter (`Backoff.DecorrelatedJitterBackoffV2(medianFirstRetryDelay, retryCount)`) to avoid synchronized retry storms.
- **EF Core connection resiliency**: `EnableRetryOnFailure(maxRetryCount: 10, maxRetryDelay: 30s)`; each query/SaveChanges retried as a unit. With explicit `BeginTransaction` (e.g., business DbContext + `IntegrationEventLogContext`), wrap in `Database.CreateExecutionStrategy().ExecuteAsync(...)` (`ResilientTransaction`, ch07).
- **HttpClient problems → `IHttpClientFactory`**:
  - `new HttpClient()` per request → socket exhaustion (`SocketException`); static singleton → stale DNS.
  - Root cause is the `HttpMessageHandler`; the factory pools handlers (default lifetime 2 min; `SetHandlerLifetime`) and hands out cheap transient `HttpClient`s.
  - Alternative without DI: singleton `HttpClient` over `SocketsHttpHandler { PooledConnectionLifetime = ... }`.
  - Usage styles: direct, named clients, **typed clients (Service Agent pattern — recommended)**, generated clients.
  - Outgoing middleware: `AddHttpMessageHandler<T>` (e.g., `HttpClientAuthorizationDelegatingHandler` forwarding bearer tokens) + `AddPolicyHandler(policy)` (Polly).
- **Book-era vs later eShop**: from eShop release 3.0 HTTP resiliency moved to a **Linkerd service mesh** (transparent retries in Kubernetes); Polly stayed for DB connections at startup.
- **Manual breaker control**: Polly `Isolate()`/`Reset()` behind a secured endpoint to deliberately isolate a downstream system during upgrades.

## Key Concepts
- **Transient fault**: self-correcting failure (network blip, failover, throttling).
- **Exponential backoff**: wait `2^attempt` seconds between retries.
- **Circuit states**: closed → open (fail fast) → half-open (trial) → closed/open.
- **`HttpPolicyExtensions.HandleTransientHttpError()`**: 5xx, 408, `HttpRequestException`.
- **Typed client**: class taking `HttpClient` in its constructor, registered with `AddHttpClient<TInterface,TImpl>()` (transient).
- **`Microsoft.Extensions.Http.Polly`**: bridge package providing `AddPolicyHandler`.
- **Execution strategy**: EF Core retry policy (`SqlServerRetryingExecutionStrategy`).
- **Bulkhead**: isolation limiting concurrent calls to a dependency.

## Mental Models
- Think of **retries as amplifiers**: every retry multiplies load on a struggling service; the breaker is the governor.
- Use **retries for transient faults, breakers for persistent ones, bulkheads for overload, fallbacks for degraded UX**.
- Think of **resilience in a saga** as two layers: transport retries (Polly, broker redelivery) make delivery likely; idempotent handlers (ch07, ch13) make the inevitable duplicates safe.
- Prefer **platform resilience (mesh, broker redelivery)** when available, code-level policies when you need business-aware handling (friendly messages on `BrokenCircuitException`).

## Anti-patterns
- **`using (var client = new HttpClient())` per call**.
- **Retrying non-idempotent operations blindly** (e.g., payment POST without an idempotency key).
- **Retry without backoff/jitter**: thundering herd.
- **Retry without circuit breaker**: self-inflicted DoS.
- **Unbounded waits / no timeouts**.
- **Retrying 404 by default** — the book's sample does `OrResult(NotFound)` for startup ordering; don't copy blindly.
- **User-initiated transactions under EF retry strategy without `CreateExecutionStrategy`**.

## Code Examples
```csharp
builder.Services.AddHttpClient<IBasketService, BasketService>()
    .SetHandlerLifetime(TimeSpan.FromMinutes(5))
    .AddHttpMessageHandler<HttpClientAuthorizationDelegatingHandler>()
    .AddPolicyHandler(GetRetryPolicy())
    .AddPolicyHandler(GetCircuitBreakerPolicy());

static IAsyncPolicy<HttpResponseMessage> GetRetryPolicy() =>
    HttpPolicyExtensions.HandleTransientHttpError()
        .WaitAndRetryAsync(Backoff.DecorrelatedJitterBackoffV2(
            medianFirstRetryDelay: TimeSpan.FromSeconds(1), retryCount: 5));

static IAsyncPolicy<HttpResponseMessage> GetCircuitBreakerPolicy() =>
    HttpPolicyExtensions.HandleTransientHttpError()
        .CircuitBreakerAsync(handledEventsAllowedBeforeBreaking: 5,
                             durationOfBreak: TimeSpan.FromSeconds(30));
```
- **What it demonstrates**: Polly v7-style policies attached to a typed client (retry outermost, breaker inner). In .NET 8+ prefer `Microsoft.Extensions.Http.Resilience` / Polly v8 (`AddStandardResilienceHandler`).

## Reference Tables

| Strategy | Handles | Polly policy (v7) | Pitfall |
|---|---|---|---|
| Retry + backoff + jitter | transient faults | `WaitAndRetryAsync` | amplifies load |
| Timeout | hung calls | `TimeoutAsync` | too short → false failures |
| Circuit breaker | persistent faults | `CircuitBreakerAsync` / Advanced | needs friendly handling of open state |
| Bulkhead | overload, resource exhaustion | `BulkheadAsync` | rejected calls need handling |
| Fallback | degraded UX for queries | `FallbackAsync` | unsuitable for commands |

| Book default | Value |
|---|---|
| HTTP retry | 6 attempts, 2^n seconds |
| Circuit breaker | open after 5 consecutive faults, 30 s break |
| Handler lifetime | 2 min default (sample sets 5 min) |
| EF retry | 10 retries, max 30 s delay |

## Worked Example
**Basket outage seen from the MVC web app.**
1. Basket starts returning 500 (eShop's `/failing?enable` middleware simulates it).
2. `CartController.Index` calls `_basketSvc.GetBasket(user)` via the typed client.
3. Retry policy retries with backoff; each failure also counts toward the breaker.
4. After 5 consecutive handled faults the breaker opens; subsequent calls throw `BrokenCircuitException` immediately for 30 s — no load on Basket, no blocked threads in MVC.
5. The controller catches `BrokenCircuitException` and shows "Basket Service is inoperative, please try later on" instead of an error page.
6. After 30 s the breaker goes half-open; one trial call succeeds → closed; fails → open again.
- Startup variant: when docker-compose starts all containers, SQL Server/RabbitMQ come up late; retries (HTTP, EF `EnableRetryOnFailure`, event-bus publish) absorb the ordering problem — `depends_on` only waits for the process, not readiness.

## Key Takeaways
1. First defense: asynchronous integration; second: client-side resilience policies.
2. Always pair retries (with backoff + jitter) with a circuit breaker and timeouts.
3. Use `IHttpClientFactory` typed clients; never new-up `HttpClient` per call.
4. Enable EF Core retry-on-failure; wrap explicit transactions in an execution strategy.
5. Handle breaker-open states with business-friendly fallbacks.
6. Only retry idempotent operations, or make them idempotent first.
7. Book APIs are Polly v7 / .NET 7 era; modern .NET uses Polly v8 resilience pipelines.

## Connects To
- **ch07**: `ResilientTransaction` for outbox writes.
- **ch13**: idempotent commands that make retries safe.
- **ch21**: [Cloud Native] resiliency patterns, Azure built-in retries, service mesh.
