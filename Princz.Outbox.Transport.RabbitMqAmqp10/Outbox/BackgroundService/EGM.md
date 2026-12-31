# RabbitMQ publisher (AMQP 1.0)

## Overview
This directory holds the RabbitMQ publisher that uses AMQP 1.0. The dispatcher in `Princz.Outbox` hands stored rows to
`RabbitMqAmqp10OutboxPublisher`, which sends the stored bytes, or a MassTransit envelope around them when a wire format asks
for one. It completes each publish with the outcome that the broker gave for that message. The namespace is
`Princz.Outbox.Transport.RabbitMqAmqp10`.

The publisher opens and owns its connection. Each routing key gets a sender link of its own, so a target that grants no
credit does not hold back the others. `Amqp10Messages` builds the native message, `Amqp10Outcomes` turns broker outcomes and
exceptions into an `OutboxPublishResult`, and `Amqp10WireFormat` holds the constants of one MassTransit or Wolverine format.
A link error reaches every message in flight on the link, so the dispatcher republishes each of them alone to find the one
at fault. Several rules below depend on the behaviour of specific client package versions, so check them again when
`RabbitMQ.AMQP.Client` or AMQPNetLite is updated.

## Interface
Public types:
- `RabbitMqAmqp10OutboxPublisher` is sealed and implements `IOutboxPublisher`, `IAsyncDisposable` and
  `IOutboxWireFormatsPublisher`. [RabbitMqAmqp10OutboxPublisher.cs:RabbitMqAmqp10OutboxPublisher]
- `CreateAsync(ConnectionSettings, RabbitMqAmqp10OutboxPublisherOptions, CancellationToken)` is the only public way to get a
  publisher. It opens the connection and the link of `RoutingKey`, so a missing exchange fails here.
  [RabbitMqAmqp10OutboxPublisher.cs:CreateAsync]
- `PublishAsync(OutboxStoredMessage, CancellationToken)` sends one message and completes with its outcome.
  [RabbitMqAmqp10OutboxPublisher.cs:PublishAsync]
- `PublishAloneAsync(OutboxStoredMessage, CancellationToken)` sends one message while nothing else of this publisher sends.
  [RabbitMqAmqp10OutboxPublisher.cs:PublishAloneAsync]
- `DisposeAsync()` waits for the sends in flight and then closes the links and the connection.
  [RabbitMqAmqp10OutboxPublisher.cs:DisposeAsync]
- `RabbitMqAmqp10OutboxPublisherOptions` is read once, when the publisher is created.
  [RabbitMqAmqp10OutboxPublisherOptions.cs:RabbitMqAmqp10OutboxPublisherOptions]
- `Exchange`, `RoutingKey` and the optional `RoutingKeyForType` set the destination. With an empty `Exchange`, the routing
  key is a queue name. [RabbitMqAmqp10OutboxPublisherOptions.cs:RoutingKey]
- `ContentType` overrides the content type of every message, and `Serializer` maps custom formats (1000 and above) to one.
  [RabbitMqAmqp10OutboxPublisherOptions.cs:Serializer]
- `WireFormats` optionally sends registered types in the MassTransit or Wolverine format.
  [RabbitMqAmqp10OutboxPublisherOptions.cs:WireFormats]
- `DeliveryDelayForType` sets a delivery delay per type id, and `QueueFullRetryDelay` sets the retry delay of a message that
  a full queue refused. [RabbitMqAmqp10OutboxPublisherOptions.cs:QueueFullRetryDelay]
- `MaxMessageBytes` limits content locally. Its default, `DefaultMaxMessageBytes`, is 16 MiB minus 64 KiB. Null
  disables only this check. Keep it below the broker's `max_message_size` to leave space for message properties.
  [RabbitMqAmqp10OutboxPublisherOptions.cs:DefaultMaxMessageBytes]
- The `IdFormat` option, of type `RabbitMqAmqp10IdFormat`, selects how ids are sent. `Text` is the default and sends the `D`
  text; `Uuid` sends an AMQP 1.0 UUID, which an AMQP 0.9.1 reader sees as `urn:uuid:` followed by the id.
  [RabbitMqAmqp10OutboxPublisherOptions.cs:RabbitMqAmqp10IdFormat]

Internal types, visible only to this assembly and its friend assemblies:
- `Amqp10Messages.Create` builds the native message of a stored row. [Amqp10Messages.cs:Amqp10Messages]
- `Amqp10Outcomes.Classify` maps an outcome or an exception to a result and has no side effects.
  [Amqp10Outcomes.cs:Amqp10Outcomes]
- `Amqp10WireFormat` holds the address, type name, content type, headers and envelope of one formatted type.
  [Amqp10WireFormat.cs:Amqp10WireFormat]
- A second `CreateAsync` overload takes a connect delegate and an optional send delegate. The public overload calls it, and
  tests pass delegates of their own to it.
  [RabbitMqAmqp10OutboxPublisher.cs:CreateAsync]

## Invariants
Creation and ownership:
- The publisher owns its connection, and the caller owns the topology. Nothing is declared on the broker.
  [RabbitMqAmqp10OutboxPublisher.cs:RabbitMqAmqp10OutboxPublisher]
- `Exchange` and `RoutingKey` must not be null and must not both be empty. `ContentType` must not be blank when set.
  `MaxMessageBytes` and `QueueFullRetryDelay` must not be negative. Violations throw before anything is connected, and so
  does a wire format registry that this transport cannot send. [RabbitMqAmqp10OutboxPublisher.cs:CreateAsync]
- Finish `WireFormats` registrations before creating the publisher. Creation freezes the registry; later registrations
  throw `InvalidOperationException`. A type without an entry uses the publisher's own format. With a registry, even
  those type ids must be registered in `MessageTypeHelper`. [Princz.Outbox/Interop/OutboxWireFormats.cs:Validate]
  [Princz.Outbox/Interop/OutboxWireCache.cs:TryGet]
- If the first link cannot be opened, the connection is closed and the error is thrown.
  [RabbitMqAmqp10OutboxPublisher.cs:RefusedAfterAttachAsync]
- `RoutingKeyForType` and `DeliveryDelayForType` must always give the same answer for the same type id. They can be called
  more than once when publishes race, and their results are cached for the publisher's lifetime. This is documented and not
  enforced. [RabbitMqAmqp10OutboxPublisherOptions.cs:RoutingKeyForType]
- A negative delivery delay throws `ArgumentOutOfRangeException` on every publish of its type id, before anything is sent.
  [RabbitMqAmqp10OutboxPublisher.cs:ResolveDeliveryDelay]
- Hundreds of routing keys do not fit this design. A working link stays open while the publisher lives, and the client's one
  session has 1024 link handles. This is documented and not enforced.
  [RabbitMqAmqp10OutboxPublisher.cs:RabbitMqAmqp10OutboxPublisher]

Links and connection:
- There is one sender link per routing key. The address of a wire format always has a link of its own, even when it equals
  the publisher's own address. [RabbitMqAmqp10OutboxPublisher.cs:_formatLinks]
- Only one caller opens a given link at a time. A failed open is remembered for one second, and sends in that time get the
  same result without another attempt, unless the connection is replaced first.
  [RabbitMqAmqp10OutboxPublisher.cs:RetryOpenAfter]
- RabbitMQ 4.4 ends the session shared by all links when a message exceeds the broker's size limit.
  RabbitMQ.AMQP.Client 1.6.0 cannot open a new link on that connection. The first send and the isolated retry
  can each end a session, requiring two connection replacements, often within one second. A shared publish that meets
  the ended session before the replacement is `Interrupted`; other publishes during replacement report `Outage`.
  [RabbitMqAmqp10OutboxPublisherOptions.cs:MaxMessageBytes]
- A connection is replaced by one caller at a time and at most once per second. This happens when the client reports it
  closed, or when a link open fails on an open connection without naming a fault of the link or its target.
  [RabbitMqAmqp10OutboxPublisher.cs:ReplaceConnectionAsync]
- A message sent alone replaces such an ended session at once, also within that second, and does not take another send's
  recent failure of that kind as its answer. Otherwise the dispatcher's round would end at its outage, every later round
  the same way, and an oversized row would never be dead-lettered. Only the first
  replacement of a message alone skips the limit; a second one, when the new connection opens no link either, keeps it.
  A missing target, a broker that cannot be reached and a closed connection keep the limit.
  [RabbitMqAmqp10OutboxPublisher.cs:OpenAsync]
- When the connection leaves the open state, or the publisher replaces it, each sender must be marked `ConnectionLost` before
  it is dropped. Otherwise its sends would be read as link errors, or a release as a missing destination, and not as an
  outage. [RabbitMqAmqp10OutboxPublisher.cs:ConnectionLost]
- A replacement marks the old connection retired before it lists the links. An open that finishes on a retired connection
  publishes its sender and then reads the mark, both with full fences, so either the replacement marks that sender or the
  open sees the mark. Such an open takes its sender out of the link without closing it and opens once more on the new
  connection when the replacement has put it in place, and otherwise reports an `Outage` without sending. The client
  registered that sender in the connection before its attach, so the replacement's close ends it; a close of the
  publisher's own overlapping that one can make the client's close throw before it closes the connection, which then
  leaks. A send on a sender of a retired connection is classified as an outage, except an accepted message, which stays
  `Published`. [RabbitMqAmqp10OutboxPublisher.cs:Retired] [RabbitMqAmqp10OutboxPublisher.cs:OpenAsync]
- A replacement that cannot connect leaves the old connection current and retired. RabbitMQ.AMQP.Client 1.6.0 may recover
  it by itself when its close was cut short, so the next open replaces it first whatever state it reports; until a
  replacement connects, at most once per second, a publish is an `Outage` and nothing is opened on it. A retired connection
  that reports open again is closed, because nothing else would close it. The client's close waits for its recovery to end,
  without a limit, so a replacement does not close a connection in recovery and otherwise waits for the close until the
  deadline of the publish at most. While that close still runs, a later replacement connects without waiting for it. An
  open that failed on a connection already replaced is made again on the new one.
  [RabbitMqAmqp10OutboxPublisher.cs:ReplaceConnectionAsync]
  [RabbitMqAmqp10OutboxPublisher.cs:OpenAsync] [RabbitMqAmqp10OutboxPublisher.cs:OnRetiredStateChanged]
- The close of a sender must not be awaited in the state-change handler, because the handler runs on the client's thread and
  the close would wait for that thread. [RabbitMqAmqp10OutboxPublisher.cs:OnConnectionStateChanged]

Sending, isolation and disposal:
- A token that is cancelled before the call throws and nothing is sent. A token cancelled later also throws, but the client
  continues the send and the broker may still accept the message. [RabbitMqAmqp10OutboxPublisher.cs:PublishCoreAsync]
- Content longer than `MaxMessageBytes` is `Rejected` without a send. For a MassTransit envelope the length of the envelope
  counts. [RabbitMqAmqp10OutboxPublisher.cs:TooLarge]
- When 128 sends on a link have passed their deadline without an outcome, further publishes on that link are not handed to
  the client. They are `Outage` when the link's target is the only one, and `Unavailable` with the same text when
  `RoutingKeyForType` or wire formats are set, so batches that also hold rows of other destinations go on. The rule follows
  the configured routes and not the links used so far: a publisher that has used only the hanging link may have others. A
  fresh batch with only rows of the hanging queue still publishes nothing, so the dispatcher counts it as an outage and reads
  the same rows again; `ChargeUnavailableAfter` ends that stall. Plain `Unavailable` also spares the retry lane when no
  destination answers, as long as this process also reads fresh rows. AMQP 0.9.1 uses the same rule for its refusals.
  [RabbitMqAmqp10OutboxPublisher.cs:MaxAbandonedSends]
- `PublishAloneAsync` is exclusive for the whole publisher and not only for one link.
  [RabbitMqAmqp10OutboxPublisher.cs:IsolateAsync]
- A message that is held back by an isolation until its token fires is `NotSent`.
  [RabbitMqAmqp10OutboxPublisher.cs:WaitHeldBackAsync]
- A send increments `_active` and then reads `_gated`; whoever closes the gate sets `_gated` and then reads `_active`. Both
  steps must stay full fences, or a send could be missed by an isolation or by disposal.
  [RabbitMqAmqp10OutboxPublisher.cs:_gated]
- Disposal is idempotent. It refuses new sends with `Outage`, waits for the sends in flight, closes the links, waits for a
  running connection replacement and then closes the connection. Errors are thrown together as one aggregate.
  [RabbitMqAmqp10OutboxPublisher.cs:DisposeCoreAsync]

Outcomes:
- Accepted is `Published`. Released on an open link means that no queue took the message: `Failed` (W7), with the
  format's retry delay when a wire format chose the address. For a type with `MessageTypeHelper.AllowNoSubscribers` on a
  link to a named exchange it is `Published`. A link whose exchange was deleted releases one message before its
  `amqp:not-found`, so for such a type each released message costs one management request on the connection, after which
  a detached link shows the missing exchange. When another message dropped the link meanwhile, that can no longer be read, and
  the message is `Interrupted`, alone `Unavailable`. [Amqp10Outcomes.cs:Released] [RabbitMqAmqp10OutboxPublisher.cs:LinkReplaced]
  The same holds for every other type: closing a link releases what is in flight on it, so a message released on a link that
  another message dropped is not charged. [RabbitMqAmqp10OutboxPublisher.cs:ReleasedByClose]
  [RabbitMqAmqp10OutboxPublisher.cs:RefusedAfterAttachAsync]
- `CreateAsync` refuses a type with `AllowNoSubscribers` whose address is a queue (an empty exchange, or a wire format
  that sends to a queue) with `InvalidOperationException`, before it connects. [MessageTypeHelper.cs:RefuseNoSubscribersToAQueue]
- A full queue (`maxlen`) is `Failed` with `QueueFullRetryDelay`, and an unavailable queue is `Unavailable`. Both hold
  whether or not the link is still open. [Amqp10Outcomes.cs:ReasonQueueFull]
- Other outcomes are `Outage` while the connection or the link is not open, so that no message is charged. One
  exception is an address that a wire format chose and that does not exist, was deleted or is closed to the user. Under
  an open connection it is `Failed` with the format's retry delay, also when its link cannot be opened. The AMQP 0.9.1
  publisher reports `Outage` when access to a format's exchange is refused. [Amqp10Outcomes.cs:Classify]
- The other exception is the broker's answer `amqp:link:message-size-exceeded`. It is about the message, so it follows the
  rule for link errors also when another send has closed the connection meanwhile to replace the session that this answer
  ended. As `Outage`, the large row would end the dispatcher's round before it is sent alone, and later rounds could end
  the same way. A client refusal with that code keeps the rule for refusals. [Amqp10Outcomes.cs:Classify]
- A link that cannot be opened is `Outage`, also when the broker refused only that one link. The exception is an error
  that says, under an open connection, that the target does not exist, was deleted or is closed to the user; the rules
  for such targets then apply. [RabbitMqAmqp10OutboxPublisher.cs:OpenFailed]
- A shared send whose link cannot be opened because the session has ended (the open failed under an open connection
  without naming a fault of the link or its target) was not sent and is `Interrupted`, so that the dispatcher sends it
  alone, which replaces the session at once. As `Outage` it would end the dispatcher's round within a second of each
  replacement, and the dispatcher's pause would grow with each large row. An exchange closed to the user whose attach the
  broker does not answer looks the same, so its round also spends the open of one message alone.
  [RabbitMqAmqp10OutboxPublisher.cs:PublishCoreAsync]
- A link that the publisher itself dropped after a link error still counts as open for the messages in flight on it.
  [RabbitMqAmqp10OutboxPublisher.cs:IsOpen]
- A target of the publisher's own that does not exist, was deleted or is closed to the user is `Outage` when it is the only
  target, and `Unavailable` with `DestinationMissing` when `RoutingKeyForType` or wire formats are set. [Amqp10Outcomes.cs:TargetGone]
- A link error is `Interrupted` for a message that was not sent alone, because the error cannot name its message. For a
  message sent alone it is `Failed`, or `Rejected` when the message is over the broker's size limit.
  [Amqp10Outcomes.cs:MessageSizeExceeded]
- A send that passed its deadline is not counted as in flight, so a message alone can be sent while it is still with the
  client, and a link error or an ended session reaches both. A message alone sent while such a send was on any link of the
  same connection, of any routing key or wire format, reports a link error as `Outage`: it must never be dead-lettered or
  charged for another send's error. [RabbitMqAmqp10OutboxPublisher.cs:AbandonedOn]
- A send that throws because another message's link error closed its sender is `Interrupted` too, unless it was sent alone:
  the error is not its own, and the broker is not down. [RabbitMqAmqp10OutboxPublisher.cs:Thrown]
- A send that the client itself refused was never sent, so it is `Interrupted`, or `Unavailable` when sent alone. The code
  recognises it by an error without an exception. [Amqp10Outcomes.cs:Refused]
- The client refuses a send on a link whose session a message on another link ended, and goes on reporting that link
  open. A message alone that the client refused on a sender opened before it is therefore sent once more, on a new link,
  before the refusal counts; otherwise a healthy row would be `Unavailable`, which the dispatcher charges when another row
  was published. [RabbitMqAmqp10OutboxPublisher.cs:PublishCoreAsync]
- With a wire format registry, a row whose type id is not registered in `MessageTypeHelper` is `UnknownType`. A row of a
  formatted type is `Rejected` when it is not stored as JSON without an encoding, or when the format uses the MassTransit
  envelope and the JSON is not an object. None of these rows is sent. [RabbitMqAmqp10OutboxPublisher.cs:_wires]
- In an answer from the broker, `amqp:internal-error` and every `amqp:connection:` code are `Outage`. Any other rejection on
  an open link is `Failed` with the broker's code and description. [Amqp10Outcomes.cs:ConnectionPrefix]
- An exception from the client that is not a cancellation is `Outage` when it is `AmqpNotOpenException` or when the
  connection or the link is not open. Otherwise it is `Failed`. [Amqp10Outcomes.cs:AmqpNotOpenException]

Message shape and memory:
- The body is a slice of the batch's memory and is not copied when an array backs it. This is safe only because the client
  encodes the whole message before its publish call returns. The code comment verifies this for RabbitMQ.AMQP.Client 1.6.0
  and AMQPNetLite 2.5.5. [Amqp10Messages.cs:Body]
- The header, the annotations of a type and the content type symbols are shared between messages, so nothing may write to
  them after creation. A message with a delivery time must get annotations of its own. [Amqp10Messages.cs:s_annotations]
- Every message is durable and carries the message id (the outside id, else the row id), `content-type`, the subject and the annotation `x-basic-type`.
  The subject and the annotation hold the type id as text, unless the wire format names a type. A wire format
  can also set its own content type. `content-encoding`,
  `correlation-id` and the application property `traceparent` are set only when the row has them. The headers of a wire
  format that have a value are sent as application properties. [Amqp10Messages.cs:Create]
- `creation-time` comes from the row id through Unix millisecond 253402300799999 inclusive. Starting at
  253402300800000 the publisher omits the property and still builds the message. Compute the limit in whole
  milliseconds: `TotalMilliseconds` rounds up at this boundary. [Amqp10Messages.cs:MaxUnixMilliseconds]
- `Uuid` ids apply only to rows without a wire format. A formatted row always sends text ids.
  [Amqp10Messages.cs:SetMessageId]
- The delivery time must be sent as a `long` in Unix milliseconds, because the broker ignores an AMQP timestamp there.
  [Amqp10Messages.cs:DeliveryTime]
- A delivery delay counts from the publish and not from the enqueue. It needs a quorum queue on RabbitMQ 4.4 or later, and a
  classic queue delivers the message at once. This is documented and not enforced.
  [RabbitMqAmqp10OutboxPublisherOptions.cs:DeliveryDelayForType]

## Side Effects
- Creation opens an AMQP 1.0 connection, and a replacement opens another one later.
  [RabbitMqAmqp10OutboxPublisher.cs:AmqpConnection]
- Creation opens the sender link of `RoutingKey`. The first send to any other target opens a link to its queue or exchange,
  and the next send after a link was dropped opens a new one. [RabbitMqAmqp10OutboxPublisher.cs:OpenAsync]
- Creation with a `WireFormats` registry freezes that registry. [Princz.Outbox/Interop/OutboxWireFormats.cs:Validate]
- Creation sends one management request for a queue named `princz-outbox-link-check`. Its answer is ignored; it only makes
  sure that an early detach from the broker has been read. [RabbitMqAmqp10OutboxPublisher.cs:OrderingProbeQueue]
- The publisher subscribes to the connection's `ChangeState` event, and unsubscribes when the publisher is disposed. When
  the connection is replaced, the old one keeps only a handler that closes it again if the client recovers it.
  [RabbitMqAmqp10OutboxPublisher.cs:ChangeState]
- Dropped senders are closed in the background and errors from that are ignored.
  [RabbitMqAmqp10OutboxPublisher.cs:CloseQuietlyAsync]
- A send that passed its deadline keeps a continuation that observes its fault and releases its place in the limit of 128.
  [RabbitMqAmqp10OutboxPublisher.cs:ContinueWith]
- An envelope body uses a buffer from the shared array pool, which is returned when the send call returns.
  [RabbitMqAmqp10OutboxPublisher.cs:ArrayPool]
- The annotations per type name and the content type symbols are cached for the whole process and are never evicted.
  [Amqp10Messages.cs:s_symbols]
- The publisher caches its links and delivery delays for its lifetime. [RabbitMqAmqp10OutboxPublisher.cs:_deliveryDelays]
- Creation reads the client's private field `_senderLink` through reflection. Without that field the check of the first link
  is skipped. [RabbitMqAmqp10OutboxPublisher.cs:NativeSenderLink]
- This directory runs no SQL and writes no logs or metrics. Failures are visible only in the returned results and in
  exceptions. [RabbitMqAmqp10OutboxPublisher.cs:OutboxPublishResult]

## Verification
The library has one test project, and it needs Docker (Testcontainers). Run from the repository root:
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- All AMQP 1.0 tests:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqAmqp10|FullyQualifiedName~Amqp10MessagesTests|FullyQualifiedName~Amqp10OutcomesTests"`
- Message building and outcome mapping only:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~Amqp10MessagesTests|FullyQualifiedName~Amqp10OutcomesTests"`
