# Chapter 3: Interprocess Communication in a Microservice Architecture

## Core Idea
IPC choice is an architectural decision that affects availability and even transaction management. Prefer loosely coupled services that communicate via asynchronous messaging (through a broker), reserve synchronous REST/gRPC mostly for external APIs, protect every synchronous call against partial failure, and publish messages atomically with database updates using the Transactional outbox.

## Frameworks Introduced
- **Interaction styles (2 dimensions)**: one-to-one vs one-to-many × synchronous vs asynchronous. Pick the style *before* the technology; it determines availability and testing strategy.
- **Remote procedure invocation (p. 72)**: client invokes a service with a synchronous request/response protocol (REST, gRPC) via an RPI proxy (outbound adapter) -> RPI server adapter.
  - When to use: external/public APIs, simple queries; accept reduced availability.
- **Circuit breaker (p. 78)**: an RPI proxy that immediately rejects invocations for a timeout period after consecutive failures exceed a threshold.
  - How (Netflix approach): (1) network timeouts — never block indefinitely; (2) limit outstanding requests per client->service (bulkhead), fail fast at the limit; (3) track success/failure, trip the breaker above an error threshold, retry after a timeout and close on success. Libraries: Hystrix (JVM), **Polly (.NET)**.
  - Plus a per-case **recovery strategy**: return an error (createOrder), or a fallback — default/cached value or omit non-critical data (delivery status in an API-composed order view).
- **Service discovery patterns**: service registry = database of instance network locations.
  - **Self registration (p. 82)** + **Client-side discovery (p. 83)**: instance registers itself (with health-check URL / heartbeat); client queries the registry, caches, load-balances (Eureka/Ribbon/Spring Cloud). Pro: works across multiple deployment platforms. Con: library per language; you run the registry.
  - **3rd party registration (p. 85)** + **Server-side discovery (p. 85)**: deployment platform's registrar registers instances; client calls a DNS name/VIP; a router load-balances (Docker, Kubernetes). Pro: no discovery code, language-neutral. Con: only covers services on that platform. *Recommended whenever possible.*
- **Messaging (p. 85)**: client invokes a service using asynchronous messaging (Enterprise Integration Patterns model: messages over channels).
  - Message = header (id, optional return address, ...) + body. Types: **Document**, **Command** (RPC-equivalent), **Event** (something notable happened; often a domain event).
  - Channels: **point-to-point** (exactly one consumer; commands) and **publish-subscribe** (all subscribers; events).
- **Transactional outbox (p. 98)**: insert outgoing messages into an OUTBOX table in the same local ACID transaction that updates business data; a Message Relay publishes them to the broker. NoSQL variant: append messages to a list attribute on the entity record.
- **Polling publisher (p. 98)**: relay periodically `SELECT`s unpublished outbox rows, publishes, then deletes/marks them. Simple; fine at low scale; frequent polling is costly; NoSQL support depends on query capabilities.
- **Transaction log tailing (p. 99)**: a transaction log miner reads the DB commit log (MySQL binlog, Postgres WAL, DynamoDB streams) and publishes each committed outbox insert. Performant, works for RDBMS and NoSQL; requires development effort. Tools: Debezium, LinkedIn Databus, DynamoDB streams, Eventuate Tram.
- **Self-contained service via async messaging**: (1) use async interaction styles end-to-end; (2) replicate data (subscribe to owners' events — CQRS-like replica); (3) **finish processing after returning a response** — validate with local data, update DB + outbox, respond, then complete asynchronously (a saga).

## Key Concepts
- **Partial failure**: a remote service is down or slow; blocked callers exhaust threads and cascade the outage.
- **API-first design**: write and review the IDL (OpenAPI, Protobuf, message channel spec) with clients before implementing.
- **Semantic Versioning**: MAJOR (incompatible), MINOR (backward-compatible enhancement), PATCH (backward-compatible fix).
- **Robustness principle**: be conservative in what you send, liberal in what you accept — services default missing request attributes; clients ignore extra response attributes.
- **Correlation id / reply channel**: asynchronous request/response is implemented by a command with a return-address header; the reply carries a correlation id equal to the request's message id.
- **Sharded (partitioned) channel + consumer group**: shard key (e.g., orderId) hashes to a shard; each shard is assigned to one instance of a logical receiver — preserves per-entity ordering while scaling out.
- **At-least-once delivery**: the norm; duplicates occur on client/network/broker failure (e.g., crash after DB commit, before ack).
- **Idempotent message handler**: repeated processing with the same input has no additional effect (cancel an already-cancelled order; create with a client-supplied ID).

## Mental Models
- Availability of a synchronous operation is the **product** of the availabilities of every service it calls: 99.5%^3 ≈ 98.5%. Each extra synchronous hop lowers it — even request/response over a broker.
- Think of the message broker as a **buffer**: orders can be accepted while fulfillment is down; messages queue until consumers return.
- Use messaging because it makes IPC **explicit** — RPC hides the physics of the network and lulls developers into false security.
- Use text formats (JSON/XML + JSON Schema) for easy evolution and readability; binary (Protocol Buffers — tagged fields, easier evolution; Avro — needs schema) for efficiency. Always cross-language; never Java serialization.
- Use idempotent handlers when logic is naturally idempotent *and* the broker preserves order on redelivery; otherwise **track processed message ids and discard duplicates**.

## Anti-patterns
- **Unbounded blocking RPI proxy**: no timeout -> thread exhaustion -> whole API gateway down.
- **Distributed transaction (2PC) across DB and broker**: not viable; Kafka etc. don't support it.
- **Update DB then send message separately**: crash in between leaves the system inconsistent.
- **Using the broker client library directly in business logic**: couples logic to broker APIs, boilerplate, no higher-level interaction styles — use a higher-level framework (Eventuate Tram; in .NET, MassTransit/NServiceBus/Wolverine play this role).
- **Hard-coded service IP addresses**: instances are dynamic (autoscaling, failures, upgrades).
- **Breaking API changes without parallel versions**: rolling upgrades mean old and new versions run simultaneously.

## Code Examples
Transactional outbox with Polling publisher, plus duplicate detection on the consumer side (SQL as described in the chapter; table names per the book):
```sql
-- Producer: one local ACID transaction
BEGIN;
  INSERT INTO ORDERS (...) VALUES (...);
  INSERT INTO OUTBOX (id, destination, headers, payload) VALUES (...);
COMMIT;

-- Message relay (Polling publisher)
SELECT * FROM OUTBOX ORDER BY ... ASC;
-- ...publish each message to its destination channel, then:
BEGIN;
  DELETE FROM OUTBOX WHERE ID IN (....);
COMMIT;

-- Consumer: dedup in the same transaction as the business update
BEGIN;
  INSERT INTO PROCESSED_MESSAGES (MSG_ID) VALUES ('xyz'); -- fails on duplicate -> discard
  UPDATE ... ;                                            -- application table
COMMIT;
```
- **What it demonstrates**: atomic "update + publish" without 2PC, and exactly-once *processing* on top of at-least-once *delivery*.

## Reference Tables
**Interaction styles (Table 3.1)**

| | One-to-one | One-to-many |
|---|---|---|
| Synchronous | Request/response | — |
| Asynchronous | Asynchronous request/response; One-way notifications | Publish/subscribe; Publish/async responses |

**Message channel implementations (Table 3.2)**

| Broker | Point-to-point | Publish-subscribe |
|---|---|---|
| JMS (ActiveMQ) | Queue | Topic |
| Apache Kafka | Topic | Topic |
| AMQP (RabbitMQ) | Exchange + Queue | Fanout exchange + queue per consumer |
| AWS Kinesis | Stream | Stream |
| AWS SQS | Queue | — |

**REST vs gRPC vs broker messaging**

| | REST | gRPC | Broker-based messaging |
|---|---|---|---|
| Pros | Simple, familiar; browser/curl testable; firewall friendly; no broker | Rich update operations; compact/efficient; bidirectional streaming; polyglot | Loose coupling (no discovery); buffering; all interaction styles; explicit IPC |
| Cons | Request/response only; reduced availability; needs discovery; multi-resource fetch and verb mapping awkward | Harder for JS clients; old firewalls lack HTTP/2; still synchronous | Broker may bottleneck / single point of failure (mitigated by HA brokers); operational complexity |

**REST maturity model (Leonard Richardson)**: Level 0 single POST endpoint; Level 1 resources; Level 2 HTTP verbs (enables GET caching); Level 3 HATEOAS (links in representations).

**Message broker selection criteria**: supported languages, standards (AMQP/STOMP), ordering, delivery guarantees, persistence, durability, scalability, latency, competing consumers.

## Worked Example
**FTGO createOrder() — from synchronous to self-contained.**
- *Synchronous version*: client `POST /orders` -> Order Service `GET /consumers/id` (Consumer Service) and `GET /restaurant/id` (Restaurant Service) -> validate -> create Order -> respond. All three must be up: 98.5% availability at 99.5% each.
- *Replica option*: Order Service subscribes to Consumer/Restaurant events and keeps local CONSUMERS/RESTAURANTS tables. Good for restaurant menus (used in Ch 5), impractical for the huge consumer dataset, and doesn't help *updating* other services' data.
- *Finish after responding*: (1) Order Service creates Order in **PENDING** and (2) returns the order ID; (3) sends `ValidateConsumerInfo` to Consumer Service and (4) `ValidateOrderDetails` to Restaurant Service; (5–6) they reply `ConsumerValidated` / `OrderDetailsValidated`; (7) replies may arrive in either order, so the Order moves to **CONSUMER_VALIDATED** or **ORDER_DETAILS_VALIDATED**, then **VALIDATED** after the second. If Consumer Service is down, orders are still accepted and validated later. Cost: the client must poll or be notified to learn the outcome — this is the saga approach of Ch 4.

## Key Takeaways
1. Default to asynchronous messaging between services; use REST/gRPC mainly at the edge.
2. Every synchronous call needs timeouts, a cap on outstanding requests, a circuit breaker, and a defined fallback.
3. Prefer platform-provided discovery (3rd party registration + Server-side discovery) unless you span platforms.
4. Evolve APIs additively (SemVer MINOR), follow the Robustness principle, and run old+new major versions side by side.
5. Use sharded channels keyed by aggregate id to scale consumers without losing per-entity ordering.
6. Assume at-least-once delivery: make handlers idempotent or record processed message ids in the same transaction.
7. Publish messages via Transactional outbox + Polling publisher (simple) or Transaction log tailing (scale).

## Connects To
- **Ch 4**: sagas are built on command/reply and events over a broker with transactional messaging.
- **Ch 5**: domain events published via the outbox; Order Service's restaurant replica.
- **Ch 6**: event store doubles as the outbox; idempotency in event-sourced handlers.
- **Ch 7**: API composition fallback strategies; CQRS replicas.
- **Ch 8**: API gateway, versioned APIs, GraphQL.
- **Enterprise Integration Patterns (Hohpe & Woolf)**; **Polly** for .NET resilience; **Debezium** for log tailing.
