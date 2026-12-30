# Chapter 10: [Containerized] DDD-Oriented Microservice — Layers, Entities, Aggregates, Value Objects, Enumerations, Validation

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 6 ("Design a DDD-oriented microservice" → "Client-side validation"). Depth: study.*

## Core Idea
For a complex business microservice like Ordering, put all business rules in a persistence-ignorant domain model of aggregates whose roots are the only entry points for change, keep the application layer thin (coordination only), and let infrastructure depend on the domain — never the reverse.

## Frameworks Introduced
- **Boundary sizing rule**: decompose into as many small services as you can *until communication across boundaries grows quickly*; heavy collaboration between two services ("Inappropriate Intimacy") means they should be one. Autonomy test: if a service needs another to serve a request directly, it isn't autonomous.
- **Three DDD layers (one project each in Ordering)**:
  - *Application* — `Ordering.API`: Web API, commands + handlers, queries, integration events; no business rules, no domain state; may hold task-progress state.
  - *Domain* — `Ordering.Domain`: POCO entities, value objects, aggregates, domain events, repository *interfaces*; no dependency on any other layer or ORM (Persistence/Infrastructure Ignorance).
  - *Infrastructure* — `Ordering.Infrastructure`: EF Core `OrderingContext`, repository implementations, mappings.
  - Dependencies: Application → Domain, Application → Infrastructure, Infrastructure → Domain; Domain → nothing.
- **Entity pattern**: defined by identity and continuity; identity may span BCs (UserId ↔ BuyerId) while attributes/behavior are BC-specific. Entities carry behavior (rich model).
- **Rich vs anemic domain model**: anemic (property bags + service-layer logic) is fine for CRUD, an anti-pattern for complex, changing domains.
- **Value Object pattern**: no identity, equality by all components, immutable (private setters in practice for serializers). Same concept may be a VO in one BC (Address in e-commerce) and an entity in another (Address in a power utility).
- **Aggregate / Aggregate Root**:
  - Identify aggregates by *transactions*: the entities that must be consistent together in common operations.
  - The root is the only gateway for changes — "a table with a loose leg" otherwise.
  - Reference other aggregates by ID only (Order has `_buyerId`, no `Buyer` navigation).
  - One transaction changes one aggregate; cross-aggregate effects go through domain events (ch11).
- **Encapsulation rules**: no public setters; child collections exposed as `IReadOnlyCollection` backed by private `List<T>`; changes via intention-revealing methods (`AddOrderItem`, `SetAwaitingValidationStatus`); EF Core maps private fields (`HasField`, field-only mapping).
- **SeedWork**: small copy-paste base set — `Entity` (Id, equality, transient check, domain-event list), `ValueObject` (component equality), `Enumeration` (smart enum), `IAggregateRoot` (marker), `IRepository<T> where T : IAggregateRoot` (exposes `IUnitOfWork`), `IUnitOfWork`.
- **Separated Interface**: repository contracts live in Domain; implementations in Infrastructure; DI binds them.
- **Enumeration classes** over `enum` for business concepts with behavior (`OrderStatus`, `CardType`): `Id` + `Name`, `GetAll<T>()`, equality by type + Id.
- **Validation in the domain**: entities are always valid; invariants enforced in constructors and methods by throwing (or Specification + Notification patterns). Mutate only after all checks pass (no half-updated state). Two-step validation: field-level on command DTOs (data annotations / FluentValidation), domain-level in entities. Client-side validation is a UX convenience; server must still validate (attack vector). Prefer decoupling client and server over DRY.

## Key Concepts
- **Aggregate**: cluster of entities/VOs treated as one consistency unit.
- **Aggregate root**: the entity guarding the aggregate's invariants (`Order`, `Buyer`).
- **Invariant**: rule that must always hold (positive units, valid address).
- **Persistence Ignorance**: domain types know nothing about storage.
- **Owned entity type** (EF Core 2.0+): maps a VO into the owner's table (`OwnsOne(o => o.Address)` → `Address_Street`, …).
- **Transient entity**: not yet persisted (`Id == default`); equality undefined.
- **HiLo sequence**: `UseHiLo("orderseq")` so IDs exist before SaveChanges.

## Mental Models
- Think of the aggregate root as **the consistency guardian**: if a rule involves two child entities, it belongs on the root.
- Use **"one aggregate per transaction"** — anything else crosses via domain events and is eventually consistent (inside the service) or via integration events (across services).
- Think **"reference by ID across aggregates and across services"** — the same discipline scales from aggregates to microservices.
- Use **enumeration classes for statuses that drive behavior** — `OrderStatus.Submitted` is a first-class domain concept in a process.

## Anti-patterns
- **`order.OrderItems.Add(new OrderItem(...))` from a handler**: bypasses invariants → transaction script.
- **Public setters on entities**.
- **Domain entities bound directly to UI/HTTP payloads**: unvalidated data enters the domain; use ViewModels/DTOs.
- **Domain project referencing EF Core**.
- **Navigation properties between aggregates**: blurs boundaries, encourages multi-aggregate transactions.
- **DDD everywhere**: CRUD services don't need it.
- **Partial mutation before validation fails**.

## Code Examples
```csharp
public class Order : Entity, IAggregateRoot
{
    private DateTime _orderDate;
    public Address Address { get; private set; }        // value object (owned type)
    private int? _buyerId;                               // FK to another aggregate, no navigation
    public OrderStatus OrderStatus { get; private set; } // Enumeration class
    private int _orderStatusId;
    private readonly List<OrderItem> _orderItems = new();
    public IReadOnlyCollection<OrderItem> OrderItems => _orderItems;

    public void AddOrderItem(int productId, string productName, decimal unitPrice,
                             decimal discount, string pictureUrl, int units = 1)
    {
        var existing = _orderItems.SingleOrDefault(o => o.ProductId == productId);
        if (existing != null)
        {
            if (discount > existing.GetCurrentDiscount()) existing.SetNewDiscount(discount);
            existing.AddUnits(units);                    // consolidate same product
        }
        else
            _orderItems.Add(new OrderItem(productId, productName, unitPrice, discount, pictureUrl, units));
    }
}
```
- **What it demonstrates**: encapsulated collection, ID-only reference to Buyer, and the book's described consolidation rule (same product → one line, keep higher discount) inside the root.

## Reference Tables

| SeedWork type | Responsibility |
|---|---|
| `Entity` | `Id`, equality by Id, `IsTransient()`, `DomainEvents` list (`AddDomainEvent`, `RemoveDomainEvent`, `ClearDomainEvents`) |
| `ValueObject` | `GetEqualityComponents()`, structural equality/hash |
| `Enumeration` | `Id`, `Name`, `GetAll<T>()`, comparisons |
| `IAggregateRoot` | marker for roots; constrains repositories |
| `IRepository<T>` | exposes `IUnitOfWork UnitOfWork` |
| `IUnitOfWork` | `SaveChangesAsync`, `SaveEntitiesAsync` |

| Concept | Entity or VO in Ordering? |
|---|---|
| Order, OrderItem, Buyer, PaymentMethod | entities (Order, Buyer = roots) |
| Address | value object |
| OrderStatus, CardType | enumeration classes |

## Worked Example
**Designing the Ordering aggregates from transactions.**
1. List the common transactions: "place order with items and shipping address", "verify/add payment method for buyer", "move order through statuses".
2. Group what must be consistent together:
   - Order + OrderItems + Address change together on placement → **Order aggregate** (root `Order`).
   - Buyer + PaymentMethods change together on payment-method verification → **Buyer aggregate** (root `Buyer`).
3. Connect aggregates by ID: `Order._buyerId`, `Order._paymentMethodId`; no navigation properties.
4. Place rules on roots: `Order.AddOrderItem` consolidates lines and keeps max discount; `Buyer.VerifyOrAddPaymentMethod` returns an existing matching card or adds one.
5. Cross-aggregate effect "when an order starts, ensure buyer and payment method exist" is *not* done in one method touching both — `Order` raises `OrderStartedDomainEvent`; a handler updates `Buyer` (ch11).
6. Persist with EF Core: `OwnsOne(o => o.Address)`, private field mappings, `Ignore(o => o.DomainEvents)`, HiLo IDs.
- Saga relevance: the Order aggregate's `OrderStatus` plus guarded transition methods form the local state machine that a distributed process (stock, payment) drives via commands.

## Key Takeaways
1. Use DDD layers only for complex services; keep the domain project dependency-free.
2. Find aggregates by transactional consistency; one aggregate per transaction.
3. Change aggregates only through root methods; no public setters; read-only collections.
4. Reference other aggregates (and services) by ID.
5. Model addresses etc. as value objects (EF owned types); statuses as enumeration classes.
6. Keep entities always valid; validate DTOs at the edge and invariants in the domain.

## Connects To
- **ch11**: domain events for cross-aggregate side effects.
- **ch12**: repositories, unit of work, EF Core mapping.
- **ch13**: commands that call aggregate methods; order status transitions.
- **Vaughn Vernon, Effective Aggregate Design**: source of aggregate rules.
