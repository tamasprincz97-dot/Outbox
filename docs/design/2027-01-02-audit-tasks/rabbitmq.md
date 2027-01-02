# RabbitMQ: topology, configuration, broker features

Code read: a local copy of main, 7da34c95. Broker probes: `rabbitmq/probe.py`, `rabbitmq/probe2.py` (4.3.9 and 4.4.2 alpine, one node each, 2027-01-02).
Words: MEASURED (probe), READ (file or URL), REASONED. No throughput was measured.

## 1. Probe results (MEASURED; the two brokers gave the same unless noted)

| Question | Result |
|---|---|
| Retry delay: argument min 1 s, later policy min 4 s | still 1.0 s. A policy cannot lengthen what an argument sets |
| Argument min 1 s, later policy min 0.2 s | 0.21 s. It can shorten |
| No arguments, later policy type all, min 3 s, on an existing queue | 3.0 s. Without both: 0 s |
| `x-delivery-limit` 6 | 7 deliveries; with a later policy 10 still 7; with a later policy 3: 4 |
| No limit argument | 21 deliveries; with a later policy 4: 5 |
| Same queue, other argument | 406 `inequivalent arg 'x-delivery-limit' for queue 'c.arg' in vhost '/': received '7' but current is '6'` |
| Passive declare, user with only read on the queue and write on the exchange | ok for both; active exchange declare 403 |
| Passive declare, user with no permission | 403 (its text says "configure access") |
| `x-consumer-timeout` 3 s on basic.consume, or on the queue | consumer canceled by the broker after 3.0 s |
| Queue argument or policy 3 s, consumer argument 1 h or 2147483647 ms | still held after 25 s: the consumer argument wins, also upwards |
| `queue.delete` with if-empty or if-unused on a quorum queue (4.4.2) | 540 NOT_IMPLEMENTED, and the connection closes |
| `import_definitions` with other arguments for an existing queue (4.4.2) | no error, the queue keeps the old arguments |
| bind and unbind, user with only write on queue and read on exchange (4.4.2) | ok; unbinding what is not bound is ok |
| delete without configure (4.4.2) | 403 |

The 4.4.0 notes say that a changed `delivery-limit` policy reaches existing queues from 4.4.0; 4.3.9 did it too.

## 2. What exists, and the shape proposed

Today (READ): `UseRabbitMq(uri, o => …)` and a handler class are enough. Queue `<service>.<handler>`, `<queue>.dead-letters`, a fanout
exchange for each message name, bindings, delayed retry 1 to 30 s, limit 5, at-least-once dead letters. No other call is needed.

```csharp
builder.Services.AddMessaging(m => m
    .ForService("shipping")
    .UseNpgsql(dataSource)
    .AddHandlers(typeof(Program).Assembly)
    .UseRabbitMq(new Uri("amqps://app:secret@rabbit1/prod"), o =>
    {
        o.Nodes = ["rabbit1", "rabbit2", "rabbit3:5671"];      // RMQ-A
        o.Topology = RabbitMqTopologyMode.Verify;               // RMQ-D; Create is the default
        o.DeliveryLimit = 8;                                    // RMQ-B: no new queue needed
    }));

[Handler(DeliveryLimit = 10, RetryMinimumSeconds = 5, RetryMaximumSeconds = 300)]      // RMQ-F
public sealed class TakePayment : IHandle<OrderPlaced> { … }

[Handler(Queue = "shipping.take-payment.v2", ReplacesQueue = "shipping.take-payment")] // RMQ-E
public sealed class TakePayment : IHandle<OrderPlaced> { … }
```

Deployment job with configure permission (the hosts then run with `Verify`):

```csharp
if (args is ["deploy-topology"]) { await app.Services.DeployRabbitMqTopologyAsync(); return; }
if (args is ["export-topology"]) { await app.Services.WriteRabbitMqDefinitionsAsync(Console.OpenStandardOutput()); return; }
```

Exported file, for `rabbitmqctl import_definitions` (names shortened):

```json
{ "exchanges": [{ "name": "order-placed.v1", "vhost": "prod", "type": "fanout", "durable": true, "auto_delete": false, "internal": false, "arguments": {} }],
  "queues":    [{ "name": "shipping.take-payment", "vhost": "prod", "durable": true, "auto_delete": false, "arguments": { "x-queue-type": "quorum", "…": "as RabbitMqQueue.Arguments" } }],
  "bindings":  [{ "source": "order-placed.v1", "vhost": "prod", "destination": "shipping.take-payment", "destination_type": "queue", "routing_key": "", "arguments": {} }],
  "policies":  [{ "name": "shipping-leaders", "vhost": "prod", "pattern": "^shipping\\.", "apply-to": "quorum_queues", "priority": 0, "definition": { "queue-leader-locator": "balanced" } }] }
```

An import does NOT report a queue that exists with other arguments (MEASURED). Only the deploy job does (406). One policy applies to a queue
at a time, so a broker that already has a policy for these queues needs the key added there.

### Permissions (READ https://www.rabbitmq.com/docs/access-control, partly MEASURED)

| User | configure | write | read |
|---|---|---|---|
| Deploy job, and a host in Create mode | its queues, its exchanges | its queues, and the default exchange for dead letters | its exchanges, its queues |
| Host in Verify mode that receives | none | the exchanges it publishes to; the default exchange for sends to a queue | its queues |
| Host that only publishes | none | its exchanges | none |

The exact pattern for the default exchange (`amq.default`) must be tested in RMQ-D; it was not probed. Broker 4.3.1 or later for passive declare without configure.

## 3. Which setting belongs where

| Setting | Argument today | A policy later | Proposal |
|---|---|---|---|
| type quorum | yes | impossible | keep |
| delivery limit | limit + 1 | lower only | constant 100; the library counts (RMQ-B) |
| retry type/min/max | yes | min and max shorter only | keep; longer needs RMQ-E. Owner decision |
| dead-letter exchange and key, strategy, overflow | yes | argument wins for the first two | keep: safety, not taste |
| leader locator | no | yes | policy (plan RMQ-3) |
| members | no (3) | `target-group-size` | policy |
| consumer timeout | no | yes | consumer argument (RMQ-C) |
| single active consumer | no | impossible | plan RMQ-9 |
| length limit | no, on purpose | `max-length` | never: a refused publish counts against healthy outbox rows |

## 4. Replace a queue: steps on the broker (RMQ-E)

1. Declare the new queue, its dead-letter queue and the exchanges; bind the new queue.
2. Passive declare of the old queue. 404: nothing to do.
3. Unbind the old queue from each exchange. Between 1 and 3 an event is in both queues; the inbox marker (same ConsumerId) skips the second.
4. Receive from both. The old one is never declared actively, so its arguments do not matter.
5. Old instances in a rolling deployment bind the old queue again when they reconnect. Harmless: both are read. Each start of a new instance unbinds again.
6. When a passive declare after each reconnect or start shows 0 messages and no session has received from the old queue for an hour: one log line, "remove ReplacesQueue and delete the queue". The library deletes nothing: quorum queues refuse delete-if-empty (MEASURED), so a check before a delete would be a race.
7. The old dead-letter queue stays. Its messages can be sent to the new queue by hand.

The order of messages across the two queues is not kept. Direct sends to the old name (`SendsTo`) still arrive, until senders change.

## 5. Consumer timeout arithmetic (RMQ-C)

The broker default is 30 min for a delivery (READ https://www.rabbitmq.com/docs/consumers and `rabbit_fifo.erl` `DEFAULT_CONSUMER_TIMEOUT_MS`; the table
of the quorum-queue page says `undefined`, so the docs disagree). The repository's guide (messaging-performance-guide, FIX-6) says "no consumer timeout by default":
correct that. The clock runs from the delivery to this host, so waiting behind another group counts.
Longest healthy hold = (ceil(Prefetch / (Concurrency x GroupSize)) + 1) x GroupSize x HandlerTimeout.
Defaults: 2 x 16 x 30 s = 16 min, fine. Above 56 s for each message at group 16, or with no limit, the broker can cancel a healthy consumer:
the session is replaced, the messages come again uncounted while the first run still works. REASONED; the cancel itself is MEASURED.

## 6. Broker and client features

| Feature | From | Verdict | Why |
|---|---|---|---|
| Delayed retry | 4.3 | used | MassTransit uses TTL queues or the plugin and calls its delay support "in transition" (https://masstransit.massient.com/configuration/transports/rabbitmq) |
| Native delivery time `x-opt-delivery-time` | 4.4 | no | Ours is in the database: commits with the business data and can be canceled. The broker's cannot be canceled |
| Deferral tokens | 4.4 | no | AMQP 1.0 consumers only (https://www.rabbitmq.com/blog/2026/10/20/rabbitmq-4.4-release) |
| Consumer timeout per consumer | 4.3 | RMQ-C | |
| Priorities (32, strict) | 4.3 | no | starvation; use a second handler queue |
| Streams, super streams | 3.9, 3.11 | no | no dead letters, no requeue of one message (https://www.rabbitmq.com/docs/streams) |
| Direct reply-to | old | plan M5 | replies at most once, same channel (https://www.rabbitmq.com/docs/direct-reply-to) |
| Batched confirms, publisher window | client 7 | built | own confirm ring in `RabbitMqConfirmedChannel` |
| Client 7.3.1, server 4.4.2 | newest | used | nuget.org index and release pages, 2027-01-02 |
| AMQP 1.0 receiver | 4.0 | no | another receiver for two features we do not need |
| Member placement by zone | 4.4 | document | policy or argument `member-placement-tag` |
| TCP buffers, Nagle | | no | no evidence of a gain; the owner of the host can set a `SocketFactory` in `ConfigureConnection` |

## 7. Compared

| | This library | MassTransit 8/9 | Wolverine 7 |
|---|---|---|---|
| Least to write | `UseRabbitMq(uri)` + class | `AddConsumer` + `ConfigureEndpoints(context)` | `UseRabbitMq().UseConventionalRouting().AutoProvision()` |
| Queue type by default | quorum | classic | classic |
| Broker retry with a delay | yes | TTL queues or plugin | not found in its RabbitMQ pages |
| Several nodes | **no** | `UseCluster` | `AddClusterNode`, TLS per node |
| Never declare / verify | **no** | not found | `ExternallyOwned`, `DeclarePassive` |
| Deploy only | **no** | `DeployTopologyOnly` | `resources setup` |
| Settings for one endpoint | **partly** | `ConsumerDefinition`, callbacks | `ConfigureListeners`, `ListenToRabbitQueue` |
| Change arguments of a full queue | **new queue by hand** | by hand | delete the queue or a policy, by hand |
| Connections of one process | one for each handler + 1 | not checked | 2 |

Sources: https://masstransit.massient.com/configuration/transports/rabbitmq, https://masstransit-project.com/advanced/topology/deploy.html,
https://wolverinefx.net/guide/messaging/transports/rabbitmq/ (and `object-management`, `conventional-routing` under it).
