---
name: dotnet-microservices-architecture
description: "Knowledge base from \".NET Microservices: Architecture for Containerized .NET Applications\" by Cesar de la Torre, Bill Wagner and Mike Rousos and \"Architecting Cloud Native .NET Applications for Azure\" by Rob Vettor and Steve Smith (Microsoft). Use when applying the authors' frameworks for integration events and the eShopOnContainers event bus, IntegrationEventLog outbox-style publishing, idempotent handlers and IdentifiedCommand, DDD/CQRS with MediatR, sagas and compensating transactions, and Polly/HttpClientFactory resilience, studying the books, or referencing their concepts."
---

<!-- argument-hint: [topic, framework name, or chapter number] -->

# .NET Microservices (Containerized) + Architecting Cloud Native .NET Apps for Azure
**Authors**: Cesar de la Torre, Bill Wagner, Mike Rousos (book 1, ~106K words, v7.0); Rob Vettor, Steve Smith (book 2, ~54K words, v1.0.3) — Microsoft | **Chapters**: 23 (ch01–ch15 [Containerized], ch16–ch23 [Cloud Native]) | **Generated**: 2026-11-23

## How to Use This Skill

- **Without arguments** — load core frameworks for reference
- **With a topic** — ask about `saga`, `outbox`, `idempotency`, `circuit breaker`, or another indexed topic; I find and read the relevant chapter
- **With chapter** — ask for `ch07`; I load that specific chapter
- **Browse** — ask "what chapters do you have?" to see the full index

When you ask about a topic not covered in Core Frameworks below, I will read
the relevant chapter file before answering.

---

## Core Frameworks & Mental Models

**1. Data sovereignty → eventual consistency (ch02, ch19).** Each microservice owns its database; no ACID transaction, join, or FK across services. Business processes spanning services must be eventually consistent, carried by asynchronous integration events. If two services constantly need each other's data, the boundary is wrong — merge or redraw along Bounded Contexts.

**2. Asynchronous integration rule (ch03, ch18).** Sync HTTP only from client → API Gateway/BFF → first-level service. Never wait on another internal service inside a request, not even for queries: replicate needed attributes locally (materialized view, e.g., Ordering's `Buyer`). Classify each interaction: **query** (avoid; materialized view, aggregator, gRPC if unavoidable), **command** (queue, one receiver, processed once), **event** (topic, many receivers, past-tense fact).

**3. Integration events + event bus (ch06).** `IntegrationEvent` (Id, CreationDate) classes defined per service (copy, don't share a library); `IEventBus { Publish; Subscribe<T,TH>; Unsubscribe; SubscribeDynamic }`; `IIntegrationEventHandler<T>.Handle`. RabbitMQ impl: one direct exchange, routing key = event type name, one queue per subscribing service; Azure Service Bus impl: topic + per-service subscription filtered by event name. The eShopOnContainers bus is proof-of-concept — production should use Azure Service Bus directly or NServiceBus/MassTransit/Brighter/Rebus.

**4. Atomic publishing = IntegrationEventLog (outbox-like) (ch07).** Never `SaveChanges(); Publish();`. Insert an `IntegrationEventLogEntry` (State NotPublished → InProgress → Published/PublishedFailed) in the *same local transaction* as the business change (`ResilientTransaction` wraps `BeginTransaction` in `Database.CreateExecutionStrategy()` when EF retries are on). Publish after commit and mark published. eShop publishes right after commit and omits the "checker" that republishes stuck rows — you must add it (or use the table-as-queue relay worker). Alternatives: event sourcing, transaction-log mining; DTC is legacy.

**5. Idempotency and deduplication (ch07, ch13).** Delivery is at-least-once; dedupe at transport (Service Bus duplicate detection, RabbitMQ `redelivered` flag) *and* application level. Prefer absolute payloads ("set price to 25" not "add 5"), guard against stale reordering, and wrap message-triggered commands in `IdentifiedCommand<T,R>(command, requestId)` → `IdentifiedCommandHandler` checks `IRequestManager.ExistAsync(id)`, records the request, then `_mediator.Send(command)`. Harden: commit the dedup record with the business change.

**6. DDD write side, simplified CQRS (ch09–ch12).** Use DDD only for complex services (Ordering); CRUD for Catalog/Basket. Layers: Ordering.API (application, thin) → Ordering.Domain (POCO, no dependencies) ← Ordering.Infrastructure (EF Core). Aggregates found by transactional consistency; change only via root methods; reference other aggregates by ID; value objects as EF owned types; statuses as `Enumeration` classes; entities always valid. Queries bypass the domain: Dapper SQL → DTOs on the same DB. One repository per aggregate root; scoped DbContext = `IUnitOfWork`.

**7. Domain events vs integration events (ch11).** Domain events: in-process (MediatR `INotification`), raised by aggregates into `DomainEvents`, dispatched in `SaveEntitiesAsync` — eShop dispatches *before* commit so side effects share one transaction. Integration events: cross-service, async, only after commit. Bridge: a domain-event handler adds the integration event to the outbox (`OrderStatusChangedTo…IntegrationEvent`).

**8. Commands through MediatR (ch13).** Immutable command → exactly one `IRequestHandler`; pipeline behaviors for logging, FluentValidation, and transaction-then-publish. Prefer synchronous in-process handling; "an asynchronous command is actually another event" (Greg Young); never fire-and-forget.

**9. eShop Ordering process = choreographed saga (ch08, ch13).** `UserCheckoutAcceptedIntegrationEvent` → `IdentifiedCommand<CreateOrderCommand>` → **Submitted** → `GracePeriodManagerService` publishes `GracePeriodConfirmedIntegrationEvent` → **AwaitingValidation** → Catalog replies `OrderStockConfirmed/RejectedIntegrationEvent` → **StockConfirmed** or **Cancelled** → Payment replies `OrderPaymentSucceeded/FailedIntegrationEvent` → **Paid** (Catalog decrements stock now) or **Cancelled** → **Shipped**. Aggregate status guards reject illegal/duplicate transitions. Stock is checked, not reserved — fewer compensations, oversell risk.

**10. Saga pattern (ch19).** Distributed transaction = sequence of local transactions; on failure run compensating transactions in reverse (refund payment, restock, cancel order). Choreograph with events (Service Bus/Event Grid topics) or orchestrate with commands (aggregator → orchestrator). Compensations are new, idempotent, retryable transactions; order steps so the least needs compensating; use pending states because sagas lack isolation.

**11. Resilience (ch14, ch21).** First defense: async integration. Then: timeouts, retry with exponential backoff + jitter (only transient: 408, 429, 5xx — never 403/400), circuit breaker (e.g., 5 faults → 30 s open), bulkhead, fallback. Use `IHttpClientFactory` typed clients + `AddPolicyHandler` (Polly); EF Core `EnableRetryOnFailure`. Know built-in SDK retries (Service Bus: 9 × 30 s) and mesh retries (Istio/Linkerd + Envoy) to avoid retry storms. Retries fix transient faults; compensation fixes business failures.

**12. Cloud-native platform (ch16–ch23, reference).** Twelve-Factor (+API first, telemetry, auth); AKS + Helm; Azure Functions/KEDA for event-driven tasks; Service Bus for business messaging, Event Grid for resource events, Event Hubs for streams; database per service with polyglot DBaaS (Azure SQL, Cosmos DB with five consistency levels, Redis); health checks (`/hc`, `/liveness`); correlation IDs in centralized logs; Key Vault + managed identity; one pipeline per service; IaC.

---

## Chapter Index

| # | Title | Key Frameworks |
|---|-------|----------------|
| [ch01](chapters/ch01-containers-docker-dotnet-choice.md) | [Containerized] Containers, Docker, .NET vs .NET Framework | image/container/registry, decision table |
| [ch02](chapters/ch02-microservices-data-sovereignty-distributed-data.md) | [Containerized] Data Sovereignty & Distributed Data Challenges | 4 challenges, BC, eventual consistency |
| [ch03](chapters/ch03-api-gateway-communication-async-messaging.md) | [Containerized] API Gateways, Communication, Async Messaging | async rule, BFF, resilient publishing |
| [ch04](chapters/ch04-health-orchestration-docker-workflow.md) | [Containerized] Resiliency, Health, Orchestrators, Docker Workflow | liveness/readiness, multi-stage builds |
| [ch05](chapters/ch05-eshop-design-crud-microservice-compose.md) | [Containerized] eShop Design, CRUD Microservice, Compose | external vs internal architecture |
| [ch06](chapters/ch06-integration-events-event-bus-rabbitmq.md) | [Containerized] Integration Events, Event Bus, RabbitMQ | IEventBus, IIntegrationEventHandler |
| [ch07](chapters/ch07-atomic-publishing-integration-event-log-idempotency.md) | [Containerized] IntegrationEventLog, Idempotency, Dedup | outbox, ResilientTransaction |
| [ch08](chapters/ch08-testing-background-tasks-ocelot-gateways.md) | [Containerized] Testing, BackgroundService, Ocelot | GracePeriodManagerService, BFF |
| [ch09](chapters/ch09-simplified-cqrs-queries-dapper.md) | [Containerized] Simplified CQRS, Dapper Queries | CQS/CQRS, ViewModels |
| [ch10](chapters/ch10-ddd-domain-model-aggregates-value-objects.md) | [Containerized] DDD Layers, Aggregates, Value Objects | aggregate root, SeedWork |
| [ch11](chapters/ch11-domain-events-vs-integration-events.md) | [Containerized] Domain Events | deferred dispatch, before/after commit |
| [ch12](chapters/ch12-persistence-repositories-unit-of-work-ef-core.md) | [Containerized] Repositories, UoW, EF Core | repository per aggregate, scoped DbContext |
| [ch13](chapters/ch13-commands-mediatr-idempotent-commands-ordering-process.md) | [Containerized] Commands, MediatR, IdentifiedCommand, Ordering Process | idempotent commands, order saga |
| [ch14](chapters/ch14-resilience-retries-circuit-breaker-httpclientfactory-polly.md) | [Containerized] Resilience: Polly, HttpClientFactory | retry, circuit breaker, typed clients |
| [ch15](chapters/ch15-health-checks-security-key-takeaways.md) | [Containerized] Health Checks, Security, Takeaways | /hc, JWT, Key Vault |
| [ch16](chapters/ch16-cloud-native-pillars-eshop-on-azure.md) | [Cloud Native] Pillars, Twelve-Factor, Dapr, eShop on Azure | 12+3 factors, Azure mapping |
| [ch17](chapters/ch17-scaling-containers-serverless-aks.md) | [Cloud Native] Scaling: AKS, Functions, KEDA | scale out, serverless fit |
| [ch18](chapters/ch18-cloud-native-communication-queues-topics-grpc.md) | [Cloud Native] Communication: Queues, Topics, gRPC | query/command/event, Service Bus |
| [ch19](chapters/ch19-cloud-native-data-distributed-transactions-saga-cqrs-es.md) | [Cloud Native] Distributed Transactions, Saga, CQRS, ES | saga, compensation, materialized view |
| [ch20](chapters/ch20-relational-nosql-cosmos-caching-search.md) | [Cloud Native] Relational vs NoSQL, Cosmos, Caching | consistency levels, cache-aside |
| [ch21](chapters/ch21-cloud-native-resiliency-polly-azure-service-mesh.md) | [Cloud Native] Resiliency, Azure Redundancy, Service Mesh | transient codes, Istio/Envoy |
| [ch22](chapters/ch22-observability-identity-security.md) | [Cloud Native] Monitoring, Identity, Security | correlation ID, RBAC |
| [ch23](chapters/ch23-devops-cicd-iac-feature-flags-summary.md) | [Cloud Native] DevOps, CI/CD, IaC, Summary | pipeline per service, feature flags |

## Topic Index

- **Aggregate / aggregate root** → ch10, ch12
- **API Gateway / BFF / Ocelot / YARP** → ch03, ch08, ch18
- **Azure Service Bus (topics, dedup, sessions, scheduled)** → ch06, ch18, ch21
- **CAP theorem** → ch02, ch19, ch20
- **Choreography vs orchestration** → ch13, ch19
- **Circuit breaker** → ch14, ch21
- **Compensating transaction** → ch19, ch11, ch13
- **Correlation ID** → ch18, ch22
- **Cosmos DB consistency** → ch20
- **CQRS** → ch09, ch19
- **Dapr** → ch16
- **Domain event** → ch11
- **Eventual consistency** → ch02, ch03, ch11, ch19
- **Event bus (IEventBus, RabbitMQ, EventBusServiceBus)** → ch06
- **Event Grid / Event Hubs** → ch18
- **Event sourcing** → ch07, ch19
- **Grace period (GracePeriodManagerService)** → ch08, ch13
- **gRPC** → ch18
- **Health checks** → ch04, ch15
- **HttpClientFactory / typed clients** → ch14
- **IdentifiedCommand / IRequestManager** → ch13, ch07
- **Idempotency / deduplication** → ch07, ch13, ch18
- **Integration event** → ch06, ch07, ch11
- **Materialized view** → ch02, ch18, ch19
- **MediatR / pipeline behaviors** → ch11, ch13
- **Ordering process state machine (stock confirmation, payment)** → ch13, ch08
- **Outbox / integration event log (IntegrationEventLogEntry)** → ch07, ch03
- **Polly / resilience** → ch14, ch21
- **Repository / unit of work** → ch12
- **Retry with exponential backoff** → ch14, ch21
- **Saga** → ch19, ch13
- **Service mesh (Istio, Linkerd, Envoy)** → ch21, ch18
- **Twelve-Factor** → ch16
- **Value object / enumeration class** → ch10

## Supporting Files

- [glossary.md](glossary.md) — all key terms with definitions
- [patterns.md](patterns.md) — all techniques and design patterns
- [cheatsheet.md](cheatsheet.md) — quick reference tables and decision guides

---

## Scope & Limits

This skill covers the two Microsoft eBooks only. Both target the .NET Core 3.1 → .NET 7 era (book 1 edition v7.0, book 2 v1.0.3, 2023); several APIs have moved on: Polly v7 policies → Polly v8 resilience pipelines / `Microsoft.Extensions.Http.Resilience`; MediatR is now commercially licensed (v13+); IdentityServer4 → Duende/OpenIddict/Entra ID; Azure AD → Microsoft Entra ID; eShopOnContainers is archived (successor: dotnet/eShop with .NET Aspire); Ocelot → Envoy/YARP; Helm Tiller removed; Startup.cs → minimal hosting. The eShop event bus, IntegrationEventLog, and choreographed Ordering flow are teaching code — production sagas should use a durable outbox relay and a service bus framework (MassTransit, NServiceBus, Dapr Workflow, Durable Functions). The full Ordering state machine and some type members (`IntegrationEventLogEntry` fields, `TransactionBehavior`) are reconstructed from the reference repository the book excerpts. Figures and diagrams in the sources were not available (text extraction). For hands-on implementation, combine with project-specific tools.
