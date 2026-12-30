# Chapter 2: Decomposition Strategies

## Core Idea
Defining the services is the essence of the microservice architecture: organize services around business concerns (business capabilities or DDD subdomains), not technical layers, using a three-step iterative process — identify system operations, identify services, define service APIs and collaborations — and eliminate god classes by giving each service its own domain model.

## Frameworks Introduced
- **4+1 view model (Kruchten)**: Logical view (classes/packages), Implementation view (modules/JARs and deployable components/WARs), Process view (runtime processes + IPC), Deployment view (machines + networking), plus Scenarios (+1) that animate the views. Monolith and microservices are styles of the *implementation view*.
- **Hexagonal architecture**: business logic at the center exposing **ports** — inbound port (service interface / public API) and outbound port (repository interface). **Inbound adapters** (REST controller, message consumer) invoke inbound ports; **outbound adapters** (DAO, proxy to remote service, event publisher) implement outbound ports. Business logic depends on nothing; adapters depend on it.
  - When to use: as the logical-view architecture of *each* service.
  - Why it works: business logic testable in isolation; reflects multiple APIs/DBs, unlike a three-tier layered stack.
- **Three-step process for defining a microservice architecture**:
  1. **Identify system operations** — (a) sketch a high-level domain model from nouns in user stories; (b) derive commands from verbs; specify each with preconditions (the scenario's "givens") and post-conditions (the "thens"). Also identify architecturally significant queries.
  2. **Identify services** — apply a decomposition pattern.
  3. **Define service APIs and collaborations** — assign each system operation to an entry-point service, then add the operations/events other services must expose to collaborate.
  - Not mechanical; iterate. Revisit when you find excessive IPC (merge) or a service grows too complex (split).
- **Decompose by business capability (p. 51)**: define services corresponding to business capabilities — what the business does to generate value (e.g., Underwriting, Claims management). Capabilities are stable ("what") even as processes ("how") change, so the architecture is stable.
  - How: analyze the organization's purpose, structure, and processes; build a capability hierarchy (capability -> sub-capabilities, often focused on one business object); map a capability or group of related sub-capabilities to a service. Choosing the hierarchy level is subjective.
- **Decompose by subdomain (p. 54)**: define services corresponding to DDD subdomains; each subdomain has its own domain model whose scope is a **bounded context** (a service or set of services).
  - Why it works: aligns with team ownership of one model; multiple models dissolve god classes.
- **Decomposition guidelines**: **Single Responsibility Principle** ("a class should have only one reason to change") -> small cohesive services; **Common Closure Principle** (things that change together for the same reason belong together) -> package components that change for the same reason into the same service. CCP is the antidote to the distributed monolith.

## Key Concepts
- **Software architecture (Bass et al.)**: the set of structures needed to reason about a system — elements, relations, and their properties. It determines quality attributes (-ilities), not functionality.
- **Architectural style**: a vocabulary of components and connectors plus constraints on combining them (Garlan & Shaw).
- **Service**: standalone, independently deployable component with an API of **commands** (update data), **queries** (retrieve data), and published **events**.
- **Loose coupling**: all interaction via the API; persistent data is private like class fields — services must never communicate via a shared database.
- **System operation**: protocol-neutral abstraction of a request the application handles — a command or a query.
- **Ubiquitous Language**: the vocabulary defined by a domain model, shared by the team.
- **God class**: bloated class used throughout the app, bundling state/behavior for many aspects (Order in FTGO) — blocks decomposition.
- **Self-contained service**: handles a request without synchronously waiting on other services (via CQRS replica or saga).

## Mental Models
- Think of a well-designed service as one that **a small team can develop with minimal lead time and minimal collaboration with other teams** — size is mostly unimportant.
- Use shared libraries only for functionality **unlikely to change** (e.g., `Money`); implement changeable business functionality (Order management) as a service, or you'll redeploy in lockstep.
- When assigning an operation to a service, prefer the service that **needs** the information (noteUpdatedLocation -> Delivery Service), else the one that **has** the information to handle it.
- If a service constantly changes because of other services, or triggers changes in them, it isn't loosely coupled.

## Anti-patterns
- **Layered (three-tier) architecture as the service blueprint**: single presentation/persistence layer, and it inverts the real dependency (business logic should define repository interfaces).
- **Shared database / Order library + central Order DB**: tight coupling, lockstep schema changes.
- **Order "data service" wrapping the DB**: anemic domain model with no business logic.
- **Single enterprise-wide model**: impossible agreement, overly complex for each part, homonyms/synonyms confusion.
- **Distributed monolith**: violating CCP so every change touches many services.

## Code Examples
The chapter's "code" is operation specifications. The createOrder() system operation spec (reconstructed):
```text
Operation       createOrder(consumerId, paymentMethod, deliveryAddress,
                            deliveryTime, restaurantId, orderLineItems)
Returns         orderId, ...
Preconditions   - The consumer exists and can place orders.
                - The line items correspond to the restaurant's menu items.
                - The delivery address and time can be serviced by the restaurant.
Post-conditions - The consumer's credit card was authorized for the order total.
                - An order was created in the PENDING_ACCEPTANCE state.

Operation       acceptOrder(restaurantId, orderId, readyByTime)
Preconditions   - order.status is PENDING_ACCEPTANCE
                - A courier is available to deliver the order.
Post-conditions - order.status changed to ACCEPTED; order.readyByTime set;
                - The courier was assigned to deliver the order.
```
- **What it demonstrates**: pre/post-conditions mirror the Given/Then of the user scenario and become the architectural scenarios (and later, saga steps).

## Reference Tables
**Obstacles to decomposition and remedies**

| Obstacle | Remedy |
|---|---|
| Network latency (too many round-trips) | Batch API; or merge services (method calls instead of IPC) |
| Synchronous IPC reduces availability | Asynchronous messaging; self-contained services (Ch 3) |
| Data consistency across services | Sagas (Ch 4) — eventually consistent; data that must be updated atomically must live in one service |
| No globally consistent view of data | Keep such data in one service (rarely a problem in practice) |
| God classes | DDD: a separate domain model per service |

**FTGO service APIs and collaborators (Table 2.3)**

| Service | Operations | Collaborators |
|---|---|---|
| Consumer Service | verifyConsumerDetails() | — |
| Order Service | createOrder() | Consumer.verifyConsumerDetails(), Restaurant.verifyOrderDetails(), Kitchen.createTicket(), Accounting.authorizeCard() |
| Restaurant Service | findAvailableRestaurants(), verifyOrderDetails() | — |
| Kitchen Service | createTicket(), acceptOrder(), noteOrderReadyForPickup() | Delivery.scheduleDelivery() |
| Delivery Service | scheduleDelivery(), noteUpdatedLocation(), noteDeliveryPickedUp(), noteDeliveryDelivered() | — |
| Accounting Service | authorizeCard() | — |

## Worked Example
**Decomposing FTGO.**
1. *Domain model* from Place Order / Accept Order scenarios: Consumer, Order, OrderLineItem, DeliveryInfo, Restaurant, MenuItem, Courier, Address, Location, PaymentInfo.
2. *Commands* (Table 2.1): createOrder (Consumer), acceptOrder and noteOrderReadyForPickup (Restaurant), noteUpdatedLocation, noteDeliveryPickedUp, noteDeliveryDelivered (Courier). *Key query*: findAvailableRestaurants(deliveryAddress, deliveryTime) — geosearch + open-hours filter, performance-critical; also findRestaurantMenu(id).
3. *Capability hierarchy -> services*: Supplier management splits into Courier Service and Restaurant Service (very different suppliers); Consumer management -> Consumer Service; Order taking and fulfillment -> Order Service, Kitchen Service (restaurant order ticket management), Delivery Service (courier availability + delivery merged because deeply intertwined); Accounting (consumer/restaurant/courier) -> one Accounting Service for now (may later split billing from payments). Note three different restaurant-related capabilities land in three services.
4. *Kill the god class*: the monolith's Order has order-taking, restaurant (accept/reject/ready), delivery (assignCourier/pickedUp/delivered), and billing state. After DDD: Order Service keeps `Order` (status, orderTotal, deliveryTime, line items, payment, consumer, restaurant); Kitchen Service has `Ticket` (status, requestedDeliveryTime, preparedByTime, TicketLineItems); Delivery Service has `Delivery` (status, pickup/delivery location, scheduled times, assigned Courier).
5. *Consequence*: these models must be kept consistent — card authorized -> create Ticket; restaurant rejects -> cancel Order and credit consumer. That is a saga (Ch 4). UI order status is composed from several services, often in the API gateway (Ch 8).

## Key Takeaways
1. Start from system operations (commands + significant queries) with explicit pre/post-conditions; they become your architectural scenarios.
2. Decompose by business capability or subdomain — both yield services around business concepts; capabilities give stability.
3. Apply SRP and CCP: one reason to change per service; things that change together live together.
4. Never share databases; data is private to its service.
5. Eliminate god classes with per-service domain models (Order / Ticket / Delivery).
6. Expect obstacles (latency, availability, consistency) and plan sagas, async messaging and CQRS from the start.
7. Treat the first decomposition as a hypothesis; merge or split as collaboration analysis reveals.

## Connects To
- **Ch 3**: choosing IPC for the collaborations; self-contained services.
- **Ch 4**: sagas maintain consistency between Order/Ticket/Delivery models.
- **Ch 5**: aggregates and Event Storming refine each service's domain model.
- **Ch 7**: CQRS replicas and API composition for queries like findAvailableRestaurants.
- **Ch 8**: API gateway translating per-service models to the UX.
- **DDD (Evans)**: subdomains, bounded contexts, Ubiquitous Language.
