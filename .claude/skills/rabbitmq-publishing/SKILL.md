---
name: rabbitmq-publishing
description: RabbitMQ broker semantics for reliable, fast publishing from .NET with RabbitMQ.Client 7.x and MassTransit. Use when changing or reviewing a RabbitMQ publisher, publisher confirms, mandatory/returns, channel or connection lifetime, connection recovery, quorum vs classic vs stream queues, flow control, or when reasoning about what an ack from the broker actually guarantees. Also use before claiming a RabbitMQ change is "at least once" or "no loss".
---

# RabbitMQ publishing (RabbitMQ.Client 7.x)

This project already implements a hand-tuned confirm path (`Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqConfirmedChannel.cs`, `RabbitMqOutboxPublisher.cs`). Read those first; this skill states the broker facts they rely on so a change does not break them.

## What a confirm means

- A channel in confirm mode numbers publishes from 1. The broker acks with `delivery-tag` = sequence number; `multiple = true` settles every outstanding number up to and including that tag. Code must settle ranges, not single tags.
- Routable message: `basic.ack` is sent once **all** target queues accepted it. Persistent message to a durable classic queue = written to disk. Quorum queue = a quorum of replicas accepted it.
- Unroutable message: the broker still **acks** it. Only with `mandatory: true` does the client learn of it, via `basic.return`, which the broker sends **before** the ack. A publisher that ignores returns silently loses unroutable messages.
- `basic.nack` means the broker could not take responsibility (internal error, queue overflow with `reject-publish`). Treat it as a failed send that may be retried.
- No reply (timeout, closed connection) proves nothing: the message may or may not have been routed. The outbox resolves this with at-least-once redelivery; never mark such a message as published.
- Confirms are per channel. A transactional channel (`tx.select`) cannot use confirms; transactions cost roughly 250x the throughput. Do not use them.

## Client 7.x API facts

- Everything is async: `IConnection.CreateChannelAsync(CreateChannelOptions)`, `IChannel.BasicPublishAsync`, events `BasicAcksAsync`, `BasicNacksAsync`, `BasicReturnAsync`, `ChannelShutdownAsync`.
- `new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true)` makes `BasicPublishAsync` wait for its own confirm and throw `PublishException` on nack or return. Tracking allocates per message (completion source, dictionary node, a sequence-number header). This project turns tracking off and tracks confirms itself to stay allocation-free; keep that unless a measurement says otherwise.
- `GetNextPublishSequenceNumberAsync` and the publish that uses it must not interleave with another publish on the same channel. Serialize sends per channel.
- With tracking off, `BasicPublishAsync` has copied the properties and the body (`ReadOnlyMemory<byte>`) when its await completes, so both may be reused then, long before the confirm. The overload with a non-null body owner does not copy the body: from the call on, the client owns that owner object and disposes it exactly once, after the body is written or when the call throws, so the caller must not dispose it. In this project only the obsolete `ZeroCopyBody` option uses that overload (off by default; leave it off in new code). It passes a retained hold on the batch, so the batch itself is still disposed as usual, and messages without a content lease and MassTransit envelopes are copied even then.
- Automatic connection recovery reopens channels, and a reopened channel numbers publishes from 1 again. Confirm state from before the shutdown is void: fail all pending waiters on `ChannelShutdownAsync` and replace the tracking object.
- A channel is not a unit of concurrency to share freely. One publisher owns a channel; use more channels (not more connections) to get parallel confirms, and a separate connection for consumers.

## Queue types

- **Quorum queues** are the default for durable data (Raft replication, poison-message `x-delivery-limit`, at-least-once dead lettering). Classic mirrored queues are removed in RabbitMQ 4.x; do not suggest them. "Lazy" mode no longer exists as a separate setting for classic queues (v2 storage behaves that way).
- Quorum queues confirm later than classic queues (replication round trip), so confirm latency, not CPU, usually bounds publish throughput. Overlap publishes on a channel (pipeline) instead of waiting per message.
- **Streams** are append-only logs with replay and offset-based consumers; their own protocol (port 5552) is much faster than AMQP for bulk publishing, with credit-based flow control.
- **Priorities** work on both types. Classic queues need `x-max-priority` at declaration and pay for each level. Quorum queues need no argument: RabbitMQ 4.3 and later apply strict priorities 0-31, so a steady flow of high-priority messages can starve the rest; 4.0 to 4.2 have two levels, mixed 2:1. A new quorum queue that is declared with `x-max-priority` is refused (406 `PRECONDITION_FAILED`, seen on 4.4.1). Prefer a separate queue per priority class.

## Flow control and backpressure

- When queues or replication cannot keep up, the broker applies credit flow to publishing connections; publishes then block in the socket write. Memory or disk alarms block all publishing connections (`ConnectionBlockedAsync`).
- Keep publishers and consumers on separate connections so consumer acks are not slowed by publisher flow control.
- Bound outstanding unconfirmed messages per channel. Unbounded in-flight publishes turn a slow broker into client memory growth.

## Testing and measuring

- Tests use a real broker from Testcontainers (`Testcontainers.RabbitMq`). To make a failure certain, gate a send (`GatedConnection`, `OversizedGate` in `RabbitMqOutboxPublisherTests.cs`) instead of racing for it.
- A publish to an exchange with no binding plus `mandatory: true` is the deterministic way to provoke a return.
- Any change to the confirm path needs an allocation check (`OutboxDispatcherAllocationTests`) and a publishers-lane row in `benchmarks/Outbox.Comparisons`, and is "not measured" until the owner runs it.

## Sources

- https://www.rabbitmq.com/docs/confirms
- https://www.rabbitmq.com/docs/connections#flow-control
- https://www.rabbitmq.com/docs/priority
- https://www.rabbitmq.com/docs/quorum-queues
- https://www.rabbitmq.com/docs/streams
- https://github.com/rabbitmq/rabbitmq-dotnet-client (7.x)
