# Chapter 6: The Messaging Model (IMessageBus, Routing, Scheduling, Serialization)

## Core Idea
`IMessageBus` is the single entry point: execute now (`InvokeAsync`), send to a known subscriber (`SendAsync`), publish to whoever listens (`PublishAsync`), or defer (`ScheduleAsync`). Where a message goes is decided by Wolverine's routing rules, not by the caller. Handlers are not bound to endpoints (unlike MassTransit consumers bound to a receive endpoint): any listener can deliver any message type it can deserialize.

## Key Concepts
- **IMessageBus / IMessageContext** — scoped service; `IMessageContext` (handler-only) adds the current `Envelope`. Outside a DI scope: inject `IWolverineRuntime` and use `new MessageBus(runtime)`.
- **Envelope** — message plus metadata (id, `MessageType`, `GroupId`, `TenantId`, `DeliverBy`, headers, attempts).
- **Send vs Publish** — the only difference: `SendAsync` throws if no subscriber exists; `PublishAsync` silently drops. (MassTransit: `Send` to an endpoint vs `Publish` to topology.)
- **InvokeAsync / InvokeAsync<T>** — run the handler inline; local handler = same thread, remote subscription = round trip waiting for ack/reply. Only Retry/RetryWithCooldown error rules apply automatically (ch07). (MassTransit: `IRequestClient<T>`.)
- **DeliveryOptions** — per-message overrides: headers (`WithHeader`), `DeliverBy`/`DeliverWithin`, `ScheduledTime`/`ScheduleDelay`, `TenantId`, `CorrelationId`, `GroupId`, `DeduplicationId`, `PartitionKey`, `AckRequested`, `ResponseType`.
- **Subscription / IMessageRoute** — resolved rule mapping a message type to one endpoint; cached per type by `IMessageRouter`.
- **Message alias** — string identity on the wire; default = .NET full name; override with `[MessageIdentity("person-born", Version = 2)]` (content type `application/vnd.person-born.v2+json`).
- **Endpoint** — configuration of one address (queue/exchange/topic/port); name it with `.Named("x")`, address with `bus.EndpointFor("x")` or `EndpointFor(new Uri("rabbitmq://queue/x"))`.

## Routing Precedence (first hit wins; explicit rules suppress the rest)
1. Message forwarding (`IForwardsTo<T>`) — routes as the destination type.
2. Explicit rules (`opts.PublishMessage<T>()`, `PublishAllMessages()`, `Publish(rule => ...)`) — used exclusively when they match.
3. Conventional local queue if a handler for the type exists in-process. Disable: `opts.Policies.DisableConventionalLocalRouting()`; keep both: `opts.Policies.ConventionalLocalRoutingIsAdditive()`.
4. Broker routing conventions (`UseConventionalRouting()` for Rabbit/SQS, ch08).

Gotcha: a message with a local handler never reaches the broker unless you disable local routing or make it additive. This matters when you want competing consumers across nodes.

Diagnose: `dotnet run -- describe`, `wolverine-diagnostics describe-routing OrderPlaced --explain`, or `runtime.RoutingFor(typeof(T)).Routes`.

## Code Examples
```csharp
await bus.InvokeAsync(new DebitAccount(1, 100));                 // inline
var r = await bus.InvokeAsync<Results>(new Numbers(3, 4));       // request/reply
await bus.SendAsync(cmd);  await bus.PublishAsync(evt);          // async
await bus.ScheduleAsync(cmd, 3.Days());                          // delay
await bus.ScheduleAsync(cmd, DateTimeOffset.UtcNow.AddHours(5)); // absolute

opts.PublishMessage<PingMessage>().ToRabbitExchange("pings");
opts.Publish(r => { r.MessagesImplementing<IEventMarker>();
                    r.MessagesFromNamespaceContaining<PingMessage>();
                    r.ToRabbitExchange("events"); });
```
Cascading with scheduling from a pure handler:
```csharp
yield return new Message1().DelayedFor(10.Minutes());
yield return new Message2().ScheduledAt(DateTimeOffset.UtcNow.AddDays(2));
yield return Respond.ToSender(new Message4());
public record OrderTimeout(string Id) : TimeoutMessage(1.Minutes()); // self-scheduling, good for sagas
```

## Request/Reply specifics
- The handler's return value is the reply for `InvokeAsync<T>`; since 3.0 it is not also published. Force publishing with `[AlwaysPublishResponse]`.
- Remote timeout defaults to 5s: `opts.DefaultRemoteInvocationTimeout = 10.Seconds()`. Forbid remote invoke entirely: `opts.EnableRemoteInvocation = false`.
- Remote reply uses a per-node reply queue (RabbitMQ: durable with 30-min TTL; can be disabled, ch08). SNS cannot do request/reply.
- `StreamAsync<T>` (handler returns `IAsyncEnumerable<T>`) and `StreamAsync<TReq,TResp>` work for local handlers only.
- Raw bytes: `bus.EndpointFor("batches").SendRawMessageAsync(bytes, typeof(RunBatch))`; a listener's `.DefaultIncomingMessage<T>()` supplies the type when the header is missing.

## Scheduling (resolution order)
1. Transport-native delay (Azure Service Bus scheduled enqueue; SQS `DelaySeconds`, max 15 min, standard queues only; Redis streams).
2. Durable endpoint: scheduled rows in the outbox/inbox store, polled by all nodes — survives restarts.
3. In-memory fallback — intended only for retry delays; lost on restart.

For large volumes of scheduled messages prefer database-backed queues (PostgreSQL transport) over the outbox scheduler. (Replaces MassTransit `IMessageScheduler`/Quartz/delayed-exchange plugin; RabbitMQ has no native delay in Wolverine, so rely on the durable outbox.)

## Message Expiration
`DeliverBy` (absolute) / `DeliverWithin(TimeSpan)` on the envelope. Wolverine discards expired messages at send and at receive, and maps to native TTL where possible (RabbitMQ per-message expiration). Three scopes:
```csharp
await bus.SendAsync(m, new DeliveryOptions { DeliverWithin = 3.Seconds() });          // per message
opts.PublishMessage<StatusUpdate>().ToRabbitQueue("transient")
    .BufferedInMemory().DeliverWithin(5.Seconds());                                   // per subscriber
[DeliverWithin(5)] public record AccountUpdated(Guid Id, decimal Balance);            // per type
```

## Serialization
- Default **System.Text.Json**; messages must be public types, no base class or interface required. Tweak: `opts.UseSystemTextJsonForSerialization(stj => ...)`.
- Opt-in packages: `WolverineFx.Newtonsoft` (separate since 6.0; `UseNewtonsoftForSerialization`), `WolverineFx.MessagePack`, `WolverineFx.MemoryPack`, `WolverineFx.Protobuf`; each has `UseXxxSerialization()` globally or per endpoint (`opts.LocalQueue("one").UseMessagePackSerialization()`, `ListenAtPort(..)`, `PublishAllMessages().ToPort(..)`).
- Versioning: new shape = new class with `[MessageIdentity("name", Version = 2)]`; handle both, or have V1 implement `IForwardsTo<V2>` with `Transform()`, or write a custom `IMessageDeserializer`.
- Marker `IMessage` / `[WolverineMessage]` only aid discovery/diagnostics of outgoing types (`describe`), useful when migrating from NServiceBus.
- Header propagation (`header-propagation.md`) forwards selected incoming headers to all outgoing messages in a handler.

## Endpoint Policies
`IEndpointPolicy.Apply(Endpoint, IWolverineRuntime)` runs once per endpoint at bootstrap (skip `EndpointRole.System`). Register with `opts.Policies.Add<T>()` or `LambdaEndpointPolicy<Endpoint>`; shorthands `opts.Policies.AllListeners(x => ...)` and `AllLocalQueues(...)`. Rabbit `UseQuorumQueues()` is itself such a policy.

## Anti-patterns
- Using `InvokeAsync` as blind cross-service RPC (hidden remote hop, 5s timeout, no outbox).
- Expecting `PublishAsync` to fail when nobody subscribes (use `SendAsync` for commands).
- Relying on in-memory scheduling for business timers on non-durable endpoints.
- Changing a message shape without bumping the `MessageIdentity` version.

## Key Takeaways
- Command = `SendAsync`, event = `PublishAsync`, query = `InvokeAsync<T>`.
- Routing: explicit > local conventional > broker conventional; verify with `describe-routing --explain`.
- The message alias is your wire contract; pin it with `[MessageIdentity]` once other systems share it.
- Only durable (outbox) endpoints make scheduling restart-safe.
- STJ default fits the stack; change serializer only for a measured need.

## Connects To
ch07 (error rules on InvokeAsync, batching, ordering), ch08 (Rabbit routing conventions, TTL), ch09 (local queues, other transports).

## Source pages
- docs/guide/messaging/message-bus.md, subscriptions.md, endpoint-operations.md, expiration.md, policies.md, header-propagation.md
- docs/guide/messages.md
