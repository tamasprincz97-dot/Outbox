# MassTransit outbox publisher

## Overview
This directory connects the outbox dispatcher to MassTransit. `MassTransitOutboxPublisher` deserializes a stored row
back into its message type and publishes the object through a MassTransit publish endpoint, so consumers receive a
normal MassTransit message. `AddMassTransitOutboxPublisher` registers that publisher in the host's service collection.

Unlike the direct broker publishers, this class handles one message per call and classifies one transport error only: a
message that RabbitMQ returned. It returns `Published`, `UnknownType` or that `Failed`; every other outcome is an
exception that the dispatcher interprets. Both types are
in the namespace `Princz.Outbox.Transport.MassTransit`.

## Interface
- `MassTransitOutboxPublisher` is a public sealed class that implements `IOutboxPublisher`. Its constructor takes an
  `IPublishEndpoint` and an `IOutboxSerializer`. [MassTransitOutboxPublisher.cs:MassTransitOutboxPublisher]
- `PublishAsync(OutboxStoredMessage, CancellationToken)` publishes one message and returns
  `OutboxPublishResult.Published`, `OutboxPublishResult.UnknownType`, or `Failed` for a message that RabbitMQ returned.
  [MassTransitOutboxPublisher.cs:PublishAsync]
- `AddMassTransitOutboxPublisher(this IServiceCollection)` is an extension method on the public static class
  `MassTransitOutboxServiceCollectionExtensions`. It registers the publisher as the singleton `IOutboxPublisher`, over
  the container's `IBus` and `IOutboxSerializer`, and returns the same collection.
  [MassTransitOutboxServiceCollectionExtensions.cs:AddMassTransitOutboxPublisher]

## Invariants
- A row whose type id is not registered returns `UnknownType` before anything is deserialized or published.
  [MassTransitOutboxPublisher.cs:TryGetTypeFromId]
- Content that deserializes to null throws `InvalidOperationException`, and nothing is published.
  [MassTransitOutboxPublisher.cs:ThrowInvalidOperationException]
- The MassTransit message id is the outside id, else the outbox row id, so the transport, the outbox and the inbox carry the same id.
  [MassTransitOutboxPublisher.cs:MessageId]
- This class sets the MassTransit correlation id only when the row has one.
  [MassTransitOutboxPublisher.cs:CorrelationId]
- `Published` is returned only after the awaited `Publish` call completes. The caller's token is passed to the call.
  [MassTransitOutboxPublisher.cs:Publish]
- On RabbitMQ (a destination address with the scheme `rabbitmq` or `rabbitmqs`) the publish sets `Mandatory`, so a
  message that no queue takes throws MassTransit's `MessageReturnedException`. That exception is caught by the name of
  its type, without a reference to MassTransit.RabbitMQ, and is `Failed` (W7): charged, and a dead letter after its last
  retry. A test on RabbitMQ pins the name. Every other exception is still thrown. [MassTransitOutboxPublisher.cs:ReturnedExceptionName]
- A type with `MessageTypeHelper.AllowNoSubscribers` is published without `Mandatory`. Other transports never get the
  flag and behave as before; none of them reports a missing queue. Returns need publisher confirms, which MassTransit
  turns on by default. [MassTransitOutboxPublisher.cs:MessageIdPipe]
- `PublishAsync` uses the library's shared-pool builder, so its result must be read once, and not between completion and
  the run of a registered continuation, as the dispatcher does. [MassTransitOutboxPublisher.cs:SharedPoolValueTaskMethodBuilder]
  [Princz.Outbox/Threading/EGM.md]
- This publisher never reports `Interrupted` and uses the default `PublishAloneAsync`. If one message closes a
  shared bus channel, each affected in-flight publish that throws a non-cancellation exception is charged as
  `Failed`, including messages that did not cause the failure. [MassTransitOutboxPublisher.cs:PublishAsync]
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:Threw]
- After 128 sends that passed their token and have not ended, it sends nothing more and answers `Unavailable`, because the bus
  holds each of them without a bound of its own. [MassTransitOutboxPublisher.cs:MaxAbandonedSends]
- While the broker is down, the bus retries the send itself, so a publish waits until the token ends it with
  `OperationCanceledException`. The dispatcher counts that as `Unavailable`. This is documented behaviour of the bus and
  the dispatcher. [MassTransitOutboxPublisher.cs:OperationCanceledException]
- As a result, a fresh batch in which nothing was published spends no retry, and while the fresh lane is in such an
  outage, neither does a batch of the retry lane in the same process. When another message of the batch was published,
  and on the retry lane of an instance whose fresh lane reads nothing (also because another instance holds the fresh
  rows), each such message is charged a retry, so a broker outage longer than the remaining retry delays dead-letters it.
  A retry-lane batch around the start or the end of an outage can be charged too. With several instances and few fresh rows the
  retry lane is therefore protected only in part. [MassTransitOutboxPublisher.cs:Unavailable]
- When `OutboxOptions.ChargeUnavailableAfter` is set and fresh batches have published nothing for at least that long,
  their `Unavailable` messages are charged too. This publisher never returns `Outage`, so a real broker outage is
  charged as well. [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:FreshOutageExpired]
- The stored traceparent is forwarded only when it parses. A malformed one is left out, and the message is still
  published. [MassTransitOutboxPublisher.cs:TryParse]
- The traceparent must be copied to a string before the publish, because the row's memory belongs to its batch and the
  pipe may run after an `await`. [MassTransitOutboxPublisher.cs:traceParent]
- A valid trace must be passed both as the `MT-Activity-Id` header and as the current activity. MassTransit sends the
  header when nothing listens to its activity source, and replaces it with its own send activity when something does.
  [MassTransitOutboxPublisher.cs:MT-Activity-Id]
- The `outbox.publish` activity has no source, so no exporter sees it. MassTransit's send span therefore names a parent
  span that no backend has, although the trace id is correct. [MassTransitOutboxPublisher.cs:outbox.publish]
- A publisher that was registered earlier wins, and `AddMassTransitOutboxPublisher` then adds nothing.
  [MassTransitOutboxServiceCollectionExtensions.cs:TryAddSingleton]
- The call may come before or after the outbox registrations. A missing `IBus` or `IOutboxSerializer` fails when the
  publisher is first resolved, not at registration. [MassTransitOutboxServiceCollectionExtensions.cs:GetRequiredService]

## Side Effects
- Each call publishes one message through MassTransit. Exchange and topic names are not set in this directory.
  [MassTransitOutboxPublisher.cs:Publish]
- MassTransit's RabbitMQ topology declares an exchange for each implemented interface and binds implementing event
  exchanges to it. Configure `cfg.Publish<IOutboxEvent>(p => p.Exclude = true)` and the same for `IOutboxCorrelated`
  when implemented. `AddMassTransitOutboxPublisher` neither configures nor checks these exclusions.
  [docs/guide.md:Exclude = true] [MassTransitOutboxServiceCollectionExtensions.cs:AddMassTransitOutboxPublisher]
- The publish context receives the message id, and when present the correlation id and the `MT-Activity-Id` header.
  [MassTransitOutboxPublisher.cs:MessageIdPipe]
- When the row has a valid trace, the current activity changes for the duration of the publish and is restored
  afterwards, also when the publish throws. [MassTransitOutboxPublisher.cs:Activity]
- The registration adds one singleton `IOutboxPublisher` to the service collection when none is present.
  [MassTransitOutboxServiceCollectionExtensions.cs:IOutboxPublisher]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. It needs Docker
  (Testcontainers).
- Narrowed run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~MassTransitOutboxPublisherTests|FullyQualifiedName~PackageBoundaryTests"`.
  The registration method is tested in `PackageBoundaryTests`.
