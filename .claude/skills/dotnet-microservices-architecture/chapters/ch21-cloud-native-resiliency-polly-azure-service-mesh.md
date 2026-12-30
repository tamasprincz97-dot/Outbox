# Chapter 21: [Cloud Native] Cloud-Native Resiliency — Polly Policies, Retry and Circuit Breaker, Azure Platform Resiliency, Built-in SDK Retries, Service Mesh

*Source: Architecting Cloud Native .NET Applications for Azure, ch. 6. Depth: study.*

## Core Idea
Resilience is two layers: **application resiliency** (Polly retry/circuit breaker/timeout/bulkhead/cache/fallback, retrying only genuinely transient failures) and **platform resiliency** (redundancy across fault domains, zones and regions; stateless scale-out; built-in SDK retries; service mesh sidecars) — and both must be exercised with chaos testing.

## Frameworks Introduced
- **Distributed failure modes**: network latency, transient faults, blocking long-running sync calls, crashed/restarting/moved hosts, overloaded services, orchestrator operations (rolling upgrades, rescheduling), hardware failure.
- **Polly policy set**: Retry, Circuit Breaker, Timeout, Bulkhead, Cache, Fallback — applied individually or combined (policy wrap), integrated with `HttpClientFactory`.
- **What to retry — transient HTTP status codes**: 404*, 408 Request Timeout, 429 Too Many Requests (throttled), 502 Bad Gateway, 503 Service Unavailable, 504 Gateway Timeout. Do **not** retry 403 Forbidden or other "working as designed" responses. (*404 listed by the book for startup races; treat with care.)
- **Retry pattern (book's walk-through)**: up to 4 retries, backoff starting at 2 s and doubling (2, 4, 8, 16 s); if the last retry fails, a **fallback** handles it gracefully.
- **Circuit breaker (book's walk-through)**: combined with retry; after e.g. 100 failures the circuit opens; every `CheckCircuit` interval (30 s) one trial call is allowed; success closes it. Prevents self-imposed denial of service that also exhausts shared memory/threads/DB connections. Invoke the retry *through* the breaker.
- **Testing for resiliency**: test end-to-end under injected failure (crash processes, expire certificates, make dependencies unavailable) — chaos engineering (Chaos Monkey style; today Azure Chaos Studio).
- **Design with resiliency (Azure whitepaper)**: hardware → Availability Sets (fault domains); datacenter → Availability Zones; region → replicate + Azure Site Recovery; heavy load → load balancers; data deletion/corruption → Azure Backup.
- **Design with redundancy**: multiple instances (AKS replica sets), load balancers removing unhealthy instances, multi-region AKS with **paired regions**, geo-replication (Azure SQL, Cosmos DB, **ACR geo-replicated images per region**), **Azure Traffic Manager** DNS routing by geography/latency/health.
- **Design for scalability**: stateless services; partition workloads into independently scalable services; favor scale-out; **scale proportionally** (don't exhaust downstream DB/cache); avoid session affinity (state in Redis); use platform autoscaling (scheduled + reactive); **scale out aggressively, scale in conservatively** (cool-down ~5 min out, ~15 min in).
- **Built-in retries in Azure SDKs**: Cosmos DB client (configurable retries/wait), StackExchange.Redis connection manager, **Service Bus RetryPolicy (default: 9 attempts, 30 s backoff)**, EF Core for Azure SQL, Storage client (with geo-secondary failover), Event Hubs RetryPolicy (exponential). Beware stacking app-level retries on top → retry multiplication.
- **Service mesh**: data plane (sidecar proxies — Envoy) + control plane (Istio, Linkerd). Provides discovery, latency-aware load balancing, retries on other instances, eviction of failing instances, timeouts, mTLS, metrics and distributed tracing — infrastructure concerns out of business code. **Istio** features: identity-based authN/authZ, HTTP/gRPC/WebSocket/TCP load balancing, routing rules, retries, failovers, fault injection, rate limits/quotas, telemetry. **Envoy**: discovery, LB, TLS termination, HTTP/gRPC proxy, circuit breaking, health checks, canary rollouts. AKS supports Istio (now as a managed add-on).

## Key Concepts
- **Transient fault**: short-lived, self-correcting.
- **Fallback**: structured degraded response after failure.
- **Fault domain / availability zone / paired region**: increasingly large failure-isolation units.
- **Sidecar**: helper process sharing the service's lifecycle.
- **Data plane / control plane**: proxies doing the work vs component configuring them.
- **Retry multiplication**: nested retries at several layers (SDK × Polly × mesh) multiplying attempts.

## Mental Models
- Use **"retry only what could succeed next time"** — classify failures before retrying.
- Think **"retry inside, breaker outside"** around each dependency, plus a timeout per attempt and a fallback at the end.
- Decide **where each retry lives** (SDK, Polly, mesh, broker redelivery) — one deliberate layer per concern.
- For sagas: transport-level retries make steps eventually happen; **idempotency** makes repeated steps harmless; **compensation** handles business failures that retries can't fix.

## Anti-patterns
- **Retrying 4xx business/auth errors** (403, 400).
- **Retry without backoff or without a breaker** — self-DoS.
- **Stacking retries in SDK + app + mesh unknowingly**.
- **Sticky sessions** — block scale-out and failover.
- **Scaling one tier without its dependencies** (connection pool exhaustion downstream).
- **Single-region, single-instance anything on the critical path**.
- **Treating compensation as a retry** — if payment is declined, retrying won't help; compensate.

## Code Examples
```csharp
// Polly v7 style: retry (2,4,8,16s) -> circuit breaker -> timeout per try, with fallback last
var timeout = Policy.TimeoutAsync<HttpResponseMessage>(TimeSpan.FromSeconds(10));
var retry = HttpPolicyExtensions.HandleTransientHttpError()          // 5xx, 408, HttpRequestException
    .OrResult(r => r.StatusCode == HttpStatusCode.TooManyRequests)   // 429
    .WaitAndRetryAsync(4, attempt => TimeSpan.FromSeconds(Math.Pow(2, attempt)));
var breaker = HttpPolicyExtensions.HandleTransientHttpError()
    .CircuitBreakerAsync(handledEventsAllowedBeforeBreaking: 100, durationOfBreak: TimeSpan.FromSeconds(30));
var fallback = Policy<HttpResponseMessage>.Handle<BrokenCircuitException>()
    .FallbackAsync(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

builder.Services.AddHttpClient<ICatalogClient, CatalogClient>()
    .AddPolicyHandler(Policy.WrapAsync(fallback, retry, breaker, timeout));
```
- **What it demonstrates**: the book's retry and breaker numbers composed outer-to-inner (fallback → retry → breaker → per-try timeout). Modern equivalent: Polly v8 `ResiliencePipeline` / `AddStandardResilienceHandler()`.

## Reference Tables

| Failure scope | Azure mitigation |
|---|---|
| Node/hardware | Availability Sets, multiple replicas |
| Datacenter | Availability Zones |
| Region | multi-region AKS, paired regions, geo-replication, Traffic Manager, Site Recovery |
| Overload | load balancer, autoscale (aggressive out, conservative in) |
| Data loss | Azure Backup, point-in-time restore |

| Azure client | Built-in retry (book era) |
|---|---|
| Cosmos DB | configurable retry count and max wait |
| Redis (StackExchange) | connection manager retries |
| Service Bus | RetryPolicy: 9 attempts, 30 s backoff |
| Azure SQL (EF Core) | execution strategy retries |
| Storage | per-service strategies, geo-secondary fallback |
| Event Hubs | exponential RetryPolicy |

## Worked Example
**Payment step of an order saga calling an external payment provider.**
1. Ordering's payment handler calls the provider through a typed `HttpClient` with: per-try timeout 10 s, retry 4× exponential on 5xx/408/429, breaker opening on sustained failure, fallback → treat as "payment pending".
2. Every attempt sends the **same idempotency key** (order ID + attempt-independent request ID) so a retry after a lost response never double-charges.
3. Provider returns **402/declined** → not transient → no retry → saga records `PaymentFailed` and triggers compensation (release stock, cancel order).
4. Provider is down for minutes → breaker opens → fallback marks the step pending; a scheduled Service Bus message (or the saga's timeout) re-attempts later instead of hammering the provider.
5. Service Bus delivers the follow-up command with its own built-in retry; if it exhausts delivery count, the message dead-letters for operator attention — not silently lost.
- Lesson: transport resilience (Polly, SDK, broker) + idempotency keys + saga compensation each cover a different failure class.

## Key Takeaways
1. Retry only transient failures (408, 429, 5xx); never 403/400.
2. Use exponential backoff, combine with a circuit breaker, add timeouts and fallbacks.
3. Know and coordinate built-in SDK and mesh retries to avoid retry storms.
4. Build redundancy at node, zone, and region levels per business SLA; geo-replicate data and images.
5. Keep services stateless, scale out aggressively and in conservatively, scale proportionally.
6. Consider a service mesh (Istio/Linkerd + Envoy) to move communication resilience out of code.
7. Prove resilience with chaos/fault-injection testing.

## Connects To
- **ch14**: Polly + HttpClientFactory implementation details (containerized book).
- **ch18**: service mesh introduction, Service Bus features.
- **ch19**: compensation vs retry in sagas.
- **ch22**: monitoring and health for detecting failures.
