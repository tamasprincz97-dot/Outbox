# Chapter 13: Refactoring to microservices

## Core Idea
Never do a big-bang rewrite. Grow a **Strangler application** (p. 432) of services around the monolith: implement new features as services, split the frontend from the backend, and extract business capabilities one vertical slice at a time. Connect services and monolith with **integration glue** behind an **Anti-corruption layer** (p. 447). Keep data consistent with **sagas that span the monolith and services**, and **sequence extractions so the monolith's saga steps are pivot or retriable transactions**, never compensatable ones.

## Frameworks Introduced
- **First, confirm you're in monolithic hell**: the business problems are slow delivery, buggy releases, and poor scalability. Rule out process causes first (e.g., manual testing); migrate only if simpler fixes fail.
- **Strangler application** (p. 432, Fowler's term): a new application of microservices that runs alongside the monolith and gradually takes over its functionality until the monolith disappears or becomes just another service. It can take years (Amazon took a couple); stop if the monolith stops being an obstacle.
  - Principles: **demonstrate value early and often** (migrate high-value, fast-changing areas first, e.g., delivery scheduling); **minimize changes to the monolith**; **defer deployment infrastructure** (you need only an automated-testing deployment pipeline at first; even a hard-coded config file for service discovery will do).
- **Three strategies**:
  1. **Implement new features as services** — the "Law of Holes" (stop digging). Stops monolith growth and demonstrates value quickly. An **API gateway** routes new functionality to the service and the rest to the monolith; **integration glue** connects them. Exception: features too small, or too tightly coupled to monolith code (chatty IPC, consistency problems), go into the monolith now and get extracted with related features later.
  2. **Separate presentation tier from backend** — split along the business-tier facade into two independently deployable apps (UI iteration, A/B tests). Only a partial solution: one or both may still be monoliths.
  3. **Extract business capabilities into services** — the main strategy. Move a vertical slice (inbound adapters, business logic, outbound adapters, database schema).
- **Extraction challenges and techniques**:
  - **Split the domain model**: replace cross-boundary object references with **primary keys** (think DDD aggregates: `Order.restaurant` → `restaurantId`). Untangle **god classes** (FTGO's `Order` also held delivery management) by extracting a new entity (`Delivery`).
  - **Refactor the database**: split tables (`ORDERS` → `ORDERS` + `DELIVERY`), following *Refactoring Databases* (Ambler & Sadalage), e.g., the Split Table refactoring.
  - **Replicate data back to the monolith** to avoid widespread changes: keep the moved fields in the monolith's schema as read-only, kept up to date from the service's events, and change only the code that *writes* them.
- **What to extract and when**: start with a time-boxed (about two weeks) ideal-architecture exercise as a revisable destination. Then either (a) **freeze the monolith and extract on demand** (forces progress, but driven by short-term needs) or (b) **rank modules by benefit** — accelerates development of roadmap-heavy areas, fixes performance/scaling/reliability problems, enables other extractions — and put extraction tasks in the backlog next to features.
- **Integration glue**: adapters on both sides plus an IPC mechanism.
  - Design the domain-facing API first: a **repository** interface for queries (`CustomerContactInfoRepository`), a **service** interface for commands (`DeliveryService`).
  - Queries: either **call a query API** (simple, but potentially inefficient and synchronous, so it reduces availability) or **maintain a replica** (effectively a CQRS view fed by domain events: efficient queries, more complexity, and the monolith must publish events).
  - Updates: use **transactional messaging** (e.g., Eventuate Tram). Simple cases send a notification or event; complex cases need a **saga**.
- **Anti-corruption layer** (p. 447): translates between the service's clean domain model and the monolith's legacy model (class names, field names, status codes). Lives in every adapter: repository proxies, event subscribers (monolith events → service model), and the monolith's own proxies to services.
- **How the monolith publishes events**: (a) add publishing calls wherever entities change — invasive and error-prone, and impossible inside stored procedures; (b) **database-level publishing** via transaction log tailing or polling (Ch 3) — no monolith changes, but you get low-level table-change events, not business events. **Subscribing** is usually easier; if the monolith's language has no broker client, write a small helper app that consumes events and updates the monolith's DB.
- **Sagas across service and monolith (the key design rule)**: a monolith step needs a compensating transaction only if a *later* step can fail. Make each monolith transaction either the **pivot transaction** or a **retriable transaction**, and **order your extractions** to keep it that way.
- **Security during migration**: the monolith's `LoginHandler` additionally sets a **`USERINFO` cookie containing a JWT** (user ID, roles) next to `JSESSIONID`. The API gateway validates it and copies it into the `Authorization` header for services. One small monolith change; user management can be extracted much later.
- **Feature-toggled cut-over**: define a coarse-grained interface over the legacy code → route all callers through it → implement a messaging proxy → choose between the legacy impl and the proxy with a **dynamic feature toggle** → flip it, flip it back if needed, then delete the legacy code.

## Key Concepts
- **Big-bang rewrite**: rebuilding from scratch; a moving target that delivers no value until done ("the only thing a Big Bang rewrite guarantees is a Big Bang!").
- **Application modernization**: converting a legacy application to a modern architecture and stack.
- **Integration glue**: inbound and outbound adapters in the service and the monolith that let them collaborate over REST and/or messaging.
- **Vertical slice**: endpoints + business logic + data access + schema for one capability.
- **Saga terms (recap from Ch 4)**: *saga* (local transactions coordinated by async messaging), *compensating transaction* (undoes a local transaction), *countermeasure* (handles lack of isolation), *semantic lock* (a flag/state such as `APPROVAL_PENDING` on a record a saga is updating), *compensatable* (may need undoing because a later step can fail), *pivot* (go/no-go point; after it the saga runs to completion), *retriable* (after the pivot; guaranteed to succeed).
- **Feature toggle**: a runtime switch that separates deploying code from releasing behavior (Fowler).

## Mental Models
- Think "servicing your car while driving at 70 mph": slower than a garage rebuild, far less risky than buying a car you can't drive yet.
- Treat the monolith as a hostile participant: every change to it is slow, risky and hard to test. Design sagas, replication and security so the monolith changes as little as possible.
- Put compensation logic in the new, testable service and keep the monolith's step at or after the pivot.
- Use a query API when lookups are rare and small; use an event-fed replica when you'd otherwise pull large or frequent data sets.
- Prefer notification commands (`ScheduleDelivery`) over making the service interpret another context's events, so the service doesn't need to know the Order lifecycle.

## Anti-patterns
- **Big-bang rewrite**: months or years of duplicating features while the legacy system keeps changing.
- **Migrating when the real problem is process** (no automated tests).
- **Building Kubernetes, service mesh and so on before you have a few services**: you lack the experience to choose.
- **Adding new features to the monolith by default**: makes the hole deeper.
- **Extracting stable, low-value parts first**: no business payoff, and you lose support.
- **Sagas that force compensatable transactions into the monolith**: a new `APPROVAL_PENDING` state on `Order` ripples through every piece of code that touches orders.
- **Letting the legacy model leak into the new service**: skipping the anti-corruption layer.
- **Hard switch-over without a toggle**: no fast way back.

## Code Examples
Integration-glue interfaces from the chapter (Java), plus a toggle-switching implementation sketched from Figure 13.23. The book shows this design only as a diagram, so this class is not the book's code.
```java
// Query side (Delayed Delivery Service -> monolith): repository + REST proxy + ACL
interface CustomerContactInfoRepository {
  CustomerContactInfo findCustomerContactInfo(long customerId);
}

// Command side (monolith -> Delivery Service): coarse-grained, remotable
interface DeliveryService {
  void schedule(...);     // -> ScheduleDelivery notification
  void reschedule(...);   // -> ReviseDelivery notification
  void cancel(...);       // -> CancelDelivery notification
}

// Figure 13.23: a dynamic feature toggle picks the legacy impl or the messaging proxy
class ToggleableDeliveryService implements DeliveryService {   // illustrative
  DeliveryService legacy;   // DeliveryServiceImpl (in-process)
  DeliveryService remote;   // proxy sending notification messages
  FeatureToggles toggles;
  DeliveryService target() { return toggles.isOn("delivery-service") ? remote : legacy; }
  public void schedule(...)   { target().schedule(...); }
  // reschedule/cancel delegate the same way
}
```
- **What it demonstrates**: domain code depends on intention-revealing interfaces; the IPC mechanism and anti-corruption translation live in the implementations; a toggle makes the cut-over reversible.

## Reference Tables
**Create-order saga by extraction sequence (who must compensate?)**

| Extracted so far | Saga steps (in order) | Monolith's role | Compensatable steps live in |
|---|---|---|---|
| Kitchen Service first (bad) | Monolith: create Order `APPROVAL_PENDING` + verify consumer → Kitchen: validate + Ticket `CREATE_PENDING` → Monolith: authorize card + Order `APPROVED` → Kitchen: Ticket `AWAITING_ACCEPTANCE` | **Compensatable** first step | **Monolith** (needs the new semantic-lock state everywhere) |
| Order Service first | Order Svc: Order `APPROVAL_PENDING` → Monolith: verify consumer + validate + create Ticket + authorize card → Order Svc: `APPROVED` | **Pivot** | Order Service |
| + Consumer Service | Order Svc: create → Consumer Svc: verify → Monolith: validate + Ticket + authorize → Order Svc: approve | Pivot | Order Service |
| + Kitchen Service | Order: create → Consumer: verify → Kitchen: validate + PENDING Ticket → Monolith: authorize card → Kitchen: Ticket `APPROVED` → Order: `APPROVED` | Pivot | Order + Kitchen Services |
| + Accounting Service | Order → Consumer → Kitchen → Accounting: authorize → Kitchen approve → Order approve | (gone) | Order + Kitchen Services |

**Integration glue options**

| Need | Option | Pros | Cons |
|---|---|---|---|
| Query other side's data | Query API (REST/gRPC) | Simple | Many or large requests; synchronous, so lower availability |
| Query other side's data | Event-fed replica (CQRS view) | Efficient, local queries | Complexity; publisher must emit events |
| Update both sides | Notification/event via transactional messaging | Simple, reliable | Only for simple cases |
| Update both sides | Saga | Handles multi-step consistency | Compensation and countermeasures, possibly in the monolith |
| Monolith publishes events | Code-level publishing | High-level business events | Invasive; misses stored procedures |
| Monolith publishes events | Transaction log tailing / polling | No monolith code changes | Low-level table-change events |

## Worked Example
**A. New feature as a service — Delayed Delivery Service** (notify customers and customer service when orders will be late or can't be picked up before closing; track statistics)
- The API gateway routes `getDelayedOrders()` to the new service and everything else to the monolith.
- Domain: `DelayedOrderNotification` (owned), plus `Order` and `Restaurant` **replicas** (a small subset of columns). A timer-driven `DelayedOrderService` finds late orders, notifies the consumer, and creates a customer-service case.
- Glue: `CustomerContactInfoRepository` → `CustomerContactInfoProxy` → monolith `GET /customers/{customerId}` (rare, small calls, so a query API is fine). Order/Restaurant events from the monolith (high-level or log-tailed, either works since this is just data sync) feed the replicas through ACL event handlers.

**B. Extracting delivery management — Delivery Service**
1. *Analyze*: delivery logic lives inside `OrderService`, and `Order` carries `scheduledPickupTime`/`scheduledDeliveryTime`. It is invoked by `acceptOrder()`, `cancelOrder()`, `noteCourierLocationUpdated()`, `noteCourierAvailabilityChanged()` and read by `getCourierPlan()`, `getOrderStatus()`, `getOrderHistory()`.
2. *Scope minimally*: extract only the scheduling core. Courier operations stay in the monolith, and the service has no public API at first.
3. *Data ownership*: the service owns courier plans and the two schedule fields; `Courier.location`/`availability` stay in the monolith.
4. *Domain*: copy `Order` → rename it `Delivery` → delete the unrelated fields; copy a slim `Courier`; `DeliveryServiceImpl` implements `DeliveryService` + `CourierService`.
5. *Glue*: monolith → service **notifications** `ScheduleDelivery`/`ReviseDelivery`/`CancelDelivery` (the service needs no Order-lifecycle knowledge). Monolith → service `CourierLocationUpdated`/`CourierAvailabilityUpdated` events (replica, may trigger rescheduling). Service → monolith `CourierPlanUpdated`/`DeliveryScheduleUpdate` events, **replicated back** so the monolith's schema and readers stay unchanged.
6. *Monolith change*: introduce the `DeliveryService` interface → reroute all callers (static typing and tests help) → toggle between `DeliveryServiceImpl` and the messaging proxy → remove the legacy code once confident.
7. *Next*: extract Order History Service (reduces back-replication), then Order → Consumer → Kitchen → Accounting, following the saga-friendly sequence above.

## Saga Relevance (C#/.NET migration)
- When a saga must include a legacy system, give the legacy system the **pivot** (or a **retriable**) step. Keep the compensatable steps (create `APPROVAL_PENDING`, reject on failure) in new, testable .NET services.
- If the legacy side must participate, wrap it with a thin **participant adapter** (command handler + ACL) that turns saga commands into calls on legacy facades or stored procedures and replies with success/failure. Use the transactional outbox on both sides; use log tailing (e.g., Debezium CDC) where the monolith can't be modified to publish.
- Semantic-lock states are the expensive part in a monolith. Before adding `APPROVAL_PENDING` to a legacy entity, check whether reordering the saga (or the extraction order) removes the need.
- Use a feature toggle (e.g., `Microsoft.FeatureManagement`) to switch a monolith call site from the in-process implementation to the saga-driven or messaging implementation, so the change can be reversed.

## Key Takeaways
1. Migrate only for a real architectural problem, incrementally, with visible business value at each step.
2. Implement new features as services first; extract the high-value, fast-changing capabilities next.
3. Minimize monolith changes: primary-key references, replicate moved data back, a single login-handler change for JWTs, log tailing for events.
4. Hide every integration behind a domain interface and an anti-corruption layer.
5. Plan extraction order around sagas: the monolith's step should be the pivot or retriable, never compensatable.
6. Cut over behind a feature toggle, then delete the legacy path.
7. Don't buy heavyweight infrastructure until a few services have taught you what you need.

## Connects To
- **Ch 2**: decomposition by business capability and subdomain; god classes.
- **Ch 3**: transactional messaging, transaction log tailing, polling publisher.
- **Ch 4**: sagas, compensations, pivot/retriable transactions, semantic locks.
- **Ch 5**: aggregates referencing each other by primary key.
- **Ch 7**: replicas as CQRS views; Order History Service.
- **Ch 8 / Ch 11**: the API gateway as router and JWT translator.
- **Ch 12**: deploy early services the same way as the monolith.
- **DDD Anti-corruption layer (Evans), Strangler Fig (Fowler), Refactoring Databases (Ambler & Sadalage), Feature Toggles (Fowler)**.
