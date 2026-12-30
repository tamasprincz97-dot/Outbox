# Chapter 12: [Containerized] Infrastructure Persistence — Repositories, Unit of Work, EF Core Mapping, NoSQL

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 6 ("Design the infrastructure persistence layer" → "Use NoSQL databases"). Depth: study (condensed).*

## Core Idea
One repository per aggregate root (interface in Domain, EF Core implementation in Infrastructure) for loading and saving aggregates on the command side, with the scoped `DbContext` acting as the unit of work so every repository and domain-event handler in one request shares one transaction; queries skip repositories entirely.

## Frameworks Introduced
- **Repository pattern (DDD flavor)**:
  - One repository per aggregate root; never for child entities (`OrderItem` has no repository).
  - Enforce with `IRepository<T> where T : IAggregateRoot`.
  - Repositories hold only what commands need (`Add`, `Update`, `GetAsync`, `FindAsync`); read screens use CQRS queries.
  - Benefits: testability (mock repos instead of DbContext), decoupling domain/app from EF.
  - Counter-view quoted (Jimmy Bogard): with CQRS, repositories over EF may add little; use them where they help. The Aggregate + rich model matters more than repositories.
- **Repository vs classic DAL**: DAL performs immediate CRUD per call; repositories + UoW accumulate changes and commit once.
- **Unit of Work**: `IUnitOfWork { SaveChangesAsync; SaveEntitiesAsync }` implemented by `OrderingContext : DbContext, IUnitOfWork`. `SaveEntitiesAsync` dispatches domain events then saves (ch11).
- **Lifetimes**: `DbContext` *scoped* (per HTTP request / message scope) so repositories and handlers in the same scope share it; repositories scoped too. Singleton repositories holding a scoped DbContext cause concurrency bugs.
- **EF Core from a DDD perspective**:
  - POCO entities; fluent API in `IEntityTypeConfiguration<T>` classes (not data annotations in the domain).
  - Field mapping: private backing fields (`_orderItems`, `_buyerId`, `_orderStatusId`) with `UsePropertyAccessMode(PropertyAccessMode.Field)`; read-only collections.
  - Shadow properties for infrastructure-only columns.
  - `OwnsOne` for value objects; `Ignore(o => o.DomainEvents)`.
  - HiLo sequences (`UseHiLo("orderseq")`) give IDs before save, batch-friendly, no round trip per insert.
  - Separate schema per service (`ordering`), and the `requests` table (`ClientRequest`) for idempotent commands.
- **Query Specification pattern** (from eShopOnWeb): encapsulate criteria + includes + paging in `ISpecification<T>`; a generic repository applies it; avoid returning `IQueryable` from repositories.
- **NoSQL persistence**: aggregates map naturally to documents (Cosmos DB, MongoDB); domain classes can remain POCOs, but transactions/consistency semantics differ — moving a relational model to documents is not free. eShop's Locations service uses MongoDB API (works against Cosmos DB).

## Key Concepts
- **`IOrderRepository`**: `Add`, `Update`, `GetAsync(orderId)`; `UnitOfWork` property.
- **`IBuyerRepository`**: `Add`, `Update`, `FindAsync(identityGuid)`, `FindByIdAsync`.
- **Persistence model vs domain model**: EF config maps one onto the other without leaking into Domain.
- **Change tracker**: EF's built-in UoW; repositories don't duplicate it.
- **`ClientRequest` / `requests` table**: Id + Name + Time; backs `IRequestManager` for idempotency.

## Mental Models
- Think **"the DbContext *is* the unit of work; repositories are typed windows onto it."**
- Use **scoped lifetime as the transaction boundary**: everything resolved in a request/message scope commits together.
- Think of **repositories as aggregate loaders, not query APIs**.

## Anti-patterns
- **Repository per table/entity** (generic CRUD repos over children) — breaks aggregate encapsulation.
- **Data annotations in domain entities** for persistence config.
- **Returning `IQueryable` from repositories**: leaks persistence into callers.
- **Mismatched lifetimes** (singleton repository capturing scoped DbContext).
- **Assuming persistence ignorance means store ignorance**: NoSQL vs SQL changes aggregate design and transaction scope.

## Code Examples
```csharp
public class OrderRepository : IOrderRepository
{
    private readonly OrderingContext _context;
    public IUnitOfWork UnitOfWork => _context;
    public OrderRepository(OrderingContext context) => _context = context;

    public Order Add(Order order) => _context.Orders.Add(order).Entity;
    public void Update(Order order) => _context.Entry(order).State = EntityState.Modified;

    public async Task<Order> GetAsync(int orderId)
    {
        var order = await _context.Orders.Include(o => o.Address)
                                         .FirstOrDefaultAsync(o => o.Id == orderId);
        if (order != null)
            await _context.Entry(order).Collection(i => i.OrderItems).LoadAsync();
        return order;
    }
}
```
- **What it demonstrates**: aggregate-level repository exposing the DbContext as `IUnitOfWork`; loads the whole aggregate.

## Reference Tables

| Mapping need | EF Core feature |
|---|---|
| value object in owner table | `OwnsOne(o => o.Address)` |
| private collection | backing field + `PropertyAccessMode.Field` |
| column without property | field-only mapping / shadow property |
| IDs before save | `UseHiLo("orderseq", schema)` |
| skip domain events | `Ignore(o => o.DomainEvents)` |
| enumeration class | FK `_orderStatusId` + `HasOne(o => o.OrderStatus)` |

| Lifetime | DbContext | Repository |
|---|---|---|
| Recommended | Scoped | Scoped |
| Avoid | Singleton/Transient (breaks shared UoW) | Singleton (captures scoped context) |

## Worked Example
**Status-change command on the write side (repository + UoW).**
1. `SetPaidOrderStatusCommandHandler.Handle(cmd)` calls `_orderRepository.GetAsync(cmd.OrderNumber)` → loads Order + Address + items into the scoped `OrderingContext`.
2. If null → return false (unknown order; idempotent no-op on redelivery to a deleted order).
3. `order.SetPaidStatus()` — aggregate validates the transition and raises `OrderStatusChangedToPaidDomainEvent`.
4. `await _orderRepository.UnitOfWork.SaveEntitiesAsync()` → dispatches the domain event (handler records `OrderStatusChangedToPaidIntegrationEvent` in the log via the same scoped context/transaction) → `SaveChangesAsync`.
5. The MediatR transaction behavior commits and publishes the logged integration events (ch13).
- Why it works: one scope = one DbContext = one transaction for the aggregate update, the domain-event side effects, and the outbox row.

## Key Takeaways
1. One repository per aggregate root; repository interfaces in Domain.
2. Use the scoped DbContext as the unit of work shared by repositories and event handlers.
3. Configure persistence with fluent API and field mappings; keep the domain clean.
4. Use repositories only for command-side loads/saves; use queries for reads.
5. Store the idempotency `requests` table and the integration event log in the same DB as the aggregates.

## Connects To
- **ch10**: aggregate design that repositories serve.
- **ch11**: `SaveEntitiesAsync` domain-event dispatch.
- **ch13**: command handlers, `IRequestManager`, transaction behavior.
- **ch20**: [Cloud Native] relational vs NoSQL trade-offs.
