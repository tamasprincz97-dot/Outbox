# Chapter 2: Messages, Handlers, Cascading & Return Values

## Core Idea
A handler is just a public method taking the message first; Wolverine finds it by convention, injects the rest, and interprets **return values** as instructions: cascade messages, run side effects, start sagas. This keeps handlers pure and unit-testable (state-based testing instead of mocking `IMessageBus`).

## Key Concepts
- **Handler discovery** - scans the *application assembly* (the one calling `UseWolverine()`) plus `[assembly: WolverineModule]` or `Discovery.IncludeAssembly(...)` assemblies; not your whole dependency tree.
- **Message identity** - string alias used in storage/transports; default is the .NET full name, override with `[MessageIdentity("person-born", Version = 2)]` (content type `application/vnd.person-born.v2+json`).
- **Cascading message** - handler return value published after the handler (and middleware) succeed; equivalent to `PublishAsync` but processed independently with its own retry loop.
- **`OutgoingMessages`** - collection return type for cascaded messages, with `RespondToSender`, `Delay`, `Schedule`.
- **Sticky handler / `Separated` mode** - bind separate handlers for the same message to separate endpoints/queues.
- **Message markers** - `IMessage`, `[WolverineMessage]` markers only help diagnostics/discovery of outgoing types.
- **`ISideEffect`** - return value that Wolverine executes inline via its `Execute`/`ExecuteAsync` (ch03).

## Frameworks Introduced
**Handler rules**: public type with public ctor, public method, public message type; first arg is the message; instance or static; type name suffix `Handler`/`Consumer` (or `IWolverineHandler`, `[WolverineHandler]` - required for static classes without the suffix); method names `Handle(s)`/`Consume(s)` (+Async) or `[WolverineHandler]` on a method. Saga names: `Start`, `Orchestrate`, `StartOrHandle`, `NotFound`. No open generic handlers, ever.

**Injectable parameters** after the message: any DI service, `Envelope`, `IMessageContext`/`IMessageBus` (scoped to this message), `CancellationToken` (carries execution timeout and shutdown), `DateTime now`/`DateTimeOffset now`, plus codegen-strategy values such as `[Entity]` loads.

**Serialization**: System.Text.Json by default. Opt-ins: `WolverineFx.Newtonsoft` (6.0: separate package, `UseNewtonsoftForSerialization`), `WolverineFx.MessagePack`, `WolverineFx.MemoryPack`, `WolverineFx.Protobuf`; settable globally or per endpoint (`opts.ListenAtPort(2223).UseMessagePackSerialization()`). Custom: `ISerializable`, `IMessageDeserializer`.

**Versioning**: additive changes first; for breaking changes either handle both types, or `IForwardsTo<T>` with `Transform()`. In 6.0 forwarders must be registered: `opts.RegisterMessageForwarder<PersonBorn, PersonBornV2>()` (auto-scan removed; `UseAutomaticForwarderDiscovery()` is obsolete).

## Mental Models
- Use a **cascading return value** instead of injecting `IMessageBus` when you only need to publish: the publish is deferred until success and is atomic with the outbox.
- Use **tuples** `(Order, OrderTimeout)` / `(HandlerContinuation, Account?, OutgoingMessages)` - each element is an independent return value.
- Use **`object`** return for conditional cascades (null is ignored).
- Use **`Separated`** multiple-handler mode for modular monoliths / event-driven fan-out; the default combines all handlers of a message type into one logical handler (one transaction), which is obsolete and removed in 7.0.

## Anti-patterns
- Returning the `ISideEffect` interface type from a method (must be concrete type).
- Expecting `InvokeAsync<TReply>` replies to also be published: the reply goes only to the caller.
- Reusing EF entities/documents as messages; fat events.
- Relying on `Auto`-style discovery across assemblies without registering them.
- Multi-host test processes: the application assembly is cached in a process-wide static, so the first host pins discovery for later hosts (symptom: `No routes can be determined` only in full-suite runs). Set `opts.ApplicationAssembly` or `Discovery.IncludeAssembly`.

## Code Examples
```csharp
// Valid handler shapes
public void Handle(Message1 m) {}
public Task<Message2> HandleAsync(Message1 m, IDocumentSession s) => ...;        // cascades Message2
public IEnumerable<object> Handle(Message3 m) { yield return new Message1(); }   // 0..n cascades

// Cascading with delivery control
public static OutgoingMessages Handle(Incoming msg)
{
    var o = new OutgoingMessages { new Message1() };
    o.RespondToSender(new Message4());
    o.Delay(new Message5(), 5.Minutes());
    return o;
}
yield return new Message2().ScheduledAt(DateTimeOffset.Now.AddDays(2));
yield return new GoNorth().ToEndpoint("important");
yield return new GoWest().ToDestination(new Uri("rabbitmq://queue/low"));
yield return new Message3().WithDeliveryOptions(new DeliveryOptions().WithHeader("foo","bar"));
yield return new Message1().WithTenantId("one");

// Discovery customization
opts.Discovery.DisableConventionalDiscovery().IncludeType<SimpleHandler>();
opts.Discovery.CustomizeHandlerDiscovery(x => x.Includes.WithNameSuffix("Worker"));
[WolverineIgnore] // class or method
opts.MultipleHandlerBehavior = MultipleHandlerBehavior.Separated;
opts.AssertNoCombinedHandlers();  // fail startup/CI on combined handlers
[StickyHandler("blue")] public static class BlueHandler { ... }
```
Custom return handling: implement `IChainPolicy`, find `chain.ReturnVariablesOfType<T>()`, call `UseReturnAction(...)`; register with `opts.Policies.Add<T>()`.

## Reference Tables
| Return type | Meaning |
|---|---|
| `void` / `Task` / `ValueTask` | no output |
| message type, `object` | one cascaded message |
| `IEnumerable<object>`, `object[]`, `IAsyncEnumerable<object>` | 0..n cascaded |
| `OutgoingMessages` | explicit cascade collection |
| implements `ISideEffect` | executed inline, same transaction (ch03) |
| `IStorageAction<T>`, `Insert<T>`, `Update<T>`... | persistence side effect (ch03) |
| `Envelope` | scheduled/custom response (`new Envelope(msg).ScheduleDelayed(5.Minutes())`) |
| inherits `Saga` | start a stateful saga |
| `ISendMyself` | message controls its own sending |
| `IAsyncEnumerable<T>` | typed streaming response (`StreamAsync<T>`) |

Reply semantics: caller `DeliveryOptions.RequireResponse<T>()` / `InvokeAsync<T>` -> receiver cascades a `T` -> routed back to sender.

Diagnostics: `opts.DescribeHandlerMatch(typeof(X))` or `dotnet run -- wolverine-diagnostics describe-handlers X` explains why a type is/isn't a handler.

## Worked Example (payment-style)
```csharp
public record DebitAccount(long AccountId, decimal Amount) : IMessage;
public record AccountOverdrawn(long AccountId);

public static class DebitAccountHandler
{
    public static (Account, OutgoingMessages) Handle(DebitAccount cmd, Account account)
    {
        account.Balance -= cmd.Amount;
        var msgs = new OutgoingMessages();
        if (account.Balance < 0) msgs.Add(new AccountOverdrawn(cmd.AccountId));
        return (account, msgs);
    }
}
```
A unit test calls `Handle` directly and asserts the tuple; no bus mock needed.

## Key Takeaways
1. Handlers need no base type; naming + public visibility is the contract.
2. Return values are the DSL: cascade, schedule, respond, side-effect, saga.
3. Cascaded messages are only sent if the handler succeeds.
4. Message aliases/versions are your wire contract; register forwarders explicitly in 6.x.
5. Choose `Separated` multiple-handler behavior now to be ready for 7.0.
6. Keep discovery explicit in multi-assembly solutions and tests.

## Connects To
ch01 (basics), ch03 (middleware, side effects), ch04 (diagnostics), ch05 (testing outgoing messages with `ShouldHaveMessageOfType`).

## Source pages
- docs/guide/messages.md
- docs/guide/handlers/index.md
- docs/guide/handlers/discovery.md
- docs/guide/handlers/return-values.md
- docs/guide/handlers/cascading.md
- docs/guide/handlers/sticky.md
- docs/guide/handlers/multi-tenancy.md
- docs/guide/handlers/batching.md (batch handlers, not detailed)
