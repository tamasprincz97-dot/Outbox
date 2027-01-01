# RabbitMQ publisher (AMQP 0.9.1)

## Overview
This directory holds the direct RabbitMQ publisher of the outbox. The dispatcher in `Princz.Outbox` reads stored rows and
hands them to `RabbitMqOutboxPublisher`, which sends the stored bytes unchanged, or wrapped in a MassTransit envelope when a
wire format asks for one. It reports one `OutboxPublishResult` per message, based on the broker's confirm. The namespace is
`Princz.Outbox.Transport.RabbitMq`.

The work is split over these files. `RabbitMqOutboxPublisher.cs` spreads sends over a fixed set of channels, replaces closed
channels and classifies failures. `RabbitMqConfirmedChannel.cs` wraps one channel and tracks confirms itself, with reusable
waiters in place of the client's per-message tracking. `RabbitMqWireFormat.cs` holds the resolved MassTransit or Wolverine format
of one message type. `RabbitMqOutboxServiceCollectionExtensions.cs` registers a publisher that makes its own connection on the
first publish, through `RabbitMqConnectingPublisher`. `RabbitMqIsolatingOutboxPublisher.cs` holds the publisher that tells a
destination that hangs from a broker that is down, for `OutboxOptions.DestinationTimeout`. `RabbitMqMassTransitTopology.cs` is the
optional step that declares MassTransit 8's publish topology for given message types. A message that closes a channel also
interrupts the others in flight on it, so the dispatcher republishes each interrupted message alone to find out which one is at
fault.

## Interface
Public types:
- `RabbitMqOutboxPublisherOptions` holds the destination (`Exchange` and `RoutingKey`, both empty by default, and the
  optional `RoutingKeyForType`), the content type settings (`ContentType`, `Serializer`), `ChannelCount` (default 4),
  `MissingExchangeRetryDelay` (default 5 seconds) and the optional `WireFormats` registry.
  [RabbitMqOutboxPublisher.cs:RabbitMqOutboxPublisherOptions]
- `RabbitMqOutboxPublisherOptions.ZeroCopyBody` is marked `[Obsolete]` and is off by default. It sends each body from the
  batch's own memory when the message carries a `ContentLease`, and copies it otherwise.
  [RabbitMqOutboxPublisher.cs:ZeroCopyBody]
- `RabbitMqOutboxPublisher` is sealed and implements `IOutboxBatchPublisher`, `IAsyncDisposable` and
  `IOutboxWireFormatsPublisher`. [RabbitMqOutboxPublisher.cs:RabbitMqOutboxPublisher]
- `CreateAsync(IConnection, RabbitMqOutboxPublisherOptions, CancellationToken)` is the only way to get a publisher. It
  validates the options and opens all channels. [RabbitMqOutboxPublisher.cs:CreateAsync]
- `PublishAsync(OutboxStoredMessage, CancellationToken)` sends one message and completes with its outcome.
  [RabbitMqOutboxPublisher.cs:PublishAsync]
- `PublishBatchAsync(IReadOnlyList<OutboxStoredMessage>, Memory<OutboxPublishResult>, int maxInFlight, CancellationToken)`
  sends a batch and writes each result at the index of its message. [RabbitMqOutboxPublisher.cs:PublishBatchAsync]
- `PublishAloneAsync(OutboxStoredMessage, CancellationToken)` sends one message while every other send of the publisher is
  held back. [RabbitMqOutboxPublisher.cs:PublishAloneAsync]
- `DisposeAsync()` waits for the sends in flight and then closes the publisher's channels.
  [RabbitMqOutboxPublisher.cs:DisposeAsync]
- `RabbitMqOutboxServiceCollectionExtensions.AddRabbitMqOutboxPublisher(IServiceCollection, Func<IServiceProvider,
  CancellationToken, Task<IConnection>> connect, Action<RabbitMqOutboxPublisherOptions> configure)` registers a singleton
  `IOutboxPublisher` that calls `connect` and `CreateAsync` on its first publish. It does nothing when an
  `IOutboxPublisher` is already registered. [RabbitMqOutboxServiceCollectionExtensions.cs:AddRabbitMqOutboxPublisher]
- `RabbitMqMassTransitTopology.DeclareAsync(IConnection, IEnumerable<Type>, CancellationToken)` declares, on one channel,
  a durable fanout exchange for each type and for each base class and interface that MassTransit counts, plus a binding
  with an empty routing key from the type's exchange straight to each of those. It returns the declared items, one line
  each. [RabbitMqMassTransitTopology.cs:DeclareAsync]

Internal types, visible only to this assembly and its friend assemblies:
- `RabbitMqConfirmedChannel` is one channel with its own confirm tracking. A batch uses `SendLock`, `Arm`, `PublishAsync` and
  `Disarm`; a single send uses `TrySend` or `SendAsync`. [RabbitMqConfirmedChannel.cs:RabbitMqConfirmedChannel]
- `RabbitMqConfirmedChannel.ConfirmWaiter` is the reusable object that a sender awaits for one confirm.
  [RabbitMqConfirmedChannel.cs:ConfirmWaiter]
- `RabbitMqWireFormat` holds the exchange, routing key, type name, content type, envelope, headers and retry delay of one
  formatted type. It does not change after construction. [RabbitMqWireFormat.cs:RabbitMqWireFormat]
- `RabbitMqConnectingPublisher` is the publisher that registration creates. It implements the same three interfaces as
  `RabbitMqOutboxPublisher`, and `IOutboxIsolatingPublisher`, and passes every call on to the publisher it made, once that exists.
  [RabbitMqOutboxServiceCollectionExtensions.cs:RabbitMqConnectingPublisher]
- `RabbitMqFormatDestinationException` reports a channel closed by a 404 while a message for a format's exchange was in
  flight. `OwnMessage` is true when that was the only message in flight.
  [RabbitMqWireFormat.cs:RabbitMqFormatDestinationException]

## Invariants
Creation and ownership:
- `RabbitMqMassTransitTopology` only declares and binds; it never deletes. A type with `[ExcludeFromTopology]` (found by the
  attribute's full name, so the package does not reference MassTransit) gets no exchange and no binding, and the other
  types of the hierarchy still do. When the broker refuses a declaration it stops, keeps what it declared, and throws
  `InvalidOperationException` with the broker's reply, the items declared before and all exchange names of the step.
  [RabbitMqMassTransitTopology.cs:Plan]
- The caller of `CreateAsync` owns the connection and the topology. The publisher never closes that connection and declares
  no exchange, queue or binding. [RabbitMqOutboxPublisher.cs:CreateAsync]
- `ChannelCount` must be between 1 and 64. [RabbitMqOutboxPublisher.cs:MaxChannelCount]
- `Exchange` and `RoutingKey` must not be null, `ContentType` must not be blank when set, and `MissingExchangeRetryDelay`
  must be positive. A violation throws before any channel is opened, and so does a wire format registry that this transport
  cannot send. `CreateAsync` and the registration make the same checks; the registration checks the options when it is
  called and the registry when the publisher is first resolved. [RabbitMqOutboxPublisher.cs:Validate]
- Finish `WireFormats` registrations before creating the publisher. Creation freezes the registry; later registrations
  throw `InvalidOperationException`. A type without an entry uses the publisher's own format. With a registry, even
  those type ids must be registered in `MessageTypeHelper`. [Princz.Outbox/Interop/OutboxWireFormats.cs:Validate]
  [Princz.Outbox/Interop/OutboxWireCache.cs:TryGet]
- If a channel fails to open during creation, the channels that were already opened are disposed and the error is thrown.
  [RabbitMqOutboxPublisher.cs:CreateAsync]
- `RoutingKeyForType` must always return the same key for the same type id. It can be called more than once when publishes
  race, and the result is cached for the publisher's lifetime. This is documented and not enforced.
  [RabbitMqOutboxPublisher.cs:RoutingKeyForType]
- A routing key over 255 UTF-8 bytes fails every publish of its type. The options do not check the length.
  [RabbitMqOutboxPublisher.cs:RoutingKeyForType]

Isolation of destinations (`RabbitMqIsolatingOutboxPublisher`, only with `OutboxOptions.DestinationTimeout`):
- It owns a main connection and, once needed, a side connection with one channel for each destination. Probes, messages sent alone
  and suspects go over the side. A suspect is a destination that had messages on a replaced path; it returns to the main
  connection after one answer. [RabbitMqIsolatingOutboxPublisher.cs:SendOnSideAsync]
- One watch looks for sends past their limit every 50 ms and sleeps when nothing is in flight, so a send costs no timer.
  [RabbitMqIsolatingOutboxPublisher.cs:WatchAsync]
- The questions for an overdue send: `BasicQos` on its channel, `BasicQos` on a channel without messages, a message to a queue that
  does not exist on a new connection. The first answer decides: no answer from the destination; a held channel; a connection that
  stands still. Without any answer, and while the broker blocks the connection, it is an outage.
  [RabbitMqIsolatingOutboxPublisher.cs:JudgeAsync]
- No channel takes a message while 31 have no answer: RabbitMQ stops reading a connection past 32 for one queue on one channel.
  [RabbitMqConfirmedChannel.cs:MaxUnanswered]
- A replaced channel stays open until its messages are answered, because the broker does not answer its close either. At the fifth
  one the connection is replaced, at most once in 5 seconds. [RabbitMqIsolatingOutboxPublisher.cs:TryHold]
- `RabbitMqConnectingPublisher` hands its publisher and connection over at the first send with a limit. From then on `connect` is
  called again and must return a new connection. [RabbitMqOutboxServiceCollectionExtensions.cs:PublishIsolatingAsync]
- Logged as a Warning: a replaced path (event id 3) and a connection that could not be opened (event id 4).
  [RabbitMqIsolatingOutboxPublisher.cs:Report]

Connecting on the first publish (`RabbitMqConnectingPublisher`):
- One attempt at a time: every publish that finds no publisher waits for the same attempt, each until its own token ends.
  The attempt has its own token, canceled only by disposal, so it outlives the publish that started it. Once it has
  outlived one caller's token, later publishes get that deadline's outage at once until it ends. It runs without the
  execution context of the publish that started it.
  [RabbitMqOutboxServiceCollectionExtensions.cs:ConnectAsync]
- Until the publisher exists, every message is `Outage` with the text `RabbitMQ is not connected: ` and the description of
  the attempt's exception or of the deadline. After disposal the text is `The publisher is disposed.` Never a success, an
  exception or a per-message failure, even when a logger throws. A batch writes that result for every message.
  [RabbitMqOutboxServiceCollectionExtensions.cs:AttemptAsync]
- A failed attempt answers every publish within the next second without a new attempt. A null connection, a synchronous
  throw from `connect` and a failure to open the channels are failures; the connection of the last is disposed.
  [RabbitMqOutboxServiceCollectionExtensions.cs:FailureHoldMs]
- After the first success `connect` is never called again: the publisher, and the client's own recovery, handle every later
  drop. [RabbitMqOutboxServiceCollectionExtensions.cs:_publisher]
- Once the publisher exists, a call costs one volatile read and allocates nothing more. A test checks the allocation.
  [Princz.Outbox.Test/TestCases/RabbitMqConnectOnFirstUseTests.cs:WarmWindowDispatch_ThroughTheWrapper_AllocatesOnlyTheMessageIdPerMessage]
- It owns the connection that `connect` returns, but never sees one that `connect` opened and then threw; that one is
  `connect`'s to dispose. Disposal cancels and awaits a running attempt without a limit, disposes the publisher and then
  the connection, also when the publisher's disposal throws, and a connection that arrives after disposal began is
  disposed without opening a channel.
  [RabbitMqOutboxServiceCollectionExtensions.cs:DisposeCoreAsync]

Outcomes:
- A cancellation is never classified. A single publish throws `OperationCanceledException`, while a batch reports
  `Unavailable` for each message whose send or confirm wait was cancelled. [RabbitMqOutboxPublisher.cs:TryClassify]
- Any other failure while the connection is not open is `Outage`, so that no message is charged for it.
  [RabbitMqOutboxPublisher.cs:TryClassify]
- On an open connection, a channel closed with 404 or 403 is `Outage`, because the publisher's own exchange is fixed and no
  message can be sent. Any other channel close is `Interrupted`. A 403 is `Outage` also when the refused exchange is one that
  a wire format chose; the rules below cover a 404 with wire formats. [RabbitMqOutboxPublisher.cs:AccessRefused]
- A broker nack is `Failed`. A message that the broker returned because no queue took it is `Failed` too (W7): the
  broker answered, so it is charged and a dead letter after its last retry, with one routing key, with
  `RoutingKeyForType` and with wire formats alike. [RabbitMqOutboxPublisher.cs:PublishReturnException]
- A type with `MessageTypeHelper.AllowNoSubscribers` is sent without the `mandatory` flag when its exchange is named, so
  the broker never returns it and a message that no queue takes is `Published`. To the default exchange (a queue) the flag
  stays, and `CreateAsync` and the registration's publisher refuse such a type with `InvalidOperationException`, because
  RabbitMQ confirms a message to a queue that does not exist. A missing exchange is still a 404.
  [RabbitMqConfirmedChannel.cs:PublishAsync] [RabbitMqOutboxPublisher.cs:WireCache]
- A message that names a queue goes through the default exchange with the queue as routing key, always `mandatory`, with the
  body, type and headers that the format of its type gives. When the broker returns it, the result is `MissingDestination` and not
  `Failed`, because the queue can come later. A name that `OutboxQueues` does not know is `UnknownType`.
  [RabbitMqOutboxPublisher.cs:TryWire] [RabbitMqWireFormat.cs:Missing]
- A destination that a wire format chose and that does not exist, or that has nothing bound to it, is the message's own
  failure. It is `Failed`, with the format's retry delay if it has one, when the broker returned the message, or when a 404
  closed the channel while this message was the only one in flight or was sent alone. [RabbitMqWireFormat.cs:Missing]
- When other messages were in flight during such a 404, each of them is `Interrupted` and must be republished alone.
  [RabbitMqOutboxPublisher.cs:RabbitMqFormatDestinationException]
- With a wire format registry, a send on a channel that a 404 has already closed is `Interrupted` when the close has not been
  handled yet, or when a message for a format's exchange was in flight at the close. Otherwise it is `Outage`.
  [RabbitMqConfirmedChannel.cs:_closedByFormat]
- With a wire format registry, a row whose type id is not registered in `MessageTypeHelper` is `UnknownType`. A row of a
  formatted type is `Rejected` when it is not stored as JSON without an encoding, or when the format uses the MassTransit
  envelope and the JSON is not an object. None of these rows is sent. [RabbitMqOutboxPublisher.cs:TryWire]
- While a format's exchange is marked missing, a publish returns `Failed` without a send and still spends an attempt.
  Match `MissingExchangeRetryDelay` to the first `OutboxOptions.RetryIntervals` entry (both default to 5 seconds) so
  the retry probes the exchange rather than failing from the cached mark. This is not enforced. A confirmed send
  clears the mark. [RabbitMqOutboxPublisher.cs:_missingUntil] [RabbitMqOutboxPublisher.cs:MissingExchangeRetryDelay]
- A failure that the publisher cannot classify on an open connection is thrown by a single publish and reported as `Failed`
  by a batch. [RabbitMqOutboxPublisher.cs:TryClassify]
- While the broker blocks publishing on the connection (a memory or disk alarm, announced with `connection.blocked`), a
  single publish, a lone republish and a whole batch return `Outage` at once and send nothing. The text is "RabbitMQ blocks
  publishing on this connection: " and the broker's reason, made once per blocked period. A message that its wire format
  keeps from being sent still gets its own outcome on the single paths. The block ends with the broker's unblocked notice
  or a shutdown of the connection. Messages already in flight keep waiting for their confirmations; one whose wait the
  caller's token ends while the connection is blocked is the same `Outage`, so it is not charged, but its batch holds its
  transaction until the deadline. A disposed publisher answers as disposed. [RabbitMqOutboxPublisher.cs:IsBlocked]
  [RabbitMqOutboxPublisher.cs:TryClassify]
- A connection that was already blocked before the publisher was created is noticed only at the broker's next notice; until
  then its publishes wait for the dispatcher's deadline. [RabbitMqOutboxPublisher.cs:_onBlocked]
- A channel that cannot be replaced gives `Outage` with "A RabbitMQ channel could not be opened. " and the type and message
  of the error that prevented it. [RabbitMqOutboxPublisher.cs:OpenFailure]
- Each channel counts, for each exchange and routing key, the messages the broker has not answered yet, and among them those
  whose sender stopped waiting (its token ended). Once a destination has such a message, a new send to it on that channel is
  refused while it has 31 unanswered messages or while the channel holds 16 such messages over all destinations. RabbitMQ
  stops reading the whole connection past 32 unanswered messages for one quorum queue on one channel
  (`quorum_commands_soft_limit`). A refused message is not sent and takes no sequence number. It is plain `Unavailable`,
  also with `RoutingKeyForType` or wire formats, and a batch goes on with its other messages. While the connection is down
  the refusal is an `Outage`, and the batch sends nothing more, as at any other outage. So when no destination
  answers, the dispatcher sees an outage, and the retry lane spends no attempts as long as this process also reads fresh
  rows. The cost: a fresh batch with only refused
  rows is an outage too, and the fresh lane waits on them until `ChargeUnavailableAfter` ends it. A
  destination without such a message is never refused, however many are in flight. A late answer lowers the counts and
  the destination comes back. A new channel starts at zero. [RabbitMqConfirmedChannel.cs:MaxUnanswered]
  [RabbitMqConfirmedChannel.cs:MaxAbandoned]
- The counts only see messages that passed their deadline, so they do not hold back the first ones. More than 32 sent at
  once to a queue that hangs, before any has passed its deadline, still stop the connection. Two routing keys to one queue
  each have their own limit of 31; the limit of 16 for the channel is shared.
- A destination is an exchange and routing key, not a queue: the publisher does not know the bindings. A key without a
  message past its deadline is never refused, so several keys (or exchanges) bound to one queue that hangs can together
  pass 32 unanswered: 16 past their deadline on one key, a window of 16 on a second key, then one more on a third. On three
  RabbitMQ 4.4 nodes, three keys with 16 messages each to a quorum queue without a majority stopped the connection about
  3 s later: the healthy queue on the same connection got 298 messages, then none until the majority was back (with one
  key, 41,313 in 30 s). So the isolation holds for a queue reached through one exchange and routing key. Types that go to
  one quorum queue can be given one routing key through `RoutingKeyForType`, so they count as one destination; a wire
  format that names its own exchange per type cannot. [RabbitMqConfirmedChannel.cs:_destinations]
- On a new channel the first message to a quorum
  queue without a majority holds back all confirms of that channel for about 65 s, until the broker rejects it; the counts
  do not prevent that. [RabbitMqConfirmedChannel.cs:_destinations]

Batches:
- `results` must be at least as long as `messages`, and `maxInFlight` must be positive. Violations throw, and so does a token
  that is already cancelled. [RabbitMqOutboxPublisher.cs:PublishBatchAsync]
- A batch uses one channel at a time and keeps at most `maxInFlight` messages unconfirmed.
  [RabbitMqOutboxPublisher.cs:SendBatchAsync]
- A closed channel is replaced only after everything sent on it has been settled. A second closed channel with no message
  sent in between ends the batch, which prevents an endless replacement loop. [RabbitMqOutboxPublisher.cs:replacedAt]
- Messages that were not sent keep the result that the caller put into `results`, so the caller must fill it with a
  meaningful initial value; the dispatcher uses `NotSent`. There are two exceptions. A blocked connection, a replacement
  channel that cannot be opened and a disposed publisher write `Outage`, and a message that its wire format keeps from
  being sent gets `UnknownType`, `Rejected` or `Failed`. [RabbitMqOutboxPublisher.cs:SendRunAsync]

Isolation and disposal:
- `PublishAloneAsync` is exclusive for the whole publisher. It waits for all sends in flight, and new sends wait until it
  ends. [RabbitMqOutboxPublisher.cs:_isolation]
- A single message that is held back by an isolation until its token fires is `NotSent`. A batch leaves its results
  untouched in that case. [RabbitMqOutboxPublisher.cs:WaitHeldBackAsync]
- A sender increments `_active` and then reads `_gated`; whoever closes the gate sets `_gated` and then reads `_active`. Both
  steps must stay full fences, or a send could be missed by an isolation or by disposal.
  [RabbitMqOutboxPublisher.cs:_gated]
- Every successful `TryEnter` must be matched by exactly one `Leave`. [RabbitMqOutboxPublisher.cs:TryEnter]
- Disposal is idempotent. After it nothing is sent and publishes return `Outage`. With a wire format registry, a single
  or isolated publish of a message that its format keeps from being sent still returns `UnknownType`, `Rejected` or
  `Failed`. A token that is already cancelled still cancels the call. Errors from closing the channels are thrown
  together as one aggregate. [RabbitMqOutboxPublisher.cs:DisposeCoreAsync]

Confirm tracking:
- The sequence number must be read and the message published under one hold of the channel's send lock. Every path that takes
  the lock must release it exactly once. [RabbitMqConfirmedChannel.cs:_send]
- An armed waiter must be awaited exactly once or, when the send failed, passed to `Disarm`. This is documented and not
  enforced. [RabbitMqConfirmedChannel.cs:Disarm]
- Callers must await the value returned by `PublishAsync` exactly once, because that returns the waiter to its pool.
  [RabbitMqOutboxPublisher.cs:PublishAsync]
- A waiter is reused only when the sender, the channel and any running completion have all released their share. Otherwise a
  late confirm could reach a new message. [RabbitMqConfirmedChannel.cs:WaiterAndChannel]
- A waiter's result is decided once, and the first caller wins. [RabbitMqConfirmedChannel.cs:TrySet]
- A waiter counts as abandoned only when its cancellation decided its result while the channel still holds it. Taking it out
  of the pending ring or the side map (ack, nack or a failed send) lowers its destination's counts; a closed channel keeps
  stale counts, because nothing is sent on it again. [RabbitMqConfirmedChannel.cs:Abandon] [RabbitMqConfirmedChannel.cs:TryRemove]
- When a new sequence number meets the ring slot of an abandoned waiter, that waiter moves to a side map by sequence number
  and the ring does not grow; a slot held by a waiter still waited for grows the ring. A waiter is set aside only once its
  deadline has passed, so the ring grows at most by the sequence numbers sent within one publish deadline and then stops,
  however long the destination stays silent; it never shrinks. Acks, nacks, multiple acks, returns and
  shutdown also look in the side map, and a lookup always checks the waiter's own sequence number, so a late answer brings
  the destination back and never settles another message. [RabbitMqConfirmedChannel.cs:Arm] [RabbitMqConfirmedChannel.cs:_late]
- A channel that has shut down never counts as open again, even when connection recovery reopens it, because its sequence
  numbers then restart from 1. [RabbitMqConfirmedChannel.cs:IsOpen]
- A multiple ack or nack settles every pending sequence number up to its tag. Over a range longer than the ring it visits
  the waiters in the ring and the side map instead of every number. [RabbitMqConfirmedChannel.cs:Settle]
- `basic.return` must arrive before the ack. A message with an outside id carries its publish number in the header
  `MT-Outbox-Seq`, written last, because outside ids can repeat. The return handler marks the waiter with that number only
  when its wire id is equal too; otherwise it looks for a waiter without an outside id whose row id equals `message-id`.
  The number alone never decides, because a header can be an old copy, and a header that is not a `long` is no number.
  A return that fits no waiter is counted in `outbox.unmatched_returns` and logged. When its number names a waiting message
  with an outside id, that message becomes `Unavailable`, never `Published`. The handler must not throw: the client would
  swallow it and the ack would publish the message. Preserve `message-id` in every wire format. A return marks only a waiter still waited
  for: a retry shares its row id with an earlier try that passed its deadline unanswered, and marking that try would leave
  the retry `Published` and lose the event. [RabbitMqConfirmedChannel.cs:OnReturnAsync]

Message shape and memory:
- Every message is persistent, and mandatory unless its type has `AllowNoSubscribers` on a named exchange. It carries the outside id, else the row id, in `D` format as message id, `type`, `content-type`,
  and the time from the row id in seconds. `type` is the type id as text, unless the wire format names a type.
  `content-encoding`, the correlation id and the `traceparent` header are set only when the row has them. A wire format
  can set its own content type and adds its headers. [RabbitMqConfirmedChannel.cs:Properties]
- With zero-copy on, the client owns the retained lease from the publish call on, even when that call throws. The lease must
  therefore be taken last. A MassTransit envelope is always copied. [RabbitMqConfirmedChannel.cs:ContentLease]

## Side Effects
- Creation opens `ChannelCount` channels on the caller's connection, with publisher confirmations on.
  [RabbitMqOutboxPublisher.cs:CreateChannelAsync]
- Each send calls `BasicPublishAsync` on the broker. [RabbitMqConfirmedChannel.cs:BasicPublishAsync]
- A closed channel is aborted and a new one is opened, by one caller at a time for each slot. If that fails, the slot stays
  empty and the next send tries again. [RabbitMqOutboxPublisher.cs:ReplaceClosedChannelAsync]
- Each channel wrapper subscribes to the ack, nack, return and shutdown events of its channel and never unsubscribes.
  [RabbitMqConfirmedChannel.cs:ChannelShutdownAsync]
- The publisher subscribes to the blocked, unblocked and shutdown events of the caller's connection and unsubscribes when it
  is disposed. An error from a connection that the caller has already disposed is ignored there.
  [RabbitMqOutboxPublisher.cs:DisposeCoreAsync]
- Each settled waiter is queued to the thread pool, and the awaiting code may continue on that thread.
  [RabbitMqConfirmedChannel.cs:UnsafeQueueUserWorkItem]
- Each channel holds a lock over its pending ring and free stack, and a send semaphore that is deliberately never disposed.
  [RabbitMqConfirmedChannel.cs:_gate]
- Each channel keeps its waiters, with their properties and envelope buffers, for reuse. The pending ring and the envelope
  buffers grow and never shrink. The side map holds only abandoned sends the broker has not answered yet.
  [RabbitMqConfirmedChannel.cs:_free]
- Each channel keeps one entry with counts for every exchange and routing key it has sent to, for its lifetime.
  [RabbitMqConfirmedChannel.cs:_destinations]
- A batch rents its waiter array from the shared array pool and returns it cleared. [RabbitMqOutboxPublisher.cs:ArrayPool]
- With `RoutingKeyForType` set, the publisher caches one routing key per type id for its lifetime.
  [RabbitMqOutboxPublisher.cs:_routingKeys]
- Creation with a `WireFormats` registry freezes that registry. [Princz.Outbox/Interop/OutboxWireFormats.cs:Validate]
- `RabbitMqOutboxPublisher` runs no SQL. Failures are visible in the returned results and in exceptions, except
  a return that fits no message: it is counted, and logged (event id 2) when the registration made the publisher. [RabbitMqOutboxPublisher.cs:OutboxErrorText]
- `RabbitMqConnectingPublisher` calls the host's `connect` function, which opens a connection and may declare topology. It
  logs one Warning (event id 1, `RabbitMqNotConnected`, category `RabbitMqOutboxPublisher`) for a failed attempt whose text
  or innermost exception type differs from the last one logged, with the exception; the result text stays the same.
  [RabbitMqOutboxServiceCollectionExtensions.cs:LogNotConnected]

## Verification
The library has one test project, and it needs Docker (Testcontainers). Run from the repository root:
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Publisher tests only:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqOutboxPublisherTests|FullyQualifiedName~RabbitMqBatchPublishTests|FullyQualifiedName~RabbitMqPublisherFastPathTests|FullyQualifiedName~SharedChannelDispatchTests|FullyQualifiedName~BrokerOutageTests|FullyQualifiedName~RabbitMqStalledDestination|FullyQualifiedName~RabbitMqConfirmRingTests"`
- Connecting on the first publish only:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqConnectOnFirstUse"`
- Isolation of destinations only (a scripted broker, then three nodes with a quorum queue without a majority):
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqIsolati"`
- MassTransit topology step only (names against MassTransit's formatter; on a broker with its management interface:
  the same topology as the native publisher, an interface consumer, an exchange with other settings, a user without
  the configure right):
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqMassTransitTopology"`
- Wire format and zero-copy tests only:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqWireFormat|FullyQualifiedName~RabbitMqZeroCopy|FullyQualifiedName~RabbitMqClientBodyOwnerTests"`
