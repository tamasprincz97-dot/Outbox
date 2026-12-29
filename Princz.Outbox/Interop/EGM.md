# Wire Formats for MassTransit and Wolverine

## Overview
This directory lets the direct RabbitMQ, Kafka and NATS publishers of this library send messages that MassTransit or
Wolverine consumers can read, without a reference to either framework. An application declares in an `OutboxWireFormats`
registry which message types go to which framework and to which destination. A type without an entry keeps the
publisher's own format.

The flow is: the public builders collect and check the settings of a type; the registry merges them and resolves them
for each transport once, when it is first read; each publisher keeps an `OutboxWireCache` that gives it the format for a
type id and rejects rows that the format cannot carry. A hosted start-up check compares the registry with the registered
serializer and publisher.

Public types are `OutboxWireFormats`, `MassTransitWireFormat`, `WolverineWireFormat` and
`OutboxWireFormatsServiceCollectionExtensions`. All other types are internal and serve the transport packages.

## Interface
- `OutboxWireFormats.MassTransit<T>(configure)` and `Wolverine<T>(configure)` declare the format of a message type. Both
  return the registry, so calls can be chained. [OutboxWireFormats.cs:OutboxWireFormats]
- `AddOutboxWireFormats(this IServiceCollection, OutboxWireFormats)` registers the registry and the start-up check. Call
  it in the hosts that write the rows as well as in the dispatcher host, and pass the same instance to the publisher's
  options. [OutboxWireFormatsServiceCollectionExtensions.cs:AddOutboxWireFormats]
- `MassTransitWireFormat` chooses a destination with `SendToQueue`, `Publish`, `ToExchange` or `ToTopic`, and adjusts
  the message with `RawJson`, `Urns`, `EntityName` and `RetryMissingDestinationAfter`.
  [OutboxWireFormatBuilders.cs:MassTransitWireFormat]
- `NativeContent(hostAddress, sourceName)` adds the source and destination address and a conversation id for every message, and to
  `RawJson` the id headers and an empty `MT-Host-Info`. It needs a RabbitMQ destination. The start fails when the type's serializer was
  not made by `CreateMassTransit`. [OutboxWireFormatBuilders.cs:NativeContent]
  [OutboxWireFormatsServiceCollectionExtensions.cs:NeedsMassTransitSerializer]
- On RabbitMQ the MassTransit body is the envelope, or with `RawJson` the stored JSON with an `MT-MessageType` header.
  Both RabbitMQ forms carry `MT-Activity-Id` when the row has a traceparent.
  On Kafka it is always the stored JSON with the header `MessageId`, and with `CorrelationId` and `MT-Activity-Id` when
  the row has them; `RawJson` and `Urns` do not change it. [OutboxWireFormatBuilders.cs:RawJson]
  [OutboxWireFormatBuilders.cs:MT-Activity-Id]
- `WolverineWireFormat` chooses a destination with `SendToQueue`, `Publish`, `ToExchange`, `ToTopic` or `ToSubject`, and
  adjusts the message with `RawJson`, `MassTransitInterop`, `TypeName` and `RetryMissingDestinationAfter`.
  [OutboxWireFormatBuilders.cs:WolverineWireFormat]
- Wolverine normally sends the stored JSON. RabbitMQ carries the type name as `type` and the traceparent as
  `parent-id`. Kafka and NATS use `message-type` for the type name, `id` for the message id (the outside id, else the row id) and `parent-id` for the
  traceparent. Omit `parent-id` when there is no traceparent. [OutboxWireFormatBuilders.cs:parent-id]
- Wolverine `RawJson` adds neither a type name nor these headers. `MassTransitInterop` sends the MassTransit envelope
  on RabbitMQ with the Wolverine type name and, when present, the traceparent as `MT-Activity-Id`.
  [OutboxWireFormatBuilders.cs:MassTransitInterop]
- Internal: `OutboxWireCache<TWire>.TryGet(in OutboxStoredMessage, out TWire?, out OutboxPublishResult)` gives a
  publisher its format for a row. True with a null format means the publisher's own format. False means that the row
  must not be sent, and the result says why. [OutboxWireCache.cs:TryGet]
- Internal: `OutboxWireFormats.AmqpFormat(Type)` gives a type's RabbitMQ format or null, for the start-up refusal of
  `MessageTypeHelper.AllowNoSubscribers` on a queue. [OutboxWireFormats.cs:AmqpFormat]
- Internal: `OutboxAmqpWireFormat` is a resolved format for AMQP 0.9.1 and 1.0, and `OutboxHeaderWireFormat` one for
  Kafka and NATS. [OutboxWireFormat.cs:OutboxAmqpWireFormat] [OutboxWireFormat.cs:OutboxHeaderWireFormat]
- Internal: `MassTransitEnvelope` writes the MassTransit JSON envelope around the stored bytes with `GetLength` and
  `Write`. [OutboxWireFormat.cs:MassTransitEnvelope]
- Internal: `IOutboxWireFormatsPublisher` is implemented by the built-in direct publishers, so that the start-up check
  can see which registry they use. [OutboxWireFormatsServiceCollectionExtensions.cs:IOutboxWireFormatsPublisher]
- Internal: `OutboxWireNames` computes the names that MassTransit 8.5 and Wolverine 6.59 give a type.
  [OutboxWireNames.cs:OutboxWireNames]
- Internal: `OutboxWireNames.MassTransitTopologyEntityName` gives MassTransit's RabbitMQ exchange name of any closed type,
  nested and generic ones included (a generic argument leaves out the namespace of the type directly around it), for the topology step of the RabbitMQ transport. `MassTransitImplementedTypes` gives the
  base classes and interfaces that both the URN list and that step use. [OutboxWireNames.cs:MassTransitTopologyEntityName]

## Invariants
- Finish all format registrations before creating a publisher. The registry freezes on its first read, and a later
  registration throws `InvalidOperationException`. [OutboxWireFormats.cs:ByType]
- Every format needs rows stored as JSON with no encoding. The MassTransit envelope also needs the content to be a JSON
  object without a byte order mark. Any other row is rejected, which dead-letters it.
  [OutboxWireFormats.cs:RejectReason]
- A row whose type id is not registered in this process is released as `UnknownType`. This answer is never cached,
  because the id may be registered later. [OutboxWireCache.cs:UnknownType]
- The registry must suit the publisher's transport. Creating an `OutboxWireCache` validates every type and throws for
  the first one that the transport cannot send. [OutboxWireFormats.cs:Validate]
- A type whose format names destinations must have one for the publisher's transport. With no destination at all, the
  publisher's own routing applies. [OutboxWireFormats.cs:ResolveHeaders]
- MassTransit formats cannot be sent on NATS, and Wolverine's `MassTransitInterop` only on RabbitMQ.
  [OutboxWireFormatBuilders.cs:UnsupportedOnNats] [OutboxWireFormatBuilders.cs:onRabbitMqOnly]
- A type can have one MassTransit and one Wolverine registration. A second one of the same framework throws
  `ArgumentException`. The two become one message, so destination, body, envelope URN list and content type must agree,
  or the second registration throws `ArgumentException`. Body, URN list and content type count only where RabbitMQ can
  be reached. The missing-destination delays must be equal only when both registrations set one; otherwise the one that
  is set applies. [OutboxWireFormats.cs:Merge]
- A format has at most one RabbitMQ destination, one Kafka topic and one NATS subject.
  [OutboxWireFormatBuilders.cs:OnlyOne]
- `RetryMissingDestinationAfter` must be positive and needs a destination in the format. It changes the delay and adds
  no attempts. [OutboxWireFormatBuilders.cs:RetryNeedsDestination]
- Three combinations of settings throw `ArgumentException`: `EntityName` without `Publish`, `RawJson` together with
  `MassTransitInterop`, and `TypeName` with `RawJson` but without `Publish`. [OutboxWireFormatBuilders.cs:Build]
- Names must not be empty or have whitespace at either end. A URN must not contain a semicolon, which separates URNs in
  the `MT-MessageType` header. `ToSubject` also rejects spaces, tabs, CR and LF inside a NATS subject at configuration
  time. [OutboxWireFormatBuilders.cs:OutboxWireNameRules] [OutboxWireFormatBuilders.cs:Subject]
- Invalid arguments to `ToSubject`, `ToExchange`, Wolverine's `Publish(prefix)` or `MassTransitInterop(urns)` leave
  the builder unchanged. A callback that catches the exception can omit the setting or supply a replacement.
  [Princz.Outbox.Test/TestCases/OutboxWireFormatsTests.cs:RefusedDestination_IsNotKept]
- When a name has to be computed, the type must have a namespace, must not be nested or generic, and must carry no
  naming attribute of the framework, also not on a base class. Otherwise registration throws and tells which setting to
  use. For the MassTransit URN list this applies to each base class and interface in the list. The exchange names of the
  topology step are the exception: nested and generic types are named there, and only a naming attribute or a type
  nested in a generic type throws.
  [OutboxWireNames.cs:RequirePlain]
- A name that is set explicitly is not computed. A MassTransit format with only a Kafka topic computes no URNs, and
  Wolverine `RawJson` without `Publish` computes no type name. [OutboxWireFormatBuilders.cs:Build]
- The envelope has a fixed field order, copies the stored bytes unchanged and takes `sentTime` from the row id, never from an outside id. Every
  attempt therefore sends the same bytes. [OutboxWireFormat.cs:sentTime]
- `MassTransitEnvelope.Write` does not check that the content is a JSON object. Its caller must have passed
  `RejectReason` first. [OutboxWireFormat.cs:Write]
- An outbox has one registry. A second `AddOutboxWireFormats` throws `InvalidOperationException`.
  [OutboxWireFormatsServiceCollectionExtensions.cs:AddOutboxWireFormats]
- The host does not start when the registered built-in publisher was created without this same registry instance,
  because it would send plain messages. [OutboxWireFormatsServiceCollectionExtensions.cs:StartAsync]
- The host does not start when a type with a format has no message type id, or when its serializer is not
  `SystemTextJsonOutboxSerializer`. The serializer check is skipped when no `IOutboxSerializer` is registered.
  [OutboxWireFormatsServiceCollectionExtensions.cs:IsRegistered]

## Side Effects
- `AddOutboxWireFormats` adds a singleton and a hosted service that does its work once, in `StartAsync`.
  [OutboxWireFormatsServiceCollectionExtensions.cs:OutboxWireFormatsCheck]
- At host start, each format is logged at Information level. A type whose JSON options write enums as strings is logged
  as a warning, because its consumers must read them as strings too.
  [OutboxWireFormatsServiceCollectionExtensions.cs:LogWireFormat]
  [OutboxWireFormatsServiceCollectionExtensions.cs:LogStringEnums]
- Registration and the freeze take a lock of the registry. Later reads take none. [OutboxWireFormats.cs:_gate]
- Type ids are resolved through the process-wide `MessageTypeHelper`. [OutboxWireFormats.cs:TryGetTypeFromId]
- Each `OutboxWireCache` keeps one entry per type id and never removes it. [OutboxWireCache.cs:_byTypeId]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxWireFormatsTests|FullyQualifiedName~WireFormatTests|FullyQualifiedName~WireFormatConsumerTests"`
  from the repository root, for the tests that cover this directory.
