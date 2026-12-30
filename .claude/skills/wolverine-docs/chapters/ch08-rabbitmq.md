# Chapter 8: RabbitMQ Transport in Depth

## Core Idea
`WolverineFx.RabbitMQ` (RabbitMQ.Client underneath) maps Wolverine endpoints to queues, exchanges and bindings. Wolverine can own the topology (`AutoProvision()`) or just use what exists. The most important production fact: Rabbit listeners default to **Inline** (one message at a time per listener, ack after success), and publishes are fire-and-forget unless confirms are enabled. MassTransit equivalents: receive endpoints, `ConfigureEndpoints` naming conventions, `ConcurrentMessageLimit`/`PrefetchCount`, `_error`/`_skipped` queues.

## Key Concepts
- **Connections** — two per transport (listener + sender), shared by all endpoints. `UseListenerConnectionOnly()` / `UseSenderConnectionOnly()` drop one.
- **Endpoint URIs** — `rabbitmq://queue/{name}`, `rabbitmq://exchange/{name}`, `rabbitmq://topic/{ex}/{key}`, `rabbitmq://exchange/{ex}/routing/{key}`; build with `RabbitMqEndpointUri.Queue("orders")`.
- **Exchanges default to fanout** unless `ExchangeType` is set; all objects are declared durable.
- **AutoProvision()** — create missing declared objects on demand; `AddResourceSetupOnStartup()` (JasperFx stateful resource) creates all eagerly at boot; they are independent and combinable.
- **ExternallyOwned()** (6.6) — use the queue/exchange but never declare, delete, or bind it (no configure permission). Differs from `DeclarePassive` (verifies existence at startup).
- **Conventional routing** — Wolverine derives queues/exchanges from message types.
- **Native DLX** — dead-lettering through RabbitMQ's `x-dead-letter-exchange`, default queue `wolverine-dead-letter-queue`.
- **Channel creation options** — `ConfigureChannelCreation(o => ...)` for confirms and dispatch concurrency.

## Connecting
```csharp
opts.UseRabbitMq(new Uri(cs)).AutoProvision();               // amqp URI
opts.UseRabbitMq(f => { f.HostName = "rabbit"; f.UserName = u; f.Ssl.Enabled = true; })
    .AddClusterNode("rabbit-1").AddClusterNode("rabbit-2").AddClusterNode("rabbit-3"); // client fails over
opts.UseRabbitMqUsingNamedConnection("rabbitmq");            // Aspire / IConfiguration name
```
- `.EnableWolverineControlQueues()` uses Rabbit (non-durable per-node queue) instead of DB polling for inter-node control traffic.
- `.DisableSystemRequestReplyQueueDeclaration()` if the user cannot create queues; this disables remote request/reply.
- Second broker: `opts.AddNamedRabbitMqBroker(new BrokerName("external"), f => ...)`, then `ListenToRabbitQueueOnNamedBroker(name, "q")`, `ToRabbitExchangeOnNamedBroker`, etc.
- Multi-tenancy: `.AddTenant("one", "vh1")` (vhost per tenant, inherits cluster nodes) or `.AddTenant("four", new Uri(..))` (separate broker); `TenantIdBehavior(FallbackToDefault | IgnoreUnknownTenants | TenantIdRequired)`; `GlobalListener()` / `GlobalSender()` opt out.
- Compatible with LavinMQ. Implements `IBrokerHealthProbe`.

## Topology Declaration and Routing
```csharp
opts.UseRabbitMq().AutoProvision()
    .DeclareExchange("exchange1", ex => ex.BindQueue("queue1", "key1"))
    .DeclareQueue("queue2", q => q.PurgeOnStartup = true)
    .BindExchange("src").ToExchange("dst", "routing.key");   // exchange-to-exchange
opts.PublishAllMessages().ToRabbitQueue("outgoing").UseDurableOutbox();
opts.PublishAllMessages().ToRabbitExchange("exchange2", e => { e.ExchangeType = ExchangeType.Direct; e.BindQueue("queue1", "k"); });
opts.PublishMessage<Msg>().ToRabbitExchange("exchange1");   // routing key = binding key
runtime.ModifyRabbitMqObjects(o => { ... });  runtime.UnBindRabbitMqQueue(q, ex, key);  // runtime declaration
```
**Topics**: `x.ToRabbitTopics("topics-exchange")`; topic defaults to the message alias; override with `[Topic("color.blue")]`; `bus.BroadcastToTopicAsync("color.*", msg)`; listen via `exchange.BindTopic("color.*").ToQueue("all")`; compute from the message: `opts.PublishMessagesToRabbitMqExchange<T>("ex", m => m.TopicName)`. Rabbit can publish to a topic exchange and a local queue at once (6.49).

**Conventional routing** `opts.UseRabbitMq().UseConventionalRouting(x => ...)`:
- Per handled message type: a durable queue named from the message alias, one inline listener, not in the outbox.
- Per sent message type, lazily: a fanout exchange named from the alias, with a subscription rule to it.
- Hooks: `ExchangeNameForSending(t => ..)`, `QueueNameForListener(t => ..)`, `ConfigureListeners((l, ctx) => l.UseDurableInbox().ListenerCount(5))`, `ConfigureSending((ex, _) => ex.ExchangeType(ExchangeType.Direct))`, `x.BindToExchange<T>(ExchangeType.Headers, arguments: ...)`.
- `UseConventionalRouting(NamingSource.FromHandlerType)` (5.25) or `MultipleHandlerBehavior.Separated`: one queue per handler, bound to the message exchange (modular monolith; each handler gets a copy). Combine with `opts.Policies.ConventionalLocalRoutingIsAdditive()` (ch06).

## Listening, Prefetch, Parallelism
```csharp
opts.ListenToRabbitQueue("orders", q => q.TimeToLive(5.Minutes()))
    .PreFetchCount(100)          // basic.qos
    .ListenerCount(5)            // N channels/consumers, works in every mode
    .ConsumerDispatchConcurrency(20)  // client-level concurrency, cheapest scale-up for Inline
    .UseDurableInbox();          // or .BufferedInMemory() / .ProcessInline() / .ProcessInParallelWithNativeAcks()
```
- Default prefetch: 100 for Inline; `2 x MaximumParallelMessages` for Buffered/Durable; for NativeAck, covers all busy lanes (partition slots or max parallel) doubled. Prefetch is the back pressure for NativeAck/Inline.
- Out-of-box Inline + dispatch concurrency 1 = one message at a time. Measured: 5ms handler at 2000 msg/s: 164/s (1), 828/s (5), 1999/s (20). Raising concurrency gives up strict ordering; use `PartitionProcessingByGroupId` for ordering.
- Acks are per message (`multiple:false`) — safe for out-of-order completion.
- Durable mode batches prefetched deliveries (up to 5ms, `MaximumMessagesToReceive` default 100) into one inbox insert; mark-as-handled coalesced (`opts.Durability.MarkAsHandledBatchSize`).
- Back pressure: exceeding `BufferingLimits` (default 1000/500) closes the channel; the broker redelivers all unacked, which can churn under sustained overload.

## Publishing Reliability
Defaults: confirms **off**, `mandatory:false`. A broker refusal after the frame is written is lost, and even the durable outbox deletes the envelope. For no-loss publishing enable both:
```csharp
.ConfigureChannelCreation(o => { o.PublisherConfirmationsEnabled = true;
                                 o.PublisherConfirmationTrackingEnabled = true;
                                 o.ConsumerDispatchConcurrency = 5; });
```
(MassTransit publishes with confirms by default.) Publishing to an unbound routing key silently drops, so provision topology.

## Dead Letter Queues
- Default: native DLX; each non-system queue gets `x-dead-letter-exchange` pointing at `wolverine-dead-letter-queue`. Buffered/Durable endpoints bypass NACK and move the message themselves.
- Rename: `.CustomizeDeadLetterQueueing(new DeadLetterQueue("error-queue"))`, per listener `.DeadLetterQueueing(new DeadLetterQueue("incoming-errors"))`.
- `DeadLetterQueueMode.InteropFriendly` — do not add DLX arguments (needed when other tools declared the queues, NServiceBus/MassTransit interop).
- `EnableEnhancedDeadLettering()` — Wolverine publishes to the DLQ with headers `exception-type`, `exception-message`, `exception-stack` (8192 chars), `failed-at`, `original-destination`, then acks; bypasses native DLX.
- `DisableDeadLetterQueueing()` — rely on Wolverine's DB dead letter storage (durable).
- `EnableDeadLetterQueueRecovery("q1","q2")` (6.9) — background consumer copies native DLQ messages into `wolverine_dead_letters` for query/replay (needs durable storage).

## Queue Types
Classic is default. `UseQuorumQueues()` / `UseStreamsAsQueues()` (policy) or `.QueueType(QueueType.quorum)` per queue; reply/control queues stay classic; streams can't be purged. Quorum queues replicate with Raft (lower throughput). **RabbitMQ 4 delivery-limit defaults to 20**: requeues, closed channels, listener restarts count, so a durable-inbox message can be dropped/dead-lettered with no exception. Opt in:
```csharp
.UseQuorumQueues().DeliveryLimitForDurableQuorumQueues(-1)   // transport-wide, durable listeners only; -1 = off
opts.ListenToRabbitQueue("payments").UseDurableInbox().DeliveryLimit(100).DrainWaitForPrefetch();
```
Existing queue + changed arguments = "inequivalent arg" startup failure; use a broker policy instead. Wolverine warns at startup when a durable quorum listener has no limit.

## Interoperability (summary; details belong to the migration chapter)
- Plain JSON in: `ListenToRabbitQueue("q").DefaultIncomingMessage<T>()`; JSON out works for non-Wolverine consumers.
- Custom mapping via `IRabbitMqEnvelopeMapper`; NServiceBus recipe (`UseNServiceBusInterop`, needs InteropFriendly DLQ).
- MassTransit recipe `.UseMassTransitInterop()` on listener and sender, envelope serialization only (not raw JSON), reserve that endpoint for MassTransit traffic, optional `MapTenantIdFrom<T>`. See docs/guide/messaging/transports/rabbitmq/interoperability.md.

## Worked Example (production-shaped)
```csharp
opts.UseRabbitMqUsingNamedConnection("rabbitmq").AutoProvision().UseQuorumQueues()
    .DeliveryLimitForDurableQuorumQueues(-1).EnableEnhancedDeadLettering()
    .ConfigureChannelCreation(o => { o.PublisherConfirmationsEnabled = true; o.PublisherConfirmationTrackingEnabled = true; });
opts.PersistMessagesWithPostgresql(pg);            // inbox/outbox
opts.Policies.UseDurableInboxOnAllListeners(); opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
opts.PublishMessage<PaymentSettled>().ToRabbitExchange("payments.events");
opts.ListenToRabbitQueue("payments.commands").ListenerCount(4).PreFetchCount(200);
```

## Anti-patterns
- Raising `MaximumParallelMessages` on an Inline Rabbit listener (no effect).
- Trusting the outbox without confirm tracking.
- Quorum queues + durable inbox without addressing the RabbitMQ 4 delivery limit.
- Using one `InteropFriendly`/MassTransit-mapped endpoint for Wolverine-to-Wolverine traffic.
- Letting a read-only Rabbit identity run with `AutoProvision()` and no `ExternallyOwned()`.

## Key Takeaways
- Know the mode: Inline default; scale with `ListenerCount`/`ConsumerDispatchConcurrency` or switch to Durable/NativeAck.
- Turn on confirms plus tracking when losing a publish is unacceptable.
- Provision explicitly (AutoProvision or resource setup); unbound keys drop silently.
- Pick DLQ strategy deliberately: native DLX, enhanced headers, or DB dead letters (plus recovery).
- Quorum queues need a delivery-limit decision.

## Connects To
ch06 (routing, expiration), ch07 (modes, circuit breaker, partitioning), ch09 (other transports), durability chapters (outbox/inbox), migration chapter (interop).

## Source pages
- docs/guide/messaging/transports/rabbitmq/index.md, listening.md, publishing.md, topics.md, conventional-routing.md, object-management.md, deadletterqueues.md, performance.md, multi-tenancy.md, multiple-brokers.md, interoperability.md
