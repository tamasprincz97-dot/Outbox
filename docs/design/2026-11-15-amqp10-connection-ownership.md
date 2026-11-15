# ADR-1: Who owns the AMQP 1.0 connection of `RabbitMqAmqp10OutboxPublisher`

**Status:** Proposed. Nothing in the code changes until the owner decides.
**Date:** 2026-11-15
**Deciders:** the owner
**Related:** `docs/superpowers/plans/2026-11-14-rabbitmq-amqp10-publisher.md` (decision 2, "the caller owns the connection",
and its implementation record), `docs/handover-2026-11-15.md` sections 3, 7 and 8 (item 22).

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

## Action items (if B is chosen)

1. [ ] Test first: `ASessionTheBrokerEnded_IsReplaced_AndPublishingWorksAgain` (oversized message with no local limit,
   then a normal publish is `Published` within `RetryOpenAfter` plus a reconnect).
2. [ ] `CreateAsync(ConnectionSettings, ...)` opens and owns the connection; `DisposeAsync` closes it after the links.
3. [ ] Replace the connection on a failed open that is neither a missing target nor a closed connection, once per
   `RetryOpenAfter`; close the old connection quietly.
4. [ ] Remove or keep the `IConnection` overload (the owner's call; keeping it keeps A's limit for its callers).
5. [ ] Release notes (breaking change), README "Publishing over AMQP 1.0", `options.md`, the lane's row setup in
   `PublisherComparison`, the sample apps if they use the package.
