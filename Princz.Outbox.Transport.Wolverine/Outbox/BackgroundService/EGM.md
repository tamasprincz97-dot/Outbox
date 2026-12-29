# Wolverine outbox publisher

## Overview
This directory connects the outbox dispatcher to Wolverine's RabbitMQ transport. `WolverineOutboxPublisher` sends the
stored JSON bytes through a Wolverine endpoint that the host has already configured, without deserializing them.

The outbox must not mark a row as published before RabbitMQ has confirmed it, and that depends on the host's Wolverine
settings. `WolverineOutboxGuard` therefore checks the configuration at startup and resolves the route of each message
type. Until the check has passed, every publish is an `Outage` and nothing is sent. The guard also adds a Wolverine rule
that restores the stored trace parent on outgoing messages. All types are in the namespace
`Princz.Outbox.Transport.Wolverine`.

## Interface
- `AddWolverineOutboxPublisher(this IServiceCollection, Action<WolverineOutboxPublisherOptions>)` is an extension method
  on the public static class `WolverineOutboxServiceCollectionExtensions`. It registers the guard, its hosted service
  and the publisher as singletons, and returns the same collection.
  [WolverineOutboxServiceCollectionExtensions.cs:AddWolverineOutboxPublisher]
- `WolverineOutboxPublisherOptions` is a public sealed class. `EndpointForType` maps a message type to an endpoint name
  or absolute URI. [WolverineOutboxPublisherOptions.cs:EndpointForType]
- The option `DefaultEndpoint` is the endpoint name or absolute URI for registered types without their own entry.
  [WolverineOutboxPublisherOptions.cs:DefaultEndpoint]
- `WolverineOutboxPublisher` is a public sealed class that implements `IOutboxPublisher`. Its constructor is internal,
  so hosts get it from dependency injection. [WolverineOutboxPublisher.cs:WolverineOutboxPublisher]
- `PublishAsync(OutboxStoredMessage, CancellationToken)` sends one message and waits for the endpoint to confirm it.
  [WolverineOutboxPublisher.cs:PublishAsync]
- `SendRaw` is an internal static method that sends one stored message to a route. Tests also call it.
  [WolverineOutboxPublisher.cs:SendRaw]
- `OutboxEnvelopeMapper` is an internal sealed class that wraps the envelope mapper of every outbox endpoint.
  [OutboxEnvelopeMapper.cs:OutboxEnvelopeMapper]
- `WolverineOutboxGuard` is an internal sealed class that implements `IHostedLifecycleService`. `ValidatedRoutes` holds
  the routes, or null when the check has not passed. [WolverineOutboxGuard.cs:ValidatedRoutes]

## Invariants
Startup check. Each failed rule makes `StartedAsync` throw `InvalidOperationException`:

- Every configured endpoint must already exist in Wolverine and belong to a configured RabbitMQ transport.
  [WolverineOutboxGuard.cs:RabbitMqTransport]
- Every configured endpoint must have the effective mode `Inline`, which the host sets with `SendInline()`.
  [WolverineOutboxGuard.cs:SendInline]
- `Durability.UseSyncRetryBlock` must be true. [WolverineOutboxGuard.cs:UseSyncRetryBlock]
- Publisher confirmations and publisher confirmation tracking must both be enabled for the RabbitMQ channel. The check
  is skipped in the durability mode `ServerlessWithOutbox`.
  [WolverineOutboxGuard.cs:PublisherConfirmationTrackingEnabled]
- Wolverine 6.59.1 makes RabbitMQ endpoints durable in the mode `ServerlessWithOutbox`, so a host in that mode fails the
  inline rule. The version's behaviour is documented; the inline rule is enforced.
  [WolverineOutboxServiceCollectionExtensions.cs:ServerlessWithOutbox]
- Every configured endpoint must report a sending connection state other than `Unknown`. This rejects Wolverine's stub
  mode, which replaces the real transport. [WolverineOutboxGuard.cs:Unknown]
- Every configured endpoint must have the library's mapper. One that was built before the host started, or whose mapper was
  replaced afterwards, is refused. [WolverineOutboxGuard.cs:EnvelopeMapper]
- Without a `DefaultEndpoint`, every registered message type needs an entry in `EndpointForType`.
  [WolverineOutboxGuard.cs:RegisteredTypes]

Publishing:

- Nothing is sent before the check has passed or after `StoppingAsync`. `PublishAsync` then returns `Outage`.
  [WolverineOutboxPublisher.cs:NotReady]
- `Published` means RabbitMQ confirmed the send, not that a queue received it. The guard checks Wolverine's
  configuration, not the broker's queues or bindings. Wolverine sends without `mandatory` in the accepted modes,
  so RabbitMQ can confirm and drop an unroutable message and the dispatcher will complete the row. Provision the
  topology first. If returns must be reported, use the direct RabbitMQ publisher with a Wolverine wire format.
  [Princz.Outbox.Test/TestCases/WolverineOutboxPublisherTests.cs:OutsideServerlessWithOutbox_AMissingQueueCanBeConfirmedAndDropped]
- A send that fails with reply code 404 (the exchange is missing) anywhere in its exception chain is `Unavailable` with
  `DestinationMissing`. The code is looked for before the connection state, because Wolverine reports the endpoint as
  disconnected after a 404. When RabbitMQ closes Wolverine's whole connection over it, the sends fail without the code
  for a few seconds and stay `Unavailable`. `MessageTypeHelper.AllowNoSubscribers` changes nothing here.
  [WolverineOutboxPublisher.cs:IsNotFound]
- Every message on an outbox endpoint is persistent, also one that the application sends there itself. Wolverine sets that only
  for durable endpoints. [OutboxEnvelopeMapper.cs:Persistent]
- A send that returns normally but has `SendAttempts` above 0 was taken by a sending failure rule. It is `Failed`, or
  `Unavailable` when the endpoint is disconnected, never `Published`. Every failed attempt counts, also one that a rule for
  another error did not match. [WolverineOutboxPublisher.cs:SendAttempts]
  [Princz.Outbox.Test/TestCases/WolverineSendLossTests.cs]
- A send that returns normally is `Published` only when the message reached Wolverine's RabbitMQ sender, where the wrapping mapper
  marks it. A stopping Wolverine returns without sending: such a message is `NotSent`, and an error during the stop is an
  `Outage`. An unmarked message of a running host is `Failed`. [OutboxEnvelopeMapper.cs:Reached]
  [Princz.Outbox.Test/TestCases/WolverineSendLossTests.cs:TheHostedWorker_StoppedDuringASend_LosesNoRow]
- The mark is in `Envelope.RoutingInformation`, which a host may use too. Wolverine applies metadata rules after the publisher's
  callback, so the mapper sets the mark last, around the host's value, and removes it before it maps the envelope again.
  [Princz.Outbox.Test/TestCases/WolverineSendLossTests.cs:ARuleThatSetsTheRoutingInformation_KeepsItForTheMapper_AndTheSendIsPublished]
- A message that an outgoing rule has scheduled for later is refused before Wolverine routes it, and is always `Failed`, whatever
  the state of the connection. Wolverine would keep it in a local queue and return. [WolverineOutboxPublisher.cs:Configure]
- The wrapper turns a `NotSupportedException` of the inner mapper into `InvalidOperationException`, because Wolverine ignores
  exactly that type on an endpoint with telemetry. [OutboxEnvelopeMapper.cs:NotSupportedException]
- A type id that is not registered, or a type without a route, returns `UnknownType`. A type's own route takes
  precedence over the default. [WolverineOutboxPublisher.cs:UnknownType]
- Only plain JSON is sent. A row with another format, or with any content encoding, is `Rejected`.
  [WolverineOutboxPublisher.cs:Rejected]
- The envelope id is the outside id, else the row id, which is the consumer's deduplication key. The envelope's correlation
  id is the stored one, or null. [WolverineOutboxPublisher.cs:SendRaw]
- Any other send that throws while Wolverine runs is `Unavailable` when the endpoint is disconnected or reconnecting, and `Failed` otherwise. Only
  `OperationCanceledException` for a canceled token leaves `PublishAsync`. [WolverineOutboxPublisher.cs:IsDisconnected]
- Cancellation ends only the wait. Wolverine receives no token and may still finish the send, so a canceled publish can
  still be delivered. [WolverineOutboxPublisher.cs:WaitAsync]
- The payload must be copied for every send, because Wolverine owns the bytes even after the caller has stopped waiting.
  [WolverineOutboxPublisher.cs:ToArray]
- The stored trace parent is applied only to envelopes from the outbox's own bus whose id matches. On a mismatch the
  parent is removed, so a message never takes another message's trace. Envelopes from other buses are not changed.
  [WolverineOutboxGuard.cs:ApplyCorrelation]
- `t_storedParent` is set only around the synchronous part of the send and is restored in `finally`, so a nested publish
  on the same thread keeps its own parent. [WolverineOutboxPublisher.cs:t_storedParent]
- `PublishAsync` uses the library's shared-pool builder, so its result must be read once, and not between completion and
  the run of a registered continuation, as the dispatcher does. [WolverineOutboxPublisher.cs:SharedPoolValueTaskMethodBuilder]
  [Princz.Outbox/Threading/EGM.md]

Registration and startup order:

- If an `IOutboxPublisher` is already registered, `AddWolverineOutboxPublisher` does nothing and does not call
  `configure`. [WolverineOutboxServiceCollectionExtensions.cs:IOutboxPublisher]
- The trace rule and the mapper policy must be added in `StartingAsync`, before hosted services start.
  [WolverineOutboxGuard.cs:StartingAsync]
- The routes are written once as a whole, after every check has passed, and are read with `Volatile.Read`.
  [WolverineOutboxGuard.cs:_routes]
- `EndpointFor(Uri)` on the message bus may be called only with the URI of an endpoint that is already configured,
  because it can create an endpoint on demand. [WolverineOutboxGuard.cs:EndpointFor]

## Side Effects
- Each publish sends one message to the RabbitMQ endpoint of its type. [WolverineOutboxPublisher.cs:SendRawMessageAsync]
- Startup adds one rule to the host's Wolverine `MetadataRules` and never removes it.
  [WolverineOutboxGuard.cs:MetadataRules]
- Startup runs the host's RabbitMQ `ChannelCreationOptions` callback once per distinct endpoint address, on a temporary
  options object. [WolverineOutboxGuard.cs:ChannelCreationOptions]
- Startup adds one endpoint policy, which sets the wrapping mapper as the last setting of each outbox endpoint.
  [OutboxEnvelopeMapper.cs:Policy]
- Startup logs one warning for each outbox endpoint that has sending failure rules. [WolverineOutboxGuard.cs:LogWarning]
- The guard is a hosted service without a background loop. A failed check is an exception from host startup.
  [WolverineOutboxServiceCollectionExtensions.cs:AddHostedService]
- The guard creates one Wolverine `MessageBus` for the outbox. [WolverineOutboxGuard.cs:MessageBus]
- Endpoint health is read during startup and after each failed send. [WolverineOutboxGuard.cs:CollectEndpointHealth]
- When a send fails after its caller stopped waiting, the fault is observed and discarded. It is not logged.
  [WolverineOutboxPublisher.cs:ContinueWith]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. It needs Docker
  (Testcontainers).
- Narrowed run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~WolverineOutboxPublisherTests|FullyQualifiedName~WolverineSendMetadataTests|FullyQualifiedName~WolverineSendLossTests|FullyQualifiedName~WolverineGuardFactsTests"`
