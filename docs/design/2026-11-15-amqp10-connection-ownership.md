# ADR-1: Who owns the AMQP 1.0 connection of `RabbitMqAmqp10OutboxPublisher`

**Status:** Accepted (Option B, 2026-11-25). Implemented with finding 2 below; finding 1 is not needed, because replacing
the connection discards what it would have cleared. The `IConnection` overload is removed.
**Date:** 2026-11-15
**Deciders:** the owner
**Related:** the AMQP 1.0 publisher's original decision 2, "the caller owns the connection".

## Context

The plan decided that the caller owns the `RabbitMQ.AMQP.Client.IConnection`, as with the AMQP 0.9.1 publisher, and the
publisher opens and closes sender links only. Two facts found while implementing it make that decision cost more than it
does for AMQP 0.9.1:

1. **The client keeps one session per connection and never replaces a dead one.** `AmqpConnection` creates its
   publisher-and-consumer session manager with one session per connection
   (`new AmqpSessionManagement(this, 1)`, `Impl/AmqpConnection.cs` line 416, client 1.4.1).
   `AmqpSessionManagement.GetOrCreateSessionAsync` hands out the first session in its bag once the bag holds one, and the
   bag is emptied only by `ClearSessions`, which a reconnect calls. A session the broker ended stays in the bag, so every
   later link open on that connection fails while the connection reports `Open`. Read from the client's source; the
   broker side was seen in the test
   `AnOversizedMessage_WithNoLocalLimit_EndsTheSession_AndEveryLaterPublishOnTheConnectionIsAnOutage`.
2. **RabbitMQ 4.4 ends the session, not the link, for a message over `max_message_size`.** Other session-level errors
   would do the same; none other was produced.

What the current code does about it: `MaxMessageBytes` defaults to 16 MiB less 64 KiB, so the one known trigger is
dead-lettered before it is sent. If a session dies anyway (a broker with a smaller limit and the default option, or a
cause not yet seen), every publish is an `Outage` with no end, nothing signals the state to the host, and the host's
consumers on the same connection lose their session with it.

For comparison: an AMQP 0.9.1 channel that the broker closes costs that channel only, and `RabbitMqOutboxPublisher`
replaces it on the caller's connection, so caller ownership costs nothing there. `KafkaOutboxPublisher` owns its producer,
built from a copy of the caller's `ProducerConfig`, and replaces it after a fatal error. `NatsOutboxPublisher` uses the
caller's connection.

## Decision

Proposed: **Option B**, the publisher owns its connection, built from the caller's `ConnectionSettings`. The owner decides.

## Options considered

### Option A: keep the caller-owned connection (what exists)

| Dimension | Assessment |
|-----------|------------|
| Complexity | Low: no change |
| Cost | None now; an unbounded outage when a session dies |
| Operability | Poor in that case: no signal, and the host's consumers on the connection fail with it |
| Consistency | Same shape as the AMQP 0.9.1 and NATS publishers |

**Pros:** no work; the host shares one connection between publishing and consuming; recovery, affinity, OAuth2 refresh and
metrics stay the host's settings.
**Cons:** a dead session needs the host to notice an outage that never ends and rebuild both the connection and the
publisher; nothing in the library tells it to.

### Option B: the publisher owns its connection, from the caller's `ConnectionSettings`

`CreateAsync(ConnectionSettings settings, options, ct)` opens the connection; the publisher closes it on dispose. When a
link open fails under an open connection with an error that is not a missing target, the publisher closes and replaces
its connection, at most once per `RetryOpenAfter`, the way the Kafka publisher replaces a fatal producer.

| Dimension | Assessment |
|-----------|------------|
| Complexity | Medium: connection create, replace and dispose, and tests for each (about one day) |
| Cost | One more AMQP connection per publisher; a breaking change of `CreateAsync` (allowed, goes in the release notes) |
| Operability | A dead session costs one replacement and the messages in flight on it, and touches no consumer of the host |
| Consistency | Same shape as the Kafka publisher |

**Pros:** the failure stays inside the publisher and ends by itself; the settings object keeps recovery, affinity, OAuth2
and metrics in the host's hands; the publisher's links no longer share the 1024 link handles of a connection with the
host's consumers (the `ponytail` in the publisher's remarks).
**Cons:** the host cannot share the connection; "a session the broker ended" is recognized from the text of a failed open,
as a missing target is now, so a client that changes the text turns the replacement into the outage of Option A, not
into something worse.

### Option C: the caller owns the connection and gives a factory for a new one

`CreateAsync(Func<CancellationToken, Task<IConnection>> connect, options, ct)`: the publisher asks for a new connection
when its session is dead and closes the old one.

| Dimension | Assessment |
|-----------|------------|
| Complexity | Medium, close to B, plus an ownership rule a caller must follow |
| Cost | Same as B |
| Operability | Same as B for the publisher; a host that returns its shared connection from the factory gets A back |
| Consistency | A shape no other transport has |

**Pros:** a host that wants its own connection object (a decorator, a test double) can give one.
**Cons:** who closes which connection becomes a rule in the docs instead of a fact of the API, and the obvious factory
(`() => sharedConnection`) brings back the failure it exists to avoid.

### Option D: keep A and wait for a client that replaces a dead session

| Dimension | Assessment |
|-----------|------------|
| Complexity | None in this repository |
| Cost | Unknown wait; the `TODO close open sessions?` in `ClearSessions` suggests the client's authors know of the gap |
| Operability | As A until then |

**Pros:** no code here. **Cons:** no date, and the package ships with the gap in the meantime.

## Trade-off analysis

The choice is between sharing one connection (A, D) and keeping a session failure inside the publisher (B, C). With
`MaxMessageBytes` on its default, A fails only for a cause nobody has produced yet, and B's cost is one connection per
publisher and a day of work. B makes the worst case "one connection replaced" instead of "an outage until someone
restarts the host, with the consumers down too", and it removes the shared link-handle budget as a side effect. C adds an
ownership rule that the most natural caller breaks. D is A with a hope.

If the owner prefers to ship the package before deciding, A with its documented limit (README, "Publishing over AMQP
1.0") is a consistent state: the default of `MaxMessageBytes` covers the only cause seen.

## Consequences (of B)

- Easier: a dead session ends by itself; the host's consumers are never affected by the publisher's traffic.
- Harder: a host that wanted one AMQP 1.0 connection per process has two; tests need a broker-side way to end a session
  (an oversized message with `MaxMessageBytes = null` does it).
- To revisit: drop the text matching when a client version exposes the session's state or error.

## Two findings to decide together with this (cleanup review, 2026-11-16)

Both were read from the client's source at `v1.4.1` and from AMQPNetLite `v2.5.4`; neither was built or run. They change
behaviour, so they were not applied in the cleanup pass. Each is easier under Option B, where the publisher already owns
the connection object.

1. **Hold the client's publisher object instead of finding it by text.** `PublisherBuilder().BuildAsync()` is only
   `new AmqpPublisher(connection, address, metricsReporter)` followed by `OpenAsync()` (`Impl/AmqpPublisherBuilder.cs`
   lines 66 to 81), and all of it is public. The publisher could construct it directly and keep the reference before the
   open can fail. That removes `LeftBehind` and its parsing of `id=<guid>` out of an exception message. It also allows
   reopening the same instance after a failed open that `CloseAsync` could not unregister (it returns before
   `RemovePublisher` when the link was never set, `Impl/AmqpPublisher.cs` lines 213 to 216). Today each retry on an ended
   session, once per second per link while rows are due, registers one more entry that cannot be removed, and the
   client's next recovery walks all of them one after another before it reaches the host's consumers.
   Cost: a downcast to `AmqpConnection` or a change of `CreateAsync`'s parameter type; the connection's metrics reporter
   is a private field, so the outbox links would report no client metrics unless it becomes an option; a reopened
   instance reuses its link name, which AMQPNetLite refuses after an attach that was never answered on a live session.
2. **Make the publisher the only owner of link recovery.** The 30-second grace (`SenderRecoveryGrace`) exists because
   the client reattaches links after a recovery and raises no event when it gives up. The publisher could subscribe to
   `IConnection.ChangeState`, close every sender when the connection leaves `Open` (the close unregisters it, so the
   client has nothing of the outbox's to reattach), and reopen lazily through the existing `OpenAsync` path. That removes
   `NotOpenSince`, the grace, the timer inside `IsOpen` and its ponytail, and takes the outbox's links out of the client's
   serial reattach chain. Cost: a handler on the client's callback thread; the first publish per link after a recovery
   pays an attach; one test and one README sentence change.

## Action items (if B is chosen)

1. [x] Test first: `ASessionTheBrokerEnded_IsReplaced_AndPublishingWorksAgain` (oversized message with no local limit,
   then a normal publish is `Published` within `RetryOpenAfter` plus a reconnect).
2. [x] `CreateAsync(ConnectionSettings, ...)` opens and owns the connection; `DisposeAsync` closes it after the links.
3. [x] Replace the connection on a failed open that is neither a missing target nor a closed connection, once per
   `RetryOpenAfter`; close the old connection quietly.
4. [x] Remove or keep the `IConnection` overload (the owner's call; keeping it keeps A's limit for its callers). Removed.
5. [x] Release notes (breaking change), README "Publishing over AMQP 1.0", `options.md`, the lane's row setup in
   `PublisherComparison`, the sample apps if they use the package (none does).

## Follow-up, 2026-12-28 (client 1.6.0, RabbitMQ 4.4.1)

- The decision stays. The line numbers above belong to client 1.4.1. The client still keeps one session for all senders of a
  connection, and a separate one for management (read).
- Finding 1 stays not needed. After ten refused opens on one connection the client's list of publishers still held one entry (run).
  `CloseAsync` still returns early when an attach was never answered (read), but then the publisher replaces the connection.
- A link that was opened on the old connection can be stored after the replacement. It is used once, the send is an `Outage`, and
  the next message goes out on the new connection. No message was lost or counted as published (run).
- One session for all links has a price: a new link to a quorum queue without a majority blocks all links of the connection. The
  management session still answers (run).
