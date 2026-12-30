# Chapter 5: [Containerized] Designing eShopOnContainers, CRUD Microservices, and Multi-Container Composition

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 5 (first part). Depth: reference.*

## Core Idea
Pick each microservice's internal architecture by its complexity — simple CRUD (Catalog, Basket) for data-driven services, DDD + CQRS (Ordering) for the core domain — while all of them share the same external rules: own database, HTTP via API Gateways for clients, integration events over an event bus between services.

## Frameworks Introduced
- **eShopOnContainers architecture**: SPA/MVC/mobile clients → BFF API Gateways (Ocelot / Envoy in later versions) → microservices (Identity, Catalog, Basket, Ordering (+ its background-tasks host and SignalR hub), Payment, Marketing, Locations) → event bus (RabbitMQ in dev, Azure Service Bus in Azure).
  - Two communication types: HTTP through gateways for queries and client commands; asynchronous integration events for propagating updates.
- **External vs internal architecture**: the external architecture (microservices, events, gateways) is uniform; the internal one varies per service.
  - CRUD for simple services; DDD/Clean/N-layer for complex, changing domains; CQRS is applied inside a service, never as a top-level architecture for the whole app. "No one architecture pattern to rule them all."
- **Benefits vs downsides of microservices**: independent deploy/scale/teams, isolated failures, tech freedom vs distribution complexity, deployment complexity, no atomic cross-service transactions, higher total resources, client-to-service mismatch (→ gateways), and hard partitioning decisions.
- **Simple CRUD microservice (Catalog.API)**: ASP.NET Core Web API + EF Core `CatalogContext`; controllers query DbContext directly; DI registers DbContext with SQL retry options; Swagger (Swashbuckle/NSwag) for metadata; API versioning by URI, query string, or header.
- **Containers for dependencies in dev/test**: one `sqldata` SQL Server container hosts all service databases (dev convenience only), `basketdata` Redis, `rabbitmq` broker; names resolve through Docker's internal DNS. Seed and migrate on startup — including `IntegrationEventLogContext` — with retries because the DB container may not be ready.

## Key Concepts
- **Data-driven / CRUD microservice**: thin layers, domain model = data model.
- **docker-compose.yml / override**: base service definitions vs environment variables (`ConnectionString`, `EventBusConnection=rabbitmq`, ports).
- **Environment variables over appsettings**: compose/orchestrator injects config; same image everywhere.
- **Startup migration + seeding**: `MigrateDbContext<CatalogContext>(seed)` then `MigrateDbContext<IntegrationEventLogContext>()`.
- **Swagger/OpenAPI**: machine-readable contract enabling client generation and API exploration.

## Mental Models
- Use **CRUD where the domain is simple, DDD where the business rules churn** — over-engineering simple services is as bad as under-engineering the core domain.
- Think of **the outbox table as part of every publishing service's schema**: it must be migrated alongside the business DB.
- Treat **dev-time single DB container as a convenience, not a design**: each service still owns its own database.

## Anti-patterns
- **One architecture pattern for every service** (e.g., CQRS everywhere).
- **Assuming dependencies are up at startup**: containers start in any order; migrations must retry.
- **Production DBs in containers**; production Redis should be a PaaS (Azure Cache for Redis).
- **Direct client-to-microservice calls at scale**: chatty, protocol-unfriendly, hard to refactor.

## Code Examples
```csharp
builder.Services.AddDbContext<CatalogContext>(options =>
{
    options.UseSqlServer(builder.Configuration["ConnectionString"],
        sqlServerOptionsAction: sqlOptions =>
        {
            sqlOptions.MigrationsAssembly(typeof(Program).GetTypeInfo().Assembly.GetName().Name);
            // Connection resiliency for transient SQL failures (see ch14)
            sqlOptions.EnableRetryOnFailure(maxRetryCount: 10,
                maxRetryDelay: TimeSpan.FromSeconds(30), errorNumbersToAdd: null);
        });
});
```
- **What it demonstrates**: CRUD service DbContext registration with transient-fault retries built in.

## Reference Tables

| eShop service | Internal style | Store |
|---|---|---|
| Catalog.API | CRUD | SQL Server (+ IntegrationEventLog) |
| Basket.API | CRUD | Redis |
| Ordering.API | DDD + CQRS + MediatR | SQL Server (EF Core writes, Dapper reads) |
| Identity.API | ASP.NET Core Identity / IdentityServer | SQL Server |
| Marketing / Locations | CRUD | SQL Server / MongoDB (Cosmos DB API) |
| Payment.API | simulated, event-driven | none |

## Key Takeaways
1. Uniform external architecture, per-service internal architecture.
2. Use CRUD for Catalog/Basket-like services; reserve DDD/CQRS for complex domains like Ordering.
3. Externalize configuration via environment variables in compose/orchestrator.
4. Migrate the integration event log table with the business DB at startup, with retries.
5. Dev containers for SQL/Redis/RabbitMQ; managed services in production.

## Connects To
- **ch06–ch07**: integration events and event log used by Catalog.
- **ch09–ch13**: Ordering's DDD/CQRS internal architecture.
- **ch16**: [Cloud Native] eShopOnContainers mapped to Azure services.
