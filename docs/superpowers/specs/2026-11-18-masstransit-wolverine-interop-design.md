# MassTransit and Wolverine interop design

Date: 2026-11-18. Branch: `ccr-e424345e-6rp1y4`, from `feature/stryker-mutation-testing` (PR #15).
Evidence: `docs/design/2026-11-18-masstransit-wolverine-wire-research.md` (the wire research, probe-verified). Section
numbers like "research 1.4" point there.

Revised twice on 2026-11-18 after the design review: first for its findings 1 to 6, then for findings 7 to 22. "Changed
in this revision" at the end lists both passes. "Open calls for the owner" lists what the owner still decides.
Step 0 of the build ran the same day; "Changed after step 0" at the end lists what it changed.

## Intent

The owner wants messages from this outbox to reach **MassTransit consumers and Wolverine handlers** as if their own bus
had sent them:

- in each framework's own format (the MassTransit envelope; Wolverine's raw JSON plus its AMQP properties), and also in
  raw JSON;
- routed to **the queue of a configured consumer**, or to the exchange the framework's topology uses;
- **whether or not the producer uses the frameworks' services.** Publishing through MassTransit's `IBus` or Wolverine's
  `IMessageBus` is one way; the raw publishers (RabbitMQ AMQP 0.9.1 and 1.0, Kafka through Confluent or Dekaf, NATS) must
  also produce messages those consumers handle, with no MassTransit or Wolverine in the producing process.

Why: today the raw publishers send the stored bytes with the type id as `type`. A default MassTransit endpoint moves every
such message to `_error`, and Wolverine drops it silently (research 7). The only working setup is a per-endpoint raw-JSON
workaround on the MassTransit side, which the sample review says needs careful setup and costs trial and error
(`docs/reviews/2026-11-13-sample-app-experience.md` item 9). The raw publishers are 2.6 times faster than going through
MassTransit's bus (README, publisher comparison), so interop should not force users back onto the slow path.

## Decided by the owner (2026-11-18)

1. Add a **Wolverine bus publisher**, a new package next to the MassTransit one.
2. **All five raw publishers** support the interop formats in this change.
3. The outbox **never declares** MassTransit or Wolverine exchanges, queues or bindings. It routes to entities the
   consumers created; a missing one is a failure that is retried.
4. Formats: each framework's own format, plus **raw JSON**. No CloudEvents, no NServiceBus in this change.
5. The Wolverine bus publisher ships with a **strict guard**: RabbitMQ endpoints only. Start-up fails unless the outbox's
   endpoints are Inline, Wolverine's synchronous retry block is on, and publisher confirmations with tracking are on.
   The cases Wolverine still loses silently are documented (section 8).
6. **Per-type serializers in this change.** Interop types can be stored as JSON while the rest of the outbox keeps
   MessagePack, MemoryPack or zstd (section 9).
7. **`NO_ROUTE` on a `Publish()` destination is `Failed`**, like any missing destination (section 5). Decided after the
   second review pass.

## Goals

- A per-message-type **wire format** setting that every raw publisher honours: destination, body shape, type name,
  content type and extra headers.
- Built-in formats for MassTransit (envelope, raw JSON, Kafka rider) and Wolverine (native, raw JSON), computed **without
  referencing MassTransit or Wolverine**, so a producer needs neither package nor licence.
- Destinations: a queue by name (a consumer's queue), the framework's type exchange, or an explicit exchange, routing
  key, topic or subject, per message type.
- `WolverineOutboxPublisher` publishes through Wolverine and keeps the outbox's at-least-once promise.
- A serializer can be chosen per message type, so interop types are stored as plain JSON next to rows in other formats.
- The row id stays the message id end to end (MassTransit `MessageId`, Wolverine `Envelope.Id`, AMQP `message_id`), and
  the correlation id and trace carry over, through the raw publishers and through both bus publishers.
- Mistakes fail loudly where the frameworks would lose data silently (research 1.1, 3.1, 3.3).

## Non-goals

- Declaring topology (owner decision 3). Interface-binding setup is documented for consumers instead
  (`DeployPublishTopology`, research 1.6).
- CloudEvents, NServiceBus, MassTransit's MessagePack/XML/BSON formats, MassTransit v9, MassTransit's SQL transport.
- Transcoding non-JSON rows (MessagePack, MemoryPack, zstd) into JSON at publish time. Rows of interop types must be
  stored as plain JSON, which per-type serializers make possible without changing the rest of the outbox. Rows already
  stored in another format before the switch are rejected, and replay does not fix them. Section 9 gives the rollout
  order that avoids this.
- Sending to a queue through `MassTransitOutboxPublisher` (section 7). A `queue:` send makes MassTransit declare the
  queue, which decision 3 rules out.
- User-written wire formats or body writers. The resolved format shapes are internal (section 2).
- Computing a consumer's queue name from its class. A producer cannot infer queue names (research 1.6), and naming the
  consumer class would need a MassTransit reference. The user passes the queue name.
- Computed names for nested, generic or attributed message types. The user gives those names (section 4).
- Sending through Wolverine's own routing. `WolverineOutboxPublisher` sends every type to a named endpoint (section 8).
- A Wolverine counterpart of `InboxConsumer<T>`. Wolverine's durable inbox already deduplicates on `Envelope.Id`, which
  will be the row id.
- Request/response, fault addresses, scheduling, expiration and `sourceAddress`/`destinationAddress` fields.
- Changing the samples. A follow-up can replace the samples' raw-JSON workaround with the envelope format.

## Anti-goals (a failure even if it works)

- The default path gets slower or allocates more. With no wire format configured, every publisher must behave and
  allocate exactly as today (`RabbitMqPublisherFastPathTests` and the dispatcher allocation tests keep their bounds).
- The core or the Abstractions gain a dependency on MassTransit, Wolverine or a broker client.
- A misconfiguration silently loses messages that the outbox reports as published: wrong URN to `_skipped`, unknown
  Wolverine name dropped, an envelope read as raw JSON with default values, or a Wolverine send that returns before the
  broker accepted it.
- The interop code re-serializes rows that are already JSON.

## Constraints

- .NET 10. MassTransit 8.5.12 and WolverineFx 6.59.1 are the reference versions; name computations must match them and
  be tested against them. MassTransit is already a package of the solution. WolverineFx is not: only
  `benchmarks/Outbox.Comparisons` references it, outside central package management. So this change is the first to
  restore Wolverine inside the solution (step 0 of the build order).
- Library hot-path rules (`.claude/rules/library.md`): no per-message allocation when warm on the default path;
  `PoolingAsyncValueTaskMethodBuilder`; a publisher throws only for bugs and cancellation; a batch owns its payload until
  every send has finished reading it (or holds it through `ContentLease`).
- Package rules (`PackageBoundaryTests`): a namespace is its package's name; code goes in the project whose dependency it
  needs; contracts go in `Princz.Outbox.Abstractions`.
- RabbitMQ 0.9.1's return handling finds a returned message by parsing `message_id` as the row Guid
  (`RabbitMqConfirmedChannel.cs:290-304`). `message_id` must stay the row id in every format.

## Approaches considered

1. **A wire-format setting per message type, honoured inside each raw publisher, with framework-free MassTransit and
   Wolverine formats in the core (chosen).** One contract, five publisher integrations, no framework dependency, stored
   JSON spliced into envelopes byte for byte. Costs: five hot paths change, and three of the frameworks' naming rules are
   reimplemented for plain types (guarded by tests against the real frameworks, with an override for every name).
2. **Use the frameworks' own serializers and naming in the producer, without their buses.** Exact names for free, but
   every producer takes MassTransit (v9 is commercial) and WolverineFx (with its code generation) as dependencies, the
   versions couple, and every message is deserialized and serialized again. Rejected.
3. **A decorator in front of any publisher that rewrites the content.** Needs no publisher change and was probe-verified
   for the MassTransit envelope on RabbitMQ 0.9.1. It cannot set `type`, headers or a per-type exchange, so it cannot
   serve Wolverine at all. Rejected.

## Design

### 1. Concepts

- **Wire format**: how messages of one type go on the wire for one transport. It has a destination, a body (the stored
  bytes as they are or, on RabbitMQ, the MassTransit envelope around them), a content type, a type name, and extra
  headers. It is resolved once per type id per publisher and cached, the way `RoutingKeyForType` is today. "This type id
  is unknown here" is the one answer that is never cached.
- **Transport kind**: RabbitMQ (both AMQP 0.9.1 and 1.0, because consumers read through 0.9.1, research 5), Kafka
  (Confluent and Dekaf) and NATS. A format is resolved for a kind, because the same framework needs different wire shapes
  on different transports (MassTransit: envelope on RabbitMQ, raw JSON with headers on Kafka).
- **Wire format registry**: maps CLR message types to format settings. Users fill it in once and give it to the
  publishers. A type with no entry keeps today's wire format. The registry freezes when a publisher first reads it; a
  later registration throws.

### 2. Contracts (internal to the `Princz.Outbox` core)

Nothing for wire formats goes into `Princz.Outbox.Abstractions`. The one public type is the `OutboxWireFormats` builder
(section 3). What a publisher reads from it is internal to the core, which already grants its internals to every
transport project (`Princz.Outbox/Global.cs`). No goal asks for user-written formats, or for third-party publishers that
honour the built-in ones. An internal shape can be made public later without a break; a public one cannot be taken back.

A sketch. Exact names and shapes are the builder's call, within these semantics:

```csharp
internal enum OutboxWireTransport { RabbitMq, Kafka, Nats }

/// What a publisher is told about one type id.
internal enum OutboxWireResolution
{
    None,         // no entry for this type: the publisher's own format, exactly as today
    Format,       // an entry: use the format that is returned
    UnknownType   // the type id is not registered in this process (section 5)
}

/// RabbitMQ, for AMQP 0.9.1 and 1.0.
internal sealed class OutboxAmqpWireFormat
{
    public string? Exchange { get; init; }       // null: the publisher's own exchange and routing key for this type.
                                                 // "": the default exchange; RoutingKey is then the queue name.
    public string RoutingKey { get; init; } = "";
    public string? TypeName { get; init; }       // replaces the type id in `type`; null: as today
    public string? ContentType { get; init; }    // null: as today
    public OutboxWireHeader[] Headers { get; init; } = [];
    public MassTransitEnvelope? Envelope { get; init; }   // null: the stored bytes as they are
}

/// Kafka and NATS: headers and a destination. No built-in format changes the body on these transports.
internal sealed class OutboxHeaderWireFormat
{
    public string? Destination { get; init; }    // a topic or a subject; null: the publisher's own for this type
    public OutboxWireHeader[] Headers { get; init; } = [];
}

/// A header whose value is a constant (a URN list, a type name) or one of the row's stored values: its id ("D"), its
/// correlation id ("D", written only when the row has one) or its traceparent (written only when one was recorded).
internal enum OutboxWireValue { Constant, RowId, CorrelationId, TraceParent }
internal readonly record struct OutboxWireHeader(string Name, OutboxWireValue Value, string? Constant = null);

/// The MassTransit envelope around the stored JSON (section 3). Used by the two RabbitMQ publishers only.
internal sealed class MassTransitEnvelope
{
    /// Exact byte length of the envelope for this message.
    public int GetLength(in OutboxStoredMessage message);
    /// Writes exactly GetLength(message) bytes.
    public void Write(in OutboxStoredMessage message, Span<byte> destination);
}

// Internal members of OutboxWireFormats:
internal OutboxWireResolution ResolveAmqp(int typeId, out OutboxAmqpWireFormat? format);
internal OutboxWireResolution ResolveHeaders(int typeId, OutboxWireTransport transport, out OutboxHeaderWireFormat? format);
internal void Validate(OutboxWireTransport transport);   // throws for a type this transport cannot send (section 5)
```

The rules behind the sketch:

- **Three answers, and one is never cached.** A publisher caches `None` and `Format` per type id for its lifetime. It
  never caches `UnknownType`, so a type id registered later is picked up. The registry freezes at the first `Resolve` or
  `Validate`; a later `.MassTransit<T>()` or `.Wolverine<T>()` throws, because a publisher may already hold the old
  answer.
- **A destination in a format always came from a wire format.** A non-null `Exchange` or `Destination` is the mark that
  section 5 needs, and the publisher copies it to the message in flight as one flag. The exchange name cannot serve as
  that mark: a queue destination uses `""`, which is also the publisher's default `Exchange`.
- **Precedence.** A format's destination, type name and content type win over the publisher's `Exchange`,
  `RoutingKeyForType`, `TopicForType`, `SubjectForType` and `ContentType` options for that type. Those options apply
  where the format leaves the member null.
- **Rejecting a row is the publisher's job, before the body is built.** Every built-in format needs a row stored as
  `Json` with no encoding, and a format with an `Envelope` also needs a JSON object. The publisher checks both and
  returns `Rejected` (section 5). The envelope writer never sees a row that fails them, so it needs no way to fail, and
  there is no `RequiresJson` flag because nothing varies.
- **No state that means nothing.** Only the builder creates these shapes. A body exists only on the RabbitMQ shape, and
  a `Constant` header always has its constant.

The envelope's exact length lets a RabbitMQ publisher rent one pooled buffer per message. Every per-message value comes
from the stored row, so a format needs no callback per message and no clock.

### 3. Built-in formats (`Princz.Outbox` core, namespace `Princz.Outbox`)

They need no dependency beyond System.Text.Json, so they belong in the core (CLAUDE.md: code goes where its dependency
is). No new interop package.

**Registry and builder.** A public `OutboxWireFormats`, the only public type of this feature. It is keyed by CLR type
and resolved through `MessageTypeHelper`, so type ids can be registered before or after it is built. One registry holds
the types of one outbox, so the destinations in it belong to that outbox's transport. A DI helper registers it as a singleton, and
each raw publisher's options get a `WireFormats` property. API shape (builder's call):

```csharp
// A RabbitMQ outbox (AMQP 0.9.1 or 1.0)
var formats = new OutboxWireFormats()
    .MassTransit<OrderPlaced>(m => m.SendToQueue("order-placed"))             // envelope to a consumer's queue
    .MassTransit<PaymentCaptured>(m => m.Publish().RawJson())                 // type exchange, raw JSON + MT-MessageType
    .Wolverine<ShipmentRequested>(w => w.SendToQueue("shipments"))            // raw JSON + type = Wolverine name
    .Wolverine<InvoiceIssued>(w => w.Publish())                               // conventional exchange = type name
    .Wolverine<OrderShipped>(w => w.MassTransitInterop().SendToQueue("shipping"));  // envelope + Wolverine name

// A Kafka outbox
var kafkaFormats = new OutboxWireFormats()
    .MassTransit<StockReserved>(m => m.ToTopic("stock"));                     // Kafka rider

// A NATS outbox
var natsFormats = new OutboxWireFormats()
    .Wolverine<AuditEntry>(w => w.RawJson().ToSubject("audit.entries"));      // DefaultIncomingMessage listeners
```

Every computed name can be overridden per type: MassTransit URNs (the list) and entity name; Wolverine type name and
exchange; topics and subjects. Queue names are never computed: the user passes them.

**One type, both frameworks.** A type may have one `.MassTransit<T>()` and one `.Wolverine<T>()` registration. The result
is still one message on the wire:

- Each registration states a body, a content type and a destination. It may also state a `type` and extra headers.
- The two merge when the body, the content type and the destination are equal. The merged format has the Wolverine name
  as `type` and the headers of both.
- Otherwise the second registration throws and names the member that differs. So does a second registration of the same
  framework for the same type.

Two pairs can agree: MassTransit raw JSON with Wolverine native, and the MassTransit envelope with Wolverine's
`MassTransitInterop()` body. The MassTransit format has no "Wolverine name" setting of its own.

**Wire contract per format and transport.** "As today" means what the publisher already writes: `message_id` = the row
id, `correlation_id` when stored, `content_type` from the stored format, the `traceparent` header, persistence.

| Format | Transport | Body | Content type | `type` | Extra headers |
|---|---|---|---|---|---|
| MassTransit envelope (default for MassTransit on RabbitMQ) | RabbitMQ | envelope (below) | `application/vnd.masstransit+json` | as today (the type id) | `MT-Activity-Id` = traceparent |
| MassTransit raw JSON | RabbitMQ | stored JSON | `application/json` | as today | `MT-MessageType` = URNs joined by `;` with no spaces; `MT-Activity-Id` |
| MassTransit (the only shape on Kafka) | Kafka | stored JSON | as today | as today | `MessageId` = row id, `CorrelationId` when stored, `MT-Activity-Id` |
| MassTransit | NATS | not supported: `Validate` throws | | | |
| Wolverine native (default for Wolverine) | RabbitMQ | stored JSON | `application/json` | Wolverine type name | `parent-id` = traceparent |
| Wolverine native | Kafka, NATS | stored JSON | as today (`content-type` header) | Wolverine type name | `message-type` = type name, `id` = row id, `parent-id` |
| Wolverine through MassTransit interop (`MassTransitInterop()`, for `UseMassTransitInterop` listeners) | RabbitMQ | envelope (below) | `application/vnd.masstransit+json` | Wolverine type name | `MT-Activity-Id` = traceparent |
| Wolverine through MassTransit interop | Kafka, NATS | not supported: `Validate` throws | | | |
| Wolverine raw JSON | any | stored JSON | as today | as today | none (for `DefaultIncomingMessage<T>` / `ReceiveRawJson<T>` listeners) |

On AMQP 1.0, `type` is sent as the `x-basic-type` annotation, extra headers as string application properties, and ids as
`D` text whatever `IdFormat` says, because neither framework parses `urn:uuid:` ids (research 5). The body stays a single
data section.

**The MassTransit envelope.** UTF-8, no BOM, compact, property order fixed:

```json
{"messageId":"<row id D>","correlationId":"<D, only when stored>",
 "messageType":["<URN of T>","<URNs of its valid base classes and interfaces>"],"message":<stored JSON bytes>,
 "sentTime":"<the time in the row id, UTC, round-trip format, 28 bytes>"}
```

- The stored bytes are spliced in unchanged. Everything except the ids, the stored JSON and `sentTime` is built once per
  type, already escaped.
- `sentTime` is the time in the row id (`OutboxMessageIds.GetTimestamp`): when the row was written, not when it was
  sent. So the envelope of a row is the same bytes on every attempt, and the writer reads no clock. Its fixed length
  keeps `GetLength` exact.
- There is no `conversationId`. It is optional (research 1.1). An earlier draft wrote the row id there and called that
  MassTransit's own rule, but the research sample shows a separate id, so the field mirrored nothing.
- The URN list mirrors MassTransit's publisher (research 1.2): T, then each valid base class and interface, honouring
  `[MessageUrn]` (inherited), so consumers of interfaces match. Overridable.
- No `sourceAddress`, `destinationAddress`, `headers` or `host`: all optional (research 1.1).

**Destinations on RabbitMQ.** `SendToQueue(q)` = exchange `""`, routing key `q`. MassTransit `Publish()` = exchange
`EntityName(T)` with key `""`. Wolverine `Publish()` = exchange `[prefix-]TypeName(T)` with key `""`. `ToExchange(x, rk)`
is explicit. A format with no destination at all leaves the publisher's own routing for that type. A format whose
destinations all belong to another transport (a queue destination given to a Kafka publisher) is a configuration error,
and `Validate` throws: a silent fallback would send the type to the default topic and report it `Published`. A format's
destination, type name and content type win over the publisher's own options for that type (section 2), so a queue
destination ignores the publisher's `Exchange`.

### 4. Naming rules (core, framework-free)

Three rules, each for a **plain type**: not nested, not generic, and without the framework's naming attribute. Each
mirrors the reference version and is tested against the real implementation in the test project (which references both
frameworks):

- MassTransit URN (research 1.2): `urn:message:Ns:Name`.
- MassTransit entity name (research 1.6): `Ns:Name`.
- Wolverine type name (research 3.2): `FullName`.

For any other type the builder throws when the format is registered, and the error names the override to set:

- a nested type or a generic type;
- a type with `MassTransit.MessageUrnAttribute`, `MassTransit.EntityNameAttribute` or
  `Wolverine.Attributes.MessageIdentityAttribute`, on itself or on a base class. The attribute is detected by its full
  type name through `CustomAttributeData`, so neither framework is referenced. Its value is not read.

The URN list is the URN of T and of each valid base class and interface (research 1.2 says which are valid). A valid one
that is nested, generic or attributed throws in the same way and asks for the URN list.

The library computes no queue name. An earlier draft derived a consumer's queue from its class with MassTransit's three
endpoint name formatters. A producer cannot infer queue names (research 1.6), and naming the consumer class needs the
MassTransit reference that this design avoids. The user passes the queue name.

The rules for nested, generic and attributed types can be added later without a break: a registration that throws today
would then compute a name.

### 5. Validation and outcomes

- Every built-in format needs a row stored as `Json` with no encoding. A row stored in another format or with an encoding is
  `OutboxPublishResult.Rejected` with an error that names the type, the format and the fix. The MassTransit envelope also
  rejects stored content that is not a JSON object (first non-whitespace byte `{`, no BOM). The publisher makes both
  checks before it builds the body (section 2); a row with a BOM is rejected, not stripped. The error says that the
  type's serializer must be JSON (section 9) and that replay does not fix a row already stored in another format.
- When a publisher has `WireFormats` and a row's type id is not registered in this process, the result is
  `OutboxPublishStatus.UnknownType` (released, no retry, counted), as `MassTransitOutboxPublisher` does: the publisher
  cannot know which format the row needs. The registry reports it as its third answer (section 2) and the publisher
  never caches it, so a type id registered later is picked up. Without `WireFormats` nothing changes.
  - This is a behaviour change for a dispatcher host with a raw publisher. Until now it never had to register message
    types. With `WireFormats` it must register every type id it dispatches, also the types that have no format.
  - An `UnknownType` row is released without a retry. A full batch of them at the head of the lane is claimed again and
    again, and the drain stops for every type. The release notes and the README say both, and name the existing
    unknown-type counter as the thing to alert on.
- Names are checked when a format is built: URNs and type names must be non-empty with no leading or trailing whitespace,
  and URNs may not contain `;`. Ids are always written as `D` GUIDs, never empty.
- `Validate(transport)` runs when each publisher is created and resolves every registered type. These throw: MassTransit
  on NATS, an envelope body (MassTransit's, or Wolverine's `MassTransitInterop()`) on Kafka or NATS, and a type whose
  destinations all belong to another transport.
- **A missing destination that came from a wire format is `Failed` for that message**: charged, retried by
  `RetryIntervals`, and dead-lettered (replayable) when the retries run out. This is owner decision 3 ("a missing queue
  or exchange is a retried failure"). It matters because the dispatcher turns a batch of nothing but `Unavailable` into
  an outage: no retry spent, dispatch paused (`OutboxDispatcher.cs:146-189`). Type exchanges and conventional queues
  exist only once their consumer has started (research 1.6, 3.4), so one undeployed consumer would otherwise stall every
  type. The publisher's own fixed exchange, queue, topic or subject keeps today's classification (`Outage`,
  `Unavailable`).
- **A late consumer spends the same budget as a poison message.** The default `RetryIntervals` give 5 attempts over
  12 minutes 35 seconds (`OutboxOptions.cs:119`), and replay takes one id per call. A consumer deployed 20 minutes after
  its producer would leave every older row of its types dead-lettered.
  - So a `Failed` for a missing format destination can carry the existing hint:
    `OutboxPublishResult.Failed(error, retryAfter)`. The hint replaces the configured delay and never adds an attempt.
  - The delay is set per format: `RetryMissingDestinationAfter(TimeSpan)`, on the MassTransit and the Wolverine builder.
    With none set, `RetryIntervals` apply as they are.
  - The window is then (attempts - 1) × delay: 5 attempts and 10 minutes cover a consumer that is 40 minutes late. The
    README gives this sum, and says that a consumer later than the window leaves dead letters to replay.
- **`NO_ROUTE` on a `Publish()` destination** (the exchange exists and nothing is bound to it) is treated like any
  missing destination: `Failed` (owner decision 7). MassTransit's own publish succeeds silently when nobody subscribes,
  so the README says that this outbox does not: a message published before the first subscriber is retried, and
  dead-lettered when the retries run out.
- **How a publisher knows.** Every message in flight carries one flag: its destination came from a wire format (on the
  confirm waiter for 0.9.1, on the link for AMQP 1.0, on the delivery state for Kafka and NATS). Every classifier takes
  that flag. This is new work in all five publishers, because today none of them sees the message when it classifies:
  - 0.9.1 maps a `404` or `403` close to `Outage` for every message on the channel, and a return to `Unavailable`
    (`RabbitMqOutboxPublisher.cs:503-533`), because its exchange is fixed;
  - AMQP 1.0 keys its links by type id under one fixed exchange (`RabbitMqAmqp10OutboxPublisher.cs:128, 424-426`), and
    treats a missing target as an outage when the publisher has one target (`:274`);
  - Kafka and NATS classify from the client's error alone.

  The exchange name cannot stand in for the flag: a queue destination uses the default exchange `""`, which is also the
  publisher's default `Exchange`.
- **RabbitMQ 0.9.1:**
  - A `NO_ROUTE` return for a flagged message is `Failed`. Without the flag it stays `Unavailable`, as today.
  - A `404` closes the channel and interrupts every message on it, and the close names no message. So:
    - when no message in flight on the closed channel is flagged, the `404` is about the publisher's own exchange:
      `Outage`, as today;
    - otherwise every message on the channel is `Interrupted` and is republished alone, the path other channel closes
      take today;
    - alone, a `404` belongs to that one message: `Failed` when it is flagged, `Outage` when it is not.
  - The publisher then marks that exchange as missing for a fixed time. While the mark holds, a send to it is `Failed`
    without touching a channel. When the mark expires, the next message of the type tries again, so a consumer that has
    started since is found.
    The time is `RabbitMqOutboxPublisherOptions.MissingExchangeRetryDelay`, 5 seconds by default. That is the default
    first retry interval, so the first retry of a failed row arrives as the mark expires and is the probe. The publisher
    cannot read `RetryIntervals`, so a host that changes the first interval sets this option to match. A longer mark
    spends a retry without a probe; a shorter one closes the shared channel more often and buys nothing for retried
    rows.
  - There is no passive declare, no side channel, no "exists" cache and no parsing of the close reply text. Nothing is
    cached as existing, so an exchange that is deleted later cannot leave a stale entry behind (a non-public message
    class gets an auto-delete exchange, research 1.6).
  - shortcut: one shared-channel close per missing exchange per mark interval, and the messages in flight on that
    channel are republished alone. Add a passive pre-check on a side channel if a measurement shows that this costs
    throughput.
  - Queue destinations go through the default exchange, which always exists, so they can be returned but never `404`.
- **AMQP 1.0:** format destinations get links keyed by the full address (exchange and key, or queue). The publisher's
  own target keeps today's keying. A link on a format address that is refused, is not open, or settles a message as
  Released is `Failed` for its messages, never `Outage`, and the one-target rule counts the publisher's own target only.
  A failing link affects only its own address.
- **Kafka and NATS:** an unknown topic, or no stream for a subject, is `Failed` for a flagged message. Without the flag
  it keeps today's result.
  - A Confluent producer creates a missing topic when the broker allows it: `allow.auto.create.topics` is true by
    default for a producer (the note on `ClientConfig.AllowAutoCreateTopics`, Confluent.Kafka 2.16.0). A mistyped topic
    would be created and every message reported `Published`, which is the declaration that decision 3 rules out. The
    Dekaf publisher already turns this off (`KafkaDekafOutboxPublisher.cs:178`); the Confluent publisher does not.
  - So when `WireFormats` is set and the user's producer configuration leaves `AllowAutoCreateTopics` unset, the
    Confluent publisher sets it to false. The setting covers the whole producer, so the publisher's own topics are no
    longer created either. It is in the release notes. Without `WireFormats` nothing changes.
  - A missing topic is reported only after the client's metadata wait, and the message holds a publish slot for that
    time. The review estimates 10 to 20 seconds; it is not measured. There is no "missing topic" mark in this change.
- **Visibility:** the start-up check that the wire-format DI helper registers (section 9) logs one line per registered
  type at Information level: the destination, type name, URNs or Wolverine name, and body shape. A wrong name is then
  one log line away, because the frameworks themselves lose such messages silently (`_skipped`, Wolverine's "No known
  handler"). The raw publishers cannot log it: none of them takes a logger. A registry that is given to a publisher's
  options without the DI helper logs nothing.

### 6. Raw publisher changes (all five)

Each publisher:
- takes `WireFormats` (default null);
- calls `Validate` at creation;
- resolves and caches each type id's format in its own representation: `CachedString` and `byte[]` header values on
  RabbitMQ 0.9.1, symbols and annotations on AMQP 1.0, `ValueHeader` sets on Confluent, header sets on Dekaf, strings on
  NATS.

The default path checks one field and otherwise runs exactly as today.

- **RabbitMQ 0.9.1** (`ConfirmWaiter.Arm`, `RabbitMqConfirmedChannel.PublishAsync`, all three send paths): per-type
  exchange and routing key, `type`, content type and extra headers set on the reused `BasicProperties`. The traceparent
  under extra names reuses the waiter's canonical buffer. The waiter gains the format-destination flag of section 5. An
  envelope body goes in a pooled buffer that lives until the client is done with it: with `ZeroCopyBody` through the
  `bodyOwner` overload, otherwise until the publish call returns.
- **AMQP 1.0** (`Amqp10Messages.Create`, and `LinkFor` in the publisher): envelope body, `x-basic-type`, application
  properties, text ids, and a link per format address. It already allocates per message, so a pooled body buffer is
  returned after the synchronous encode.
- **Kafka Confluent** (`KafkaMessageScratch.Fill`): headers and topic only. Header sets are cached per format and
  optional-header combination. `PublishAloneAsync` copies options by hand (`KafkaOutboxPublisher.cs:214-218`) and must
  copy `WireFormats` too. With `WireFormats`, the producer is built with topic auto-creation off (section 5).
- **Kafka Dekaf** (`KafkaDekafRecordHeaders.Fill`): headers and topic only. The body stays the stored content, so the
  size check and the buffer lifetime rules do not change. `PublishAloneAsync` copies the option.
- **NATS** (`SendAsync`): headers and subject only.

No built-in format changes the body on Kafka or NATS: every such row of the section 3 table is "stored JSON". So these
three publishers get no body writer.

### 7. `MassTransitOutboxPublisher`: outage and trace fixes, no send to a queue

This publisher keeps publishing through the bus. Two things change, because the goals cover the bus path too:

- **A lost connection is `Unavailable`, not a charged failure.** Today the publisher catches nothing
  (`MassTransitOutboxPublisher.cs:11-18`), and the review found that the exception is charged as `Failed`. A broker
  outage longer than the retry budget then dead-letters the rows that pass through it. The publisher catches the
  exceptions that report a lost or refused connection and returns `Unavailable`, which charges nothing. Every other
  exception keeps today's result. Which exception types those are in 8.5.12 is the builder's call, pinned by a test with
  a stopped broker.
- **The stored traceparent is forwarded.** Today the publish pipe sets the message id and the correlation id only
  (`:22-29`), so the consumer's trace does not continue the producer's. How the trace is set (a header in the pipe, or
  an `Activity` started from the stored traceparent) is the builder's call. The test asserts that the consumer sees the
  stored trace as its parent.

Both are behaviour changes for every user of this publisher, and both are in the release notes.

An earlier draft also added a send to `queue:<name>`. It is withdrawn:

- MassTransit's `Send` to a `queue:` address declares exchange `Q`, queue `Q` and the binding (research 1.6). The outbox
  would not make the declare call itself, but the effect on the broker is the one decision 3 rules out.
- The declared queue is classic and has no arguments, and queue arguments are compared strictly (research 1.6). If the
  producer runs first, a consumer with `SetQuorumQueue` or a TTL gets `406` and its endpoint keeps faulting. If the
  consumer runs first, every send from the producer fails.
- A mistyped queue name creates a durable queue that nobody reads. Every message is `Published`, which is the silent
  loss the anti-goals name.

To reach one consumer's queue, use the raw RabbitMQ publisher with `.MassTransit<T>(m => m.SendToQueue(name))`: the
envelope format, `mandatory`, no declaration, and a missing queue is a retried failure (section 5).

The owner can reinstate a bus send as a stated exception to decision 3. It would then take the full send address from
the user (`queue:`, `exchange:` or a URI), and the README would carry the three traps above.

### 8. `WolverineOutboxPublisher` (new package `Princz.Outbox.Transport.Wolverine`)

- Depends on WolverineFx and WolverineFx.RabbitMQ 6.59.1 (added to `Directory.Packages.props`) and the core. The name follows the
  `Transport.<technology>` category, so the CI filters apply. `PackageBoundaryTests` keeps hard-coded lists, and the new
  project is added to them. Its csproj follows the MassTransit package's conventions.
- **Every type goes to a named endpoint.** The options map a message type to a Wolverine endpoint (a name or a `Uri`),
  and may name one default endpoint for all other types. The send is `IMessageBus.EndpointFor(name or Uri)` and
  `IDestinationEndpoint.SendRawMessageAsync(byte[], Type, Action<Envelope>)`. The stored JSON goes as it is, with
  `Envelope.Id` = row id, `CorrelationId` and `ParentId` (traceparent) set in the callback. No re-serialization; one
  `byte[]` copy per message, because the API takes an array.
- **There is no send through Wolverine's routing.** An earlier draft deserialized a type that had no endpoint and sent
  it with `SendAsync`. That re-serializes rows that are already JSON (an anti-goal). It may not be able to set
  `Envelope.Id`, and then the consumer's deduplication does not work. A routing mistake would end as a dead letter.
  Owner decision 1 is met by the endpoint path. So a type with no endpoint and no default is a configuration error:
  - the guard below fails start-up for every type id that is registered at that time;
  - a row of such a type that turns up later is `UnknownType`, as for a type id this process does not know.
- **At-least-once guard (owner decision 5).** The outbox must not report `Published` before the broker accepted the
  message. In WolverineFx 6.59.1 three things stand in the way. The design review found them in the decompiled packages,
  and step 0 proved them against a stopped broker (research 3.5, `WolverineGuardFactsTests`):
  - only an `Inline` sending agent awaits the transport;
  - `InlineSendingAgent` posts through JasperFx's `RetryBlock`, which logs a failure, retries it in the background and
    returns normally, unless `Durability.UseSyncRetryBlock` is set;
  - `WolverineRabbitMqChannelOptions.PublisherConfirmationsEnabled` and `PublisherConfirmationTrackingEnabled` are off by
    default. `ConfigureChannelCreation` turns them on, and so does `DurabilityMode.ServerlessWithOutbox`, through the
    internal `RabbitMqTransport.RequirePublisherConfirms`, without touching the options.

  So the guard fails start-up, naming each offending endpoint and the setting that fixes it, unless all of the following
  hold:
  1. every endpoint the outbox sends to is a RabbitMQ endpoint (Wolverine's Kafka, NATS and other transports are refused
     in this change);
  2. every such endpoint is `Inline`;
  3. `Durability.UseSyncRetryBlock` is true;
  4. the RabbitMQ transport creates its channels with publisher confirmations and tracking: both flags are true after
     `RabbitMqTransport.ChannelCreationOptions` runs on a fresh `WolverineRabbitMqChannelOptions`, or
     `Durability.Mode` is `ServerlessWithOutbox`. The guard must read both, because the mode leaves the options false;
  5. every registered type id has an endpoint, or the options name a default endpoint.

  The guard reads public members only, and step 0 found one for every condition: `IWolverineRuntime.DurabilitySettings`
  (`UseSyncRetryBlock`, `Mode`), `IWolverineRuntime.Endpoints`, `Endpoint.Mode`, `WolverineOptions.Transports` and
  `RabbitMqTransport.ChannelCreationOptions`. It does not reflect over non-public members, which a patch release can
  rename. `RabbitMqTransport` is public but lives in the `Wolverine.RabbitMQ.Internal` namespace, so the guard's tests
  pin it.

  The guard must not depend on the order in which hosted services are registered. They start in that order
  (`OutboxServiceCollectionExtensions.cs:19-20` uses plain `AddHostedService`), and the dispatcher resolves its publisher
  on the first batch (`OutboxPipeline.cs:18-25`), so an outbox registered before Wolverine could publish before a guard
  that is an ordinary hosted service has run. So:
  - the guard runs in `IHostedLifecycleService.StartedAsync`, after every service's `StartAsync`, when Wolverine's
    runtime is up. An exception there still fails start-up;
  - until the guard has passed, `WolverineOutboxPublisher` returns `Outage` for every message. That charges nothing and
    pauses dispatch, so no row goes through an endpoint nobody has checked, whichever service starts first;
  - a setting the guard cannot read counts as a failed check.

  The package therefore references WolverineFx.RabbitMQ 6.59.1 as well as WolverineFx.
- **What Wolverine still loses silently, documented in the README.** Outside `ServerlessWithOutbox`, Wolverine publishes
  without `mandatory`, so a send to a missing queue, or to an exchange with no binding, is confirmed and dropped. Even in
  that mode `mandatory` covers queue endpoints only. MassTransit's bus publish has the same trap today. The README
  recommends the raw RabbitMQ publisher with the Wolverine format where that matters: it sends with `mandatory` and
  confirms. A test pins the missing-queue behaviour, so a Wolverine upgrade that changes it is noticed.
- **Outcomes.** `UnknownType` for an unregistered type id. Any exception is `Failed`, with one exception: an outage
  is `Unavailable` where a public signal shows it. Step 0 found that an inline send to a stopped broker throws a plain
  `InvalidOperationException` ("Channel has not been started for this sender"), so the exception type cannot carry the
  rule of section 7 here. Step 6 looks for a public signal of a lost connection (the transport's health, for example)
  and pins it with the stopped-broker test. Until one is found, an outage is charged like any failure: rows are retried
  and, past `MaxAttempts`, dead-lettered and replayable, never lost. This is open call 1.

### 9. Per-type serializers (owner decision 6)

Today one `IOutboxSerializer` writes every row, and each writer stamps its single `Format` on the whole commit:
- the UNNEST insert binds a scalar `$4::smallint` (`OutboxStorageLayout.cs`, both layouts);
- the COPY writer takes one `format` argument (`NpgsqlOutboxUnitOfWork.WriteCopyAsync`);
- the batch writer stamps that one format on every statement;
- `EFCoreOutboxUnitOfWork` sets `ContentFormat = serializer.Format`, and so does `OutboxSaveChangesInterceptor` (`:216`).

The encoding is already per row. The schema already stores `content_format` per row, and every reader and publisher
already uses the row's own format, so **no migration is needed**.

- **Contract (Abstractions):** a selector, `IOutboxSerializerSelector { IOutboxSerializer For(Type messageType); }`,
  which gives the same answer for the same type for its lifetime. `IOutboxSerializer` is unchanged, so custom serializers
  keep compiling. This is my call over the alternative of returning the format from every `Serialize` call, which would
  break every custom serializer.
- **Core:** `OutboxSerializers : IOutboxSerializer, IOutboxSerializerSelector`, a default serializer plus per-type
  overrides:
  - **Reads** (`Deserialize*`, used by the MassTransit bus publisher) go to the type's serializer when its
    format matches the row's. Otherwise they go to the first serializer, default first, that writes the row's format; if
    none does, they throw `InvalidDataException` as the contract says.
  - **`GetContentType`** maps a custom format through the serializer that writes it.
  - **The plain `Serialize` methods** throw `InvalidOperationException` for an overridden type, naming the selector. A
    writer that does not ask the selector would otherwise store the default's format on that type's rows, mislabelling
    them silently.
- **One registration.** The DI helper registers the composite as `IOutboxSerializer` only. There is no separate selector
  service: the writers and the interop check take the one registered serializer and test it with
  `as IOutboxSerializerSelector`. The reasons:
  - Every serializer registration is first-wins (`TryAddSingleton`). Registered under two interfaces after, say,
    `AddMessagePackOutboxSerializer()`, the composite would win the selector and lose the serializer: the writers would
    stamp MessagePack while a check that asks the selector passes. So the helper throws when an `IOutboxSerializer` is
    already registered.
  - The composite is the outermost serializer. A zstd wrapper goes around one type's serializer inside it, never around
    the composite: the wrapper is not a selector and reports its inner format (`ZstdDictionaryOutboxSerializer.cs:77`).
  - The host builds the EF unit-of-work provider and the interceptor itself, and must pass them the registered instance.
    No start-up check can see a different one; the per-row `Rejected` check of section 5 is what catches it.
- **Writers:** every writer asks the selector once per type, with no allocation: a cache per type, and no lookup at all
  when the registered serializer is not a selector. It stores each row's format:
  - `OutboxContentMetadata` and the array buffer gain a format;
  - the UNNEST insert takes a per-row `smallint[]` in place of the scalar, in the named and positional variants, for
    `SingleTable` and `Split`;
  - COPY writes each row's format; the batch insert binds it per statement;
  - the EF unit of work and the interceptor set it per entity.

  With no selector registered, every writer sends the same SQL text and the same parameters as today. The anti-goal
  decides this; it is not the builder's call. The per-row path runs only when the registered serializer is a selector.
  Whether a selector commit whose rows all share one format also keeps the scalar statement is the builder's call. The
  write-path allocation gates must hold on both paths.

  `OutboxContentMetadata` is a public struct, so its new member is a breaking change for the release notes.
  `benchmarks/Outbox.ProducerComparison` uses the changed buffer and is missing from CLAUDE.md's harness build list:
  build it with this step and add it to that list.
- **Interop link:** the wire-format DI helper registers a start-up check, and it is called in every host that declares
  interop types: the hosts that write rows as well as the dispatcher. It needs no publisher. The serializer that matters
  is the writer's, and the README recommends the dispatcher as its own deployment, where a check sees nothing that writes.
  - Every type with an interop format must resolve to a serializer that writes `Json` and adds no encoding, or the host
    fails to start, naming the type and the fix (`For<T>(json serializer)`).
  - A zstd wrapper reports its inner format, so the format alone does not show the encoding. How the check reads the
    encoding is the builder's call; a serializer it cannot read fails the check.
  - The per-row `Rejected` check of section 5 stays as the last line. It catches rows written before the switch and
    writers the check could not see.
  - The same check logs each registered type's format once (section 5, Visibility).
- **Rollout order for a type that already has rows.** `Rejected` dead-letters at once and replay does not fix the row,
  so the order matters:
  1. Deploy the JSON override for the type to every host that writes it.
  2. Wait until no row of the type in another format is left: pending, waiting for a retry, or dead-lettered and still
     to be replayed.
  3. Deploy the wire format to the dispatcher.

  Done in one deployment, rows written by instances that are still on the old version are dead-lettered for good. The
  README states this order. Transcoding such rows on a cold path at publish time would remove the need for it; that
  stays a non-goal unless the owner changes it.

### 10. Tests

Container tests use the existing fixtures (RabbitMQ, Kafka, NATS Testcontainers) and real consumers. The test project
references `MassTransit.Kafka` 8.5.12, WolverineFx RabbitMQ, Kafka and NATS 6.59.1, and the runtime code generation
package Wolverine needs. `Princz.Outbox.Benchmark` references the test project, so these packages flow into it too. Step 0
of the build order checks that both projects still restore and build.

- **Naming (no container):** URNs, URN lists, entity names and Wolverine type names of plain types, each compared with
  the framework's own implementation over a shared set of contract types. A nested, a generic and an attributed type
  each throw at registration and name the override, and so does a URN list that would contain one. With the override
  set, the same types register.
- **Registry (no container):** a `.MassTransit<T>()` and a `.Wolverine<T>()` registration merge when body, content type
  and destination agree. When they do not, the second one throws and names the member.
- **Body and header writers (no container):** envelope bytes (golden, and equal on a second write of the same row),
  exact `GetLength`, `sentTime` equal to the time in the row id, splice of the stored JSON unchanged, correlation
  present and absent, rejection of non-JSON, non-object and encoded rows.
- **End to end on RabbitMQ 0.9.1:**
  - envelope to a default MassTransit endpoint by queue, and by type exchange to a subscribed consumer;
  - raw JSON with `MT-MessageType` filtering on a raw endpoint;
  - Wolverine native by queue and by conventional exchange;
  - Wolverine raw JSON to a `DefaultIncomingMessage<T>` listener;
  - `MassTransitInterop()` (envelope plus Wolverine name) to a `UseMassTransitInterop` listener;
  - one merged registration (MassTransit raw JSON with Wolverine native, on one exchange), received by a MassTransit raw
    endpoint and by a Wolverine listener;
  - one message with an enum, a decimal and a Guid, stored with the default JSON options, to a MassTransit consumer and
    to a Wolverine handler: the values arrive equal.

  Each asserts that `_skipped`, `_error` and the Wolverine dead-letter queue stay empty.
- **In every end-to-end test, on every path** (RabbitMQ 0.9.1, AMQP 1.0, Kafka, NATS and the two bus publishers): the
  received `MessageId` or `Envelope.Id` is the row id, and the correlation id and the trace parent are the stored ones.
- **Failure modes:**
  - A missing queue, or a missing per-type exchange, is `Failed`: charged, and dispatch is not paused.
  - For the exchange: messages of other types that shared the closed channel are republished and end `Published`; a
    second message of the type inside the mark interval is `Failed` with no channel close; once the exchange exists and
    the mark has expired, the type is published.
  - A `404` with no flagged message in flight is still `Outage`, as today.
  - `Validate` refuses a type whose only destination belongs to another transport.
  - A non-JSON row is `Rejected`.
  - An exchange that existed, took a message and was then deleted: the next message of the type is `Failed`. Nothing
    remembers that the exchange existed.
  - A missing destination with `RetryMissingDestinationAfter` set is `Failed` with that delay, and no attempt is added.
  - Kafka, on Confluent and on Dekaf: a format topic that does not exist is `Failed`, and the broker has no such topic
    afterwards.
  - NATS: a format subject with no stream is `Failed`.
  - `UnknownType`: with `WireFormats`, a row of an unregistered type id is released, not charged, and counted. After the
    type id is registered, the same publisher publishes it.
- **Interface consumer:** a consumer of an interface receives a `Publish()`ed message when its bus sets
  `DeployPublishTopology` (research 1.6, source only so far). If that setting is not enough, the test pins the
  consumer-side step that works, and the README documents it. Decision 3 stays.
- **AMQP 1.0:** envelope to MassTransit and Wolverine native, through RabbitMQ's conversion, including `IdFormat.Uuid`
  being overridden to text ids for formatted types.
- **Kafka (Confluent and Dekaf):** a MassTransit rider `TopicEndpoint<T>` and a Wolverine Kafka listener. On both
  publishers, a row that is republished alone (`PublishAloneAsync`) carries the same format headers and topic as in a
  batch.
- **NATS:** a Wolverine NATS listener, and `Validate` refusing MassTransit.
  - WolverineFx.Nats 6.59.1 depends on NATS.Net 2.8.2, while the library's publisher uses NATS.Client 3.3.2. Try the
    listener in process first.
  - If the mixed versions break at runtime, the listener runs as a small child-process console project that references
    only WolverineFx.Nats. It reports what it received over a NATS reply subject. Everything else stays in
    `Princz.Outbox.Test`.
- **MassTransitOutboxPublisher:** a stopped broker gives `Unavailable` and nothing is charged; the consumer sees the
  stored trace as its parent.
- **WolverineOutboxPublisher:**
  - a per-type endpoint and the default endpoint, with the row id kept;
  - start-up refused for each failed guard condition (non-Inline endpoint, `UseSyncRetryBlock` off, confirms off, a
    non-RabbitMQ endpoint, a registered type with no endpoint and no default);
  - a stopped broker gives `Unavailable` and nothing is charged;
  - with the outbox registered before Wolverine, a row dispatched before the guard has passed is `Outage` and is not
    sent;
  - with the guard satisfied, a broker that does not confirm (a paused connection, the existing `PausableTcpProxy`)
    does not report `Published`;
  - a send to a missing queue outside `ServerlessWithOutbox`, pinned as confirmed and dropped (the documented trap).
- **Allocation:** the existing bounds unchanged on the default path. Add a bound for a Wolverine-native RabbitMQ publish,
  which is headers only.
- **Envelope buffer:** envelope publishes with `ZeroCopyBody` on and off, under concurrent batches. Every received body
  is intact, and each rented buffer is returned exactly once.
- **Per-type serializers, on both layouts:**
  - one commit mixing a JSON type with MessagePack and MemoryPack types, through every writer (Array, Batch, COPY, the
    EF unit of work, the interceptor);
  - each row stores its own format, and is read back and published with its own content type;
  - `OutboxSerializers` read routing (by type, then by format), and its refusal of the plain `Serialize` for an
    overridden type;
  - the interop start-up check, in a host with no publisher, and its refusal of JSON wrapped in zstd;
  - the helper's refusal when another `IOutboxSerializer` is already registered;
  - the write-path allocation gates unchanged.
- `PackageBoundaryTests`: the new package, the core still free of MassTransit, Wolverine and broker references, and the
  Wolverine/JasperFx prefixes in the forbidden lists.
- Stryker: add the new container-free test classes to `mutation/stryker-core.json`'s filter, so the core's new code is
  mutated.

### 11. Docs and measurement

- README:
  - an interop section with one block per path (MassTransit by queue and publish; Wolverine by queue and publish; raw
    JSON; Kafka; the two bus publishers);
  - the consumer-side requirements: `DeployPublishTopology` for interface consumers, `UseMassTransitInterop` +
    Wolverine name, `DefaultIncomingMessage<T>`, and the Wolverine bus publisher's guard settings (Inline,
    `UseSyncRetryBlock`, publisher confirms with tracking) with the losses they cannot prevent;
  - the shape of the stored JSON: the bytes reach the consumer unchanged, and both frameworks read enums as numbers
    (research 1.3, 3.1). A string enum converter in the outbox's `JsonSerializerOptions` makes the consumer fault every
    message while the outbox reports `Published`;
  - the silent-loss traps. One more belongs to them: on MassTransit raw JSON and on the Kafka rider, MassTransit decodes
    `SentTime` from the message id, and that time is wrong for outbox ids (research 1.4);
  - that a dispatcher with `WireFormats` must register every type id, and what a batch of unknown types does (section 5);
  - the window that the retry budget gives a late consumer, and `RetryMissingDestinationAfter` (section 5);
  - the rollout order for a type that already has rows (section 9);
  - replace the raw-JSON workaround text.
- The XML doc at `RabbitMqOutboxPublisher.cs:46` ("This adapter does not produce MassTransit's transport envelope") is
  rewritten.
- `CLAUDE.md`: "thirteen projects" becomes fourteen with the new package in the list, and
  `benchmarks/Outbox.ProducerComparison` joins the harness build list.
- README, serializers section: per-type serializers, and that interop types need a JSON serializer.
- `docs/performance/release-notes.md`: every new public member, and the behaviour changes.
  - Opt-in: `Failed` for missing per-type destinations, text ids on AMQP 1.0 for formatted types, `UnknownType` with
    `WireFormats` (so the dispatcher must register every type id), and no topic auto-creation on the Confluent producer
    with `WireFormats`.
  - For everyone: `OutboxContentMetadata` gains a format (a breaking change); `MassTransitOutboxPublisher` reports a
    lost connection as `Unavailable` and forwards the stored traceparent.
  - With a selector registered: writers store the format per row.
- `docs/performance/options.md`: the new options and what each costs.
- Measurement (CLAUDE.md "Done means"):
  - a BenchmarkDotNet benchmark of the envelope body writer, and of a formatted versus a plain publish setup per message,
    in the existing micro-benchmark project;
  - a write-path case for the per-row format (one serializer versus a selector with overrides) in the existing write
    benchmarks, because the per-row format touches every writer;
  - optionally, a comparison row "raw publisher + MassTransit envelope" next to "MassTransit publisher".

  All are described as not measured until the owner runs them.

## Build order and gates

The parts depend on each other in two places only: the naming rules feed the registry, and the registry feeds the
publishers. So the change is built as steps, and each can be reverted without the others:

0. **Spike, with no library change.** Add the new packages to the test project. Restore and build it and
   `Princz.Outbox.Benchmark`, and time the suite. Prove the Wolverine guard facts of section 8 with the paused-broker
   test and add them to the research document. Gate: all of this holds, or the design changes before any publisher does.
   Done on 2026-11-18: the facts hold, two of them with a correction (research 3.5, "Changed after step 0").
1. **Per-type serializers** (section 9). Done on 2026-11-18.
2. **Naming rules and the registry** (sections 2 to 4). No container. Done on 2026-11-18, with the envelope writer, the
   row check of section 5 and the DI helper with its start-up check (section 9), which the publishers then reuse.
3. **RabbitMQ 0.9.1** (sections 5 and 6). The first end-to-end test passes here, with no new package.
4. **AMQP 1.0, Kafka Confluent, Kafka Dekaf and NATS**, one step each.
5. **`MassTransitOutboxPublisher`** (section 7).
6. **`Princz.Outbox.Transport.Wolverine`** (section 8).

Gates for every step:

- the build has no error, and the whole suite passes on both layouts;
- the allocation and fast-path bounds are unchanged;
- every harness that uses a changed member builds;
- the step's public members and behaviour changes are in the release notes;
- a step that touches a hot path (1, 3 and 4) has its benchmark case, and is described as not measured until the owner
  runs it.

Whether each step is its own commit is the owner's call. The project default is one commit.

## Calls made in this design (the owner can override any)

- The built-in formats live in the core, so there is no new interop package. The 2026-11-12 "No Interop package"
  decision stands.
- The wire-format shapes are internal to the core. Only the `OutboxWireFormats` builder is public, and only the two
  RabbitMQ publishers write a body.
- A type whose destinations all belong to another transport fails `Validate`. It does not fall back to the publisher's
  own routing.
- Non-JSON or encoded rows under an interop format are `Rejected` (dead-lettered), not transcoded. A start-up check stops
  the common cause: an interop type whose serializer is not JSON. The check runs in every host that declares the type,
  and a type that already has rows is switched in the order of section 9.
- A missing destination that came from a wire format is `Failed` (charged and retried), never `Unavailable`. One
  undeployed consumer must not pause the whole outbox.
- On RabbitMQ 0.9.1, a `404` is settled by republishing alone, and the missing exchange is then marked for a fixed time.
  There is no passive pre-check; it can be added if a measurement asks for it.
- The wire-format DI helper logs every type's format once, at Information level. The raw publishers take no logger.
- Names are computed for plain types only. A nested, generic or attributed type throws at registration and asks for the
  name. No queue name is computed.
- A type with a MassTransit and a Wolverine registration is one message. The two merge when body, content type and
  destination agree, and throw otherwise.
- A `Failed` for a missing format destination can carry a retry delay, set per format. The default is none.
- With `WireFormats`, the Confluent producer does not create topics unless the user's configuration says so.
- With no selector registered, every writer sends the same SQL and parameters as today.
- `MassTransitOutboxPublisher` reports a lost connection as `Unavailable`. `WolverineOutboxPublisher` does so only
  through a public signal that a test pins (open call 1).
- Per-type serializers use a selector next to an unchanged `IOutboxSerializer`. The composite refuses the plain
  `Serialize` for overridden types, so no writer can mislabel rows. It is registered once, as `IOutboxSerializer`, and
  the helper throws when another serializer is already registered.
- `MassTransitOutboxPublisher` gets no send to a queue (section 7). The raw RabbitMQ publisher covers that case. It does
  get the outage classification and the trace.
- The envelope carries `messageId`, `correlationId`, `messageType`, `message` and `sentTime` (the time in the row id),
  and nothing else.
- The URN list includes base classes and interfaces, like MassTransit's own publisher.
- `UnknownType` when `WireFormats` is set and the type id is unknown.
- `WolverineOutboxPublisher` sends every type to a named endpoint. There is no send through Wolverine's routing.
- `WolverineOutboxPublisher` returns `Outage` until its guard has passed.

## Open calls for the owner

The design takes a default for each of these, so the builder is not blocked. Each is the owner's to change.

1. **A Wolverine outage without a typed exception** (section 8). Default: `Failed` unless step 6 finds a public
   signal of a lost connection. The other choice is matching the exception message, which turns an outage into
   `Unavailable` today and breaks silently when Wolverine rewords it. (This replaced the call on what the guard may
   read: step 0 found public members for every condition.)
2. **Commits.** Default: the project's rule, one commit. The build order above is written so that each step can be its
   own commit and be reverted alone.
3. **Section 7 changes an existing publisher for every user.** Default: in this change, as step 5, because the goals
   name the bus path. It can be its own change.
4. **Strict naming** (section 4). Default: only plain types get a computed name. The rules for nested, generic and
   attributed types can be added, at the price of their parity tests.
5. **From the first pass, still open:** a bus send to a queue as a stated exception to decision 3 (section 7), and
   transcoding non-JSON rows in place of the rollout order (section 9).

## Left to the builder

Exact type and member names; the options shapes and DI helpers; the header-set caching scheme on each Kafka client; the
pooled-buffer mechanics per transport within the lifetime rules above; how `WolverineOutboxPublisher` reads endpoint
modes, channel-creation options and the durability settings through public members; which exception types mean a lost
connection in each bus publisher, and how the MassTransit publisher forwards the trace; the selector's per-type cache,
and whether a selector commit of one format keeps the scalar insert statement; test fixture structure and which consumer
hosts are shared; the benchmark's exact cases.

## Risks

- **Reimplemented names drift from the frameworks.** Only three rules for plain types are reimplemented. The parity
  tests pin both versions, every name can be overridden, and the README states the reference versions.
- **Wolverine in the test project.** Runtime code generation and JasperFx dependencies may slow the suite or conflict with
  pinned packages. Check the restore and the suite time; static code generation is the fallback.
- **Some evidence is from source only, or from another version.** Wolverine on Kafka and NATS and
  `DeployPublishTopology` come from source. The Wolverine guard facts come from decompiled code. The MassTransit rider
  was probed on Kafka 3.9.1, while the fixture runs 4.4.0. Step 0 and the end-to-end tests are the first real check.
- **A dispatcher that does not register its types stalls.** With `WireFormats`, a batch of unknown type ids at the head
  of the lane stops the drain (section 5). This is documented and counted, not prevented.
- **A consumer later than the retry window leaves dead letters, and replay takes one id per call.**
  `RetryMissingDestinationAfter` widens the window. It does not remove the limit.
- **A missing Kafka topic holds a publish slot until the client gives up on it.** The review estimates 10 to 20 seconds.
  Not measured, and there is no missing-topic mark.
- **The stored JSON may not be in the shape the consumer reads**, for example enums as strings. It is documented, and
  one test covers the default options. Nothing checks a user's own options.
- **The per-row format touches every writer's hot path and SQL, on both layouts.** The write-path allocation gates and
  the layout tests guard it. The write benchmark case measures it, and the change stays described as not measured until
  the owner runs that.
- **The Wolverine bus publisher can still lose a message to a missing queue or binding.** That is Wolverine's own
  behaviour, outside the guard's reach. It is documented and pinned by a test, and the raw publisher is the recommended
  path where it matters.
- **The `404` rule on RabbitMQ 0.9.1 costs one shared-channel close per missing exchange per mark interval.** The
  messages in flight on that channel are republished alone. Not measured. A passive pre-check on a side channel is the
  fallback if a measurement shows a cost.

## Changed in this revision (2026-11-18, after the design review)

The numbers are the review's finding numbers.

**First pass, findings 1 to 6:**

1. Section 7: the `queue:` send through `MassTransitOutboxPublisher` is withdrawn, because it makes MassTransit declare
   the consumer's queue. Goals, non-goals, tests and calls follow.
2. Section 9: the interop check runs in every host that declares the types, and a rollout order is given for a type that
   already has rows.
3. Section 9: the composite serializer is registered once, and the helper throws on a second registration.
4. Section 8: the guard no longer depends on registration order, and the publisher returns `Outage` until it has passed.
5. Sections 5 and 6: every message in flight carries a format-destination flag. On RabbitMQ 0.9.1 the `404` rule is
   "republish alone, then mark the exchange missing"; the passive pre-check is gone.
6. Sections 2, 3 and 6: the wire-format shapes are internal and only the builder is public. Only the two RabbitMQ
   publishers write a body. A destination of another transport fails `Validate`.

The missing-exchange mark is `MissingExchangeRetryDelay`, 5 seconds by default (section 5). The value is not measured.

**Second pass, findings 7 to 22:**

7. Sections 3 and 4: `SendToConsumer<T>` and the endpoint name formatters are cut. Names are computed for plain types
   only; any other type throws and asks for the name.
8. Section 8: the Wolverine-routed path is cut. Every type goes to a named endpoint, and a type without one fails the
   guard.
9. Sections 7 and 8: both bus publishers report a lost connection as `Unavailable`. `MassTransitOutboxPublisher` also
   forwards the stored traceparent.
10. Sections 5 and 6: with `WireFormats`, the Confluent producer does not create topics. Missing-topic and
    missing-stream tests are added.
11. Section 5: a `Failed` for a missing format destination can carry a per-format retry delay. `NO_ROUTE` on a
    `Publish()` destination was named as an owner call, and the owner ruled: `Failed` (decision 7).
12. Section 5: the dispatcher must register every type id when `WireFormats` is set, and the stall that a batch of
    unknown types causes is stated. (Never caching the "unknown" answer and freezing the registry came with the first
    pass.)
13. Section 9: with no selector registered, the write path keeps today's SQL and parameters. The `OutboxContentMetadata`
    break and the `Outbox.ProducerComparison` build are named.
14. Constraints, section 10 and the build order: "both already used in this repo" is corrected, a spike is step 0, and
    the id, correlation id and trace are asserted in every end-to-end test.
15. Sections 10 and 11: the shape of the stored JSON is a README requirement, with one end-to-end test.
16. A new "Build order and gates" section.
17. Section 3: a MassTransit and a Wolverine registration for one type merge or throw. `MassTransitInterop()` on the
    Wolverine builder replaces the "Wolverine name" setting of the MassTransit envelope.
18. Section 3: the envelope has no `conversationId`, and `sentTime` is the time in the row id.
19. Section 5: the per-type log line comes from the DI helper's start-up check, because no raw publisher takes a logger.
20. Section 10: tests for the two Kafka `PublishAloneAsync` copies, the envelope buffer with `ZeroCopyBody`,
    `UnknownType` and a deleted exchange.
21. Small corrections: the XML doc at `RabbitMqOutboxPublisher.cs:46`, the hard-coded lists of `PackageBoundaryTests`,
    and "thirteen projects" in `CLAUDE.md`. The review asked for "item 11" of the sample review. Item 9 is the right one
    for the raw-JSON workaround, so the reference stays and the word "fiddly", which is item 11's, is gone.
22. Section 11: the `SentTime` trap on MassTransit raw JSON and the Kafka rider is a README item.

Not changed: the research document. The review's four notes on it (the probe code is not kept, the guard facts are
missing, the `queue:` send against a quorum queue was never probed, the rider was probed on Kafka 3.9.1) stay open; step
0 of the build order covers the guard facts.

## Changed after step 0 (2026-11-18)

Step 0 ran on branch `feat/masstransit-wolverine-interop`. `WolverineGuardFactsTests` pins its results, and research 3.5
records them.

1. The three guard facts hold: only an inline endpoint awaits the transport; without `UseSyncRetryBlock` a send to a
   stopped broker returns normally and the message is lost; with it the send throws after about 0.5 s.
2. Condition 4 of the guard reads two members. `ServerlessWithOutbox` turns confirms on without touching
   `ChannelCreationOptions`, so a check of the options alone would refuse that mode.
3. Every guard condition has a public member, so the old open call 1 (what the guard may read) is settled. Its place is
   taken by the outage question: the stopped-broker exception is a plain `InvalidOperationException`, so section 8 now
   charges an outage as `Failed` until step 6 finds a public signal.
4. Two build facts, not design changes: WolverineFx brings the NewId package, which clashes with `MassTransit.NewId` in
   `Princz.Outbox.Benchmark` (the project now aliases it), and a Wolverine host needs `WolverineFx.RuntimeCompilation`
   or `TypeLoadMode.Static`.
