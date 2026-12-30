# Chapter 9: [Containerized] Simplified CQRS in the Ordering Microservice — Queries with Dapper and ViewModels

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 6 (opening sections). Depth: study.*

## Core Idea
Apply DDD constraints only where state changes (commands), and let queries bypass the domain model entirely: Ordering uses one database but two logical models — an EF Core aggregate-based write model and Dapper SQL queries returning client-shaped ViewModels — the "simplified CQRS" that eShopOnContainers recommends as the default.

## Frameworks Introduced
- **CQS → CQRS**:
  - *CQS* (Bertrand Meyer): each method either returns data (query, side-effect free) or changes state (command) — never both.
  - *CQRS* (Greg Young, Udi Dahan): separate *models* (and optionally stores/processes) for reads and writes; can extend to separate read DB and Event Sourcing — **not** used in eShop.
- **Simplified CQRS (eShop Ordering)**:
  - When: a complex domain needing DDD on writes, with UI queries that cut across aggregates.
  - How: (1) write side — commands → MediatR handlers → aggregates → repositories → EF Core; (2) read side — `IOrderQueries` with raw SQL via Dapper on the *same* DB, joining any tables, returning ViewModels; (3) no aggregate rules on reads.
  - Cost: schema changes affect both EF mappings and hand-written SQL.
- **"CQRS and DDD are patterns, not architectures"**: architectural styles (microservices, SOA, EDA) describe the whole system; CQRS/DDD describe the inside of one BC. Forcing them everywhere "leads to failure" — many BCs should be CRUD.
- **ViewModel choice — dynamic vs static DTOs**:
  - Dynamic (`QueryAsync<dynamic>`): agile early; no Swagger types, weak contract.
  - Static DTO/record (`OrderSummary`): explicit contract, works with `[ProducesResponseType]`, better long-term.
  - Book's experience: start dynamic, refactor to static once stable.
- **Query-side technology menu**: EF Core projections, AutoMapper projections, stored procedures, views, materialized views, micro-ORM (Dapper), ADO.NET.

## Key Concepts
- **Query (CQRS)**: side-effect-free, therefore idempotent — safe to repeat.
- **Command (CQRS)**: intent to change state; goes through domain rules.
- **ViewModel / DTO**: data shaped for a client screen, independent of domain entities.
- **`IOrderQueries`**: read-side service in `Ordering.API/Application/Queries`.
- **Dapper**: micro-ORM; `SqlConnection.QueryAsync<T>(sql)`.
- **`[ProducesResponseType]`**: documents return types/status codes for Swagger.

## Mental Models
- Think of aggregates as **consistency boundaries for writes**; reading through them adds complexity without benefit.
- Use **"same database, two models"** as the cheap first step; move to a separate read store (fed by events) only when performance or scale demands it.
- Treat **queries as idempotent by nature** and commands as the only place needing idempotency machinery (ch13).

## Anti-patterns
- **Loading aggregates to build list screens**: N+1 loads and repository bloat.
- **CQRS + Event Sourcing as the default architecture for the whole system**.
- **Dynamic ViewModels in long-lived public APIs**: undocumented, fragile contracts.
- **Adding query methods to repositories for every screen**: repositories are for aggregates.

## Code Examples
```csharp
public record OrderSummary(int ordernumber, DateTime date, string status, double total);

public class OrderQueries : IOrderQueries
{
    private readonly string _connectionString;
    public OrderQueries(string cs) => _connectionString = cs;

    public async Task<IEnumerable<OrderSummary>> GetOrdersFromUserAsync(Guid userId)
    {
        using var connection = new SqlConnection(_connectionString);
        return await connection.QueryAsync<OrderSummary>(
            @"SELECT o.[Id] AS ordernumber, o.[OrderDate] AS [date], os.[Name] AS [status],
                     SUM(oi.units * oi.unitprice) AS total
              FROM [ordering].[Orders] o
              LEFT JOIN [ordering].[orderitems] oi ON o.Id = oi.orderid
              LEFT JOIN [ordering].[orderstatus] os ON o.OrderStatusId = os.Id
              LEFT JOIN [ordering].[buyers] ob ON o.BuyerId = ob.Id
              WHERE ob.IdentityGuid = @userId
              GROUP BY o.[Id], o.[OrderDate], os.[Name]
              ORDER BY o.[Id]", new { userId });
    }
}
```
- **What it demonstrates**: read side joins across aggregate tables (Order, OrderItem, OrderStatus, Buyer) freely, returning a record DTO.

## Reference Tables

| Aspect | Write side (commands) | Read side (queries) |
|---|---|---|
| Entry | `IMediator.Send(command)` | `IOrderQueries` from controller |
| Model | DDD aggregates (Order, Buyer) | ViewModels/DTOs |
| Tech | EF Core + repositories + UoW | Dapper raw SQL |
| Rules | invariants, domain events | none (side-effect free) |
| Idempotency | must be engineered | inherent |

| ViewModel style | Pros | Cons |
|---|---|---|
| dynamic | fast iteration, SQL-driven shape | no Swagger types, implicit contract |
| static DTO / record | explicit contract, Swagger, compile-time | update DTO when SQL changes |

## Worked Example
**Order list screen in Ordering.**
1. Client: `GET /api/v1/orders` through the shopping BFF gateway.
2. `OrdersController.GetOrders()` gets the user id from `IIdentityService` and calls `_orderQueries.GetOrdersFromUserAsync(userId)` — no MediatR, no repository.
3. Dapper runs one SQL statement joining `Orders`, `orderitems`, `orderstatus`, `buyers`, aggregating totals in SQL.
4. Returns `IEnumerable<OrderSummary>` with `[ProducesResponseType(typeof(IEnumerable<OrderSummary>), 200)]` so Swagger documents it.
5. Contrast: the write path for `CreateOrder` goes through `IdentifiedCommand` → `CreateOrderCommandHandler` → `Order` aggregate → `IOrderRepository` → `UnitOfWork.SaveEntitiesAsync` (ch13).
- Saga relevance: the status column the list shows (`Submitted`, `AwaitingValidation`, `StockConfirmed`, `Paid`, `Shipped`, `Cancelled`) is written only by the command side as the order process advances; the read side just reflects it, eventually.

## Key Takeaways
1. Separate queries from commands even within one service and one database.
2. Use DDD/aggregates only on the write side; query freely across tables on the read side.
3. Use Dapper (or EF projections) for queries; return explicit DTOs once APIs stabilize.
4. CQRS/DDD are per-BC patterns; don't apply them to simple CRUD services.
5. Remember the hidden cost: schema changes touch EF mappings and SQL queries.

## Connects To
- **ch10**: aggregates and entities used by the write side.
- **ch13**: commands, MediatR pipeline.
- **ch19**: [Cloud Native] full CQRS with separate read stores and event sourcing.
