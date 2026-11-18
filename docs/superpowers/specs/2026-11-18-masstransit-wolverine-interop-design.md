# MassTransit and Wolverine interop design

Date: 2026-11-18. Branch: `ccr-e424345e-6rp1y4`, from `feature/stryker-mutation-testing` (PR #15).
Evidence: `docs/design/2026-11-18-masstransit-wolverine-wire-research.md` (the wire research, probe-verified). Section
numbers like "research 1.4" point there.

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
workaround on the MassTransit side, which the sample review called fiddly (`docs/reviews/2026-11-13-sample-app-experience.md`
item 9). The raw publishers are 2.6 times faster than going through MassTransit's bus (README, publisher comparison), so
interop should not force users back onto the slow path.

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

## Goals

- A per-message-type **wire format** setting that every raw publisher honours: destination, body shape, type name,
  content type and extra headers.
- Built-in formats for MassTransit (envelope, raw JSON, Kafka rider) and Wolverine (native, raw JSON), computed **without
  referencing MassTransit or Wolverine**, so a producer needs neither package nor licence.
- Destinations: "send to this consumer's queue", "publish to the framework's type exchange", or an explicit exchange,
  routing key, topic or subject, per message type.
- `MassTransitOutboxPublisher` can send to a consumer's queue as well as publish.
- `WolverineOutboxPublisher` publishes through Wolverine and keeps the outbox's at-least-once promise.
- A serializer can be chosen per message type, so interop types are stored as plain JSON next to rows in other formats.
- The row id stays the message id end to end (MassTransit `MessageId`, Wolverine `Envelope.Id`, AMQP `message_id`), and
  the correlation id and trace carry over.
- Mistakes fail loudly where the frameworks would lose data silently (research 1.1, 3.1, 3.3).

## Non-goals

- Declaring topology (owner decision 3). Interface-binding setup is documented for consumers instead
  (`DeployPublishTopology`, research 1.6).
- CloudEvents, NServiceBus, MassTransit's MessagePack/XML/BSON formats, MassTransit v9, MassTransit's SQL transport.
- Transcoding non-JSON rows (MessagePack, MemoryPack, zstd) into JSON at publish time. Rows of interop types must be
  stored as plain JSON, which per-type serializers make possible without changing the rest of the outbox. Rows already
  stored in another format before the switch are rejected, and replay does not fix them.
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

- .NET 10. MassTransit 8.5.12 and WolverineFx 6.59.1 are the reference versions (both already used in this repo); name
  computations must match them and be tested against them.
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
   JSON spliced into envelopes byte for byte. Costs: five hot paths change, and the frameworks' naming rules are
   reimplemented (guarded by tests against the real frameworks, with an override for every name).
2. **Use the frameworks' own serializers and naming in the producer, without their buses.** Exact names for free, but
   every producer takes MassTransit (v9 is commercial) and WolverineFx (with its code generation) as dependencies, the
   versions couple, and every message is deserialized and serialized again. Rejected.
3. **A decorator in front of any publisher that rewrites the content.** Needs no publisher change and was probe-verified
   for the MassTransit envelope on RabbitMQ 0.9.1. It cannot set `type`, headers or a per-type exchange, so it cannot
   serve Wolverine at all. Rejected.

## Design

### 1. Concepts

- **Wire format**: how messages of one type go on the wire for one transport. It has a destination, a body (the stored
  bytes as they are, or a body writer), a content type, a type name, and extra headers. It is resolved once per type id
  per publisher and cached, the way `RoutingKeyForType` is today.
- **Transport kind**: RabbitMQ (both AMQP 0.9.1 and 1.0, because consumers read through 0.9.1, research 5), Kafka
  (Confluent and Dekaf) and NATS. A format is resolved for a kind, because the same framework needs different wire shapes
  on different transports (MassTransit: envelope on RabbitMQ, raw JSON with headers on Kafka).
- **Wire format registry**: maps CLR message types to format settings. Users fill it in once and give it to the
  publishers. A type with no entry keeps today's wire format.

### 2. Contracts (`Princz.Outbox.Abstractions`, namespace `Princz.Outbox`)

A sketch. Exact names and shapes are the builder's call, within these semantics:

```csharp
public enum OutboxWireTransport { RabbitMq, Kafka, Nats }

public interface IOutboxWireFormats
{
    /// The format for this type id on this transport; null keeps the publisher's own format. Called once per type id per
    /// publisher; the result is cached for the publisher's lifetime.
    OutboxWireFormat? Resolve(int typeId, OutboxWireTransport transport);

    /// Throws when a configured type cannot be sent on this transport (e.g. MassTransit on NATS). Publishers call it when
    /// they are created.
    void Validate(OutboxWireTransport transport);
}

public sealed class OutboxWireFormat
{
    public OutboxWireDestination? Destination { get; init; }   // null: the publisher's own routing for this type
    public string? TypeName { get; init; }                     // replaces the type id in `type`
    public string? ContentType { get; init; }                  // null: from the stored format, as today
    public IReadOnlyList<OutboxWireHeader> Headers { get; init; } = [];
    public IOutboxWireBody? Body { get; init; }                // null: the stored bytes as they are
    public bool RequiresJson { get; init; }                    // reject rows not stored as Json without encoding
}

/// RabbitMQ: a queue (default exchange, routing key = queue) or an exchange and routing key. Kafka: a topic. NATS: a subject.
public sealed record OutboxWireDestination(...);

/// A header whose value is a constant (an URN list, a type name) or one of the row's stored values: its id ("D"), its
/// correlation id ("D", written only when the row has one) or its traceparent (written only when one was recorded).
public readonly record struct OutboxWireHeader(string Name, OutboxWireValue Value, string? Constant = null);

public interface IOutboxWireBody
{
    /// Exact byte length of the wire body for this message.
    int GetLength(in OutboxStoredMessage message);
    /// Writes exactly GetLength(message) bytes.
    void Write(in OutboxStoredMessage message, Span<byte> destination);
}
```

The exact-length body contract lets Kafka (Confluent) write straight into its exact-length scratch array, and the other
publishers rent one pooled buffer. Every per-message value comes from the stored row or the clock, so a format never needs
a callback per message.

### 3. Built-in formats (`Princz.Outbox` core, namespace `Princz.Outbox`)

They need no dependency beyond System.Text.Json, so they belong in the core (CLAUDE.md: code goes where its dependency
is). No new interop package.

**Registry and builder.** A public `OutboxWireFormats : IOutboxWireFormats`, keyed by CLR type and resolved through
`MessageTypeHelper`, so types can be registered before or after it is built. A DI helper registers it as a singleton, and
each raw publisher's options get a `WireFormats` property. API shape (builder's call):

```csharp
var formats = new OutboxWireFormats()
    .MassTransit<OrderPlaced>(m => m.SendToQueue("order-placed"))             // envelope on RabbitMQ
    .MassTransit<PaymentCaptured>(m => m.Publish().RawJson())                 // type exchange, raw JSON + MT-MessageType
    .MassTransit<OrderShipped>(m => m.SendToConsumer<OrderShippedConsumer>(MassTransitEndpointNaming.KebabCase))
    .MassTransit<StockReserved>(m => m.ToTopic("stock"))                      // Kafka rider
    .Wolverine<ShipmentRequested>(w => w.SendToQueue("shipments"))            // raw JSON + type = Wolverine name
    .Wolverine<InvoiceIssued>(w => w.Publish())                               // conventional exchange = type name
    .Wolverine<AuditEntry>(w => w.RawJson().ToSubject("audit.entries"));      // DefaultIncomingMessage listeners, NATS
```

Every computed name can be overridden per type: MassTransit URNs (the list), entity name and queue; Wolverine type name,
exchange and queue; topics and subjects.

**Wire contract per format and transport.** "As today" means what the publisher already writes: `message_id` = the row
id, `correlation_id` when stored, `content_type` from the stored format, the `traceparent` header, persistence.

| Format | Transport | Body | Content type | `type` | Extra headers |
|---|---|---|---|---|---|
| MassTransit envelope (default for MassTransit on RabbitMQ) | RabbitMQ | envelope (below) | `application/vnd.masstransit+json` | as today (the type id), or the Wolverine name if set for Wolverine `UseMassTransitInterop` listeners | `MT-Activity-Id` = traceparent |
| MassTransit raw JSON | RabbitMQ | stored JSON | `application/json` | as today | `MT-MessageType` = URNs joined by `;` with no spaces; `MT-Activity-Id` |
| MassTransit (the only shape on Kafka) | Kafka | stored JSON | as today | as today | `MessageId` = row id, `CorrelationId` when stored, `MT-Activity-Id` |
| MassTransit | NATS | not supported: `Validate` throws | | | |
| Wolverine native (default for Wolverine) | RabbitMQ | stored JSON | `application/json` | Wolverine type name | `parent-id` = traceparent |
| Wolverine native | Kafka, NATS | stored JSON | as today (`content-type` header) | Wolverine type name | `message-type` = type name, `id` = row id, `parent-id` |
| Wolverine raw JSON | any | stored JSON | as today | as today | none (for `DefaultIncomingMessage<T>` / `ReceiveRawJson<T>` listeners) |

On AMQP 1.0, `type` is sent as the `x-basic-type` annotation, extra headers as string application properties, and ids as
`D` text whatever `IdFormat` says, because neither framework parses `urn:uuid:` ids (research 5). The body stays a single
data section.

**The MassTransit envelope.** UTF-8, no BOM, compact, property order fixed:

```json
{"messageId":"<row id D>","correlationId":"<D, only when stored>","conversationId":"<row id D>",
 "messageType":["<URN of T>","<URNs of its valid base classes and interfaces>"],"message":<stored JSON bytes>,
 "sentTime":"<UTC now, round-trip format, 28 bytes>"}
```

- The stored bytes are spliced in unchanged. Everything except the ids, the stored JSON and `sentTime` is built once per
  type, already escaped.
- `conversationId` = the row id follows MassTransit's own rule for a new conversation. `sentTime` is the time of the
  send, as in MassTransit; its fixed length keeps `GetLength` exact.
- The URN list mirrors MassTransit's publisher (research 1.2): T, then each valid base class and interface, honouring
  `[MessageUrn]` (inherited), so consumers of interfaces match. Overridable.
- No `sourceAddress`, `destinationAddress`, `headers` or `host`: all optional (research 1.1).

**Destinations on RabbitMQ.** `SendToQueue(q)` = exchange `""`, routing key `q`. MassTransit `Publish()` = exchange
`EntityName(T)` with key `""`. Wolverine `Publish()` = exchange `[prefix-]TypeName(T)` with key `""`. `ToExchange(x, rk)`
is explicit. A format without a destination for the resolving transport (for example a queue destination on a Kafka
publisher) leaves the publisher's own routing for that type. A queue destination ignores the publisher's `Exchange`.

### 4. Naming rules (core, framework-free)

Each mirrors the reference version and is tested against the real implementation in the test project (which references
both frameworks):

- MassTransit URN (research 1.2): `urn:message:Ns:Name`, `Outer+Inner`, `Name[[Ns:Arg],[...]]`, and `[MessageUrn]`
  (inherited, `useDefaultPrefix`). The URN list adds valid base classes and interfaces.
- MassTransit entity name (research 1.6): `Ns:Name`, `Outer-Inner`, `Name--Arg--`, and `[EntityName]` (inherited).
- MassTransit endpoint name from a consumer type (research 1.6 table): default, kebab-case and snake-case, with prefix and
  `includeNamespace`. A trailing `Consumer` is removed. A generic consumer uses its last type argument.
- Wolverine type name (research 3.2): `[MessageIdentity]` with `.Vn`, `FullName`, the nested `Outer_FullName` form, and
  generic names without namespaces.
- Attributes are found by their full type name (`MassTransit.MessageUrnAttribute`, `MassTransit.EntityNameAttribute`,
  `Wolverine.Attributes.MessageIdentityAttribute`), through `CustomAttributeData`, with base classes searched where the
  framework searches them. Neither framework is referenced.

### 5. Validation and outcomes

- `RequiresJson` is set for every built-in format. A row stored in another format or with an encoding is
  `OutboxPublishResult.Rejected` with an error that names the type, the format and the fix. The MassTransit envelope also
  rejects stored content that is not a JSON object (first non-whitespace byte `{`, no BOM). The error says that the
  type's serializer must be JSON (section 9) and that replay does not fix a row already stored in another format.
- When a publisher has `WireFormats` and a row's type id is not registered in this process, the result is
  `OutboxPublishStatus.UnknownType` (released, no retry, counted), as `MassTransitOutboxPublisher` does: the publisher
  cannot know which format the row needs. Without `WireFormats` nothing changes.
- Names are checked when a format is built: URNs and type names must be non-empty with no leading or trailing whitespace,
  and URNs may not contain `;`. Ids are always written as `D` GUIDs, never empty.
- `Validate(transport)` runs when each publisher is created: MassTransit on NATS, and an explicit envelope on Kafka,
  throw.
- **A missing destination that came from a wire format is `Failed` for that message**: charged, retried by
  `RetryIntervals`, and dead-lettered (replayable) when the retries run out. This is owner decision 3 ("a missing queue
  or exchange is a retried failure"). It matters because the dispatcher turns a batch of nothing but `Unavailable` into
  an outage: no retry spent, dispatch paused (`OutboxDispatcher.cs:146-189`). Type exchanges and conventional queues
  exist only once their consumer has started (research 1.6, 3.4), so one undeployed consumer would otherwise stall every
  type. The publisher's own fixed exchange, queue, topic or subject keeps today's classification (`Outage`,
  `Unavailable`). The README says a consumer deployed later than the retry budget leaves dead letters to replay.
- **RabbitMQ 0.9.1:**
  - A `NO_ROUTE` return for a format destination is `Failed`.
  - A `404` closes the channel and interrupts every message on it. So before the first send to an exchange that came from
    a wire format, the publisher checks it with `ExchangeDeclarePassiveAsync` on a dedicated side channel; a passive
    declare creates nothing. It caches "exists" for its lifetime, and caches "missing" for about the first retry
    interval, failing those sends without touching the shared channels. A `404` that still arrives (the exchange was
    deleted later) is attributed to the message whose exchange the close reply names. That message is `Failed`; the
    others are `Interrupted` and republished alone, as today.
  - Queue destinations go through the default exchange, which always exists, so they need no check.
- **AMQP 1.0:** links are keyed by the full address (exchange and key, or queue), so formats with per-type exchanges get
  their own links. A missing target (link refused, or the message settled Released) for a format destination is
  `Failed`. A failing link affects only its own address.
- **Kafka and NATS:** an unknown topic, or no stream for a subject, is `Failed` when the topic or subject came from a wire
  format.
- **Visibility:** each publisher logs, once per type at Information level, the resolved destination, type name, URNs or
  Wolverine name, and body shape. A wrong name is then one log line away, because the frameworks themselves lose such
  messages silently (`_skipped`, Wolverine's "No known handler").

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
  under extra names reuses the waiter's canonical buffer. A body from `IOutboxWireBody` goes in a pooled buffer that lives
  until the client is done with it: with `ZeroCopyBody` through the `bodyOwner` overload, otherwise until the publish
  call returns.
- **AMQP 1.0** (`Amqp10Messages.Create`): body, `x-basic-type`, application properties, text ids and per-address links.
  It already allocates per message, so a pooled body buffer is returned after the synchronous encode.
- **Kafka Confluent** (`KafkaMessageScratch.Fill`): the body is written into the exact-length scratch array; header sets
  are cached per format and optional-header combination. `PublishAloneAsync` copies options by hand
  (`KafkaOutboxPublisher.cs:214-218`) and must copy `WireFormats` too.
- **Kafka Dekaf** (`KafkaDekafRecordHeaders.Fill`, the `message.Content` arguments): a body buffer must outlive a send
  whose fate is unknown. It goes back to a pool only after a delivery report, and is dropped after a failed or canceled
  send, as the header sets are today. The size check applies to the wire body. `PublishAloneAsync` copies the option.
- **NATS** (`SendAsync`): headers and body. The client copies before returning, so a pooled buffer is returned in the
  `finally`.

### 7. `MassTransitOutboxPublisher`: send to a consumer's queue

- New options (builder's shape): per message type, either publish (today's behaviour, the default) or send to a queue.
- A queue is named either explicitly or as `SendToConsumer<TConsumer>()`. The latter resolves the name from the bus's own
  `IEndpointNameFormatter` and the consumer's definition in DI, so it matches `ConfigureEndpoints` exactly.
- Sending uses `ISendEndpointProvider.GetSendEndpoint(new Uri("queue:" + name))`, cached per type, with the existing
  `MessageIdPipe` adapted to `SendContext`. `queue:` is MassTransit's own send address. MassTransit declares the queue as
  a classic queue without arguments, as it always does; the outbox declares nothing itself.
  - A missing consumer then still gets its messages, because the queue exists. A consumer endpoint with queue arguments
    (`SetQuorumQueue`, a TTL) answers with a loud `406` instead.
  - Each type can therefore take a full MassTransit send address instead (`exchange:<queue>` or a `rabbitmq://` URI).
    The README states the trade-off: `exchange:` avoids the `406`, but loses messages sent before the consumer has bound
    its queue.
  - An end-to-end test against a quorum-queue consumer pins what actually happens.
- `AddMassTransitOutboxPublisher` gains an overload that takes the options. The existing overload keeps its behaviour.

### 8. `WolverineOutboxPublisher` (new package `Princz.Outbox.Transport.Wolverine`)

- Depends on WolverineFx and WolverineFx.RabbitMQ 6.59.1 (added to `Directory.Packages.props`) and the core. The name follows the
  `Transport.<technology>` category, so CI filters and `PackageBoundaryTests` patterns apply. Its csproj follows the
  MassTransit package's conventions.
- **Endpoint-routed types** (the default when an endpoint is configured): `IMessageBus.EndpointFor(name or Uri)` and
  `IDestinationEndpoint.SendRawMessageAsync(byte[], Type, Action<Envelope>)`. The stored JSON goes as it is, with
  `Envelope.Id` = row id, `CorrelationId` and `ParentId` (traceparent) set in the callback. No re-serialization; one
  `byte[]` copy per message, because the API takes an array.
- **Wolverine-routed types** (no endpoint configured): deserialize with `IOutboxSerializer` and send through Wolverine's
  routing (`SendAsync`, which throws when no route exists, so "no subscriber" is a failure, not a silent success). The
  builder finds how to set `Envelope.Id` to the row id on this path. If 6.59.1 offers no supported way, document that
  Wolverine's durable-inbox deduplication does not work for routed types, and recommend endpoint routing.
- **At-least-once guard (owner decision 5).** The outbox must not report `Published` before the broker accepted the
  message. In WolverineFx 6.59.1 three things stand in the way (found by the design review in the decompiled packages):
  - only an `Inline` sending agent awaits the transport;
  - `InlineSendingAgent` posts through JasperFx's `RetryBlock`, which logs a failure, retries it in the background and
    returns normally, unless `Durability.UseSyncRetryBlock` is set;
  - `WolverineRabbitMqChannelOptions.PublisherConfirmationsEnabled` and `PublisherConfirmationTrackingEnabled` are off by
    default. Only `DurabilityMode.ServerlessWithOutbox` (`RabbitMqTransport.RequirePublisherConfirms`) turns them on.

  So the guard, run by an `IHostedService` that the registration helper adds and that starts after Wolverine's, fails
  start-up, naming each offending endpoint and the setting that fixes it, unless all of the following hold:
  1. every endpoint the outbox sends to is a RabbitMQ endpoint (Wolverine's Kafka, NATS and other transports are refused
     in this change);
  2. every such endpoint is `Inline`;
  3. `Durability.UseSyncRetryBlock` is true;
  4. the RabbitMQ transport creates its channels with publisher confirmations and tracking. Check this by evaluating
     the transport's channel-creation options on a fresh options object, or by finding `ServerlessWithOutbox`.

  The package therefore references WolverineFx.RabbitMQ 6.59.1 as well as WolverineFx. For routed types, the same checks
  run on the resolved routes at first use per type, and a failing route returns `Failed` with the explanation instead of
  sending.
- **What Wolverine still loses silently, documented in the README.** Outside `ServerlessWithOutbox`, Wolverine publishes
  without `mandatory`, so a send to a missing queue, or to an exchange with no binding, is confirmed and dropped. Even in
  that mode `mandatory` covers queue endpoints only. MassTransit's bus publish has the same trap today. The README
  recommends the raw RabbitMQ publisher with the Wolverine format where that matters: it sends with `mandatory` and
  confirms. A test pins the missing-queue behaviour, so a Wolverine upgrade that changes it is noticed.
- `UnknownType` for an unregistered type id; outcomes are classified like the MassTransit publisher's.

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
  overrides, registered by a DI helper as both interfaces:
  - **Reads** (`Deserialize*`, used by the MassTransit and Wolverine bus publishers) go to the type's serializer when its
    format matches the row's. Otherwise they go to the first serializer, default first, that writes the row's format; if
    none does, they throw `InvalidDataException` as the contract says.
  - **`GetContentType`** maps a custom format through the serializer that writes it.
  - **The plain `Serialize` methods** throw `InvalidOperationException` for an overridden type, naming the selector. A
    writer that does not ask the selector would otherwise store the default's format on that type's rows, mislabelling
    them silently.
- **Writers:** every writer asks the selector once per type, with no allocation: a cache per type, and no lookup at all
  when the registered serializer is not a selector. It stores each row's format:
  - `OutboxContentMetadata` and the array buffer gain a format;
  - the UNNEST insert takes a per-row `smallint[]` in place of the scalar, in the named and positional variants, for
    `SingleTable` and `Split`;
  - COPY writes each row's format; the batch insert binds it per statement;
  - the EF unit of work and the interceptor set it per entity.

  A writer may keep the scalar statement when every row of a commit has the same format (the builder's call). Either way,
  the write-path allocation gates must hold.
- **Interop link:** the wire-format DI helper registers a start-up check. Every type with an interop format must resolve
  to a serializer that writes `Json`, or the host fails to start, naming the type and the fix (`For<T>(json serializer)`).
  The per-row `Rejected` check of section 5 still catches encodings (zstd) and rows written before the switch.

### 10. Tests

Container tests use the existing fixtures (RabbitMQ, Kafka, NATS Testcontainers) and real consumers. The test project
references `MassTransit.Kafka` 8.5.12, WolverineFx RabbitMQ, Kafka and NATS 6.59.1, and the runtime code generation
package Wolverine needs.

- **Naming parity (no container):** URNs, URN lists, entity names, endpoint names (all three formatters, prefix,
  namespace, generic and nested consumers), and Wolverine type names (plain, nested, generic, `[MessageIdentity]` with
  version). Each is compared with the framework's own implementation over a shared set of contract types.
- **Body and header writers (no container):** envelope bytes (golden), exact `GetLength`, splice of the stored JSON
  unchanged, correlation present and absent, rejection of non-JSON, non-object and encoded rows.
- **End to end on RabbitMQ 0.9.1:**
  - envelope to a default MassTransit endpoint by queue, and by type exchange to a subscribed consumer;
  - raw JSON with `MT-MessageType` filtering on a raw endpoint;
  - Wolverine native by queue and by conventional exchange;
  - Wolverine raw JSON to a `DefaultIncomingMessage<T>` listener;
  - envelope plus Wolverine name to a `UseMassTransitInterop` listener.

  Each asserts the received `MessageId`/`Envelope.Id`, the correlation id and the trace parent, and that `_skipped`,
  `_error` and the Wolverine dead-letter queue stay empty.
- **Failure modes:**
  - A missing queue, or a missing per-type exchange, is `Failed`: charged, and dispatch is not paused. For the exchange,
    the shared channels stay open thanks to the passive check, and a batch of other types in the same dispatch is
    published.
  - A non-JSON row is `Rejected`.
- **Interface consumer:** a consumer of an interface receives a `Publish()`ed message when its bus sets
  `DeployPublishTopology` (research 1.6, source only so far). If that setting is not enough, the test pins the
  consumer-side step that works, and the README documents it. Decision 3 stays.
- **AMQP 1.0:** envelope to MassTransit and Wolverine native, through RabbitMQ's conversion, including `IdFormat.Uuid`
  being overridden to text ids for formatted types.
- **Kafka (Confluent and Dekaf):** a MassTransit rider `TopicEndpoint<T>` and a Wolverine Kafka listener.
- **NATS:** a Wolverine NATS listener, and `Validate` refusing MassTransit.
  - WolverineFx.Nats 6.59.1 depends on NATS.Net 2.8.2, while the library's publisher uses NATS.Client 3.3.2. Try the
    listener in process first.
  - If the mixed versions break at runtime, the listener runs as a small child-process console project that references
    only WolverineFx.Nats. It reports what it received over a NATS reply subject. Everything else stays in
    `Princz.Outbox.Test`.
- **MassTransitOutboxPublisher:** `SendToQueue` and `SendToConsumer` reach only that endpoint.
- **WolverineOutboxPublisher:**
  - endpoint-routed and routed types, with the row id kept;
  - start-up refused for each failed guard condition (non-Inline endpoint, `UseSyncRetryBlock` off, confirms off, a
    non-RabbitMQ endpoint), and the same refusal on first use of a routed type;
  - with the guard satisfied, a broker that does not confirm (a paused connection, the existing `PausableTcpProxy`)
    does not report `Published`;
  - a send to a missing queue outside `ServerlessWithOutbox`, pinned as confirmed and dropped (the documented trap).
- **Allocation:** the existing bounds unchanged on the default path. Add a bound for a Wolverine-native RabbitMQ publish,
  which is headers only.
- **Per-type serializers, on both layouts:**
  - one commit mixing a JSON type with MessagePack and MemoryPack types, through every writer (Array, Batch, COPY, the
    EF unit of work, the interceptor);
  - each row stores its own format, and is read back and published with its own content type;
  - `OutboxSerializers` read routing (by type, then by format), and its refusal of the plain `Serialize` for an
    overridden type;
  - the interop start-up check;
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
  - the silent-loss traps;
  - replace "This adapter does not produce MassTransit's transport envelope" and the raw-JSON workaround text.
- README, serializers section: per-type serializers, and that interop types need a JSON serializer.
- `docs/performance/release-notes.md`: every new public member, and the behaviour changes.
  - Opt-in: `Failed` for missing per-type destinations, text ids on AMQP 1.0 for formatted types, and `UnknownType` with
    `WireFormats`.
  - For everyone: writers store the format per row.
- `docs/performance/options.md`: the new options and what each costs.
- Measurement (CLAUDE.md "Done means"):
  - a BenchmarkDotNet benchmark of the envelope body writer, and of a formatted versus a plain publish setup per message,
    in the existing micro-benchmark project;
  - a write-path case for the per-row format (one serializer versus a selector with overrides) in the existing write
    benchmarks, because the per-row format touches every writer;
  - optionally, a comparison row "raw publisher + MassTransit envelope" next to "MassTransit publisher".

  All are described as not measured until the owner runs them.

## Calls made in this design (the owner can override any)

- The built-in formats live in the core, so there is no new interop package. The 2026-11-12 "No Interop package"
  decision stands.
- Non-JSON or encoded rows under an interop format are `Rejected` (dead-lettered), not transcoded. A start-up check stops
  the common cause: an interop type whose serializer is not JSON.
- A missing destination that came from a wire format is `Failed` (charged and retried), never `Unavailable`. One
  undeployed consumer must not pause the whole outbox.
- On RabbitMQ 0.9.1, a per-type exchange gets a passive check on a side channel before its first use. A passive
  declare creates nothing, so this keeps decision 3, and it keeps a missing exchange from closing the shared channels.
- Each publisher logs every type's resolved format once, at Information level.
- Per-type serializers use a selector next to an unchanged `IOutboxSerializer`. The composite refuses the plain
  `Serialize` for overridden types, so no writer can mislabel rows.
- `MassTransitOutboxPublisher` can also take a full send address per type (`exchange:` or a URI), for consumer queues
  with arguments.
- The envelope carries `messageId`, `correlationId`, `conversationId`, `messageType`, `message` and `sentTime` (send
  time), and nothing else.
- The URN list includes base classes and interfaces, like MassTransit's own publisher.
- `UnknownType` when `WireFormats` is set and the type id is unknown.
- `MassTransitOutboxPublisher` sends to `queue:` addresses (MassTransit's convention), not `exchange:`.
- `SendAsync` semantics (no route is a failure) for Wolverine-routed types.

## Left to the builder

Exact type and member names; the options shapes and DI helpers; the header-set caching scheme on each Kafka client; the
pooled-buffer mechanics per transport within the lifetime rules above; how `WolverineOutboxPublisher` reads endpoint
modes, channel-creation options and the durability settings, and sets the envelope id on routed sends in 6.59.1; the
selector's per-type cache and whether a single-format commit keeps the scalar insert statement; test fixture structure and which consumer hosts are shared; the
benchmark's exact cases.

## Risks

- **Reimplemented names drift from the frameworks.** The parity tests pin both versions, every name can be overridden,
  and the README states the reference versions.
- **Wolverine in the test project.** Runtime code generation and JasperFx dependencies may slow the suite or conflict with
  pinned packages. Check the restore and the suite time; static code generation is the fallback.
- **The Wolverine-routed path cannot set the envelope id.** The endpoint-routed path is the recommended one.
- **Kafka and NATS behaviour for Wolverine comes from source only.** The end-to-end tests are its first real check.
- **The per-row format touches every writer's hot path and SQL, on both layouts.** The write-path allocation gates and
  the layout tests guard it. The write benchmark case measures it, and the change stays described as not measured until
  the owner runs that.
- **The Wolverine bus publisher can still lose a message to a missing queue or binding.** That is Wolverine's own
  behaviour, outside the guard's reach. It is documented and pinned by a test, and the raw publisher is the recommended
  path where it matters.
