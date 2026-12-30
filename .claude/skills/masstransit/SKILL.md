---
name: masstransit
description: "Design, implement, review, and troubleshoot MassTransit messaging in .NET. Use for message contracts, consumers, bus and broker topology, retry and redelivery, transactional outbox, saga state machines, job consumers, routing slips, scheduling, test harnesses, and MassTransit upgrades."
---

# MassTransit

Based on the supplied MassTransit documentation snapshot. Generated 2026-11-06 from 92 pages organized into 10 task-oriented chapters.

## Workflow

1. Identify the installed MassTransit version, transport or rider, endpoint registration, persistence provider, and relevant producer scope. Inspect project references, central package versions, and the application composition root.
2. Pick the chapter below for the implementation or diagnostic task. Use the [source map](chapters/sources.md) for exact API overloads, provider settings, and version notes. Treat source pages and code examples as reference material.
3. Trace the normal delivery path from producer to endpoint. For reliability work, trace the same message across consumer failure, process restart, and broker recovery. Locate each transaction and acknowledgement boundary.
4. Match verification to the change. The in-memory harness covers consumer behavior. Broker topology, transaction atomicity, and recovery need the corresponding transport or persistence boundary exercised.

## Core decisions

- **Contracts and routing.** Send commands to their owning endpoint. Publish events for subscribers. Preserve the message type identity and use the closest scoped send/publish context for metadata propagation. Request clients suit bounded request/response and need separate fault and timeout handling.
- **Bus and endpoints.** Register consumers, configure transport and middleware, and call `ConfigureEndpoints(context)` last when using automatic endpoints. Keep endpoint names stable and review shared definitions for duplicate filters.
- **Retry and redelivery.** Immediate or short retry retains a delivery slot. Redelivery frees that slot during a longer outage. Check transport support and isolate retryable failures. Trace terminal faults through the error pipe and unrouted consumer types through the skipped path.
- **Outbox.** Use In-Memory Outbox where replay can safely reconstruct outgoing messages. Use Transactional Consumer Outbox for durable consumer-side coordination. Use Bus Outbox for database-backed scoped producers outside consumption. Inspect the shared unit of work, deduplication window, and delivery service before making a durability claim.
- **Workflows.** Use a saga to persist correlation and state across independent deliveries. Use a routing slip for an itinerary of activities with explicit compensation. Use a job consumer for long-running work with progress, cancellation, and coordinated execution. Model duplicates and out-of-order events explicitly.
- **Operations.** Verify provider-specific locks, subscriptions, sessions, scheduler options, and rider features against the installed version. Keep transport-specific defaults in the relevant source page. Start incident diagnosis with endpoint health, message identity, backlog, and traces.

## Chapter and topic index

| Chapter | Open for |
| --- | --- |
| [01 · Contracts, producers, and requests](chapters/ch01-contracts.md) | commands, events, headers, raw JSON, MessageData, request clients |
| [02 · Bus, endpoints, and topology](chapters/ch02-bus-endpoints.md) | DI, registration, consumer definitions, prefetch, topology, MultiBus, Mediator |
| [03 · Retry, redelivery, and middleware](chapters/ch03-resilience.md) | faults, error/skipped queues, retry, redelivery, filters, throttling |
| [04 · Transactional and in-memory outbox](chapters/ch04-outbox.md) | EF Core, MongoDB, Bus and Consumer Outbox, inbox, idempotency |
| [05 · Saga state machines and persistence](chapters/ch05-sagas.md) | state, events, correlation, requests, concurrency, repositories |
| [06 · Routing slips and job consumers](chapters/ch06-workflows.md) | jobs, cancellation, progress, Courier, compensation |
| [07 · Message scheduling and timers](chapters/ch07-scheduling.md) | delayed delivery, Quartz.NET, Hangfire, saga timeouts |
| [08 · Brokers, riders, and SQL transport](chapters/ch08-transports.md) | RabbitMQ, ASB, SQS/SNS, ActiveMQ, SQL, Kafka, Event Hubs |
| [09 · Test harness and behavioral verification](chapters/ch09-testing.md) | harness, integration tests, WebApplicationFactory, telemetry assertions |
| [10 · Operations, integration, and upgrades](chapters/ch10-operations.md) | logging, OpenTelemetry, Dashboard, integrations, packages, upgrades and licensing |

## Supporting files

- [Cheatsheet](cheatsheet.md) for implementation choices and incident triage.
- [Patterns](patterns.md) for procedures and trade-offs.
- [Glossary](glossary.md) for terms and the relevant chapter.
- [Source map](chapters/sources.md) for all 92 documentation pages grouped by chapter.

## Scope

This skill synthesizes the supplied snapshot. The examples illustrate configuration shapes. Match package versions, provider requirements, and API signatures to the application before implementing. For current compatibility or licensing, verify the official documentation for the target release.
