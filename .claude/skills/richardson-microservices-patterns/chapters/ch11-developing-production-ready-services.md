# Chapter 11: Developing production-ready services

## Core Idea
A service that meets its functional requirements still isn't production-ready until it is **secure, configurable, and observable**. In a distributed system: authenticate at the API gateway and pass a transparent **Access token** (JWT) to services (p. 354); inject environment-specific settings with **Externalized configuration** (p. 361); implement the six observability patterns; and get most of this for free by building on a **Microservice chassis** (p. 379), increasingly helped by a **Service mesh** (p. 380).

## Frameworks Introduced
- **Four developer-owned security aspects**: authentication, authorization (roles + ACLs), auditing, secure IPC (TLS everywhere; possibly authenticated service-to-service calls).
- **Access token pattern** (p. 354): the API gateway authenticates every request and passes a token carrying identity and roles to each service it calls.
  - Why: the monolith's **in-memory security context** (thread-local) and **centralized session** can't work across processes, and a shared session DB would violate loose coupling.
  - How: API clients send credentials (e.g., Basic auth) on each request; login clients `POST /login` once and get a token (as cookies). The gateway validates the token and forwards it to services.
  - Token type: **opaque** tokens need a synchronous call to a security service on every use (latency, availability hit); **transparent** tokens (JWT, signed claims + expiry) can be verified locally. JWTs can't be revoked, so keep them short-lived and refresh them.
- **OAuth 2.0 in a microservice architecture**: Authorization Server (e.g., Spring OAuth) issues an **access token** (often a JWT) and a long-lived, revocable **refresh token**; services are **Resource Servers**; the **API gateway is the OAuth client**. API clients: gateway → Password Grant → access token → `Authorization: Bearer` to services. Login clients: gateway's Login Handler does the Password Grant, returns both tokens as cookies, and the Session Authentication Interceptor uses a **Refresh Grant** when the access token expires.
  - Three key ideas, whatever the tech: (1) the gateway authenticates clients; (2) gateway and services pass a transparent token such as a JWT; (3) services read identity and roles from the token.
- **Authorization placement**: the gateway can do coarse role-to-URL checks (fails fast, but couples the gateway to services in lockstep). **Services** must do fine-grained role checks and per-aggregate **ACLs** (e.g., a consumer sees only their own orders), because the gateway lacks the domain knowledge.
- **Externalized configuration** (p. 361): supply environment-specific property values (broker locations, credentials) at runtime. Build once, deploy everywhere.
  - **Push model**: the deployment infrastructure passes environment variables or a config file at instance creation. Simple and universal, but hard to change on a running process, and values get scattered across deployment definitions.
  - **Pull model**: the service reads from a **configuration server** (Git, SQL/NoSQL, Spring Cloud Config, HashiCorp Vault, AWS Parameter Store). The server's own location is pushed. Benefits: centralized config with global defaults and per-service overrides, transparent decryption of secrets, dynamic reconfiguration. Drawback: one more piece of infrastructure to run.
  - Spring Boot precedence (higher overrides lower): command-line args > `SPRING_APPLICATION_JSON` > JVM system props > OS env vars > config file in the current directory. (ASP.NET Core's configuration providers layer the same way.)
- **Observability patterns** (developers instrument the service; operations runs the collecting infrastructure):
  1. **Health check API** (p. 366): `GET /health` returns 200 if healthy, 503 otherwise (Spring Boot Actuator `/actuator/health`; the .NET HealthChecks library is named in the book at `/hc`). Check connections to DB and broker; optionally run a **synthetic transaction**. Infrastructure must call it: service registry (Eureka), Docker, Kubernetes probes.
  2. **Log aggregation** (p. 368): log to **stdout**; the infrastructure ships logs to a central server (ELK = Elasticsearch, Logstash, Kibana; Fluentd, Flume, CloudWatch Logs) for search and alerts.
  3. **Distributed tracing** (p. 370): give each external request a unique ID; record a **trace** as a tree of **spans** (operation name, start, end). An instrumentation library (Spring Cloud Sleuth, via AOP/interceptors) propagates context (B3 headers `X-B3-TraceId`, `X-B3-ParentSpanId`) and reports spans to a server (Zipkin, AWS X-Ray). Bonus: the trace ID appears in every log line.
  4. **Application metrics** (p. 373): name + value + timestamp (+ dimensions). Collect with a metrics library (Micrometer). Deliver by **push** (CloudWatch) or **pull** (Prometheus scraping `/actuator/prometheus`); visualize in Grafana and alert on rates.
  5. **Exception tracking** (p. 376): report exceptions to a service (Honeybadger, Sentry) that de-duplicates them, alerts, and tracks resolution. Better than grepping multi-line stack traces in logs.
  6. **Audit logging** (p. 377): record user, action and business object(s) in a DB table. Options: code in business logic (error-prone, tangled), AOP (reliable, but only sees method names and arguments), or **event sourcing** (free audit of writes if events carry the user ID; queries are not recorded).
- **Microservice chassis** (p. 379): a framework set handling externalized config, health checks, metrics, logging, exception tracking, distributed tracing, service discovery and circuit breakers. FTGO uses Spring Boot + Spring Cloud; Go has Go Kit and Micro. Drawback: you need one per language/platform.
- **Service mesh** (p. 380): networking infrastructure that all service traffic flows through, providing circuit breakers, tracing, discovery, load balancing, rule-based routing and mutual TLS (Istio, Linkerd, Conduit; the book calls Linkerd the most mature at the time of writing). The chassis then shrinks to app-coupled concerns (config, health checks, trace-header propagation). The mesh also lets you **separate deployment from release** (Ch 12).

## Key Concepts
- **Principal**: the human or application being authenticated.
- **Security context**: per-request info about the principal. In-memory in a monolith; carried by a token across services.
- **Instance-based security / ACL**: permission tied to a specific business object (aggregate).
- **JWT**: signed JSON claims (identity, roles, expiry), verifiable without a call to a security service, but irrevocable.
- **Trace / span / parent span**: an external request / one operation / its caller in the tree.
- **Dimensions**: name-value tags on metric samples used for aggregation (service, instance, area).
- **Synthetic transaction**: a health check that exercises the API end to end like a client would.

## Mental Models
- Think of the gateway as the single authentication choke point: get it right once, and keep unauthenticated traffic out of the internal network.
- Use coarse checks at the edge and fine-grained checks (ACLs) in the service that owns the aggregate.
- Treat configuration as an input to the deployable artifact, never part of it. Rebuilding per environment is a smell.
- Every observability pattern has two halves: you instrument, ops collects. Shipping without your half is shipping blind.
- Prefer framework/AOP-based instrumentation over calls sprinkled through business code.

## Anti-patterns
- **Authenticating in every service**: lets unauthenticated requests into the network, relies on every team getting it right, and every service must handle every auth mechanism.
- **Shared session database across services**: couples services.
- **Opaque tokens validated by RPC on every hop**: adds latency and an availability dependency.
- **Long-lived JWTs**: a stolen one can't be revoked.
- **Config profiles baked into source** (Spring profiles holding prod credentials): a security vulnerability that also limits where you can deploy.
- **Logging to local files in containers/serverless**: AWS Lambda doesn't even have a permanent filesystem. Log to stdout.
- **Alerting on exceptions by log grepping**: multi-line entries, no de-duplication, no resolution tracking.

## Code Examples
Custom business metrics for saga outcomes (Listing 11.1, Micrometer; indentation restored and the book's elisions kept):
```java
public class OrderService {
  @Autowired
  private MeterRegistry meterRegistry;

  public Order createOrder(...) {
    ...
    meterRegistry.counter("placed_orders").increment();
    return order;
  }

  public void approveOrder(long orderId) {
    ...
    meterRegistry.counter("approved_orders").increment();
  }

  public void rejectOrder(long orderId) {
    ...
    meterRegistry.counter("rejected_orders").increment();
  }
}
```
- **What it demonstrates**: `approveOrder`/`rejectOrder` are the Create Order saga's final steps, so these counters measure saga completion versus compensation. Scraped by Prometheus as `placed_orders_total{service="ftgo-order-service"}`; alert when the rate drops. In .NET: `System.Diagnostics.Metrics.Meter.CreateCounter<long>("approved_orders")` with the OpenTelemetry Prometheus exporter.

## Reference Tables
**Externalized configuration: push vs pull**

| | Push | Pull |
|---|---|---|
| Mechanism | Env vars / config file set by deployment infrastructure | Service queries a config server at startup (and maybe polls) |
| Examples | Docker/Kubernetes env, Spring Boot property sources | Spring Cloud Config, Vault, AWS Parameter Store, Git, DB |
| Reconfigure running instance | Hard or impossible (restart) | Possible (dynamic reconfiguration) |
| Secrets | Plain values unless the platform helps | Transparent decryption |
| Cost | No extra infrastructure | Another component to operate |

**Observability patterns: developer vs operations**

| Pattern | Developer does | Operations runs | Example tech |
|---|---|---|---|
| Health check API | `/health` endpoint, custom checks | Invoker (registry, Docker, K8s probes) | Spring Boot Actuator, .NET HealthChecks |
| Log aggregation | Useful structured logs to stdout | Pipeline + log server | ELK, Fluentd, CloudWatch Logs |
| Distributed tracing | Add instrumentation library | Tracing server | Sleuth/Zipkin, X-Ray |
| Application metrics | Instrument + expose | Metrics server, dashboards, alerts | Micrometer, Prometheus, Grafana |
| Exception tracking | Client library or filter | Tracking service | Honeybadger, Sentry |
| Audit logging | Write audit records (code / AOP / event sourcing) | Storage and review | DB table |

## Worked Example
**Securing and observing FTGO's `GET /orders/{orderId}`**

1. *Monolith baseline*: `POST /login` → `LoginHandler` checks credentials, stores principal and roles (`CONSUMER`, `RESTAURANT`, `COURIER`, `ADMIN`) in an `HttpSession`, returns `JSESSIONID`. `SessionBasedSecurityInterceptor` rebuilds the thread-local security context per request. Sticky sessions complicate load balancing and shutdown (session draining).
2. *Microservices*: a login client `POST`s credentials to the API gateway → the gateway's Login Handler sends a Password Grant to the Spring OAuth server (user DB) → gets access + refresh tokens and sets them as cookies.
3. The client calls `GET /orders/1` with the cookies. The gateway's Session Authentication Interceptor validates the access token (refreshing via Refresh Grant if near expiry) and calls Order Service with `Authorization: Bearer <JWT>`.
4. Order Service verifies the JWT signature and expiry, reads user ID and roles, and applies an ACL: the consumer who placed the order, or a customer-service agent.
5. *Configuration*: Order History Service gets `BOOTSTRAP_SERVERS=kafka1:9092`, `AWS_REGION`, and AWS keys via env vars (push), or just `CONFIG_SERVER_URL` and pulls the rest.
6. *Observability*: Kubernetes probes `/actuator/health` (DB test query, broker check). Logs go to stdout and carry `[ftgo-order-service,<traceId>,<spanId>,false]`, so searching by trace ID finds every entry for the request across the gateway and services. Zipkin shows the gateway span with its Order Service child span. Prometheus scrapes the placed/approved/rejected counters. Sentry de-duplicates exceptions.

## Saga Relevance (C#/.NET)
- **Identity across async saga steps**: HTTP gets the JWT, but saga commands and events travel over the broker. Put the user ID in message headers or the event payload (also needed for event-sourced audit logs), and let participants check authorization against it rather than re-authenticating.
- **Tracing across messaging**: propagate trace context in message headers so one trace covers `POST /orders` → saga commands → participant replies. OpenTelemetry's .NET instrumentation for MassTransit/Wolverine/Azure Service Bus does this with W3C `traceparent` (the modern equivalent of the book's B3). Include the saga or correlation ID in log scopes.
- **Health checks**: include the broker and the outbox relay in `/health`. A saga service with a dead broker connection is "running but failed."
- **Metrics**: count saga starts, completions, compensations, and time-in-`*_PENDING` state; alert on growing pending counts.
- ASP.NET Core chassis equivalents: `IConfiguration` providers (env vars, Azure App Configuration, Key Vault, Vault) for config, `AddHealthChecks()`, OpenTelemetry for traces and metrics, Serilog to stdout, Sentry SDK, .NET Aspire `ServiceDefaults` for a ready-made chassis.

## Key Takeaways
1. Authenticate once at the API gateway; propagate a short-lived JWT; authorize (including ACLs) inside the owning service. Use OAuth 2.0 rather than a homegrown user service.
2. Build once and inject config at runtime. Use env vars (push) by default and a config server (pull) when you need centralization, secret decryption, or live reconfiguration.
3. Every service needs a health endpoint, stdout logs, a trace ID, business metrics, exception reporting, and an audit trail.
4. Use AOP, interceptors or middleware for tracing and auditing instead of hand-written calls.
5. Start new services from a microservice chassis; expect a service mesh to take over network concerns (TLS, retries, routing).

## Connects To
- **Ch 3**: service discovery and circuit breakers (chassis or mesh concerns).
- **Ch 6**: event sourcing as a built-in audit log.
- **Ch 8**: the API gateway as the authentication edge and OAuth client.
- **Ch 12**: env-var config in Docker/Kubernetes; liveness/readiness probes calling the health API; service mesh traffic routing (Istio).
- **OAuth 2.0 / OpenID Connect, JWT (RFC 7519), OpenTelemetry, Twelve-Factor App (config, logs)**.
