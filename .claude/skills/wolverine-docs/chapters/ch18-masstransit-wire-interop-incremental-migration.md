# Chapter 18: RabbitMQ Wire Interop with MassTransit and Incremental Migration

## Core Idea
Wolverine and MassTransit can share one RabbitMQ broker and exchange messages in **both directions**, so you can migrate one service, or even one queue, at a time. Interop is configured **per endpoint** with `UseMassTransitInterop()`. It swaps the envelope mapper so that Wolverine reads and writes MassTransit's JSON envelope (`application/vnd.masstransit+json`) instead of its own header protocol. It only works when MassTransit uses its **standard envelope serialization**, not raw JSON.

## Frameworks Introduced
- **Envelope mappers**: every transport maps broker messages to and from Wolverine's `Envelope`. RabbitMQ uses `IRabbitMqEnvelopeMapper` (`MapEnvelopeToOutgoing`, `MapIncomingToEnvelope`). The built-in recipes are MassTransit, NServiceBus, CloudEvents and raw JSON. The same MassTransit interop exists for Azure Service Bus, SQS and SNS. Kafka has no MassTransit interop.
- **`UseMassTransitInterop(mt => ...)`** on a listener or a subscriber. Options:
  - `mt.UseSystemTextJsonForSerialization(stj => ...)` customises the inner JSON.
  - `mt.MapTenantIdFrom<T>(env => ...)` maps the tenant id. `env` is a `MassTransitEnvelope<T>` exposing `Message` and `Headers`. This is inbound only.
  - `mt.ReadMessageDataFrom(store)` hydrates MassTransit `MessageData<T>` claim-checks into `[Blob]` properties. This is read-only, and MassTransit's in-memory repository can't be read.
- **`DefaultIncomingMessage<T>()`**: required on MassTransit-fed listeners. Wolverine **cannot derive the .NET type from MassTransit's `messageType` URNs**, so each interop queue should carry exactly one message type.
- **`opts.Policies.RegisterInteropMessageAssembly(asm)`** maps interface-published contracts onto concrete types, and resolves types for the database interop.
- **`DeadLetterQueue(name, DeadLetterQueueMode.InteropFriendly)`**: by default Wolverine declares queues with `x-dead-letter-exchange` and a global `wolverine-dead-letter-queue`. Queues that MassTransit already declared carry different arguments, and declaring them again fails, so use InteropFriendly mode on shared queues.
- **MassTransit PostgreSQL SQL-transport interop** (6.0): `opts.UseMassTransitPostgresqlInterop(autoProvision: true)`, `ToMassTransitPostgresqlQueue("q")`, `ListenToMassTransitPostgresqlQueue("q")`. Wolverine calls MassTransit's stored functions (`send_message`, `fetch_messages`, `delete_message`/`unlock_message`). MassTransit owns the `transport` schema. The body is **bare** JSON plus a `urn:message:{Namespace}:{TypeName}` type, not the wrapped envelope.

## Key Concepts
- **MassTransit envelope**: a JSON wrapper carrying `messageId`, `correlationId`, `conversationId`, `messageType[]` (URNs), `responseAddress`, `faultAddress`, `headers` and `message`. Wolverine's interop mapper reads and writes it. The `ConsumeContext` shim maps `MessageId` to `Envelope.Id` and `Headers` to `Envelope.Headers`.
- **Reserved interop endpoint**: an endpoint configured for MassTransit should carry **only** MassTransit traffic. Don't send Wolverine-to-Wolverine messages through it.
- **Request/reply across frameworks** is supported. `.UseForReplies()` on an interop listener lets MassTransit replies come back. The docs warn about "hiccups" with automatic reply queue names and reserved characters.
- **Message type name**: Wolverine's identity is the full .NET name by default, or `[MessageIdentity("alias", Version = n)]`. It matters for Wolverine-to-Wolverine traffic and for publishing from the RabbitMQ console (set the `type` *property*, not a header). For MassTransit-bound traffic, the URN in the envelope is what MassTransit routes on.
- **Raw JSON**: a non-Wolverine sender publishing plain JSON only needs `DefaultIncomingMessage<T>()`. Replies and correlation are lost.
- **Exchange topology**: MassTransit publishes to one fanout exchange per message type (named `Namespace:TypeName`), bound to per-consumer queue exchanges. That naming is MassTransit's convention, not something these docs specify. Wolverine's *conventional* routing is described as "very similar" to MassTransit's, but for interop, **name exchanges explicitly**.

## Mental Models
- Use **one queue per message type** on interop listeners. That limitation is what makes `DefaultIncomingMessage<T>()` safe.
- Use **InteropFriendly DLQ** whenever MassTransit declared the queue first. Point it at MassTransit's existing `<queue>_error` queue if ops already watches those.
- Migrate **consumers before producers**. A Wolverine listener can read MassTransit envelopes from the same queue, so producers don't have to change.
- Migrate a producer only once every consumer of its messages can read what it sends. Keep `UseMassTransitInterop()` on its subscriber until the last MassTransit consumer of that type is gone.
- **Competing consumers across frameworks** work on the same queue during a rolling deploy. Retry, DLQ and fault semantics differ per pod during that window, so make the handlers idempotent first.

## Anti-patterns
- Enabling `AutoProvision()` against queues MassTransit owns without first matching queue type (quorum vs classic) and dead-letter arguments. RabbitMQ returns `PRECONDITION_FAILED` and the listener won't start.
- Using `AutoPurgeOnStartup()` anywhere except test samples.
- Expecting a MassTransit requester to get a `Fault<TRequest>` when a Wolverine responder throws. Wolverine doesn't send one, so the requester **times out** instead. The docs don't document fault replies.
- Switching MassTransit to raw JSON "to make interop easier". Wolverine's MassTransit interop then **stops** working. Use the raw-JSON path with `DefaultIncomingMessage` instead.
- Relying on interface-typed contracts without registering the interop assembly.
- Hosting both Wolverine and MassTransit buses in one process for long. It's possible, but you get two retry systems and two health checks. Keep that state short.

## Code Examples
```csharp
builder.UseWolverine(opts =>
{
    opts.UseRabbitMq(new Uri(rabbitUri))
        // don't re-declare MassTransit queues with Wolverine's DLX arguments
        .CustomizeDeadLetterQueueing(new DeadLetterQueue("errors", DeadLetterQueueMode.InteropFriendly))
        .UseQuorumQueues();

    // Inbound: MassTransit producer -> existing MassTransit queue -> Wolverine handler
    opts.ListenToRabbitQueue("update-payment-state-message")
        .DefaultIncomingMessage<UpdatePaymentStateMessage>()
        .UseMassTransitInterop(mt => mt.UseSystemTextJsonForSerialization(stj =>
            stj.TypeInfoResolverChain.Insert(0, MassTransitContext.Default)))
        .DeadLetterQueueing(new DeadLetterQueue("update-payment-state-message_error",
            DeadLetterQueueMode.InteropFriendly))
        .PreFetchCount(200)
        .MaximumParallelMessages(5);

    // Outbound: Wolverine -> MassTransit consumers in other services
    opts.PublishMessage<SendPaymentsStatesAuditingToInvoiceSystemMessage>()
        .ToRabbitExchange("PaymentCore.IntegrationEvents.Invoice:SendPaymentsStatesAuditingToInvoiceSystemMessage")
        .UseMassTransitInterop();

    opts.Policies.RegisterInteropMessageAssembly(typeof(NotifyTaEvent).Assembly);
});
```
Custom mapper (for systems that aren't MassTransit, or to carry extra headers):
```csharp
opts.ListenToRabbitQueue("emails").UseInterop(new SpecialMapper()).DefaultIncomingMessage<SendEmail>();
```

## Reference Tables

| Transport | Mapper | Built-in interop |
|---|---|---|
| RabbitMQ | `IRabbitMqEnvelopeMapper` | MassTransit, NServiceBus, CloudEvents, raw JSON |
| Azure Service Bus | `IAzureServiceBusEnvelopeMapper` | same |
| SQS / SNS | `ISqsEnvelopeMapper` / `ISnsEnvelopeMapper` | same |
| Kafka | `IKafkaEnvelopeMapper` | CloudEvents, raw JSON |
| PostgreSQL (MassTransit SQL transport) | function-driven | MassTransit (bare JSON + URN) |

**Incremental migration phases** (from the docs' checklist, adapted)

| Phase | Do | Exit criterion |
|---|---|---|
| 1 Coexist | Add WolverineFx and WolverineFx.RabbitMQ, `UseWolverine()`, interop on the endpoints you touch, register contract assemblies, make contracts concrete | Wolverine host starts against prod topology without redeclaring anything |
| 2 Handlers | `IConsumer<T>` to convention handlers (optionally via the shim first), `ConsumeContext` to method injection, `Publish` to return values, `IFilter` to middleware, retry to policies | Per-queue parity tests green |
| 3 Sagas | Consumer sagas to `Saga`, state machines rewritten, persistence configured | n/a if there are no sagas |
| 4 Cleanup | Remove interop where no MassTransit peer remains, drop the MassTransit packages, enable the durable outbox, pre-generate code | No `MassTransit` references |

## Worked Example
Service A (MassTransit) publishes `UpdatePaymentStateMessage`. Service B is migrating.

1. Deploy B' (Wolverine) listening on B's existing queue with `DefaultIncomingMessage<UpdatePaymentStateMessage>().UseMassTransitInterop()` and an InteropFriendly DLQ. For one release, old B pods and B' pods compete on the queue.
2. Scale old B to 0.
3. B' publishes its follow-up events to the MassTransit type-exchanges with `UseMassTransitInterop()`, so MassTransit consumers in services C and D are unaffected.
4. When A migrates, A' sends to the same queue, still through an interop subscriber (MassTransit envelope), until B' drops interop on that listener in a coordinated release. Only then can both switch to native Wolverine envelopes.

## Key Takeaways
- Interop is per endpoint, needs MassTransit's envelope serializer, and needs `DefaultIncomingMessage<T>`.
- Use the InteropFriendly DLQ on queues MassTransit declared.
- Reserve interop endpoints for MassTransit traffic.
- Consumers move first and producers last. Interop stays until the last MassTransit peer is gone.
- Fault events and fault replies don't cross the boundary.
- A PostgreSQL SQL-transport interop exists, but it's unrelated to RabbitMQ.

## Connects To
ch08 (RabbitMQ topology, quorum, DLQ), ch10 (durability), ch13 (claim checks), ch17 (concept mapping), ch19 (plan for this codebase).

## Source pages
- guide/messaging/transports/rabbitmq/interoperability.md
- tutorials/interop.md
- guide/migrating-to-wolverine.md
- guide/messaging/transports/rabbitmq/deadletterqueues.md
- guide/messaging/transports/rabbitmq/object-management.md (quorum queues)
- guide/durability/postgresql.md (MassTransit Interoperability)
- guide/durability/claim-checks.md
- guide/messaging/transports/sns.md
- guide/messages.md (message type name)
