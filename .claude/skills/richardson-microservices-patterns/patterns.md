# Patterns: Microservices Patterns

Page numbers refer to the book's List of Patterns.

## Monolithic architecture (p. 40)
**When**: small, early apps, startups
**How**: single deployable unit
**Trade-offs**: simple but degrades into monolithic hell

## Microservice architecture (p. 40)
**When**: large, complex apps
**How**: loosely coupled, independently deployable services, DB per service
**Trade-offs**: velocity vs distributed-systems and ops complexity

## Decompose by business capability (p. 51)
**When**: defining services
**How**: map capability hierarchy to services
**Trade-offs**: stable architecture; level choice subjective

## Decompose by subdomain (p. 54)
**When**: defining services with DDD
**How**: one service per subdomain/bounded context
**Trade-offs**: kills god classes; needs consistency between models

## Remote procedure invocation (p. 72)
**When**: external APIs, simple request/response
**How**: REST or gRPC via proxies
**Trade-offs**: easy; lowers availability, needs discovery

## Circuit breaker (p. 78)
**When**: any sync call
**How**: timeouts + request limits + trip on error threshold + fallback
**Trade-offs**: needs per-case recovery strategy

## Self registration (p. 82) + Client-side discovery (p. 83)
**When**: multiple deployment platforms
**How**: instances register; clients query registry and load-balance
**Trade-offs**: library per language, run a registry

## 3rd party registration (p. 85) + Server-side discovery (p. 85)
**When**: default on K8s/Docker
**How**: platform registrar + router/VIP
**Trade-offs**: only for platform-deployed services

## Messaging (p. 85)
**When**: inter-service communication by default
**How**: commands/events over broker channels
**Trade-offs**: availability, loose coupling vs broker ops

## Transactional outbox (p. 98)
**When**: update DB and send message atomically
**How**: insert message into OUTBOX in same local txn
**Trade-offs**: needs a relay

## Polling publisher (p. 98)
**When**: low scale, RDBMS
**How**: relay polls outbox, publishes, deletes
**Trade-offs**: simple; polling cost

## Transaction log tailing (p. 99)
**When**: scale, NoSQL
**How**: mine commit log (Debezium, binlog, WAL)
**Trade-offs**: performant; dev effort

## Saga (p. 114)
**When**: command updates >1 service
**How**: local txns + async messaging + compensations
**Trade-offs**: no isolation -> countermeasures; eventual consistency

## Transaction script (p. 149)
**When**: simple logic
**How**: procedural method per request
**Trade-offs**: doesn't scale with complexity

## Domain model (p. 150)
**When**: complex logic
**How**: OO classes with state+behavior
**Trade-offs**: needs aggregates in microservices

## Aggregate (p. 150)
**When**: structuring domain model
**How**: root-only refs, ID refs, one aggregate per txn
**Trade-offs**: multi-aggregate updates become sagas

## Domain event (p. 160)
**When**: others care about state changes
**How**: aggregate returns events; service publishes via outbox
**Trade-offs**: enrichment vs event stability

## Event sourcing (p. 184)
**When**: reliable events, audit/history
**How**: persist events; process()/apply()
**Trade-offs**: learning curve, evolution, deletion, needs CQRS

## API composition (p.223)
**When**: PK/FK joins across services
**How**: composer calls providers in parallel and joins in memory
**Trade-offs**: simple, but lower availability, inconsistent reads, inefficient for large joins

## CQRS (p.228)
**When**: multi-service filtering or sorting, specialized stores, separation of concerns, event sourcing
**How**: event handlers update a view DB, query API reads it
**Trade-offs**: efficient, diverse queries vs complexity and replication lag

## API gateway (p.259)
**When**: any client outside the firewall
**How**: routing, composition, protocol translation, edge functions, client-specific APIs
**Trade-offs**: encapsulation and fewer round-trips vs another HA component and a possible bottleneck

## Backends for frontends (p.265)
**When**: several teams share one gateway
**How**: one gateway per client type, shared common library
**Trade-offs**: autonomy, isolation and scaling vs duplication risk

## Consumer-driven contract test (p.302)
**When**: every inter-service API
**How**: consumer writes example contracts; provider's pipeline runs generated tests
**Trade-offs**: fast and isolated vs maintaining contracts

## Consumer-side contract test (p.303)
**When**: testing the client adapter
**How**: stub provider from published contracts
**Trade-offs**: no running provider needed

## Service component test (p.335)
**When**: acceptance tests for one service
**How**: stub dependencies; in-process or out-of-process
**Trade-offs**: speed vs realism

## Access token (p.354)
**When**: authenticating across services
**How**: gateway authenticates and passes a JWT; services authorize
**Trade-offs**: no shared session; JWT can't be revoked, so keep it short-lived

## Externalized configuration (p.361)
**When**: always
**How**: push (env vars) or pull (config server)
**Trade-offs**: simplicity vs dynamic, centralized, encrypted config

## Health check API (p.366)
**When**: always
**How**: /health checks DB and broker; infrastructure polls it
**Trade-offs**: detail level vs leaking sensitive info

## Log aggregation (p.368)
Log to stdout; central search and alerting

## Distributed tracing (p.370)
Trace ID + spans propagated in headers; Zipkin or X-Ray; correlates logs

## Application metrics (p.373)
Counters and gauges with dimensions; push or pull (Prometheus)

## Exception tracking (p.376)
Report exceptions to a de-duplicating tracker (Sentry, Honeybadger)

## Audit logging (p.377)
Record user + action + object; code, AOP, or event sourcing

## Microservice chassis (p.379)
Framework handling cross-cutting concerns; one per language

## Service mesh (p.380)
Proxy layer for TLS, routing, retries, tracing; enables canary releases

## Language-specific packaging format (p.387)
Few services or early migration; fast but no isolation

## Deploy a service as a VM (p.390)
Encapsulated and isolated; slow and heavy

## Deploy a service as a container (p.393)
Default; fast and isolated; you operate the orchestrator

## Sidecar (p.410)
Cross-cutting concerns in a co-located container

## Serverless deployment (p.416)
Stateless request/event services; cold-start latency; no long-lived consumers

## Strangler application (p.432)
**Incremental replacement**: new features as services, extract capabilities

## Anti-corruption layer (p.447)
Translate models in every glue adapter and event handler
