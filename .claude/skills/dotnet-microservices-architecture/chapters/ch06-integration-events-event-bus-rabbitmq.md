# Chapter 6: [Containerized] Integration Events, the Event Bus Abstraction, and the RabbitMQ Implementation

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 5 ("Implementing event-based communication between microservices"). Depth: study.*

## Core Idea
Integration events are small, per-service data classes describing something that happened; they travel through an `IEventBus` abstraction (publish/subscribe) whose RabbitMQ or Azure Service Bus implementation is swapped by DI — but the eShopOnContainers bus is a proof of concept, and production systems should use a real service bus (Azure Service Bus, NServiceBus, MassTransit, Brighter, Rebus).

## Frameworks Introduced
- **Eventually consistent business transaction via events**: a series of distributed actions; at each step a service updates its own entity and publishes the event that triggers the next step. This is the eShopOnContainers equivalent of a choreographed saga.
- **Integration event design**:
  - A plain data-holding class deriving from `IntegrationEvent` (which carries `Id` (Guid) and `CreationDate`).
  - Define events *in each microservice's application layer* (copy the class), like ViewModels — do **not** share an integration-events library across services; that couples them like a shared domain model would.
  - Size events "just right": not so fat they leak the publisher's model, not so data-deficient that consumers must call back synchronously.
  - Shareable libraries: only final infrastructure building blocks (the Event Bus client API) and generic tools (serializers).
- **Observer vs Publish/Subscribe**: Observer — observable notifies observers directly (they know each other). Pub/Sub — a broker/event bus sits in between; publisher and subscribers know only the bus.
- **Event bus = abstraction + one or more implementations**: `IEventBus` interface; `EventBusRabbitMQ` (dev/test), `EventBusServiceBus` (Azure Service Bus); chosen through DI per environment.
  - Use your own abstraction only for basic pub/sub; for rich features (sagas, outbox, retries, dedup) use the product's API directly instead of hiding it behind a lowest-common-denominator interface.
- **RabbitMQ implementation mechanics**:
  - One *direct exchange* (`BROKER_NAME`, e.g. `eshop_event_bus`); routing key = event type name.
  - Each microservice has its own queue (`_queueName`, the subscription client name); `Subscribe<T,TH>()` binds the queue to the exchange with routing key `typeof(T).Name` and records the handler in an in-memory subscriptions manager.
  - On message arrival, the bus deserializes by event name and resolves `IIntegrationEventHandler<T>` from a DI scope, then calls `Handle`.
  - Publish wraps `BasicPublish` in a **Polly retry policy** because RabbitMQ may start later than the services under docker-compose; uses a persistent connection (`IRabbitMQPersistentConnection`) rather than a connection per publish.
- **Subscription at startup**: receiver services subscribe in startup code (e.g., Basket subscribes to `ProductPriceChangedIntegrationEvent` and `OrderStartedIntegrationEvent`).
- **Dynamic subscriptions**: `SubscribeDynamic<TH>(eventName)` with `IDynamicIntegrationEventHandler` handles events as dynamic JSON without a compiled event type.

## Key Concepts
- **`IntegrationEvent`**: base record with `Id` and `CreationDate`; the `Id` enables deduplication downstream.
- **`IEventBus`**: `Publish`, `Subscribe<T,TH>`, `Unsubscribe<T,TH>`, `SubscribeDynamic<TH>`, `UnsubscribeDynamic<TH>`.
- **`IIntegrationEventHandler<T>`**: `Task Handle(T @event)`; the callback in the receiving service.
- **`IEventBusSubscriptionsManager`**: in-memory map event name → handler types.
- **`EventBusRabbitMQ` / `EventBusServiceBus`**: the two eShop implementations.
- **Direct exchange + routing key**: RabbitMQ topology mapping event names to service queues.
- **Proof-of-concept bus**: lacks production features (outbox relay, dead-lettering policy, retries with backoff on consume, sagas, monitoring).

## Mental Models
- Think of an integration event as **a published contract of a fact**, versioned like a public API.
- Use **one queue per subscribing service, one routing key per event type**: every service gets its own copy; competing instances of the same service share the queue.
- Think of **your event bus abstraction as a seam, not a product** — it lets dev use RabbitMQ and Azure use Service Bus, but it should stay thin.

## Anti-patterns
- **Shared "Contracts/IntegrationEvents" NuGet across services**: lock-step deployments and hidden coupling (book's guidance; many teams consciously accept shared contracts with versioning).
- **Shipping the hand-rolled RabbitMQ bus to production**: missing reliability features.
- **Opening a new RabbitMQ connection per publish**: the book's simplified sample does this only for illustration.
- **Data-deficient events** forcing consumers to call back the publisher synchronously.
- **Leaky fat events** exposing the publisher's internal model.

## Code Examples
```csharp
public record IntegrationEvent
{
    public IntegrationEvent() { Id = Guid.NewGuid(); CreationDate = DateTime.UtcNow; }
    [JsonInclude] public Guid Id { get; private init; }
    [JsonInclude] public DateTime CreationDate { get; private init; }
}

public interface IEventBus
{
    void Publish(IntegrationEvent @event);
    void Subscribe<T, TH>() where T : IntegrationEvent where TH : IIntegrationEventHandler<T>;
    void Unsubscribe<T, TH>() where TH : IIntegrationEventHandler<T> where T : IntegrationEvent;
    void SubscribeDynamic<TH>(string eventName) where TH : IDynamicIntegrationEventHandler;
    void UnsubscribeDynamic<TH>(string eventName) where TH : IDynamicIntegrationEventHandler;
}

public interface IIntegrationEventHandler<in T> where T : IntegrationEvent
{
    Task Handle(T @event);
}
```
- **What it demonstrates**: the whole eShopOnContainers EventBus contract; `IntegrationEvent` shape reconstructed from the reference repo.

## Reference Tables

| Option | Level | Use for |
|---|---|---|
| eShop `EventBusRabbitMQ` | hand-rolled on RabbitMQ client | dev/test, learning |
| eShop `EventBusServiceBus` | hand-rolled on Azure Service Bus topics | Azure demo deployments |
| Azure Service Bus (direct) | managed broker | hyper-scale production |
| NServiceBus / MassTransit / Brighter / Rebus / EasyNetQ | service bus frameworks | production: sagas, outbox, retries, dedup |

## Worked Example
**Wiring Basket to react to Catalog price changes (RabbitMQ).**
1. Catalog and Basket each define their own `ProductPriceChangedIntegrationEvent(ProductId, NewPrice, OldPrice)` class deriving from `IntegrationEvent` (same name and JSON shape; separate code).
2. DI registers `IEventBus` → `EventBusRabbitMQ` with the subscription client name (`"Basket"`), connection string `EventBusConnection=rabbitmq`, and retry count.
3. Basket startup: `eventBus.Subscribe<ProductPriceChangedIntegrationEvent, ProductPriceChangedIntegrationEventHandler>()` → queue `Basket` bound to exchange `eshop_event_bus` with routing key `ProductPriceChangedIntegrationEvent`.
4. Catalog publishes the event (atomically via the event log — ch07). The exchange routes it by name to every bound queue (Basket's, and any future subscriber's — no change to Catalog).
5. Basket's consumer receives the message, looks up handlers for the routing key, deserializes into Basket's own event class, resolves the handler in a new DI scope and calls `Handle`.
6. If Basket is down, the message waits in its queue; when Basket restarts it catches up — the eventual consistency window.
- Swap to Azure: register `EventBusServiceBus` instead; Service Bus topic + per-service subscription with SQL/correlation filter on the event name replaces exchange + routing key. Application code is unchanged.

## Key Takeaways
1. Model cross-service changes as integration events; each step in a business process reacts and publishes the next.
2. Keep events per-service (copy, don't share), "just right" in size, with an `Id` for dedup.
3. Keep the `IEventBus` abstraction thin; for production pick a real service bus and use its API.
4. RabbitMQ topology: one direct exchange, routing key = event name, one queue per subscribing service.
5. Add retry around broker connection/publish — dependencies start in any order.

## Connects To
- **ch07**: atomic publishing (IntegrationEventLog) and idempotent handlers.
- **ch13**: `UserCheckoutAcceptedIntegrationEvent` → `IdentifiedCommand<CreateOrderCommand,bool>`.
- **ch18**: [Cloud Native] Azure Service Bus topics, Event Grid, queues.
- **ch19**: [Cloud Native] choreographed sagas over events.
