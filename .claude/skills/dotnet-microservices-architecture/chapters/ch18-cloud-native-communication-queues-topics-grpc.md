# Chapter 18: [Cloud Native] Communication Patterns — Gateways, Queries/Commands/Events, Azure Queues, Service Bus Topics, Event Grid, Event Hubs, gRPC, Service Mesh

*Source: Architecting Cloud Native .NET Applications for Azure, ch. 4. Depth: study.*

## Core Idea
Classify every service-to-service interaction as a **query** (needs an answer now), a **command** (do this, one receiver), or an **event** (this happened, many receivers), then pick the transport: avoid sync HTTP chains for queries (materialized views, aggregators, gRPC when unavoidable), send commands over queues (Azure Storage Queues / Service Bus queues), publish events over topics (Service Bus topics for enterprise messaging, Event Grid for reactive push, Event Hubs for streams).

## Frameworks Introduced
- **Front-end communication**: direct client-to-service only for trivial systems; otherwise an **API Gateway** (reverse proxy + cross-cutting offload) kept thin (no business logic) and split per client type via **Backends for Frontends**. Options: Ocelot, **YARP** (Microsoft reverse proxy library), Azure Application Gateway (L7, WAF; AGIC for AKS), Azure API Management (policies, dev portal; consumption tier for serverless).
- **Real-time push**: Azure SignalR Service (managed WebSockets/SSE/long polling; works with Functions).
- **Three interaction types** for back-end services:
  1. **Query** — immediate response required. Options:
     - Direct HTTP (minimize; never chains — latency is the sum, any failure breaks the chain; a chain signals poor modeling).
     - **Materialized View** — keep a local denormalized copy of others' data (updated by events).
     - **Service Aggregator** — a dedicated service sequencing calls for one operation (e.g., checkout aggregator).
     - **Request/Reply over queues** — request queue + response queue + correlation ID.
     - gRPC for unavoidable synchronous calls.
  2. **Command** — producer tells a specific consumer to act; usually no reply (or reply on another channel); best async via a **queue** (point-to-point, one consumer instance processes each message; producer and consumer scale independently; cross-language).
  3. **Event** — publisher announces a state change to a broker; subscribers react; Publish/Subscribe over **topics** (one-to-many, rule-filtered subscriptions). An event bus class encapsulates the broker.
- **Azure Storage Queues vs Service Bus queues**: see table. Wrap the SDK behind an intermediate API to stay swappable.
- **Azure Service Bus topics**: up to 2,000 subscriptions, rule filters, duplicate detection, transactions, partitioning, **scheduled delivery** and **message deferral** (workflow ordering), sessions (group related messages).
- **Azure Event Grid**: serverless push-model eventing backplane; deep Azure resource integration (no-code resource events), custom HTTP events, filtering, 24-hour retry, dead-lettering; very high throughput; **no ordering, transactions, or sessions**.
- **Pull (Service Bus) vs push (Event Grid)**: pull gives consumer pace control and buffering at the cost of polling latency/overhead; push is near real-time and cheap but handlers must throttle/scale themselves.
- **Azure Event Hubs**: streaming ingestion; partitioned consumer model; retention (default 1 day) enables replay; Kafka protocol support.
- **gRPC**: HTTP/2 + Protocol Buffers (`.proto` contracts, generated client/server stubs); multiplexing, binary, bi-directional streaming; up to ~8x faster than JSON with 60–80% smaller payloads; gRPC-Web for browsers. Book's rule: **gRPC should be the primary choice for direct synchronous service-to-service calls** (eShop's shopping aggregator → Catalog/Basket/Ordering via gRPC). REST stays for public APIs.
- **Service mesh**: sidecar proxies (Envoy) handle service-to-service communication, retries, mTLS, telemetry; control plane configures them (Istio, Linkerd) — covered in ch21.

## Key Concepts
- **Queue**: point-to-point, competing consumers.
- **Topic + subscription**: pub/sub with per-subscription rules/filters.
- **Correlation ID**: ties reply messages to requests (also the backbone of saga correlation).
- **Duplicate detection** (Service Bus): broker discards a resent message with the same `MessageId` inside a configured window.
- **Sessions**: ordered, grouped processing of messages sharing a `SessionId`.
- **Scheduled message / deferral**: time-delayed or postponed processing.
- **Dead-letter queue**: holding area for messages that cannot be delivered/processed.

## Mental Models
- Ask **"query, command, or event?"** before choosing HTTP, queue, or topic.
- Think **"the less inter-service communication, the better"** — the best call is the one your model made unnecessary.
- Use **Service Bus for business messaging (commands, integration events, sagas), Event Grid for reacting to platform/resource events, Event Hubs for telemetry streams**.
- Use **scheduled messages as saga timeouts** (e.g., grace period, payment deadline) instead of polling tables.

## Anti-patterns
- **Chained synchronous HTTP queries** across services.
- **Business logic in gateways** — they become monoliths/bottlenecks.
- **Dedicated queue per consumer for broadcast** — use topics.
- **Coupling service code directly to a queue SDK** — wrap behind an abstraction.
- **Using Event Grid where ordering/transactions are needed**.
- **Trusting "at most once" broker wording**: the book says Service Bus duplicate detection guarantees at-most-once processing; in practice delivery is at-least-once and dedup is time-window bound — consumers still need idempotency.

## Code Examples
```csharp
// Command over a Service Bus queue with a deterministic MessageId (enables duplicate detection)
await using var client = new ServiceBusClient(connectionString);
ServiceBusSender sender = client.CreateSender("ship-order");
var cmd = new ShipOrderCommand(orderId);
await sender.SendMessageAsync(new ServiceBusMessage(BinaryData.FromObjectAsJson(cmd))
{
    MessageId = $"ship-{orderId}",          // same logical command => same id => dropped if resent
    CorrelationId = orderId.ToString(),       // saga/process correlation
    SessionId = orderId.ToString(),           // optional: ordered per order
    ScheduledEnqueueTime = DateTimeOffset.UtcNow.AddMinutes(1) // optional: delayed (timeout/grace)
});
```
- **What it demonstrates**: command messaging with Azure.Messaging.ServiceBus (modern SDK, not shown in the book) using the book's Service Bus features: duplicate detection, sessions, scheduled delivery.

## Reference Tables

| | Azure Storage Queue | Azure Service Bus Queue |
|---|---|---|
| Model | simple REST queue | brokered (AMQP/HTTP) |
| Max message | 64 KB | 256 KB (Premium larger) |
| Capacity | up to 500 TB | 80 GB per queue |
| Ordering | no guarantee | FIFO (with sessions) |
| Dedup / transactions / sessions | no | yes |
| Cost | storage only | base + per operation |
| Use when | cheap, huge, simple | enterprise messaging, workflows |

| | Service Bus Topics | Event Grid | Event Hubs |
|---|---|---|---|
| Model | pull, brokered pub/sub | push, reactive events | partitioned stream |
| Ordering/transactions/sessions | yes | no | per-partition order |
| Retention after read | no (consumed) | no | yes (replay) |
| Sweet spot | integration events, sagas | Azure resource events, serverless | telemetry, Kafka-compatible streams |

| Query option | Coupling | Latency |
|---|---|---|
| Direct HTTP/gRPC | high | network per call |
| Materialized view | low | local read, eventual |
| Aggregator service | medium (centralized) | sum/parallel of calls |
| Request/reply queues | low | async round trip |

## Worked Example
**Order shipping in a cloud-native eShop variant.**
1. Ordering marks an order `Paid` and must make Shipping create a shipment → a **command** with exactly one receiver: send `CreateShipment` to Shipping's Service Bus **queue** (fire-and-forget; reply via event if needed).
2. Shipping completes and announces `ShipmentCreated` → an **event**: publish to the `eshop` **topic**; subscriptions with filters (`EventName = 'ShipmentCreated'`) for Ordering (update status), Notifications (email via an Azure Function), and Analytics.
3. The Web aggregator renders an order page needing catalog + order data → a **query**: the aggregator calls Catalog and Ordering via **gRPC** in parallel; long-term, Ordering keeps a materialized copy of product names so the page needs one call.
4. A storage account blob upload (invoice PDF) triggers downstream processing → **Event Grid** resource event to an Azure Function, no custom publisher code.
5. Click-stream telemetry → **Event Hubs** for analytics.

## Key Takeaways
1. Classify interactions as query, command, or event; transport follows.
2. Gateways: thin, per client type (BFF); APIM for enterprise, YARP/Ocelot for simple.
3. Avoid synchronous query chains; prefer materialized views; use gRPC when you must call synchronously.
4. Commands → queues; events → topics; Service Bus for business messaging, Event Grid for resource events, Event Hubs for streams.
5. Exploit Service Bus duplicate detection, sessions, scheduled delivery, deferral — but keep consumers idempotent.

## Connects To
- **ch03**: communication styles (containerized book).
- **ch06**: eShop EventBus with Service Bus implementation.
- **ch19**: sagas choreographed over topics or orchestrated with Durable Functions.
- **ch21**: service mesh resilience.
