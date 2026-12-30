# Chapter 4: Runtime Architecture, Configuration, Codegen, Diagnostics & Observability

## Core Idea
Wolverine's runtime = generated adapter classes (built from your DI registrations) wrapping your handlers, plus endpoints in three delivery modes, plus a node/agent cluster. Because behavior is conventional and generated, Wolverine ships heavy introspection: a CLI (`describe`, `codegen`, `wolverine-diagnostics`), structured logging, OpenTelemetry traces and metrics. Production readiness = pre-generate code, run `TypeLoadMode.Static`, keep Roslyn out of the image.

## Key Concepts
- **Endpoint modes**: *Inline* (send hits broker immediately; receive processes before ack; safest without inbox, bottlenecks), *Buffered* (in-memory `System.Threading.Channels` between broker and handlers, back-pressure via `BufferingLimits`, may lose in-flight messages on crash), *Durable* (buffered + inbox/outbox in DB; the mode needed for guaranteed delivery).
- **Local queue** - in-process async queue; not shared across nodes (use a broker for competing consumers); can be made durable.
- **`TypeLoadMode`** - `Dynamic` (default; compile on first use), `Static` (load pre-generated types from the application assembly, never compile), `Auto` (hybrid; team recommends against).
- **`WolverineFx.RuntimeCompilation`** - package holding Roslyn (~100 MB). 6.0 core no longer ships it; Dynamic/Auto require it, Static does not.
- **`ServiceLocationPolicy`** - 6.0 default `NotAllowed`: opaque scoped/transient lambda registrations throw `InvalidServiceLocationException` at startup. Alternatives: `AllowedButWarn`, `AlwaysAllowed`, or allow-list `opts.CodeGeneration.AlwaysUseServiceLocationFor<T>()` (e.g. Refit proxies, read-replica DbContext).
- **Generated adapters are singleton-like**: built once; singleton services are inlined as ctor args; disposables get `using`.
- **Node / leader / agent** - elected leader assigns agents (durability recovery per tenant DB, exclusive listeners, Marten projections) to nodes; failover on node loss; needs durable storage. `DurabilityMode.Solo` for dev/tests; `Serverless`/`ServerlessWithOutbox` for functions/Lambda.

## Frameworks Introduced
**Pre-generated code workflow (production)**
1. `dotnet run -- codegen write` at build time (writes `Internal/Generated/WolverineHandlers`, naming `[Message]Handler#######`).
2. Production: `TypeLoadMode.Static` and fail fast on stale/missing code.
3. Reference `WolverineFx.RuntimeCompilation` only in Debug if you want Roslyn out of the image:
```csharp
builder.Services.CritterStackDefaults(x =>
{
    x.Production.GeneratedCodeMode = TypeLoadMode.Static;
    x.Production.AssertAllPreGeneratedTypesExist = true;   // handlers auto-asserted from 6.30
});
// dev only: opts.UseRuntimeCompilation();
```
```xml
<ItemGroup Condition="'$(Configuration)' == 'Debug'"><PackageReference Include="WolverineFx.RuntimeCompilation" Version="6.0.0" /></ItemGroup>
```
Docker: run `dotnet run -- codegen write` in the build stage (host starts without infra: CLI "metadata-only" mode stubs transports and persistence; also for OpenAPI `GetDocument.Insider`). Re-generate after changing handler signatures or middleware (stale files aren't detected). Delete files via IDE can leave `<Exclude/>` in csproj. If handlers live in a class library, do NOT set `ApplicationAssembly` to it (use `Discovery.IncludeAssembly`), or set `GeneratedCodeOutputPath`.

**CLI (`return await app.RunJasperFxCommands(args)`)**
| Command | Purpose |
|---|---|
| `dotnet run -- describe` | Options, listeners, routing table, sending endpoints, error policies, HTTP endpoints |
| `dotnet run -- codegen preview` / `write` | Show / emit generated code |
| `wolverine-diagnostics codegen-preview --handler X` (or `--route "POST /api/orders"`) | Code for one chain |
| `wolverine-diagnostics describe-routing X [--explain] [--json] [--all]` | Where/why a message routes (`runtime.ExplainRoutingFor(type)`, `bus.PreviewSubscriptions(msg)` programmatic) |
| `wolverine-diagnostics describe-handlers X` | Why a type is/isn't a handler |
| `dotnet run capabilities wolverine.json` | JSON dump of full config (detect config drift) |
| `check-env`, `run --check` | Environment checks (DB, broker, container) |
| `resources`, `storage` | Set up/teardown stateful resources; administer message store |

**Configuration structure**: single `WolverineOptions` (ServiceName, Services, Discovery, Policies, CodeGeneration, Durability, Tracking, Tags). Modularize with `IWolverineExtension.Configure(options)` or `services.ConfigureWolverine(...)`. Aspire: `PersistMessagesWithPostgresqlUsingNamedConnection("name")`, `UseRabbitMqUsingNamedConnection("name")` read `ConnectionStrings:<name>` lazily.

**Logging/telemetry**
- Handler logs use `ILogger<TMessage>` (filter by message type, not handler). Defaults: execution start/stop Debug, success Information. Tune: `opts.Policies.MessageExecutionLogLevel(LogLevel.None)`, `MessageSuccessLogLevel(...)`, `LogMessageStarting(LogLevel.Information)`; per chain `chain.SuccessLogLevel`/`ProcessingLogLevel` in `Configure(HandlerChain)`, or `[WolverineLogging(telemetryEnabled: false, successLogLevel: ...)]`.
- `opts.InvokeTracing = InvokeTracingMode.Full` for structured logs on `InvokeAsync` (default is lightweight).
- Audited members: `[Audit]` on message properties or `ForMessagesOfType<I>().Audit(x => x.AccountId)` (direct member access only); saga/stream ids are auto-audited. Beware PII.
- Wire Tap (`IWireTap`) copies messages flowing through endpoints for audit.
- OpenTelemetry: `.AddSource("Wolverine")` for traces; metrics need wildcard `.AddMeter("Wolverine*")` (meter is `Wolverine:{AppName}`). Spans tag `handler.type`, `message.handler`; exceptions recorded on spans (`opts.Tracking.RecordExceptionsOnSpans`). Correlation id defaults to current `Activity` root id and propagates to cascaded messages.
- Metrics: `wolverine-messages-sent`, `-messages-succeeded`, `-execution-time`, `-effective-time`, `-execution-failure`, `-dead-letter-queue`, plus gauges `-inbox-count`, `-outbox-count`, `-scheduled-count`; tags `message.type`, `message.destination`, `tenant.id`, `source`.
- `opts.EnableHeartbeats()` emits `WolverineHeartbeat` for external monitors; optional message encryption (`runtime/encryption`).

## Mental Models
- Use `Dynamic` in dev, `Static` + pre-generated code in prod/AOT/serverless (cold start, memory, Roslyn-free).
- Use Durable endpoints wherever losing a message matters; Buffered for cheap replaceable work.
- Use `describe`/`describe-routing --explain`/`codegen preview` *before* the debugger.
- Dashboard the three key numbers: queue depth, retry rate, dead-letter count.
- Graceful shutdown: let SIGTERM drain; durable inbox recovers the rest.

## Anti-patterns
- Runtime IoC resolution inside generated code (service locator) breaks scoping of `IMessageBus`/sessions; look for `_serviceScopeFactory.CreateScope()` in `codegen preview`.
- Relying on `AddMeter("Wolverine")` (matches nothing).
- Running `codegen write` where `Program.cs` connects to DB/broker eagerly.
- Native AOT: still in progress; only `Static` mode plus the AOT-clean subset; `codegen write` stays dev-time.

## Key Takeaways
1. Handler code is generated from DI registrations; keep registrations concrete.
2. `codegen write` in CI/Docker + `Static` mode is the production default.
3. `describe` and `describe-routing --explain` replace guesswork about routing/middleware.
4. Wire OTel with `AddSource("Wolverine")` and `AddMeter("Wolverine*")`.
5. Delivery guarantee is a property of the endpoint mode, not the transport.

## Connects To
ch01 (DI guidance), ch03 (policies appear in codegen), ch05 (Solo mode, stub transports), durability and transports chapters.

## Source pages
- docs/guide/runtime.md
- docs/guide/configuration.md
- docs/guide/codegen.md
- docs/guide/command-line.md
- docs/guide/diagnostics.md
- docs/guide/logging.md
- docs/guide/aot.md
- docs/guide/aspire.md
- docs/guide/extensions.md
- docs/guide/serverless.md
- docs/guide/runtime/heartbeats.md, runtime/encryption.md
- docs/introduction/best-practices.md (production section)
