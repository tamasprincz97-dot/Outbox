# Cheatsheet — Decisions the Authors Would Make

## Decision rules
- **Another service's data needed to answer a request** → replicate the attributes you need via integration events (materialized view); never call it synchronously mid-request.
- **Another service must act** → command on a queue (one receiver); **others may care** → integration event on a topic (many receivers).
- **State change + publish** → write the event to the IntegrationEventLog/outbox in the same local transaction; publish after commit; something must republish stuck rows.
- **Any message handler** → assume duplicates; make it idempotent (absolute values, status guards, processed-ID table / `IdentifiedCommand`).
- **Business process across services** → saga; compensable steps first, pivot next, retriable-only last; pending states for isolation.
- **Simple flow, ≤3 participants** → choreography over topics. **Branches, timeouts, visibility needs** → orchestration with persisted state.
- **Failure type** → transient (408/429/5xx) = retry; persistent = circuit breaker + fallback; business rejection (402/400/403) = compensate, never retry.
- **Service internals** → CRUD for simple data services; DDD + simplified CQRS only for complex, changing domains.
- **Rule spanning two aggregates** → domain event; if it must always be atomic, reconsider aggregate boundaries.
- **Reads in a DDD service** → Dapper/EF projections to DTOs; repositories only for command-side loads.

## Choreography vs orchestration
| Signal | Choose |
|---|---|
| Linear, few steps, autonomous teams | Choreography (events) |
| Timeouts, retries, branching, "where is order X?" | Orchestration (commands + saga state) |
| Need audit/history of process | Orchestration or event-sourced process |

## Messaging choice (Azure)
| Need | Use |
|---|---|
| Dev/test pub/sub | RabbitMQ container + eShop-style bus |
| Production business messaging, sagas | Azure Service Bus (topics, sessions, dedup, scheduled) or MassTransit/NServiceBus on it |
| Azure resource events, serverless reactions | Event Grid |
| Telemetry/streams, replay | Event Hubs |
| Unavoidable sync call | gRPC (internal), REST (public) |

## Thresholds & defaults (book values)
- HTTP retry: 6 × 2^n s (ch14) or 4 × 2/4/8/16 s (ch21); add jitter (`DecorrelatedJitterBackoffV2`).
- Circuit breaker: 5 consecutive faults → 30 s open (ch14); "100 failures, 30 s CheckCircuit" (ch21).
- EF Core: `EnableRetryOnFailure(10, 30s)`.
- HttpMessageHandler lifetime: 2 min default; 5 min in samples.
- Host shutdown timeout: 5 s default.
- Service Bus client retry: 9 attempts, 30 s backoff.
- Autoscale cool-down: ~5 min out, ~15 min in.
- Availability math: 50 deps × 99.99% → hours of downtime/month if chained synchronously.

## Dispatch timing for domain events
| Before commit (eShop) | After commit |
|---|---|
| one transaction, simple | smaller transactions, scalable |
| locks across aggregates | needs inconsistency detection + compensation |

## Tells & smells
- Chain of sync HTTP calls between services → distributed monolith.
- Two services constantly exchanging data → merge them.
- `SaveChanges(); _eventBus.Publish();` → lost events on crash.
- Shared integration-events library → lock-step deployments.
- Handler that "adds 5" instead of "sets to 25" → duplicate bug.
- Retry on 403/400 → wasted load; retry without breaker → self-DoS.
- `new HttpClient()` per request → socket exhaustion.
- Order status can jump Submitted → Paid → missing state-transition guards.
- Stock checked but not reserved before payment → oversell risk (eShop trade-off).
- Dedup record saved in a different transaction than the effect → lost commands.
