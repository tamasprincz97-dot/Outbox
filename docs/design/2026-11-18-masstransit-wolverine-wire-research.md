# MassTransit and Wolverine on the wire: what a producer outside their buses must send

Research of 2026-11-17/18 for the interop design (`docs/superpowers/specs/2026-11-18-masstransit-wolverine-interop-design.md`).
It answers one question: what must a publisher that runs neither MassTransit nor Wolverine put on the wire, and where must
it send it, so that their consumers handle the message?

## Method and limits

- Versions: MassTransit 8.5.12 (with MassTransit.Kafka 8.5.12), WolverineFx 6.59.1 (RabbitMQ, Kafka and NATS
  transports), RabbitMQ 4.4.0, RabbitMQ.Client 7.2.2 to 7.3.0-beta.0, RabbitMQ.AMQP.Client 1.4.1, Kafka 3.9.1.
- Every RabbitMQ claim below was observed with a probe unless it says "source". Each probe ran a real MassTransit bus or
  Wolverine host against a RabbitMQ container. It captured what the framework itself sends, and sent hand-made messages
  with plain RabbitMQ.Client to see which ones the consumer handled. Source claims cite the framework source at the
  pinned tag. A second agent checked each topic against the source and probes and corrected six claims; the corrections
  are folded in.
- Kafka for MassTransit was probed. Kafka and NATS for Wolverine come from source only, and so do NServiceBus, CloudEvents
  on MassTransit, MassTransit's MessagePack/XML/BSON serializers and MassTransit v9.
- The probe code is not kept in the repository. The integration tests of the interop work replace it; section 3.5
  is the first of them.

## 1. MassTransit 8.5.12 on RabbitMQ

### 1.1 The envelope (`application/vnd.masstransit+json`)

What MassTransit itself sends for `Publish(new OrderPlaced(...))`: exchange `Probe.Contracts:OrderPlaced`, routing key
`""`, `content_type=application/vnd.masstransit+json`, `delivery_mode=2`, `message_id` = the envelope `messageId`, no
`type`, no `MT-*` headers (with an ActivityListener on MassTransit's source it adds `MT-Activity-Id`). The body is UTF-8
without a BOM:

```json
{"messageId":"d5150000-440d-8cbc-4ad3-08df44fc2584","requestId":null,"correlationId":null,
 "conversationId":"d5150000-440d-8cbc-6bfa-08df44fc2586","initiatorId":null,
 "sourceAddress":"rabbitmq://host/vhost/bus-name?temporary=true","destinationAddress":"rabbitmq://host/Probe.Contracts:OrderPlaced",
 "responseAddress":null,"faultAddress":null,"messageType":["urn:message:Probe.Contracts:OrderPlaced"],
 "message":{"orderId":"8d2b5f8e-...","amount":"1234.5600","tier":2,...},"sentTime":"2026-11-17T10:00:00.1234567Z",
 "headers":{},"host":{...}}
```

What a consumer needs (66 hand-made messages):

- The body is a JSON object, UTF-8, no BOM. `message` is a non-null JSON **object** (a JSON string fails).
- `messageType` is an array that contains the consumer's URN for its message type, compared case-insensitively, with no
  trimming. Extra entries are harmless. A URN without the `urn:message:` prefix does not match.
- Everything else is optional. The smallest accepted envelope is `{"messageType":["urn:message:Ns:Type"],"message":{...}}`.
  Absent ids, addresses, `sentTime` and `expirationTime` give null on `ConsumeContext`; absent `headers` and `host` give
  empty values.
- Ids that are present must be GUID strings (`D`, `N`, `B` or `P`). Any other string throws when the id is first read:
  with tracing on, before the consumer runs; without it, after the consumer has run, and the message still goes to
  `_error`. A numeric id faults during deserialization. Addresses that are present must be absolute URIs, with the same
  failure modes.
- In envelope mode the AMQP `message_id`, `correlation_id` and `type` properties and the `MT-MessageType` header are not
  used for the message. The envelope's ids win.
- A message whose URNs match no consumer on the endpoint moves silently to `<queue>_skipped`. A fault moves it to
  `<queue>_error`. Both queues are created on first use.

### 1.2 Message type URNs

- `urn:message:<Namespace>:<Name>`; nested `urn:message:<Ns>:<Outer>+<Inner>`; generic
  `urn:message:<Ns>:<Name>[[<ArgNs>:<ArgName>],[...]]` (arity suffix removed, each argument with its own namespace).
- `[MessageUrn("x")]` gives `urn:message:x` (`[MessageUrn("scheme:x", false)]` gives `scheme:x`). The attribute is
  inherited by derived classes. A type with the attribute is matched only by its custom URN.
- MassTransit's publisher lists the type's URN, then every base class and interface that is a valid message type: it has
  a namespace, is not in `System.*`, and is not a core-library or context type. Matching is by URN only, with no
  inference: a consumer of `IOrderEvent` receives the message only when its URN is listed.
- The producer's own CLR type does not matter. Any producer can reach a consumer of `Probe.Contracts.OrderPlaced` by
  writing that URN.

### 1.3 JSON

MassTransit reads with `PropertyNameCaseInsensitive`, camelCase naming, comments skipped, trailing commas allowed, and the
converters `StringDecimalJsonConverter`, `SystemTextJsonMessageDataConverter` and `SystemTextJsonConverterFactory`.
Payloads written with `JsonSerializerDefaults.Web` or the default options both work. Decimals may be numbers or strings,
enums must be numbers, Guids must be `D`. A producer that writes enums as strings breaks MassTransit consumers unless they
change their options (`ConfigureJsonSerializerOptions`, or `SetMessageSerializerOptions<T>` for one type). Interface
contracts are deserialized into a generated class, so the JSON only needs the interface's properties.

### 1.4 Raw JSON (`application/json`)

- Not registered by default. The receive endpoint (or the bus) must call `UseRawJsonDeserializer()`. With
  `isDefault: true`, raw JSON is also used for a missing or unknown content type, and then an envelope sent without a
  content type is consumed with every property at its default. A producer must always set `content_type`.
- Lookup is by media type, case-insensitive, parameters ignored (`application/json; charset=utf-8` selects raw JSON).
- `RawSerializerOptions.Default` is `CopyHeaders | AddTransportHeaders`; `AnyMessageType` is off.
- Without an `MT-MessageType` header every consumer on the endpoint receives the message. With it (exact name, URNs
  separated by `;` with no spaces) only the listed types are delivered.
- `ConsumeContext.MessageId`, `CorrelationId`, `ConversationId`, `RequestId` and `InitiatorId` come from the
  `MessageId`, `CorrelationId`, `ConversationId`, `RequestId` and `MT-InitiatorId` headers, and the first two fall back
  to the AMQP `message_id` and `correlation_id` properties. An empty `MessageId` header stops the fallback, so a producer
  must never write an empty id header. `MT-Source-Address`, `MT-Response-Address` and `MT-Fault-Address` must be absolute
  URIs.
- `SentTime` is decoded from `MessageId` as a MassTransit `NewId`. For a ULID or UUIDv7 it is a far-future date or null.
  The envelope carries `sentTime` correctly; raw JSON cannot.

### 1.5 Tracing

Consumers continue a trace from the transport header `MT-Activity-Id` (a W3C traceparent string), optionally
`MT-Activity-Correlation-Context` (baggage) and `MT-Activity-Propagation` (`Link` or `New`). A `traceparent` header is
ignored, and so is a copy that exists only in the envelope's `headers`.

### 1.6 Routing and topology

- A receive endpoint is a durable classic queue `Q` declared without arguments (`x-queue-type=quorum` only with
  `SetQuorumQueue`), plus a durable fanout exchange `Q` bound to it with `""`.
- Each consumed message type has a durable fanout exchange without arguments, named `<Namespace>:<Name>` (nested
  `Outer-Inner`, generic `Name--Arg--`, the argument's namespace written only when it differs). `[EntityName("x")]`
  (inherited by derived classes), `cfg.Message<T>(x => x.SetEntityName(...))` and a custom entity name formatter change
  it. `[MessageUrn]` does not. A non-visible class (including a public class nested in an internal one) gets
  `durable=false, auto_delete=true`. The type exchange is bound exchange-to-exchange to the endpoint exchange `Q`.
- **Interface bindings come from the publisher.** On its first `Publish`, MassTransit binds the class exchange to the
  exchanges of each valid base class and interface. A consumer never creates them. On a clean broker, a raw publish to
  `Probe.Contracts:OrderShipped` reached only the `OrderShipped` consumer, not the `IOrderEvent` consumer.
  `cfg.DeployPublishTopology = true` on the consuming bus deploys them at start (source).
- Three ways reach one endpoint from plain RabbitMQ.Client: the default exchange with routing key `Q`, exchange `Q`, or a
  type exchange the endpoint subscribes to. MassTransit's own `Send` to `queue:Q` declares exchange `Q`, queue `Q` and the
  binding, then publishes to exchange `Q`. Its `destinationAddress` is then `rabbitmq://host[:port]/Q?bind=true`; the
  field is informational and not used for routing.
- Queue names come from the consumer application, so a producer cannot infer them. `ConfigureEndpoints` uses the
  registered `IEndpointNameFormatter`:

  | consumer type | Default | Kebab | Snake |
  |---|---|---|---|
  | `OrderPlacedConsumer` | `OrderPlaced` | `order-placed` | `order_placed` |
  | `AuditConsumer<ShipmentDispatched>` (generic: last type argument) | `ShipmentDispatched` | `shipment-dispatched` | `shipment_dispatched` |
  | nested `Outside.InnerConsumer` | `Inner` | `inner` | `inner` |
  | `HTTPRequestConsumer` | `HTTPRequest` | `httprequest` | `httprequest` |
  | `V2OrderConsumer` | `V2Order` | `v2-order` | `v2_order` |

  A trailing `Consumer` is removed, case-insensitively. A prefix is prepended before the case conversion; `includeNamespace`
  joins the namespace parts. A definition's `EndpointName`, an `InstanceId` and a manual `ReceiveEndpoint("name")`
  override all of this.
- Declaring compatibility: redeclaring MassTransit's exact shape is idempotent. A different exchange type, `durable`,
  `auto_delete` or `alternate-exchange` gives `406 PRECONDITION_FAILED`, and a wrongly pre-declared exchange kept a
  MassTransit endpoint faulting. Queue arguments are compared strictly, so a producer must never declare a consumer's
  queue. A 404 or 406 closes the channel; a 541 (transient non-exclusive queue, refused by RabbitMQ 4.4) closes the
  connection.
- A mandatory publish to a fanout exchange with no binding returns `312 NO_ROUTE`. MassTransit itself publishes without
  `mandatory`, so "no subscriber yet" is a silent success there.

## 2. MassTransit 8.5.12 Kafka rider

- The record value is raw camelCase JSON. An envelope is not unwrapped: the consumer receives default values.
- `MessageId`, `CorrelationId`, `ConversationId` and `InitiatorId` are UTF-8 GUID header strings. A malformed GUID made
  the consumer throw, and the message was dropped with the offset committed and no fault logged. `MT-Activity-Id` carries
  the trace. `SourceAddress` must be an absolute URI. `RequestId`, `ExpirationTime`, the response and fault addresses and
  `Host` are always null on the rider.
- `Content-Type` is ignored. `TopicEndpoint<T>` ignores the key unless the consumer reads it.
- MassTransit has no NATS transport.

## 3. Wolverine 6.59.1 on RabbitMQ

### 3.1 What Wolverine sends and reads

- Body: bare System.Text.Json, camelCase, enums as numbers. Wolverine reads case-insensitively; enums and decimals sent
  as strings fail.
- AMQP properties: `type` = the message type name, `message_id` = the envelope id (a Guid), `correlation_id`,
  `content_type=application/json`, `expiration`. Headers (longstr): `conversation-id`, `parent-id` (a W3C traceparent),
  `reply-uri`, `sent-at`, `source`, `tenant-id`, `saga-id`, `accepted-content-types`, `wolverine-protocol-version`.
  It never writes `id`, `message-type`, `correlation-id` or `content-type` headers on RabbitMQ.
- A listener needs the message type, and reads it only from the AMQP `type` property. A `message-type` header alone sends
  the message to the dead-letter queue (`wolverine-dead-letter-queue`). An unknown or differently cased `type` is logged
  at Information and **acknowledged and dropped**.
- The envelope id comes only from `message_id`. A missing or non-Guid value gets a new id, which defeats Wolverine's
  durable-inbox deduplication. Correlation comes only from `correlation_id`. `content_type` is optional; a missing or
  unknown one falls back to the endpoint's default serializer. The trace parent comes from `parent-id`; `traceparent` is
  ignored.
- `DefaultIncomingMessage<T>()` on a listener accepts raw JSON with no `type` and forces `T` for every message on it.

### 3.2 Message type names

`ToMessageTypeName(Type)`: `[MessageIdentity("alias")]` (with `Version = n`, `alias.Vn`); otherwise the CLR `FullName`. A
nested type becomes `<DeclaringTypeName>_<FullName>`, for example `Outer_Probe.Messages.Outer+NestedMessage`. A generic
type loses every namespace: `Wrapper<OrderPlaced>` is `WrapperOrderPlaced`, `Pair<A,B>` is `PairA_B`. Matching is exact
and case-sensitive. A `[MessageIdentity]` type is known only by its alias; `opts.RegisterMessageType(type, alias)` adds
receive-only aliases.

### 3.3 Interop modes on a listener

- `UseMassTransitInterop()` reads the MassTransit envelope but cannot take the type from `messageType`. It needs the AMQP
  `type` set to the Wolverine name, `DefaultIncomingMessage<T>()`, or the URN registered as an alias. MassTransit ignores
  `type`, so **one MassTransit envelope plus `type` = Wolverine name feeds both frameworks**. On such a listener the trace
  parent is `MT-Activity-Id`, raw JSON must be labelled exactly `application/json`, and a missing envelope
  `correlationId` clears the AMQP correlation id.
- `InteropWithCloudEvents()` reads structured CloudEvents only. `UseNServiceBusInterop()` writes and reads `NServiceBus.*`
  headers.
- A plain listener given a MassTransit or CloudEvents body together with a valid `type` runs the handler with an object
  whose matching top-level properties are bound and the rest default. Silent data loss.

### 3.4 Routing and topology

- `ToRabbitQueue("q")` publishes to exchange `""` with routing key `q`. `ToRabbitExchange("x")` publishes to `x` with an
  empty key. `ToRabbitRoutingKey("x", "rk")` uses `x` and `rk`. `ToRabbitTopics("x")` picks the key per message.
- Conventional routing (`UseConventionalRouting()`): each handled type gets a durable fanout exchange named after the type
  name and a durable queue of the same name bound to it. Senders publish to the exchange with an empty key.
  `PrefixIdentifiers("pfx")` prepends `pfx-` to these names. `ExchangeNameForSending`, `QueueNameForListener` and
  `MultipleHandlerBehavior.Separated` can change them.
- AutoProvision declares exchanges durable, not auto-delete, without arguments (fanout by default), and queues durable
  with `x-dead-letter-exchange=wolverine-dead-letter-queue` (plus `x-queue-type` only for quorum or stream). A queue
  declared without that argument, or with another queue type or a TTL, gives `406` and Wolverine's host start fails after
  its retry budget (about two minutes).
- Conventional exchanges and queues exist only once the consuming host has started. Before that, a publish gets `404`
  (missing exchange, channel closed) or a silent drop (missing queue without `mandatory`).

### 3.5 What a send guarantees (step 0 of the build, 2026-11-18)

Pinned by `Princz.Outbox.Test/TestCases/WolverineGuardFactsTests.cs`: a Wolverine host per case, RabbitMQ 4.4 stopped
after a first send, and a second send through `IMessageBus.EndpointFor(queue).SendRawMessageAsync`. Source claims come
from `Wolverine.RabbitMQ` 6.59.1, decompiled.

- On a running broker, `SendRawMessageAsync(bytes, type, e => e.Id = id)` arrives with `message_id` = `id`.
- Inline endpoint, defaults: the send to the stopped broker **returns normally** (5 to 12 ms). The message is lost and
  nothing reaches the caller.
- Inline endpoint with `Durability.UseSyncRetryBlock = true`: the send **throws** after about 0.5 s. The exception is a
  plain `InvalidOperationException` ("Channel has not been started for this sender"), not a RabbitMQ.Client connection
  exception, so the type alone does not tell an outage from any other failure.
- Buffered endpoint with `UseSyncRetryBlock = true`: the send returns normally. Only an inline endpoint awaits the
  transport.
- Publisher confirms: the channel is created with confirms and tracking when `RabbitMqTransport.ChannelCreationOptions`
  (set through the public `ConfigureChannelCreation`) turns both on, **or** when `Durability.Mode` is
  `ServerlessWithOutbox`. Source: `ConnectionMonitor` ORs the options with the internal
  `RabbitMqTransport.RequirePublisherConfirms`, which is `Mode == ServerlessWithOutbox`. That mode leaves the options
  untouched, so a check must read both. `RabbitMqTransport` is public but sits in the `Wolverine.RabbitMQ.Internal`
  namespace.
- `mandatory` is set only when `RequirePublisherConfirms` is true and the endpoint is a queue (`RabbitMqSender`), so a
  send to a missing queue outside `ServerlessWithOutbox` is dropped (source; the drop itself is not probed here).
- Public members a guard can read: `IWolverineRuntime.DurabilitySettings.UseSyncRetryBlock` and `.Mode`,
  `IWolverineRuntime.Endpoints`, `Endpoint.Mode` (`EndpointMode.Inline`), `WolverineOptions.Transports`,
  `RabbitMqTransport.ChannelCreationOptions`.
- Two build facts. WolverineFx depends on the NewId 4.0.1 package, whose `MassTransit.NewId` type
  `MassTransit.Abstractions` 8.5.12 also contains: a project that references both and names `NewId` fails with CS0433
  (`Princz.Outbox.Benchmark` now aliases the package). And 6.59.1 ships no runtime compiler: a host without
  `WolverineFx.RuntimeCompilation` starts only with `CodeGeneration.TypeLoadMode = TypeLoadMode.Static` and no handlers
  to generate.

## 4. Wolverine 6.59.1 on Kafka and NATS (source only)

Both use the base envelope mapper: everything is a header, with the names `message-type`, `id` (a Guid), `content-type`,
`correlation-id`, `conversation-id`, `parent-id`, `sent-at` and so on, as UTF-8 or string values. The Kafka key is the
partition key or the id; Kafka also offers `ReceiveRawJson<T>`. Topics and subjects are literal (no conventional routing
on either). NATS honours `DefaultIncomingMessage` and sets `Nats-Msg-Id`.

## 5. RabbitMQ AMQP 1.0 publish, AMQP 0.9.1 consume (RabbitMQ 4.4.0)

- A string `message-id` or `correlation-id` passes through; a uuid becomes `urn:uuid:<D>`, which neither framework parses.
  Interop needs text ids.
- The 0.9.1 `type` can be set only through the message annotation `x-basic-type`. `subject` is dropped.
- Application properties become headers: strings, symbols and binary arrive as longstr. uuid and char values are dropped,
  `System.Decimal` cannot be encoded, and a described value ends the session.
- Only a single data section reaches the reader as raw bytes; `amqp-value` bodies arrive AMQP-encoded with
  `type=amqp-1.0`.
- `/exchanges/X/K` routes to `X` with key `K`, `/exchanges/X` with key `""`, `/queues/Q` through the default exchange.
  Percent-encoding reaches `Ns:Type` exchanges. An unroutable message is settled Released; a decode or `user-id` error
  detaches the link.
- A MassTransit envelope sent this way is consumed by a default MassTransit endpoint.

## 6. One message for several consumers

A raw JSON body with `content_type=application/json`, AMQP `type` = the Wolverine name, a GUID `message_id` and an
`MT-MessageType` header, published once to a fanout exchange, was handled by a MassTransit raw-JSON endpoint and a plain
Wolverine listener, and sent directly to a Wolverine MassTransit-interop listener it was handled there too. The same message
failed on a default MassTransit endpoint (`_error`). The MassTransit envelope was handled by a default MassTransit
endpoint, a raw-default MassTransit endpoint and a Wolverine MassTransit-interop listener.

## 7. The library's publishers today, seen by these consumers

The raw publishers send the stored bytes with `content_type` from the stored format, `message_id` = the row id,
`type` = the type id as text (`"42"`), `timestamp`, `correlation_id` and a `traceparent` header. So:

- A default MassTransit endpoint moves every message to `_error` ("Value cannot be null (Parameter 'envelope')").
- A MassTransit endpoint with `UseRawJsonDeserializer` handles it, with a usable `MessageId` and a wrong `SentTime`, and
  without the trace (`traceparent` is ignored).
- Wolverine drops it: `type` `"42"` names no handler. A listener with `DefaultIncomingMessage<T>` handles it.
- AMQP 1.0 with `IdFormat.Uuid`: both frameworks lose the id.

## 8. Other formats (prior art)

- MassTransit 8.5 has no CloudEvents support (a third-party package adds it). Wolverine reads structured CloudEvents only.
- CAP, Brighter, Rebus, NServiceBus, Debezium and Eventuate all keep the body raw and put metadata in headers, choose the
  destination per type or row and the format per endpoint. None emits the MassTransit envelope; only Wolverine does.
- Wolverine can also write into MassTransit's PostgreSQL SQL transport by calling its functions, a broker-free route this
  library could take one day. Not examined further.
