# Chapter 5: Testing & Health Checks

## Core Idea
Test at two levels. (1) **Unit**: handlers are pure functions, so call `Handle` directly and assert on returned values/cascades. (2) **Integration with tracked sessions**: Wolverine instruments itself so a test can run a message and *wait until all resulting async work is complete* (across local queues and, optionally, brokers), then assert on what was sent/executed/scheduled. No sleeps, no polling.

## Frameworks Introduced
**Unit testing** - state-based, no mocks of the bus. Helper extensions on `IEnumerable<object>`/`TestMessageContext`:
```csharp
var ctx = new TestMessageContext();
await DebitAccountHandler.Handle(cmd, account, session, ctx);
ctx.Sent.ShouldHaveMessageOfType<AccountOverdrawn>().AccountId.ShouldBe(account.Id);
ctx.ScheduledMessages().ShouldHaveEnvelopeForMessageType<EnforceDeadline>().ScheduleDelay.ShouldBe(10.Days());
```
**Tracked sessions** (extensions on `IHost`, and `IServiceProvider` from 3.13):
```csharp
var session = await host.InvokeMessageAndWaitAsync(new DebitAccount(111, 300));
session.Sent.SingleMessage<AccountOverdrawn>().AccountId.ShouldBe(111);
```
Siblings: `SendMessageAndWaitAsync`, and `host.MessageBus()` for raw bus access. Throws `AggregateException` if any handler in the session failed.

Advanced builder `host.TrackActivity()`:
| Option | Use |
|---|---|
| `.Timeout(1.Minutes())` | default is only 5 s; bounds whole session incl. stages |
| `.IncludeExternalTransports()` | wait on messages going through real brokers (careful) |
| `.AlsoTrack(otherHost)` / `.WaitForMessageToBeReceivedAt<T>(host)` | multi-host tests |
| `.DoNotAssertOnExceptionsDetected()` | test error handling |
| `.IgnoreFailureAcks()` | ignore failure acknowledgements |
| `.WaitForExecutionOf<T>(n)` | wait for N executions (e.g. daemon-published messages) |
| `.WaitForCondition(ITrackedCondition)` | e.g. broker fan-out of same envelope id to N queues |
| `.IgnoreMessageType<T>()`, `.IgnoreMessagesMatchingType(pred)`, `.IgnoreEnvelopes(e => ...)` | scope away background traffic (envelope filter narrows *recording*, not completion) |
| `opts.Tracking.IgnoreMessagesFromAssembly(...)` / `IgnoreEndpoint(uri)` | host-wide rules (6.50) |

Session collections: `Sent`, `Received`, `Executed`, `Scheduled` (scheduled counts as complete). `await tracked.PlayScheduledMessagesAsync(10.Seconds())` replays scheduled messages immediately and returns a new session.

**Isolation helpers**
- `opts.StubAllExternalTransports()` or `services.DisableAllExternalWolverineTransports()` (no listeners, stubbed senders, no broker connections), ideal with Alba/`WebApplicationFactory`: `AlbaHost.For<Program>(x => x.ConfigureServices(s => s.DisableAllExternalWolverineTransports()))`.
- `services.RunWolverineInSoloMode()` / `DurabilityMode.Solo`: skip leader election for fast cold starts.
- `host.StubWolverineMessageHandling<TRequest, TResponse>(req => ...)` stubs remote request/reply handlers.
- `await host.ClearAllWolverineStorageAsync()` (6.22) resets inbox/outbox and DB-queue tables between runs (opt-in, broader than `RebuildAsync`).
- Specifications: **WolverineFx.Bobcat** (+ `.Http`) gives Given/When/Then specs over tracked sessions, oriented to Marten/Polecat event-sourced slices; mostly relevant if you adopt event sourcing, so skim it.

## Key Concepts
- **Tracked session** - recording window over envelopes sent/handled that completes when all outstanding work finishes.
- **First-use compile cost** - in `Dynamic` mode the first handler use compiles Roslyn code and eats the 5 s timeout; warm handlers once at fixture start: iterate `host.GetRuntime().Handlers.Chains` and call `HandlerFor(chain.MessageType)` (catch `NoHandlerForEndpointException`), or use Static mode.
- **Circuit breaker state belongs to the host**, not the test: failures persist for `TrackingPeriod` (10 min default). Give breaker-tripping tests their own host with short `PauseTime`/`TrackingPeriod`; await `runtime.Tracker.WaitForListenerStatusAsync(uri, ListeningStatus.Paused, 30.Seconds())` instead of sleeping.
- **Host reuse** - `IHost` is expensive; cache it per fixture, but avoid cross-test traffic bleed.

## Mental Models
- Use **unit tests** for decision logic (given state + message, what returns?).
- Use **tracked sessions** whenever a message spawns cascades or async effects; assert on `Sent`/`Executed` not DB timing.
- Use **stubbed transports** in CI unless you are explicitly testing broker behavior; then use `IncludeExternalTransports()` plus a long timeout.
- Test idempotency: handle the same message twice and assert the second changed nothing (best-practices guidance for at-least-once delivery).

## Anti-patterns
- Multiple hosts in one test process without setting `ApplicationAssembly`/`Discovery.IncludeAssembly`: first host pins handler discovery (order-dependent `No routes can be determined`).
- Raising the timeout to hide cold compile; warm up instead.
- Sharing one host among tests that script failures (circuit breaker/pause carry-over).
- Hosts with an always-busy background (e.g. embedded monitoring) and no ignore rules: sessions never complete.
- Abstracting `IMessageBus` for testability: use cascading returns plus tracked sessions.

## Health Checks (`WolverineFx.HealthChecks`)
```csharp
builder.Services.AddHealthChecks()
    .AddWolverine(tags: new[] { "live", "ready" })            // WolverineBusHealthCheck: runtime started?
    .AddWolverineListeners(tags: new[] { "ready" });           // listener agents' status
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });
```
Listener mapping: all `Accepting` = Healthy; any `TooBusy`/`GloballyLatched` = Degraded; all `Stopped` = Unhealthy; no matching listeners = Healthy with note. Filter with `AddWolverineListeners(name:, filter: a => a.Uri.Scheme == "rabbitmq", tags:)`. Per-broker connectivity checks are out of scope. Pattern for Kubernetes: bus check feeds liveness and readiness, listener check feeds readiness only. Agents themselves implement `IHealthCheck`.

## Worked Example
```csharp
await using var host = await AlbaHost.For<Program>(x =>
    x.ConfigureServices(s => { s.DisableAllExternalWolverineTransports(); s.RunWolverineInSoloMode(); }));
await host.ClearAllWolverineStorageAsync();
var session = await host.TrackActivity().Timeout(15.Seconds()).InvokeMessageAndWaitAsync(new ApprovePayment(id));
session.Sent.SingleMessage<PaymentApproved>().PaymentId.ShouldBe(id);
```

## Key Takeaways
1. Handlers are testable as plain functions; cascades are return values.
2. Tracked sessions replace sleeps; timeout defaults to 5 s.
3. Disable external transports and use Solo mode for fast, hermetic integration tests.
4. Mind process-wide application-assembly caching, first-use compile time, and breaker state across shared hosts.
5. Replace MassTransit's test harness (`IPublishedMessage`, `Consumed`) with `Sent`/`Executed` collections on the tracked session.

## Connects To
ch03 (circuit breakers, error policies), ch04 (Static codegen, Solo/serverless modes), ch02 (discovery and application assembly), durability chapters (storage reset, scheduled messages).

## Source pages
- docs/guide/testing.md
- docs/guide/testing-with-bobcat.md (skimmed)
- docs/guide/health-checks.md
- docs/introduction/best-practices.md (idempotency testing)
