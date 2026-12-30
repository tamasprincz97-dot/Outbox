---
name: richardson-microservices-patterns
description: "Knowledge base from \"Microservices Patterns\" by Chris Richardson. Use when applying Richardson's frameworks for sagas (compensatable/pivot/retriable steps, isolation countermeasures), transactional outbox and messaging, service decomposition, DDD aggregates and domain events, event sourcing, CQRS and API composition, API gateway, microservice testing and contracts, observability, deployment, or strangler refactoring; when studying the book or referencing its patterns."
---

<!-- argument-hint: [topic, pattern name, or chapter number] -->

# Microservices Patterns
**Author**: Chris Richardson (Manning, 2019) | **Pages**: ~520 | **Chapters**: 13 | **Generated**: 2026-11-23

## How to Use This Skill

- **No arguments**: load the core frameworks below.
- **With a topic** (e.g. `saga countermeasures`, `outbox`, `CQRS`): find it in the Topic Index and read that chapter file before answering.
- **With a chapter** (`ch04`): load `chapters/ch04-*.md`.
- Code in the book is Java (Spring, Eventuate Tram). For .NET implementations, combine this skill with `saga-pattern-dotnet`.

When a question goes beyond the Core Frameworks, read the relevant chapter file first.

---

## Core Frameworks & Mental Models

### Sagas (ch04, p.114)
- **Saga** = a sequence of local transactions, each triggered by a message. A failure triggers **compensating transactions** in reverse order. The transaction model is **ACD**: atomicity, consistency and durability, but **no isolation**.
- **Step types.** Classify every step, then order them:
  - **Compensatable**: can fail, and is undone by a compensation. Goes before the pivot.
  - **Pivot**: the go/no-go step. Once it commits, the saga runs to completion. Make it the riskiest irreversible step (e.g. card authorization).
  - **Retriable**: comes after the pivot and is guaranteed to succeed, so it is retried until it does.
  - Read-only steps, and steps followed only by always-succeeding steps, need no compensation.
- **Coordination.** Choose **choreography** only for simple sagas: it spreads saga logic across services, risks cyclic dependencies and is hard to understand. Choose **orchestration** for everything else. The orchestrator is a persistent state machine that sends commands and handles replies; participants keep the business logic.
- **Anomalies**: *lost update* (one saga overwrites another's change), *dirty read* (reading a change that is later compensated), *fuzzy/non-repeatable read*.
- **Countermeasures** (keep these exact names):
  - **Semantic lock**: a `*_PENDING` flag set by a compensatable step and cleared by the final step or by compensation. Other sagas must either fail and retry, or block (blocking needs deadlock detection).
  - **Commutative updates**: e.g. debit/credit, so a compensation commutes with other sagas' changes.
  - **Pessimistic view**: reorder steps so risky updates happen last, in retriable steps (e.g. increase available credit last).
  - **Reread value**: verify the record is unchanged before overwriting (optimistic offline lock).
  - **Version file**: record operations so out-of-order ones (cancel before create) can be resolved.
  - **By value**: choose per request between a saga and a distributed transaction, based on business risk.
- **Participants**: each step is one local transaction, uses a *correlation id*, is idempotent (at-least-once delivery), and sends replies through the outbox.

### Reliable messaging (ch03)
- **Transactional outbox** (p.98): insert outgoing messages into an OUTBOX table in the same local transaction as the business change, then publish them with a **Polling publisher** (p.98, simple, for an RDBMS at low scale) or **Transaction log tailing** (p.99, e.g. Debezium, for scale or NoSQL). Never update the DB and publish separately.
- Assume at-least-once delivery. Use **idempotent handlers**, or insert into a PROCESSED_MESSAGES table in the same transaction.
- For per-entity ordering at scale, use **sharded channels** keyed by aggregate id, with consumer groups.
- **Synchronous calls**: availability is the product of the participants' availabilities, so prefer messaging. For every synchronous call use a timeout, a cap on outstanding requests, a **Circuit breaker** (p.78) and an explicit fallback. Aim for **self-contained services** that respond without calling other services synchronously.

### Decomposition and business logic (ch02, ch05)
- **Decompose by business capability** (p.51) or **by subdomain** (p.54, DDD bounded contexts). Split god classes per context. Use SRP and the Common Closure Principle. Teams of 8–12 people.
- **Aggregate** rules (p.150): reference only the root, refer to other aggregates by id, and update **one aggregate per transaction**. Anything that crosses aggregates in different services becomes a saga. Keep aggregates small.
- **Domain events** (p.160): aggregates return events and the service publishes them through the outbox. Enrich events with the data consumers need. Use Event Storming to discover them.
- **Event sourcing** (p.184): persist events, rebuild state with `apply()`, decide with `process()`. Use snapshots, optimistic locking, upcasters, pseudonymization for GDPR. Event sourcing almost always needs CQRS. A saga with an event-sourced store needs intent events such as `SagaReplyRequested`.

### Queries (ch07)
- Use **API composition** (p.223) by default. Switch to **CQRS** (p.228) when composition would need large in-memory joins, when the owning store can't serve the query, or when another team should own the query.
- CQRS view handlers must be idempotent. Store the max processed eventId per aggregate. Expect replication lag, and design the UI for it, for example by showing a pending state mid-saga.

### External APIs, testing, production (ch08–ch12)
- **API gateway** (p.259) for clients outside the firewall, or **Backends for frontends** (p.265), one per client type. Authenticate at the gateway; authorize in the owning service.
- Testing follows the **test pyramid**. Replace end-to-end interaction tests with **consumer-driven contract tests** (p.302). Saga tests: the happy path plus one test per compensation path (ch09), and command/reply contracts with participants (ch10). Assert saga outcomes eventually (with polling), never immediately after the request.
- Production readiness: **Access token** (JWT, short-lived), **Externalized configuration**, **Health check API**, **Log aggregation**, **Distributed tracing** (propagate across message headers), **Application metrics**, **Exception tracking**, **Audit logging**, **Microservice chassis** or **Service mesh**.
- Deployment preference: serverless → container → VM → language package. Saga orchestrators and outbox relays are long-running consumers, so run them in containers, not serverless.

### Refactoring (ch13)
- **Strangler application** (p.432): implement new features as services (the "Law of Holes"), then extract the capabilities with the most benefit. Every adapter between a service and the monolith goes through an **Anti-corruption layer** (p.447).
- In a saga spanning the monolith and services, **make the monolith's step the pivot or a retriable step**, so the monolith never has to implement compensation. Choose the extraction order to keep it that way.

---

## Chapter Index

| # | Title | Key Frameworks |
|---|-------|----------------|
| [ch01](chapters/ch01-escaping-monolithic-hell.md) | Escaping monolithic hell | Monolithic vs Microservice architecture, scale cube, pattern language, reverse Conway |
| [ch02](chapters/ch02-decomposition-strategies.md) | Decomposition strategies | 4+1 views, hexagonal architecture, system operations, decompose by capability/subdomain |
| [ch03](chapters/ch03-interprocess-communication.md) | Interprocess communication | API evolution, REST/gRPC, circuit breaker, discovery, messaging, outbox, polling publisher, log tailing |
| [ch04](chapters/ch04-managing-transactions-with-sagas.md) | Managing transactions with sagas | Saga, compensatable/pivot/retriable, choreography vs orchestration, anomalies, countermeasures |
| [ch05](chapters/ch05-designing-business-logic.md) | Designing business logic | Transaction script, domain model, aggregate, domain event, Event Storming |
| [ch06](chapters/ch06-event-sourcing.md) | Event sourcing | process()/apply(), event store, snapshots, upcasting, sagas + event sourcing |
| [ch07](chapters/ch07-implementing-queries.md) | Implementing queries | API composition, CQRS, view design, idempotent view updates |
| [ch08](chapters/ch08-external-api-patterns.md) | External API patterns | API gateway, BFF, edge functions, GraphQL |
| [ch09](chapters/ch09-testing-microservices-part-1.md) | Testing, part 1 | Test pyramid/quadrant, contract tests, deployment pipeline, saga unit tests |
| [ch10](chapters/ch10-testing-microservices-part-2.md) | Testing, part 2 | Integration/contract tests, service component test, user journey test |
| [ch11](chapters/ch11-developing-production-ready-services.md) | Production-ready services | Access token, externalized config, observability patterns, chassis, service mesh |
| [ch12](chapters/ch12-deploying-microservices.md) | Deploying microservices | Container/VM/serverless, Kubernetes probes, sidecar, canary |
| [ch13](chapters/ch13-refactoring-to-microservices.md) | Refactoring to microservices | Strangler application, integration glue, ACL, sagas spanning monolith |

## Topic Index

- **ACD / lack of isolation** → ch04
- **Aggregate** → ch05, ch06
- **Anti-corruption layer** → ch13
- **API composition** → ch07
- **API gateway / BFF** → ch08
- **Circuit breaker** → ch03
- **Commutative updates** → ch04
- **Compensating / compensatable transaction** → ch04, ch13
- **Consumer-driven contract test** → ch09, ch10
- **CQRS** → ch07, ch06
- **Decompose by business capability / subdomain** → ch02
- **Distributed tracing / observability** → ch11
- **Domain event** → ch05
- **Event sourcing / event store / snapshot / upcaster** → ch06
- **Feature toggle** → ch13
- **Idempotent consumer / message dedup** → ch03, ch07
- **Kubernetes / deployment** → ch12
- **Orchestration vs choreography** → ch04
- **Pessimistic view / reread value / version file / by value** → ch04
- **Pivot / retriable transaction** → ch04, ch13
- **Polling publisher / transaction log tailing** → ch03
- **Saga (definition, orchestrator, participant)** → ch04
- **Saga + event sourcing** → ch06
- **Saga testing** → ch09, ch10
- **Saga spanning monolith and services** → ch13
- **Semantic lock** → ch04
- **Service discovery** → ch03
- **Sharded channels / message ordering** → ch03
- **Strangler application** → ch13
- **Transactional outbox** → ch03
- **2PC / XA (why not)** → ch03, ch04

## Supporting Files

- [glossary.md](glossary.md): key terms with definitions
- [patterns.md](patterns.md): every pattern, with when to use it, how, and trade-offs
- [cheatsheet.md](cheatsheet.md): decision rules and thresholds

---

## Scope & Limits

This skill covers the book's content. The chapters were summarized from a PDF conversion: figure text and Java listing indentation were garbled, so code snippets were reconstructed. Lines labelled ".NET mapping" are additions, not from the book. Known errors in the book itself (the inverted check in `Order.revise()`, state and step name mismatches between figures and listings) are flagged in ch04–ch06.
