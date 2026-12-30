# Chapter 15: [Containerized] Health Monitoring, Security (AuthN/AuthZ, Secrets), and Key Takeaways

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 7 (Health monitoring), ch. 8 (security), ch. 9 (takeaways). Depth: reference.*

## Core Idea
Expose a `/hc` health endpoint per service that checks its real dependencies (SQL, Redis, RabbitMQ, storage) so orchestrators and watchdogs can route and roll out safely; authenticate centrally (gateway or STS issuing JWTs), authorize with roles/policies, and keep secrets out of code (env vars / Secret Manager in dev, Azure Key Vault in prod).

## Frameworks Introduced
- **ASP.NET Core health checks** (`Microsoft.Extensions.Diagnostics.HealthChecks`): `AddHealthChecks().AddCheck(...)`; custom `IHealthCheck` (e.g., `SqlConnectionHealthCheck` running `SELECT 1`); a service is healthy only if all checks pass. Keep checks cheap.
- **AspNetCore.Diagnostics.HealthChecks** (open-source): ready-made checks — `AddSqlServer`, `AddRedis`, `AddRabbitMQ`, `AddAzureServiceBusTopic`, `AddAzureBlobStorage`, etc.; `MapHealthChecks("/hc", new HealthCheckOptions { ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse })`, plus a liveness endpoint (`/liveness`) with only a self check.
- **Watchdog**: a separate service (`HealthChecks.UI`) polling each service's `/hc` and showing a dashboard; can trigger alerts/actions.
- **Orchestrator use of health**: stop routing to unhealthy instances, restart them, gate rolling upgrades (e.g., upgrade a fraction of nodes at a time, roll back on unhealthy).
- **Advanced monitoring**: metrics + event streams visualized (Azure Monitor, Application Insights, Grafana) — see ch22.
- **Authentication patterns**:
  - Centralized at the API Gateway, or each service validating tokens issued by a **Security Token Service** (Identity microservice).
  - ASP.NET Core Identity (users/roles store, 2FA), external providers (Microsoft, Google, Facebook, Twitter), OpenID Connect/OAuth 2.0 via **IdentityServer4** / OpenIddict (eShop's Identity.API) or Azure AD.
  - Services consume **JWT bearer tokens** (`AddAuthentication().AddJwtBearer(options => { options.Authority = identityUrl; options.Audience = "orders"; })`); HTTPS only.
- **Authorization**: `[Authorize]`, role-based (`[Authorize(Roles = "Administrator")]`), policy-based (`AddPolicy` with `RequireRole`, `RequireClaim`, custom `IAuthorizationRequirement` + handler); minimal APIs use `.RequireAuthorization()`.
- **Secrets**: environment variables (hierarchy via `:` / `__`), Secret Manager (`dotnet user-secrets`) for dev, **Azure Key Vault** for prod (register last so it overrides; managed identity preferred over client secrets).
- **Book key takeaways**: containers as unit of deployment; microservices for large, evolving systems only; DDD + SOA heritage; challenges = fragmented data, resilient communication, eventual consistency, operational complexity; resilient mechanisms either from infrastructure (orchestrators, service buses) or custom; orchestrators are essential at scale.

## Key Concepts
- **Liveness vs readiness**: process alive vs dependencies ready.
- **`/hc` endpoint**: eShop convention for health status JSON.
- **STS**: service issuing security tokens (IdentityServer).
- **Audience / scope**: token target ("orders", "basket").
- **Policy-based authorization**: named rule sets evaluated by handlers.

## Mental Models
- Treat **health checks as part of the deployment contract**: they decide whether your new version goes live.
- Use **"authenticate once at the edge, validate tokens everywhere"**; never trust internal network position alone.
- Treat **secrets as configuration that must never touch source control**.

## Anti-patterns
- **Expensive health checks** (heavy queries) hammering dependencies.
- **Readiness checks that include downstream microservices** — cascading "unhealthy" across the fleet.
- **Passing JWTs over plain HTTP**.
- **Secrets in appsettings.json committed to git**.

## Code Examples
```csharp
builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy())
    .AddSqlServer(builder.Configuration["ConnectionString"], name: "OrderingDB-check")
    .AddRabbitMQ($"amqp://{builder.Configuration["EventBusConnection"]}", name: "ordering-rabbitmqbus-check");

app.MapHealthChecks("/hc", new HealthCheckOptions
{
    Predicate = _ => true,
    ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse
});
app.MapHealthChecks("/liveness", new HealthCheckOptions { Predicate = r => r.Name.Contains("self") });
```
- **What it demonstrates**: readiness (`/hc`, all dependencies) vs liveness (`/liveness`, self only) in an eShop-style service.

## Reference Tables

| Concern | Dev | Production |
|---|---|---|
| Secrets | env vars, Secret Manager | Azure Key Vault (+ managed identity) |
| Identity provider | IdentityServer container | Azure AD / Entra ID, hosted IdP |
| Health dashboard | HealthChecks.UI watchdog | Azure Monitor / App Insights alerts |

## Key Takeaways
1. Every service exposes liveness and readiness endpoints; orchestrators act on them.
2. Use AspNetCore.Diagnostics.HealthChecks for SQL/Redis/RabbitMQ/Service Bus checks.
3. Centralize authentication (STS/IdP), validate JWTs in each service, authorize with policies.
4. Keep secrets out of code; Key Vault in production.
5. Microservices pay off only for large, evolving systems — the book's closing caution.

## Connects To
- **ch04**: health vs diagnostics concepts.
- **ch08**: gateways as authentication front door.
- **ch22**: [Cloud Native] monitoring, identity, security in Azure.
