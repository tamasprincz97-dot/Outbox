# Patterns — .NET Microservices (Containerized) + Cloud Native .NET for Azure

## Database per Service (Data Sovereignty)
**When to use**: every microservice. **How**: private store reachable only via the owner's API/events; polyglot persistence. **Trade-offs**: no joins/ACID across services → materialized views and sagas. (ch02, ch19)

## Integration Events over an Event Bus
**When to use**: propagate committed state changes to other services. **How**: per-service `IntegrationEvent` classes; `IEventBus.Publish`/`Subscribe<T,TH>`; RabbitMQ direct exchange (routing key = event name) or Service Bus topics. **Trade-offs**: eventual consistency; custom bus is PoC-grade — use a real service bus in production. (ch06, ch18)

## Outbox / IntegrationEventLog (atomic publish)
**When to use**: any handler that changes state and publishes. **How**: insert `IntegrationEventLogEntry` in the same local transaction (`ResilientTransaction`); after commit publish and mark Published; a relay/worker republishes NotPublished/InProgress rows. **Trade-offs**: duplicates possible → idempotent consumers; eShop lacks the republisher. (ch07)

## Idempotent Receiver / Deduplication
**When to use**: all message handlers. **How**: absolute-value payloads; processed-ID tables; `IdentifiedCommand<T,R>` + `IRequestManager`; broker duplicate detection; check RabbitMQ `redelivered`. **Trade-offs**: storage of IDs; dedup windows; record must commit with the business change. (ch07, ch13)

## Saga (Choreography / Orchestration)
**When to use**: business transactions spanning services. **How**: local transactions in sequence; on failure run compensating transactions in reverse; choreograph via events (eShop Ordering) or orchestrate via commands + persisted state. **Trade-offs**: no isolation (use pending states); compensations must be idempotent; choreography is hard to trace at scale. (ch13, ch19)

## Compensating Transaction
**When to use**: undo a committed saga step. **How**: explicit business inverse (refund, release stock, cancel order); safe no-op if original never happened; retry until success. **Trade-offs**: some steps aren't compensable (emails) → order them last or apologize. (ch19)

## Grace Period / Timeout Step
**When to use**: allow cancellation window or enforce deadlines in a process. **How**: background service polls state and publishes `GracePeriodConfirmedIntegrationEvent`; or Service Bus scheduled messages. **Trade-offs**: polling latency vs scheduled-message complexity. (ch08, ch13)

## Simplified CQRS
**When to use**: complex domain with cross-aggregate read screens. **How**: commands → MediatR → aggregates/EF Core; queries → Dapper SQL → DTOs, same DB. **Trade-offs**: two code paths to maintain on schema change. (ch09)

## Aggregate + Domain Events
**When to use**: complex, changing business rules. **How**: root-only mutations, ID references between aggregates, `AddDomainEvent`, deferred dispatch in `SaveEntitiesAsync` (before commit in eShop). **Trade-offs**: before-commit = bigger transactions; after-commit = compensation needed. (ch10, ch11)

## Command + MediatR Pipeline
**When to use**: every state change in a DDD service. **How**: immutable command → `IRequestHandler`; behaviors for logging, FluentValidation, transaction + publish. **Trade-offs**: indirection; async commands complicate result reporting. (ch13)

## Repository + Unit of Work
**When to use**: command-side aggregate persistence. **How**: one repository per aggregate root; scoped DbContext as `IUnitOfWork`. **Trade-offs**: may duplicate EF; skip for reads. (ch12)

## Retry with Exponential Backoff + Jitter
**When to use**: transient faults (408, 429, 5xx, SQL failover). **How**: Polly `WaitAndRetryAsync`, decorrelated jitter; EF `EnableRetryOnFailure`; SDK built-ins. **Trade-offs**: amplifies load; only for idempotent ops. (ch14, ch21)

## Circuit Breaker
**When to use**: persistent dependency failure. **How**: Polly `CircuitBreakerAsync(5, 30s)` behind retry; handle `BrokenCircuitException` with fallback. **Trade-offs**: tuning thresholds; open state must be user-friendly. (ch14, ch21)

## Typed Client via IHttpClientFactory
**When to use**: all outbound HTTP. **How**: `AddHttpClient<IFoo,Foo>()` + `AddPolicyHandler` + delegating handlers; handler lifetime ~2–5 min. **Trade-offs**: tied to MS DI. (ch14)

## API Gateway / BFF + Aggregator
**When to use**: multiple clients and services. **How**: thin gateway per client type (Ocelot, YARP, Envoy, APIM); composition in aggregator services (gRPC downstream). **Trade-offs**: extra hop, risk of "new ESB". (ch03, ch08, ch18)

## Materialized View
**When to use**: a service needs others' data to answer requests. **How**: local denormalized copy updated by events; single owner per data set. **Trade-offs**: staleness, duplication. (ch02, ch19)

## Health Checks (Liveness/Readiness)
**When to use**: every deployed service. **How**: `/liveness` self check, `/hc` dependencies (SQL, RabbitMQ, Service Bus); orchestrator and watchdog consume. **Trade-offs**: expensive or cascading checks. (ch15)

## Service Mesh Sidecar
**When to use**: many services on Kubernetes needing uniform retries, mTLS, telemetry. **How**: Istio/Linkerd + Envoy sidecars. **Trade-offs**: operational complexity; avoid duplicate retry layers. (ch21)
