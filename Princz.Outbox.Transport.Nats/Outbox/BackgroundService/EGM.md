# NATS JetStream publisher

## Overview
This directory holds the outbox publisher that sends stored messages to a NATS JetStream stream. The outbox dispatcher
calls `NatsOutboxPublisher` with stored rows. Each message is sent as a core NATS request with the stored bytes as the
payload, and the reply is the stream's acknowledgement (PubAck). The publisher turns that reply, or the exception, into
one `OutboxPublishResult` per message.

The caller owns the NATS connection and the stream. The publisher creates neither and leaves the connection open when it
is disposed. The row id is sent as `Nats-Msg-Id`, so JetStream drops a message that is sent again within the stream's
duplicate window. All types are in the namespace `Princz.Outbox.Transport.Nats`.

## Interface
- `NatsOutboxPublisher` is a public sealed class that implements `IOutboxBatchPublisher`, `IAsyncDisposable` and
  the internal interface `IOutboxWireFormatsPublisher`. [NatsOutboxPublisher.cs:NatsOutboxPublisher]
- The public constructor `NatsOutboxPublisher(INatsConnection connection, NatsOutboxPublisherOptions options)` does not
  connect. The first publish connects when that is needed. [NatsOutboxPublisher.cs:INatsConnection]
- `PublishAsync(OutboxStoredMessage, CancellationToken)` sends one message and waits for its PubAck.
  [NatsOutboxPublisher.cs:PublishAsync]
- `PublishBatchAsync` takes an `IReadOnlyList<OutboxStoredMessage>`, a `Memory<OutboxPublishResult>`, an
  `int maxInFlight` and a `CancellationToken`. It sends a batch as concurrent requests and writes each outcome
  to the same index of the results.
  [NatsOutboxPublisher.cs:PublishBatchAsync]
- `DisposeAsync()` refuses later publishes and completes when those in flight have finished.
  [NatsOutboxPublisher.cs:DisposeAsync]
- `NatsOutboxPublisherOptions` is a public sealed class that the constructor reads once. `Subject` is required, and a
  JetStream stream must capture it. [NatsOutboxPublisherOptions.cs:Subject]
- The option `SubjectForType` names a subject per type id. A subject from `WireFormats` (Wolverine wire formats)
  overrides both. [NatsOutboxPublisherOptions.cs:SubjectForType]
- The option `ContentType` overrides the content type of every message. The option `Serializer` maps custom formats
  (1000 and above) to a content type. [NatsOutboxPublisherOptions.cs:Serializer]
- The option `AckTimeout` sets how long a publish waits for the PubAck. Null means the connection's
  `NatsOpts.RequestTimeout`. [NatsOutboxPublisherOptions.cs:AckTimeout]
- `NatsOutboxHeaders` is a public static class with the header names for consumers: `Nats-Msg-Id`, `message-id`, `type`,
  `content-type`, `content-encoding`, `correlation-id` and `traceparent`. [NatsOutboxHeaders.cs:NatsOutboxHeaders]
- `FillHeaders` and `Classify` are internal static methods that write the headers and map a PubAck reply to an outcome.
  [NatsOutboxPublisher.cs:FillHeaders]
- `NatsPubAckReader` is an internal sealed class that reads a successful PubAck without allocating.
  [NatsPubAckReader.cs:NatsPubAckReader]
- `NatsWireFormat` is an internal sealed class, the NATS view of one wire format. [NatsWireFormat.cs:NatsWireFormat]

## Invariants
Configuration:

- The constructor throws when `connection` or `options` is null, `Subject` is blank or contains a space, tab, CR or LF,
  or `ContentType` is blank but not null. The client would refuse a subject with whitespace on every publish, which
  would charge every message. [NatsOutboxPublisher.cs:IndexOfAny]
- The constructor throws `ArgumentException` when `ContentType`, or a type name or constant header value of a NATS wire
  format, does not survive the connection's `NatsOpts.HeaderEncoding` (ASCII by default). The client would send '?' in
  its place without an error, and the row would count as published. Latin-1 text passes when the encoding is Latin-1.
  The consumers must read headers with the same encoding. A strict encoding (`EncoderFallback.ExceptionFallback`) that
  throws `EncoderFallbackException` counts as not holding the text, in the constructor and for a serializer's content type
  of one message alike. [NatsOutboxPublisher.cs:Holds]
- `AckTimeout` must be positive and at most about 49 days, or the constructor throws `ArgumentOutOfRangeException`.
  [NatsOutboxPublisher.cs:MaxAckTimeout]
- The constructor freezes the `WireFormats` registry, and throws `InvalidOperationException` when a registered type
  cannot be sent on NATS, which includes every type with a MassTransit format.
  [Princz.Outbox/Interop/OutboxWireFormats.cs:Validate]
- `SubjectForType` should be deterministic and free of side effects, because concurrent first publishes can each call
  it. Null selects `Subject`. An empty result or one containing a space, tab, CR or LF fails validation before caching.
  Only a usable subject is cached by type id; after a selector error the next lookup can try again.
  [NatsOutboxPublisher.cs:SubjectFor] [NatsOutboxPublisher.cs:Usable]

Publishing:

- A publish that starts while the connection is reconnecting or has failed returns `Outage` before it calls the
  subject selector or sends a request. [NatsOutboxPublisher.cs:Disconnected]
- `PublishAsync` throws `OperationCanceledException` when its token is canceled. Before the call nothing was sent; later
  the stream may have stored the message. If the connection is not open when a running publish is canceled, the result
  is `Outage` instead. [NatsOutboxPublisher.cs:SendAsync]
- `PublishBatchAsync` throws `OperationCanceledException` only for a token canceled before the call. A send canceled
  later is `Unavailable` when the connection is open and `Outage` when it is not.
  [NatsOutboxPublisher.cs:OperationCanceledException]
- `PublishBatchAsync` also throws when `messages` is null, the results are shorter than the messages, or `maxInFlight`
  is not positive. It never has more than `maxInFlight` unsettled sends. [NatsOutboxPublisher.cs:maxInFlight]
- After the first `Outage` or a cancellation, a batch starts nothing more. Messages that were never started keep the
  caller's value. [NatsOutboxPublisher.cs:outage]
- A batch awaits every send it started before it returns, so no send can read a message's content afterwards.
  [NatsOutboxPublisher.cs:started]
- With `WireFormats` set, a row whose type id is not registered in this process returns `UnknownType`. A row whose type
  has a wire format but that is not stored as plain JSON without an encoding is `Rejected`. Neither is sent.
  [Princz.Outbox/Interop/OutboxWireCache.cs:TryGet]
- Headers of a wire format are written last, so they replace a standard header with the same name.
  [NatsOutboxPublisher.cs:FillHeaders]
- A header set may be cleared and reused only after the send that held it has completed.
  [NatsOutboxPublisher.cs:_headers]

Outcomes:

- `Published` requires a PubAck without an error, with a stream name and a sequence other than zero. A PubAck that
  reports a duplicate is also `Published`. Any other reply without a PubAck error is `Failed`.
  [NatsOutboxPublisher.cs:NoAck]
- A message above the stream's maximum size (err_code 10054) or above the server's `max_payload` is `Rejected`.
  [NatsOutboxPublisher.cs:StreamMessageExceedsMaximum]
- A duplicate that is still being stored (10158) and a message that the store refused (10077) are `Unavailable`.
  [NatsOutboxPublisher.cs:StreamStoreFailed]
- Missing storage, memory or resources, JetStream unavailable or disabled, and any other error with code 503 are
  `Outage`. Other PubAck errors are `Failed`. [NatsOutboxPublisher.cs:ServiceUnavailable]
- Errors preparing headers, computing the content type or selecting a subject (including an invalid subject) return
  `Failed` before the send, even before the first connection opens. A serializer's content type that the header encoding
  cannot hold is such an error; the check runs per message and allocates nothing for ASCII text. The dispatcher charges
  that message and the batch can continue. Cancellation requested by the caller follows the cancellation rules above.
  [NatsOutboxPublisher.cs:SendAsync] [NatsOutboxPublisher.cs:ContentTypeOf]
- For a send exception, the publisher checks the payload size first. Any other send failure while the connection is
  not open is `Outage`, so it does not charge the message. [NatsOutboxPublisher.cs:NatsPayloadTooLargeException]
- On an open connection, a missing reply or blocked writer is `Unavailable`. `NatsConnectionFailedException`,
  `ObjectDisposedException` and server authentication errors are `Outage` even while the state reads `Open`.
  Unrecognized send exceptions are `Failed`. [NatsOutboxPublisher.cs:NatsConnectionFailedException]
  [NatsOutboxPublisher.cs:NatsTimeoutException]
- A subject that no stream captures is `Unavailable`. When a wire format named the subject, it is `Failed` with the
  format's `RetryMissingDestinationAfter` delay. [NatsWireFormat.cs:Missing]
- With `SubjectForType` or `WireFormats` set, a subject that no stream captures and that no format named is
  `Unavailable` with `DestinationMissing`, so the dispatcher can defer those rows. [NatsOutboxPublisher.cs:Classify]
- The publisher never reports `Interrupted`, because an error belongs to its own message. It therefore keeps the default
  `PublishAloneAsync`; a change that adds `Interrupted` must override that method.
  [NatsOutboxPublisher.cs:PublishAloneAsync]
- JetStream removes duplicates only within the stream's `duplicate_window` (two minutes by default). A message sent
  again after that is stored again, so consumers must still deduplicate. [NatsOutboxHeaders.cs:duplicate_window]

Lifetime and shared state:

- `DisposeAsync` can be called more than once. After it, every publish returns `Outage` and sends nothing. The
  connection stays open. [NatsOutboxPublisher.cs:Disposed]
- `_active` and `_disposed` change only under `_gate`. A batch counts as one unit, and its sends are not counted
  separately. [NatsOutboxPublisher.cs:TryEnter]
- `NatsPubAckReader` takes its short path only for a lone JSON object that clearly reports a stored message. Any other
  reply goes to the client's own serializer, so errors are read in full. [NatsPubAckReader.cs:IsStored]
- `NatsPubAckReader.Stored` is one shared instance with placeholder values for the stream and the sequence. Do not pass
  it to callers. [NatsPubAckReader.cs:Stored]

## Side Effects
- Each send makes one NATS request. The wire format's subject takes precedence over `SubjectForType`, which falls
  back to `Subject`. [NatsOutboxPublisher.cs:RequestAsync]
- `Nats-Msg-Id` is always the row id, because JetStream drops a second message with the same one. An outside id goes into
  `message-id`, which is absent otherwise. [NatsOutboxHeaders.cs:OutsideMessageId]
- Each message carries `Nats-Msg-Id`, `type` and `content-type`. It carries `content-encoding`, `correlation-id` and
  `traceparent` when the row has them, and the headers of the wire format. The `type` value is the type id as
  text, unless the wire format names a type. [NatsOutboxPublisher.cs:FillHeaders]
- When a listener is on the "NATS.Net" activity source, the client overwrites `traceparent` with its own send span. This
  code creates no activity. [NatsOutboxPublisher.cs:ActivityListener]
- The constructor validates and freezes the caller's `WireFormats` registry through `OutboxWireCache`.
  [NatsOutboxPublisher.cs:OutboxWireCache]
- Each batch rents an array from the shared `ArrayPool` and returns it cleared. [NatsOutboxPublisher.cs:ArrayPool]
- Header sets are pooled per publisher without a size limit, up to the highest number of concurrent sends.
  [NatsOutboxPublisher.cs:ConcurrentQueue]
- Subjects are cached per type id for the lifetime of the publisher. [NatsOutboxPublisher.cs:_subjects]
- This directory writes no logs and no metrics and starts no background tasks. Errors are returned as the text of the
  result. [NatsOutboxPublisher.cs:OutboxErrorText]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. It needs Docker
  (Testcontainers).
- Narrowed run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~NatsOutboxPublisherTests|FullyQualifiedName~NatsOutboxPublisherPreparationTests|FullyQualifiedName~NatsOutboxPublisherInFlightTests|FullyQualifiedName~NatsBatchPublishTests|FullyQualifiedName~NatsDispatchTests|FullyQualifiedName~NatsWireFormatTests"`
