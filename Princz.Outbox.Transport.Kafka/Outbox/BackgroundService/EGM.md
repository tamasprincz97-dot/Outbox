# Kafka publisher (Confluent.Kafka)

## Overview
This directory holds the outbox publisher that sends stored messages to Kafka through the Confluent.Kafka client. The
outbox dispatcher in the core package reads rows from the database and calls `KafkaOutboxPublisher`, which sends the
stored bytes unchanged and reports one `OutboxPublishResult` per message. The dispatcher uses that result to complete
the row, retry it, dead-letter it, or treat the batch as an outage.

The publisher owns its producer. It builds the producer from a copy of the caller's `ProducerConfig`, replaces it after
a fatal error, and disposes it. A publish is finished only when librdkafka reports the delivery, so a published message
has been acknowledged by the broker. Delivery is at least once, and consumers deduplicate on the `message-id` header.

One message goes through these steps: `TryProduce` looks up the wire format and the topic, `KafkaMessageScratch` fills
the message object of the current thread, `Produce` copies it into librdkafka, and a pooled `KafkaDeliveryWaiter` waits
for the delivery report. `Classify` turns the report's error into an outcome. All types are in the namespace
`Princz.Outbox.Transport.Kafka`.

## Interface
- `KafkaOutboxPublisher` is a public sealed class that implements `IOutboxBatchPublisher`, `IAsyncDisposable` and
  the internal interface `IOutboxWireFormatsPublisher`. [KafkaOutboxPublisher.cs:KafkaOutboxPublisher]
- The public constructor `KafkaOutboxPublisher(ProducerConfig config, KafkaOutboxPublisherOptions options)` builds the
  producer at once. The caller's config object is not changed or kept. [KafkaOutboxPublisher.cs:ProducerConfig]
- `PublishAsync(OutboxStoredMessage, CancellationToken)` sends one message and completes with the outcome of its
  delivery report. [KafkaOutboxPublisher.cs:PublishAsync]
- `PublishBatchAsync` takes an `IReadOnlyList<OutboxStoredMessage>`, a `Memory<OutboxPublishResult>`, an
  `int maxInFlight` and a `CancellationToken`. It sends a batch and writes each outcome to the same index of the
  results. [KafkaOutboxPublisher.cs:PublishBatchAsync]
- `PublishAloneAsync(OutboxStoredMessage, CancellationToken)` retries one message through a second producer that puts
  one record into each Kafka record batch. The dispatcher calls it after an `Interrupted` result.
  [KafkaOutboxPublisher.cs:PublishAloneAsync]
- `DisposeAsync()` waits for messages in flight and then disposes the producers. [KafkaOutboxPublisher.cs:DisposeAsync]
- `KafkaOutboxPublisherOptions` is a public sealed class. `Topic` is required, and `TopicForType` can name another topic
  per message type id. [KafkaOutboxPublisher.cs:TopicForType]
- The option `WireFormats` adds MassTransit and Wolverine wire formats. A topic from a wire format overrides both
  `TopicForType` and `Topic`. [KafkaOutboxPublisher.cs:WireFormats]
- The option `ContentType` overrides the content type of every message. The option `Serializer` maps custom formats
  (1000 and above) to a content type. [KafkaOutboxPublisher.cs:ContentType]
- The option `KeyByCorrelationId` (off by default) sends the correlation id as the Kafka key.
  [KafkaOutboxPublisher.cs:KeyByCorrelationId]
- The option `ReuseAlternatePayloadArray` (on by default) keeps a second payload array per publishing thread.
  [KafkaOutboxPublisher.cs:ReuseAlternatePayloadArray]
- The option `OnError` receives every error that the producer raises. [KafkaOutboxPublisher.cs:OnError]
- `KafkaOutboxHeaders` is a public static class with the header names for consumers: `message-id`, `type`,
  `content-type`, `content-encoding`, `correlation-id` and `traceparent`. [KafkaOutboxPublisher.cs:KafkaOutboxHeaders]
- An internal constructor accepts a producer decorator, a drain timeout and the isolated mode. Tests use it, and
  `PublishAloneAsync` uses it to build the isolated publisher.
  [KafkaOutboxPublisher.cs:drainTimeout]
- `Classify` is an internal static method that maps a Kafka error to an outcome. [KafkaOutboxPublisher.cs:Classify]
- `KafkaDeliveryWaiter` is an internal sealed class, the pooled wait for one delivery report.
  [KafkaDelivery.cs:KafkaDeliveryWaiter]
- `KafkaMessageScratch` is an internal sealed class, the message object that each thread reuses. Tests and benchmarks
  also use it. [KafkaDelivery.cs:KafkaMessageScratch]
- `KafkaWireFormat` is an internal sealed class that holds the topic, type name and headers of one wire format, already
  encoded as bytes. [KafkaWireFormat.cs:KafkaWireFormat]

## Invariants
Configuration:

- The constructor throws `ArgumentException` (or `ArgumentNullException`) when `config` or `options` is null, `Topic` is
  blank, `ContentType` is blank but not null, `transactional.id` is set, or `acks` or `request.required.acks` is 0.
  [KafkaOutboxPublisher.cs:DisablesAcknowledgements]
- These settings apply only when the caller left them unset: `acks=all`, `enable.idempotence=true`,
  `message.timeout.ms=20000` (not added when `delivery.timeout.ms` is set) and `linger.ms=0` (not added when
  `queue.buffering.max.ms` is set). [KafkaOutboxPublisher.cs:DefaultMessageTimeoutMs]
- The constructor freezes the `WireFormats` registry, and throws `InvalidOperationException` when a registered type
  cannot be sent on Kafka. [Princz.Outbox/Interop/OutboxWireFormats.cs:Validate]
- `allow.auto.create.topics` defaults to false when `WireFormats` is set.
  [KafkaOutboxPublisher.cs:allow.auto.create.topics]
- Delivery reports and the background poll are always on, whatever the caller set. Without them no publish would ever
  complete. The delivery report fields are always `none`, because only the report's error is read.
  [KafkaOutboxPublisher.cs:EnableBackgroundPoll]
- A caller that sets `acks=1` must also set `enable.idempotence=false`. This code does not check it; according to its
  documentation, librdkafka rejects a bad combination with `InvalidOperationException`.
  [KafkaOutboxPublisher.cs:InvalidOperationException]
- Keep `message.timeout.ms` below `OutboxOptions.PublishBatchTimeout` (20 seconds against 30 seconds by default).
  Otherwise the producer can keep a queued copy for each time the dispatcher sends the row again. This is documented,
  not enforced. [KafkaOutboxPublisher.cs:PublishBatchTimeout]
- `TopicForType` must be deterministic and free of side effects, because concurrent first sends can call it more than
  once. Its result is cached per type id, and null means `Topic`. [KafkaOutboxPublisher.cs:TopicForType]
- An exception from `TopicForType` is not cached and is handled like one from `Produce`. An ordinary exception fails
  only that message (`Failed`). A `KafkaException` is classified by its error code, so it can also give `Outage` or be
  retried as a full queue. [KafkaOutboxPublisher.cs:TryProduce]
- `OnError` runs on the producer's poll thread. It must return quickly and must not call or wait on the publisher. This
  is documented, not enforced. [KafkaOutboxPublisher.cs:OnError]

Publishing:

- A token that is already canceled sends nothing. `PublishAsync` returns a canceled task, `PublishAloneAsync` throws at
  the call, and `PublishBatchAsync` fails with `OperationCanceledException` after its argument checks.
  [KafkaOutboxPublisher.cs:FromCanceled]
- A cancellation while the delivery report is awaited gives `Unavailable`, and the message may still be delivered.
  [KafkaDelivery.cs:Canceled]
- A cancellation in `PublishAsync` while it waits for room in librdkafka's queue gives `NotSent`.
  [KafkaOutboxPublisher.cs:PublishWhenRoomAsync]
- `PublishBatchAsync` throws when `messages` is null, the results are shorter than the messages, or `maxInFlight` is not
  positive. It never has more than `maxInFlight` messages produced without a report read.
  [KafkaOutboxPublisher.cs:maxInFlight]
- In a batch, a refused message gets its own result and the others continue. After a refusal with `Outage`, or after a
  cancellation, nothing more is produced: unsent entries keep the caller's value, and every produced message is still
  awaited. [KafkaOutboxPublisher.cs:stopped]
- With `WireFormats` set, a row whose type id is not registered in this process returns `UnknownType`. A row whose type
  has a wire format but that is not stored as plain JSON without an encoding is `Rejected`. Neither is sent.
  [Princz.Outbox/Interop/OutboxWireCache.cs:TryGet]
- The key is null unless `KeyByCorrelationId` is on and the row has a correlation id. A shared partition does not by
  itself keep rows in order, because publishes run concurrently and retries come later.
  [KafkaOutboxPublisher.cs:KeyByCorrelationId]
- The record timestamp is the send time, not the enqueue time. An enqueue time could make a delayed row break the
  broker's timestamp limit or expire as soon as it is appended. [KafkaDelivery.cs:Timestamp]

Outcomes:

- A fatal error is always `Outage`. Authentication, cluster authorization, protocol and producer-state errors are also
  `Outage`. [KafkaOutboxPublisher.cs:IsFatal]
- Timeouts, transport, replica and leader errors, an unknown topic and a denied topic give `Unavailable`. An error that
  the method does not list gives `Failed`. [KafkaOutboxPublisher.cs:Classify]
- With `TopicForType` or `WireFormats` set, `UnknownTopicOrPart`, `Local_UnknownTopic`, `Local_UnknownPartition` and
  `TopicAuthorizationFailed` give `Unavailable` with `DestinationMissing`, so the dispatcher can defer those rows instead
  of letting them block other topics. With one topic they stay plain `Unavailable`. The isolated producer gets a
  `TopicForType` only when the publisher has one, so it decides the same way. [KafkaOutboxPublisher.cs:_manyDestinations]
- The broker checks a whole record batch, so one bad record must not dead-letter its neighbours. On the shared producer,
  `MsgSizeTooLarge`, `InvalidMsg` and `InvalidMsgSize` from a delivery report, and `Local_InvalidDifferentRecord`, give
  `Interrupted`. On the isolated producer the first three give `Rejected`.
  [KafkaOutboxPublisher.cs:Local_InvalidDifferentRecord]
- `InvalidRecord` and `Local_BadMsg` always give `Rejected`. `MsgSizeTooLarge`, `InvalidMsg` and `InvalidMsgSize` also
  give `Rejected` when the `Produce` call itself refuses the message. A rejected row is dead-lettered.
  [KafkaOutboxPublisher.cs:Local_BadMsg]
- When a wire format named the topic and the topic is unknown, the result is `Failed` with the format's
  `RetryMissingDestinationAfter` delay instead of `Unavailable`. [KafkaWireFormat.cs:Missing]
- After a fatal error every publish returns `Outage` while a message is in flight or a `Produce` call is running. The
  first publish that finds neither replaces the producer. If the replacement cannot be built, the result is `Outage`
  again. [KafkaOutboxPublisher.cs:Enter]
- `DisposeAsync` can be called more than once. It waits up to 30 seconds for reports, waits for running `Produce` calls,
  disposes the producer, and gives `Unavailable` to messages without a report. Later publishes return `Outage`.
  [KafkaOutboxPublisher.cs:DisposeCoreAsync]

Internal rules for changes to this code:

- A waiter has two owners, the sender and the producer, and is reused only after both have released it. Otherwise a late
  report could reach a new message. [KafkaDelivery.cs:WaiterAndProducer]
- The first outcome of a waiter wins; a later report or cancellation changes nothing. [KafkaDelivery.cs:TrySet]
- `WaitAsync` must be awaited exactly once, after a successful `Produce`. When `Produce` fails, `Disarm` must give back
  both shares. [KafkaDelivery.cs:Disarm]
- There must be no `await` between `KafkaMessageScratch.Fill` and `Produce`, because the same thread can fill the object
  again. librdkafka copies the content inside `Produce`, so the row's memory is not read after that call.
  [KafkaDelivery.cs:Fill]
- A delivery report removes the message from the in-flight list before exposing its result. Canceling the wait
  can expose `Unavailable` first, without removing the message. Until the report arrives, it can delay disposal
  and prevent replacement of a failed producer. [KafkaDelivery.cs:Report] [KafkaDelivery.cs:Canceled]
- `_gate` guards the current producer, the in-flight list, the waiter slots and the disposed flag. Never dispose a
  producer while holding it: disposal waits for the poll thread, which may need the lock.
  [KafkaOutboxPublisher.cs:_gate]
- `_producing` is incremented under `_gate` and decremented without it. The interlocked decrement and the memory barrier
  in `DisposeAsync` make sure that one side sees the other. [KafkaOutboxPublisher.cs:_producing]
- Confluent sends the whole value array, so a payload array must have exactly the content length. Each thread keeps the
  last array up to 1 MiB and one replaced array up to 16 KiB. [KafkaDelivery.cs:MaxAlternatePayload]

## Side Effects
- Each publish sends one record to the topic of the wire format, of `TopicForType`, or `Topic`, with the partition left
  to the partitioner. [KafkaOutboxPublisher.cs:TryProduce]
- Each record carries `message-id` (the outside id, else the row id), `type` and `content-type`. It carries `content-encoding`, `correlation-id` and
  `traceparent` when the row has them, followed by the headers of the wire format. The `type` value is the type id as
  text, unless the wire format names a type. [KafkaDelivery.cs:HeaderSet]
- The constructor starts a Confluent producer with a background poll thread. A fatal error leads to a new one, and the
  old one is disposed on the publishing thread. [KafkaOutboxPublisher.cs:Generation]
- The first call to `PublishAloneAsync` starts a second producer, which `DisposeAsync` also disposes.
  [KafkaOutboxPublisher.cs:_isolatedPublisher]
- The registered error callback stops librdkafka from logging these errors itself. They are visible only through
  `OnError`; this directory writes no logs and no metrics. [KafkaOutboxPublisher.cs:SetErrorHandler]
- When librdkafka's queue is full and no message of the call is in flight, the publisher waits 5 ms between attempts.
  [KafkaOutboxPublisher.cs:QueueFullDelay]
- `DisposeAsync` runs the shutdown on the thread pool through `Task.Run`. [KafkaOutboxPublisher.cs:DisposeCoreAsync]
- Waiters are pooled per publisher without a size limit, and batch arrays are rented from the shared `ArrayPool`.
  [KafkaOutboxPublisher.cs:ArrayPool]
- Resolved topics are cached per type id for the lifetime of the publisher. [KafkaOutboxPublisher.cs:_topics]
- Each publishing thread keeps one `KafkaMessageScratch` for its lifetime, shared by every Confluent publisher on that
  thread. [KafkaDelivery.cs:t_current]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. It needs Docker
  (Testcontainers).
- Narrowed run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~KafkaOutboxPublisherTests|FullyQualifiedName~KafkaOutboxPublisherBookkeepingTests|FullyQualifiedName~KafkaBatchPublishTests|FullyQualifiedName~KafkaMessageScratchTests|FullyQualifiedName~KafkaWireFormatTests"`
