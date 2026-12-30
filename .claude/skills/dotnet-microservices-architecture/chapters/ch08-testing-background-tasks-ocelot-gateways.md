# Chapter 8: [Containerized] Testing, Background Tasks (IHostedService / GracePeriodManagerService), and Ocelot API Gateways

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 5 (final sections). Depth: reference (background-task part slightly deeper because it drives the Ordering grace period).*

## Core Idea
Test each microservice at unit, integration (TestServer), functional, and multi-service levels; run time-driven process steps such as the Ordering grace period as `BackgroundService` hosted services that poll the DB and publish integration events; and front the system with several thin Ocelot (or Envoy) BFF gateways plus optional aggregator services.

## Frameworks Introduced
- **Test levels for microservices**: unit (controllers/handlers with mocks; xUnit + Moq), integration (in-memory `TestServer` / `WebApplicationFactory`, real infra via compose), functional per microservice (`{Service}.FunctionalTests`), and application-level functional tests spanning services (`Application.FunctionalTests`), driven by test-specific docker-compose files. Limit slow integration tests.
- **Hosted services**: `IHostedService` (`StartAsync`/`StopAsync`) tied to host lifetime; derive from `BackgroundService` and implement `ExecuteAsync(stoppingToken)`.
  - Host choice: put background tasks in the web host, or in a separate generic `IHost` process/container so they scale independently (eShop separates Ordering background tasks).
  - Uses: DB polling, cache refresh, queue consumers, scheduled jobs.
  - Shutdown: default 5 s grace (`UseShutdownTimeout` / `HostOptions.ShutdownTimeout` to change); honor the token.
  - Deployment caveat: IIS/App Service app-pool recycling can kill hosts; orchestrators keep N instances; Azure Functions or Windows Services are alternatives.
- **GracePeriodManagerService (Ordering)**: loop every `CheckUpdateTime`: query orders still `Submitted` whose grace period (`GracePeriodTime`) has elapsed, publish `GracePeriodConfirmedIntegrationEvent(orderId)` for each, then `Task.Delay`. This time-based trigger advances the Ordering process (ch13 Worked Example).
- **Ocelot API Gateway**: an ASP.NET Core app + `configuration.json` routes (`Routes`, formerly `ReRoutes`): `UpstreamPathTemplate`/`UpstreamHttpMethod` (client-facing) → `DownstreamPathTemplate`/`DownstreamScheme`/`DownstreamHostAndPorts` (internal service). Optional `AuthenticationOptions` (JWT bearer via IdentityServer), rate limiting, QoS (Polly-based circuit breaker), caching.
  - One Ocelot Docker image reused for several BFFs (`webshoppingapigw`, `mobileshoppingapigw`, `webmarketingapigw`, `mobilemarketingapigw`) by mounting different configuration files.
  - Aggregator services (e.g., Web.Shopping.HttpAggregator) for multi-service composition; gateways stay routing-only.
  - Kubernetes: put an Ingress (e.g., NGINX) in front of the BFF gateways.
  - Later eShop versions replaced Ocelot with **Envoy** (WebSocket/gRPC support); Ocelot v16+ renamed `ReRoutes` → `Routes`.

## Key Concepts
- **`BackgroundService`**: abstract base implementing `IHostedService` with a stopping `CancellationTokenSource`.
- **`AddHostedService<T>()`**: registration.
- **TestServer**: in-memory host for integration tests without network.
- **BFF gateway**: per-client-type gateway.
- **Aggregator**: dedicated service composing multiple downstream calls for one client operation.
- **Upstream/Downstream**: client-facing vs internal route templates in Ocelot.

## Mental Models
- Think of a grace period as **a timer that turns into an event**: background polling converts elapsed time into an integration event that the domain can react to.
- Use **"gateway = routing + cross-cutting; aggregator = composition"** to keep gateways from becoming monoliths.
- Prefer a **separate host for background work** when it must scale or fail independently of the API.

## Anti-patterns
- **Raw background threads / `Task.Run` without hosting**: killed abruptly at shutdown, no graceful cleanup.
- **Ignoring the stopping token**: forced kill after the shutdown timeout, half-finished work.
- **Single gateway aggregating everything**: monolithic aggregator coupling all services.
- **Exposing internal service ports in production** (compose `ports:` mappings meant for dev only).

## Code Examples
```csharp
public class GracePeriodManagerService : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // SELECT Id FROM ordering.orders WHERE DATEDIFF(minute, OrderDate, GETDATE()) >= @GracePeriodTime
            //   AND OrderStatusId = 1 (Submitted)
            foreach (var orderId in GetConfirmedGracePeriodOrders())
                _eventBus.Publish(new GracePeriodConfirmedIntegrationEvent(orderId));

            try { await Task.Delay(_settings.CheckUpdateTime, stoppingToken); }
            catch (TaskCanceledException) { /* shutting down */ }
        }
    }
}
```
- **What it demonstrates**: time-driven process step published as an integration event (simplified; query shape from the reference repo).

## Reference Tables

| Test type | Scope | eShop location |
|---|---|---|
| Unit | class/handler/controller, mocks | `{Service}.UnitTests` |
| Integration | service + real infra (TestServer, DB containers) | `{Service}.FunctionalTests` |
| Functional (service) | one microservice end to end | `{Service}.FunctionalTests` |
| Functional (application) | flows across services | `Application.FunctionalTests` |

| Ocelot key | Meaning |
|---|---|
| `UpstreamPathTemplate` | path the client calls on the gateway |
| `UpstreamHttpMethod` | allowed verbs |
| `DownstreamPathTemplate` | path on the internal service |
| `DownstreamHostAndPorts` | internal DNS name + port (e.g., `catalog-api:80`) |
| `AuthenticationOptions` | auth provider key + scopes |

## Key Takeaways
1. Mix fast unit tests with a limited set of TestServer/compose-based integration tests.
2. Implement scheduled/polling work as `BackgroundService`; respect cancellation.
3. The Ordering grace period is a polling hosted service publishing `GracePeriodConfirmedIntegrationEvent`.
4. Use several thin BFF gateways; put composition in aggregator services.
5. Ocelot is fine for simple gateways; eShop moved to Envoy; consider Azure API Management in Azure.

## Connects To
- **ch03**: API Gateway pattern rationale.
- **ch13**: Ordering process steps triggered by the grace period event.
- **ch18**: [Cloud Native] gateways (Application Gateway, API Management) and aggregators.
