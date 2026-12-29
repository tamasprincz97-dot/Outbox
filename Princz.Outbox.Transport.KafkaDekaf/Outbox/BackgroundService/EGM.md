# Kafka publisher (Dekaf)

## Overview
This directory holds the outbox publisher that sends stored messages to Kafka through Dekaf, a Kafka client written in
C#. It has the same role as the Confluent publisher and writes the same headers and values, so a consumer can read
messages from either one. The outbox dispatcher calls `KafkaDekafOutboxPublisher` with stored rows and receives one
`OutboxPublishResult` per message.

The publisher builds and owns its producer. The constructor does not connect; the first publish starts the producer, and
until a broker answers every publish is an `Outage`. A publish is finished only when the client reports the delivery.
Delivery is at least once, and consumers deduplicate on the `message-id` header.

There are two ways to send. A single publish awaits the client's produce call. A batch and an isolated retry hand each
record to the client with a delivery handler and then flush the producer, because the client could otherwise hold a
partly filled batch for tens of milliseconds. All types are in the namespace `Princz.Outbox.Transport.KafkaDekaf`.

## Interface
- `KafkaDekafOutboxPublisher` is a public sealed class that implements `IOutboxBatchPublisher`, `IAsyncDisposable` and
  the internal interface `IOutboxWireFormatsPublisher`. [KafkaDekafOutboxPublisher.cs:KafkaDekafOutboxPublisher]
- The public constructor takes `Action<ProducerBuilder<byte[], ReadOnlyMemory<byte>>> configure` and
  `KafkaDekafOutboxPublisherOptions options`. The delegate sets the bootstrap servers and other client settings. It runs
  once for each producer that is built, so it can run more than once. [KafkaDekafOutboxPublisher.cs:ProducerBuilder]
- `PublishAsync(OutboxStoredMessage, CancellationToken)` sends one message and completes with its delivery outcome.
  [KafkaDekafOutboxPublisher.cs:PublishAsync]
- `PublishBatchAsync` takes an `IReadOnlyList<OutboxStoredMessage>`, a `Memory<OutboxPublishResult>`, an
  `int maxInFlight` and a `CancellationToken`. It sends a batch and writes each outcome to the same index of the
  results. [KafkaDekafOutboxPublisher.cs:PublishBatchAsync]
- `PublishAloneAsync(OutboxStoredMessage, CancellationToken)` retries one message through a second producer that sends
  one record at a time. The dispatcher calls it after an `Interrupted` result.
  [KafkaDekafOutboxPublisher.cs:PublishAloneAsync]
- `DisposeAsync()` waits for records in flight and then disposes the producers.
  [KafkaDekafOutboxPublisher.cs:DisposeAsync]
- `KafkaDekafOutboxPublisherOptions` is a public sealed class. `Topic` is required, `TopicForType` can name a topic per
  type id, and a topic from `WireFormats` overrides both. [KafkaDekafOutboxPublisherOptions.cs:TopicForType]
- The option `ContentType` overrides the content type of every message. The option `Serializer` maps custom formats
  (1000 and above) to a content type. [KafkaDekafOutboxPublisherOptions.cs:Serializer]
- The option `KeyByCorrelationId` (off by default) sends the correlation id as the Kafka key.
  [KafkaDekafOutboxPublisherOptions.cs:KeyByCorrelationId]
- `MaxMessageBytes` is a local content limit. `DefaultMaxMessageBytes` is 1,032,192 bytes, leaving 16 KiB for the
  key, headers and framing under Dekaf 1.29.0's 1 MiB request limit. Null disables only the local check. Raising
  or removing it cannot raise the client's limit. Use the Confluent publisher for larger requests.
  [KafkaDekafOutboxPublisherOptions.cs:DefaultMaxMessageBytes]
- `KafkaDekafOutboxHeaders` is a public static class with the header names for consumers: `message-id`, `type`,
  `content-type`, `content-encoding`, `correlation-id` and `traceparent`.
  [KafkaDekafOutboxPublisherOptions.cs:KafkaDekafOutboxHeaders]
- An internal constructor can replace the calls into the client through the internal delegates `Produce` and `Fire`.
  Tests use it, and `PublishAloneAsync` uses it to build the isolated publisher.
  [KafkaDekafOutboxPublisher.cs:Fire]
- `Classify` and `IsTopicNotFound` are internal static methods that map client errors to outcomes.
  [KafkaDekafOutboxPublisher.cs:IsTopicNotFound]
- `KafkaDekafDeliveryWaiter` is an internal sealed class, the pooled wait for one record's outcome.
  [KafkaDekafDelivery.cs:KafkaDekafDeliveryWaiter]
- `KafkaDekafRecordHeaders` is an internal struct with the reusable headers of one record.
  [KafkaDekafDelivery.cs:KafkaDekafRecordHeaders]
- `KafkaDekafWireFormat` is an internal sealed class that holds the topic, type name and headers of one wire format.
  [KafkaDekafWireFormat.cs:KafkaDekafWireFormat]

## Invariants
Configuration:

- `acks=all` and idempotence are set after the caller's `configure` delegate, so the caller cannot turn them off.
  [KafkaDekafOutboxPublisher.cs:WithIdempotence]
- The caller can override these defaults: a delivery timeout of 20 seconds, a maximum block of 10 seconds, a buffer of
  64 MiB and no automatic topic creation. [KafkaDekafOutboxPublisher.cs:WithDeliveryTimeout]
- The default delivery timeout is below the default `OutboxOptions.PublishBatchTimeout` of 30 seconds. With a longer one
  the client can still hold a record after the dispatcher has sent the row again. This is documented, not enforced.
  [KafkaDekafOutboxPublisher.cs:DefaultDeliveryTimeout]
- With `KeyByCorrelationId` the publisher selects `PartitionerType.ConsistentRandom`, so a key lands on the same
  partition as with the Confluent publisher. The caller can override this too.
  [KafkaDekafOutboxPublisher.cs:ConsistentRandom]
- The constructor throws an `ArgumentException` type when `configure` or `options` is null, `Topic` is blank,
  `ContentType` is blank but not null, or `MaxMessageBytes` is negative. [KafkaDekafOutboxPublisher.cs:ThrowIfNegative]
- According to its documentation, the constructor also throws `InvalidOperationException` when Dekaf rejects the
  configuration, for example one without a bootstrap server. [KafkaDekafOutboxPublisher.cs:InvalidOperationException]
- The constructor freezes the `WireFormats` registry, and throws `InvalidOperationException` when a registered type
  cannot be sent on Kafka. [Princz.Outbox/Interop/OutboxWireFormats.cs:Validate]
- `TopicForType` must be deterministic and free of side effects, because concurrent first sends can call it more than
  once. Its result is cached per type id, and null means `Topic`. An exception from it fails only that message and is
  not cached. [KafkaDekafOutboxPublisherOptions.cs:TopicForType]
- A `transactional.id` in the caller's configuration is not supported. The publisher cannot detect it.
  [KafkaDekafOutboxPublisher.cs:transactional.id]
- Do not listen to the "Dekaf" activity source when consumers continue the trace from the last `traceparent` header,
  because a single publish then adds a second one. This is documented, not enforced.
  [KafkaDekafOutboxPublisher.cs:traceparent]

Publishing:

- A token that is already canceled gives `OperationCanceledException`, and nothing is sent. `PublishBatchAsync` checks
  its arguments first. [KafkaDekafOutboxPublisher.cs:ThrowIfCancellationRequested]
- A cancellation after the record was handed to the client gives `Unavailable`, and the record may still arrive.
  [KafkaDekafDelivery.cs:Canceled]
- A cancellation while waiting for the producer to start, or for the turn on the isolated producer, gives `NotSent`. In
  a batch the results then keep the caller's values. [KafkaDekafOutboxPublisher.cs:NotSent]
- `PublishBatchAsync` throws when `messages` is null, the results are shorter than the messages, or `maxInFlight` is not
  positive. It never has more than `maxInFlight` records handed over and not yet read.
  [KafkaDekafOutboxPublisher.cs:maxInFlight]
- In a batch, a refused message gets its own result and the others continue. After a refusal with `Outage`, or after a
  cancellation, nothing more is sent and the unsent entries keep the caller's value.
  [KafkaDekafOutboxPublisher.cs:stopped]
- When the producer cannot be started, or the publisher is disposed, every entry of a batch gets the same `Outage`.
  [KafkaDekafOutboxPublisher.cs:notStarted]
- With `WireFormats` set, a row whose type id is not registered in this process returns `UnknownType`. A row whose type
  has a wire format but that is not stored as plain JSON without an encoding is `Rejected`. Neither is sent.
  [Princz.Outbox/Interop/OutboxWireCache.cs:TryGet]
- In a batch or an isolated retry the hand-over itself cannot be canceled, because the client may still read the
  message. Such a publish can pass its deadline by up to the maximum block. [KafkaDekafOutboxPublisher.cs:AppendedAsync]
- The isolated publisher hands over the next record only after the client has reported the previous one, also when that
  caller stopped waiting. [KafkaDekafOutboxPublisher.cs:_alone]
- The key is null unless `KeyByCorrelationId` is on and the row has a correlation id.
  [KafkaDekafDelivery.cs:keyByCorrelationId]
- The record timestamp is the send time, not the enqueue time. [KafkaDekafDelivery.cs:timestamp]

Outcomes:

- Content above `MaxMessageBytes` is `Rejected` without a send. If the check lets an oversized value
  through, Dekaf's `ArgumentOutOfRangeException` maps to `Failed` and spends retries. This is different from the
  broker's `MessageTooLarge` report. [KafkaDekafOutboxPublisher.cs:_maxMessageBytes]
  [KafkaDekafOutboxPublisherOptions.cs:ArgumentOutOfRangeException] [KafkaDekafOutboxPublisher.cs:Classify]
- `InvalidRecord`, `CorruptMessage` and `RecordListTooLarge` apply to a whole record batch. They give `Interrupted` on
  the shared producer and `Rejected` on the isolated one. `MessageTooLarge` is always `Rejected`.
  [KafkaDekafOutboxPublisher.cs:RecordListTooLarge]
- Refused credentials, cluster authorization, protocol and producer-state errors, and a lack of memory for a batch
  (`ArenaAllocationFailed`), give `Outage`. Timeouts, throttling, a purged record and network, replica, leader and topic
  errors give `Unavailable`. An error that `Classify` does not list gives `Failed`.
  [KafkaDekafOutboxPublisher.cs:ArenaAllocationFailed]
- A failed start is remembered for 1 second, and every publish in that time gets the same result.
  [KafkaDekafOutboxPublisher.cs:_startFailed]
- A topic that was not found is also remembered for 1 second. After that, one send at a time tries the topic again, and
  the others still get the stored failure. [KafkaDekafOutboxPublisher.cs:Probing]
- When a wire format named the topic and the topic is not found, the result is `Failed` with the format's
  `RetryMissingDestinationAfter` delay. If all brokers are down for a topic not seen before, the client's error looks
  the same. [KafkaDekafWireFormat.cs:Missing]
- Here "not found" means that the client's metadata lookup timed out, or that it reported a produce error with neither
  an error code nor a failure kind. A broker error code such as `UnknownTopicOrPartition` gives `Unavailable`, also for
  a format's topic. [KafkaDekafOutboxPublisher.cs:IsTopicNotFound]
- With `TopicForType` or `WireFormats` set, the broker's `UnknownTopicOrPartition`, `InvalidTopicException` and
  `TopicAuthorizationFailed` give `Unavailable` with `DestinationMissing`, so the dispatcher can defer those rows. A
  metadata timeout and a produce error without a code do not, because all brokers being down looks the same.
  [KafkaDekafOutboxPublisher.cs:ManyDestinations]
- `DisposeAsync` can be called more than once. It waits up to 30 seconds for reports, disposes the producer, and gives
  `Unavailable` to records without a report. Later publishes return `Outage`.
  [KafkaDekafOutboxPublisher.cs:DefaultDrainTimeout]

Internal rules for changes to this code:

- A waiter has two owners, the sender and the client, and is reused only after both have released it. Otherwise a late
  outcome could reach a new message. [KafkaDekafDelivery.cs:WaiterAndClient]
- `WaitAsync` must be awaited exactly once, and the delivery handler must not block, because it runs on a thread of the
  client. [KafkaDekafDelivery.cs:OnReport]
- Only the first delivery report counts. It removes the record from the in-flight count before exposing its result.
  Canceling the wait can return `Unavailable` while the record is still counted. Waiting for the report can delay
  disposal and the next isolated send. [KafkaDekafDelivery.cs:Settle] [KafkaDekafDelivery.cs:Canceled]
- The header arrays may be written again only after a delivered record, because the client may still read them after any
  other end. A waiter whose record failed gets new arrays, and a single publish that failed or was canceled drops its
  set. A canceled wait alone does not replace a waiter's arrays, because the waiter is not reused before the client has
  reported. [KafkaDekafDelivery.cs:_renewHeaders]
- `KafkaDekafRecordHeaders` is a mutable struct. Create it with `new()`, because `default` has no arrays, and fill it by
  reference, because a copy loses a trace buffer that grew. [KafkaDekafDelivery.cs:KafkaDekafRecordHeaders]
- Every `Admit` must be matched by exactly one `Left`. `Admit` calls `Left` itself for a message that it refuses. `Left`
  decrements the in-flight count and releases the isolated publisher's turn, so a missing call blocks the next isolated
  retry and delays disposal. [KafkaDekafOutboxPublisher.cs:Left]

## Side Effects
- The first publish connects to Kafka through `InitializeAsync`. A semaphore allows one start at a time.
  [KafkaDekafOutboxPublisher.cs:InitializeAsync]
- Each publish sends one record to the topic of the wire format, of `TopicForType`, or `Topic`.
  [KafkaDekafOutboxPublisher.cs:ProduceAsync]
- A batch and an isolated retry flush the producer. The flush covers the whole producer, so concurrent batches on one
  publisher can wait for each other. Its exceptions are ignored, because outcomes come through the waiters.
  [KafkaDekafOutboxPublisher.cs:FlushAsync]
- Each record carries `message-id` (the outside id, else the row id), `type` and `content-type`. It carries `content-encoding`, `correlation-id` and
  `traceparent` when the row has them, followed by the headers of the wire format. The `type` value is the type id as
  text, unless the wire format names a type. [KafkaDekafDelivery.cs:Fill]
- `PublishAloneAsync` builds its isolated producer on demand. Concurrent first calls can each run `configure`; only
  one producer is kept and the others are disposed. A failed build returns `Outage` and can be retried on the next
  call. [KafkaDekafOutboxPublisher.cs:_isolatedPublisher]
- `DisposeAsync` runs the shutdown on the thread pool through `Task.Run`.
  [KafkaDekafOutboxPublisher.cs:DisposeCoreAsync]
- Waiters and header sets are pooled per publisher under `_poolGate`. The list of waiters never shrinks; the code
  comment gives about 600 bytes per waiter. [KafkaDekafOutboxPublisher.cs:_waiters]
- Batch arrays are rented from the shared `ArrayPool` and cleared before they are returned.
  [KafkaDekafOutboxPublisher.cs:ArrayPool]
- Topics are cached by type id and by name for the lifetime of the publisher.
  [KafkaDekafOutboxPublisher.cs:_topicsByType]
- This directory writes no logs and no metrics. Errors are returned as the text of the result.
  [KafkaDekafOutboxPublisher.cs:OutboxErrorText]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. It needs Docker
  (Testcontainers).
- Narrowed run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~KafkaDekafOutboxPublisherTests|FullyQualifiedName~KafkaDekafHandOverTests|FullyQualifiedName~KafkaDekafRecordHeadersTests|FullyQualifiedName~KafkaDekafDispatchTests|FullyQualifiedName~KafkaDekafWireFormatTests"`
