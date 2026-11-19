# MassTransit and Wolverine interop, steps 4 to 6: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Every raw publisher honours `OutboxWireFormats`, `MassTransitOutboxPublisher` stops charging outages and forwards the trace, and a new `Princz.Outbox.Transport.Wolverine` package publishes through a Wolverine bus behind a start-up guard.

**Architecture:** The core registry (`Princz.Outbox/Interop/`, step 2) answers `ResolveAmqp` / `ResolveHeaders` per type id. Each publisher resolves a type once into its own cached shape (the pattern of step 3's `RabbitMqWireFormat`), checks the row with `OutboxWireFormats.RejectReason`, and classifies a missing destination that a format chose as `Failed` with the format's `RetryMissingDestinationAfter`. Without `WireFormats` every path checks one field and runs as before.

**Tech Stack:** .NET 10, RabbitMQ.AMQP.Client 1.4.1, Confluent.Kafka 2.16.0, Dekaf, NATS.Client 3.3.2, MassTransit 8.5.12, WolverineFx and WolverineFx.RabbitMQ 6.59.1, xUnit 2, Testcontainers.

**Spec:** `docs/superpowers/specs/2026-11-18-masstransit-wolverine-interop-design.md` (sections 2 to 8, 10, 11, "Build order and gates"). Wire facts: `docs/design/2026-11-18-masstransit-wolverine-wire-research.md`. Where things stand: `docs/handover-2026-11-19-interop-step3.md`.

## Global Constraints

- The outbox never declares topology. A missing destination a format chose is a retried failure (`Failed`), never `Outage` or `Unavailable` (owner decision 3). The publisher's own fixed destination keeps today's classification.
- `NO_ROUTE` on a `Publish()` destination is `Failed` (owner decision 7).
- With `WireFormats`, an unregistered type id is `OutboxPublishResult.UnknownType`, never cached (section 5).
- A formatted row not stored as `Json` with no encoding is `Rejected` (reason from `OutboxWireFormats.RejectReason(message, envelope)`).
- `Validate(transport)` runs in each publisher's create path: MassTransit on NATS, an envelope on Kafka or NATS, and a type whose destinations all belong to another transport throw.
- Ids on the wire are always `D` GUID text (AMQP 1.0 too, whatever `IdFormat` says).
- Hot paths: no new per-message allocation when warm on the default path; `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]` on async dispatch methods; a `ValueTask` is awaited once. Existing allocation bounds stay unchanged.
- No `ConfigureAwait(false)`. Comments say why; a shortcut is `ponytail: <limit>, <when to upgrade>`.
- Every new public member and behaviour change goes in `docs/performance/release-notes.md`, and in `options.md` / `README.md` where users look. Performance changes are "not measured" until the owner measures.
- Commit only when the owner asks, one commit unless they ask for a split, explicit paths, no AI attribution lines.
- Gate for every task: `dotnet build Princz.Outbox.sln -c Release -nologo -v q` has 0 errors, and the affected test classes pass. Gate for every step: the whole suite on both layouts (`OUTBOX_TEST_LAYOUT=Split`), about 12 minutes each, run in the background.
- Docker: only containers named `outbox-*` (Testcontainers names its own). Run `docker-up` first on the cloud VM.
- Adding a NuGet package needs the owner's go-ahead (Task 1, Task 7).
- Each publisher of step 4 touches a hot path, so it gets a micro item next to `I01`/`I02` in `Princz.Outbox.Benchmark/Benchmarks/Micro/InteropBenchmarks.cs` (formatted against plain header setup) with its line in `ITEMS` of `benchmarks/Outbox.Micro/micro.py`, and a warm allocation bound for a formatted publish where the publisher already has one. Described as not measured.

## Review Focus

1. A batch that mixes formatted and plain types where only the formatted destination is missing: the plain messages must end `Published` and dispatch must not pause.
2. `PublishAloneAsync` on Kafka (both clients) and NATS must carry exactly the same headers and destination as the batch path (the Kafka publishers copy options by hand into a second instance).
3. A format destination on the same address as the publisher's own target (AMQP 1.0): the format's link must be keyed by its address, and a refused format link must not mark the publisher's own target as down.
4. The Confluent producer with `WireFormats` and `AllowAutoCreateTopics` left unset must not create a mistyped topic; with the user's explicit `AllowAutoCreateTopics = true` the user's value wins.
5. A `MassTransitOutboxPublisher` publish during a broker outage must not charge the row (`Unavailable`), while a serializer bug is still `Failed`.

---

### Task 1: Wolverine end-to-end tests on RabbitMQ 0.9.1 (owner go-ahead needed for the package)

Ask the owner first: add `WolverineFx.RuntimeCompilation` 6.59.1 (it depends on `JasperFx.RuntimeCompiler` 5.0.1) to `Directory.Packages.props` and `Princz.Outbox.Test.csproj`. If refused, skip this task and note it in the handover.

**Files:**
- Modify: `Directory.Packages.props`, `Princz.Outbox.Test/Princz.Outbox.Test.csproj`
- Create: `Princz.Outbox.Test/TestCases/RabbitMqWireFormatWolverineTests.cs`

**Interfaces:**
- Consumes: `RabbitMqOutboxPublisherOptions.WireFormats`; `RabbitMqPublisherFixture`; contracts in namespace `Princz.Outbox.Test.RabbitWireContracts` (add new ones with ids 9751 and up).

- [ ] **Step 1: Add the package; check `Princz.Outbox.Test` and `Princz.Outbox.Benchmark` restore and build** (NewId CS0433 is already aliased in the benchmark project).
- [ ] **Step 2: Write the tests.** One Wolverine host per test (`Host.CreateDefaultBuilder().UseWolverine(o => o.UseRabbitMq(uri)...)`), handler as a static class with a `Handle(T)` method that completes a `TaskCompletionSource`:
  - `WolverineNative_ToAQueue_IsHandled`: `.Wolverine<T>(w => w.SendToQueue(q))`, listener `o.ListenToRabbitQueue(q)`. Assert values equal, `Envelope.Id == row.Id`, `Envelope.CorrelationId == stored`, `Envelope.ParentId` (or `Activity.Current.ParentId`) carries the stored trace id.
  - `WolverineNative_PublishedToTheConventionalExchange_IsHandled`: `.Wolverine<T>(w => w.Publish())`, host with `UseConventionalRouting()`; start the host before publishing.
  - `WolverineRawJson_ToADefaultIncomingMessageListener_IsHandled`: `.RawJson().SendToQueue(q)`, listener `.DefaultIncomingMessage<T>()`.
  - `MassTransitInterop_ToAUseMassTransitInteropListener_IsHandled`: `.MassTransitInterop().SendToQueue(q)`, listener `.UseMassTransitInterop()`.
  - `MergedRegistration_IsHandledByAMassTransitRawEndpointAndAWolverineListener`: `.MassTransit<T>(m => m.ToExchange(x).RawJson()).Wolverine<T>(w => w.ToExchange(x))` with a fanout exchange `x` bound to both queues (the test declares it); also closes deferred minor M6.
  - `AnEnumADecimalAndAGuid_ArriveEqual_InAWolverineHandler`.
  - Each test asserts `wolverine-dead-letter-queue` stays empty (passive declare; 404 = empty, as in `RabbitMqWireFormatEndToEndTests.MessageCountAsync`).
- [ ] **Step 3: Run** `dotnet test Princz.Outbox.Test -c Release --filter "FullyQualifiedName~RabbitMqWireFormatWolverineTests"`. Expected: PASS. Then prove the tests can fail: rerun once with `WireFormats = null` (expected: FAIL), and restore.
- [ ] **Step 4: Also add** `MassTransitInterfaceConsumer_ReceivesAPublishedType_WhenItsBusDeploysPublishTopology` to `RabbitMqWireFormatEndToEndTests` (spec section 10, "Interface consumer"; README currently says "no test here checks it yet"). If `DeployPublishTopology` is not enough, pin the step that works and fix the README sentence.
- [ ] **Step 5: Release notes** (drop "the test project has no runtime compiler package yet" from the step 3 entry; record the package).

### Task 2: AMQP 1.0 publisher (`Princz.Outbox.Transport.RabbitMqAmqp10`)

**Files:**
- Create: `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/Amqp10WireFormat.cs`
- Modify: `RabbitMqAmqp10OutboxPublisherOptions.cs` (add `public OutboxWireFormats? WireFormats { get; set; }`), `Amqp10Messages.cs` (`Create`), `RabbitMqAmqp10OutboxPublisher.cs` (`LinkFor` around line 424, the classification around line 274, the publish path around line 233)
- Test: `Princz.Outbox.Test/TestCases/RabbitMqAmqp10WireFormatTests.cs`

**Interfaces:**
- Consumes: `OutboxWireFormats.ResolveAmqp(int, out OutboxAmqpWireFormat?)`, `OutboxWireFormats.RejectReason`, `MassTransitEnvelope.GetLength/Write`.
- Produces: `internal sealed class Amqp10WireFormat(OutboxAmqpWireFormat format)` with the address (`/exchanges/{x}/{k}`, `/exchanges/{x}`, or `/queues/{q}`, percent-encoded so `Ns:Type` works, research 5), the `x-basic-type` annotation value, content type, header names and constants, envelope, `Missing(string error)` returning `Failed(error, RetryAfter)`.

- [ ] **Step 1: Write failing tests**, reading back over AMQP 0.9.1 with `BasicGet` (`Amqp10TestBroker` gives both protocols):
  - `Envelope_ToAQueue_ArrivesAsTheEnvelopeBytes_WithTextIds` — body equals `MassTransitEnvelope.Write`, `message_id` equals `row.Id.ToString("D")`, also with `IdFormat = Uuid` on the options.
  - `WolverineNative_SetsTheBasicTypeAnnotation_AndParentIdAsAStringProperty` — 0.9.1 `type` equals the full name, header `parent-id` equals the traceparent.
  - `AFormatLink_IsKeyedByItsAddress_NotByTheTypeId` — two types, same publisher exchange, different format queues: each arrives in its own queue.
  - `AMissingFormatQueue_IsFailed_AndDoesNotMarkTheOwnTargetDown` — the next plain message still `Published`; with `RetryMissingDestinationAfter` the result carries it.
  - `UnknownType_AndRejected_AsOnRabbitMq091`.
  - An end-to-end test with a MassTransit default endpoint (copy the harness of `RabbitMqWireFormatEndToEndTests.RunAsync`).
- [ ] **Step 2: Run them**, expected FAIL (no `WireFormats` member: compile error, then behaviour failures once it exists).
- [ ] **Step 3: Implement.** Format destinations get links keyed by full address in a separate dictionary; the publisher's own target keeps its keying; the one-target outage rule counts the own target only (spec section 5, "AMQP 1.0"). A refused, closed or Released-settled format link is `Failed` for its messages. Bodies: a pooled envelope buffer returned after the synchronous encode (spec section 6). Application properties as strings only (uuid and decimal are dropped or unencodable, research 5).
- [ ] **Step 4: Run** the new class and `RabbitMqAmqp10OutboxPublisherTests`, `RabbitMqAmqp10MessageTests`. Expected: PASS.
- [ ] **Step 5: Docs** (README AMQP 1.0 section, release notes: text ids for formatted types override `IdFormat`).

### Task 3: Kafka Confluent publisher (`Princz.Outbox.Transport.Kafka`)

**Files:**
- Create: `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaWireFormat.cs`
- Modify: `KafkaOutboxPublisher.cs` (options class at line 10: add `WireFormats`; producer build at line 93: `AllowAutoCreateTopics = false` when `WireFormats` is set and the user left it null; `PublishAloneAsync` option copy at lines 214-218 must copy `WireFormats`; `Classify` at line 482 takes the format), `KafkaDelivery.cs` (`KafkaMessageScratch.Fill`, line 145: topic and header set per format)
- Test: `Princz.Outbox.Test/TestCases/KafkaWireFormatTests.cs` (use `KafkaPublisherFixture`)

**Interfaces:**
- Consumes: `OutboxWireFormats.ResolveHeaders(typeId, OutboxWireTransport.Kafka, out OutboxHeaderWireFormat?)`.
- Produces: `internal sealed class KafkaWireFormat(OutboxHeaderWireFormat format)`: topic (null = the publisher's own), cached UTF-8 header name/value sets per optional-header combination (correlation present or not, trace present or not), `TypeName` bytes, `Missing(string)`.

- [ ] **Step 1: Failing tests:**
  - `MassTransitRider_Headers_AreMessageIdCorrelationIdAndActivityId` (values: row id `D`, stored correlation `D`, traceparent).
  - `WolverineNative_Headers_AreMessageTypeIdAndParentId` (`message-type` = full name, `id` = row id).
  - `AFormatTopicThatDoesNotExist_IsFailed_AndTheBrokerHasNoSuchTopicAfterwards`.
  - `WithWireFormats_TheProducerDoesNotAutoCreateTopics_UnlessTheUserSetIt`.
  - `PublishAlone_CarriesTheSameHeadersAndTopicAsTheBatch` (Review Focus 2).
  - `Validate_RefusesTheEnvelopeAndATypeWithOnlyARabbitMqDestination`.
  - End to end: a MassTransit rider `TopicEndpoint<T>` (needs `MassTransit.Kafka` 8.5.12 in the test project; ask the owner if it is not referenced yet).
- [ ] **Step 2: Run**, expected FAIL.
- [ ] **Step 3: Implement.** The missing-topic error is reported after the client's metadata wait (spec says 10 to 20 s, not measured): no mark in this change.
- [ ] **Step 4: Run** the new class and `KafkaOutboxPublisherTests`. Expected: PASS.
- [ ] **Step 5: Docs** (release notes: `AllowAutoCreateTopics` off with `WireFormats` is a behaviour change for the whole producer).

### Task 4: Kafka Dekaf publisher (`Princz.Outbox.Transport.KafkaDekaf`)

**Files:**
- Create: `Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafWireFormat.cs`
- Modify: `KafkaDekafOutboxPublisherOptions.cs` (`WireFormats`), `KafkaDekafDelivery.cs` (`KafkaDekafRecordHeaders.Fill`, line 30), `KafkaDekafOutboxPublisher.cs` (`PublishAloneAsync` option copy at line 207, `Classify` at line 588 and `IsTopicNotFound` at 584 take the format). Topic auto-creation is already off (line 178).
- Test: `Princz.Outbox.Test/TestCases/KafkaDekafWireFormatTests.cs` (use `KafkaDekafTestSupport`)

**Interfaces:** as Task 3, with Dekaf header sets. The body stays the stored content, so size checks and buffer lifetime rules do not change.

- [ ] **Step 1: Failing tests:** the same six as Task 3 except auto-creation, named the same with the class prefix.
- [ ] **Step 2: Run**, expected FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the new class and `KafkaDekafOutboxPublisherTests`. Expected: PASS.
- [ ] **Step 5: Docs.**

### Task 5: NATS JetStream publisher (`Princz.Outbox.Transport.Nats`)

**Files:**
- Create: `Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsWireFormat.cs`
- Modify: `NatsOutboxPublisherOptions.cs` (`WireFormats`), `NatsOutboxPublisher.cs` (`SendAsync`: subject and headers; `Classify` at line 230: "no stream for subject" is `Failed` for a formatted message)
- Test: `Princz.Outbox.Test/TestCases/NatsWireFormatTests.cs`

**Interfaces:** `ResolveHeaders(typeId, OutboxWireTransport.Nats, ...)`; header values as strings.

- [ ] **Step 1: Failing tests:** `WolverineNative_Headers_AreMessageTypeIdAndParentId`, `AFormatSubjectWithNoStream_IsFailed`, `Validate_RefusesMassTransit`, `PublishAlone_CarriesTheSameHeadersAndSubject`.
- [ ] **Step 2: Run**, expected FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the new class and `NatsOutboxPublisherTests`. Expected: PASS. A Wolverine NATS listener test follows spec section 10 (in process first; a child-process console project only if NATS.Net 2.8.2 and NATS.Client 3.3.2 clash at runtime) and needs Task 1's package.
- [ ] **Step 5: Docs.** Then run the whole suite on both layouts: this closes step 4.

### Task 6: `MassTransitOutboxPublisher` (step 5, section 7)

**Files:**
- Modify: `Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxPublisher.cs`
- Test: `Princz.Outbox.Test/TestCases/MassTransitOutboxPublisherTests.cs` (create if missing; `BrokerOutageTests` in `RabbitMqOutboxPublisherTests.cs` shows how to start and stop a broker and a bus)

**Interfaces:** `PublishAsync` keeps its signature. `MessageIdPipe` gains the traceparent.

- [ ] **Step 1: Failing tests:**
  - `APublishDuringABrokerOutage_IsUnavailable_AndChargesNothing` (stopped broker container).
  - `AnExceptionThatIsNoOutage_IsStillFailed` — e.g. a type whose deserialization throws.
  - `TheConsumer_SeesTheStoredTraceAsItsParent` (`ActivityListener` on `MassTransit`, as in `RabbitMqWireFormatEndToEndTests`).
- [ ] **Step 2: Run**, expected FAIL.
- [ ] **Step 3: Implement.** Catch the exception types the outage test shows (the builder's call, spec section 7; record them in a comment), return `Unavailable`. Forward the trace by setting the `MT-Activity-Id` header in the pipe, or by starting an `Activity` from the stored traceparent around `Publish`; pick the one the test proves.
- [ ] **Step 4: Run** the new tests and `OutboxWorkerRegressionTests`, `MessageIdentityTests`. Expected: PASS.
- [ ] **Step 5: Release notes:** both behaviour changes apply to every user of this publisher. Run the whole suite on both layouts.

### Task 7: `Princz.Outbox.Transport.Wolverine` (step 6, section 8)

**Files:**
- Create: `Princz.Outbox.Transport.Wolverine/Princz.Outbox.Transport.Wolverine.csproj` (conventions of the MassTransit package csproj), `Global.cs`, `Outbox/BackgroundService/WolverineOutboxPublisher.cs`, `WolverineOutboxPublisherOptions.cs`, `WolverineOutboxGuard.cs` (an `IHostedLifecycleService`), `WolverineOutboxServiceCollectionExtensions.cs`
- Modify: `Princz.Outbox.sln`, `Directory.Packages.props` (WolverineFx and WolverineFx.RabbitMQ 6.59.1 are already pinned for the tests; check), `Princz.Outbox/Global.cs` (grant internals), `Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs` (add the project; Wolverine/JasperFx prefixes to the forbidden lists of the other projects), `CLAUDE.md` ("thirteen projects" becomes fourteen, list the package; add `benchmarks/Outbox.ProducerComparison` to the harness build list), README, release notes
- Test: `Princz.Outbox.Test/TestCases/WolverineOutboxPublisherTests.cs`

**Interfaces:**
- Produces: `public sealed class WolverineOutboxPublisherOptions { public IDictionary<Type, string> EndpointForType { get; } ; public string? DefaultEndpoint { get; set; } }` (names or `Uri` strings; the builder may add `Uri` overloads), `public sealed class WolverineOutboxPublisher : IOutboxPublisher`, `services.AddWolverineOutboxPublisher(Action<WolverineOutboxPublisherOptions>)`.
- Send path: `IMessageBus.EndpointFor(name).SendRawMessageAsync(byte[], Type, e => { e.Id = row.Id; e.CorrelationId = ...; e.ParentId = traceparent; })`, one `byte[]` copy per message (spec section 8).

- [ ] **Step 1: Failing tests** (spec section 10, "WolverineOutboxPublisher"):
  - `APerTypeEndpointAndTheDefaultEndpoint_KeepTheRowId`.
  - Start-up refused, one test each: `ANonInlineEndpoint`, `UseSyncRetryBlockOff`, `PublisherConfirmsOff`, `ANonRabbitMqEndpoint`, `ARegisteredTypeWithNoEndpointAndNoDefault`; the message names the endpoint and the fixing setting.
  - `ServerlessWithOutbox_CountsAsConfirmsOn` (the guard reads both the options and the mode).
  - `BeforeTheGuardHasPassed_EveryMessageIsOutage_AndNothingIsSent` (outbox registered before Wolverine).
  - `ABrokerThatDoesNotConfirm_IsNotPublished` (`PausableTcpProxy`).
  - `AStoppedBroker_IsNotCharged` if a public outage signal is found; otherwise pin `Failed` and record open call 1.
  - `ASendToAMissingQueueOutsideServerlessWithOutbox_IsConfirmedAndDropped` (pins the documented trap).
  - `UnknownType_ForAnUnregisteredTypeId`.
- [ ] **Step 2: Run**, expected FAIL.
- [ ] **Step 3: Implement** per spec section 8. The guard reads public members only (`IWolverineRuntime.DurabilitySettings`, `IWolverineRuntime.Endpoints`, `Endpoint.Mode`, `WolverineOptions.Transports`, `RabbitMqTransport.ChannelCreationOptions`); a setting it cannot read fails the check. 6.59.1 needs `TypeLoadMode.Static` with no handlers in hosts without the runtime compiler (research 3.5).
- [ ] **Step 4: Run** the new class and `PackageBoundaryTests`. Expected: PASS.
- [ ] **Step 5: Docs, then the whole suite on both layouts.** README: the guard settings and the losses Wolverine cannot prevent; recommend the raw publisher with the Wolverine format where `mandatory` matters. Close the gap that rows which are not JSON leave on this publisher (spec section 8 / handover): return `Rejected` with `RejectReason`.

### Task 8: Deferred minors from the step 3 review

**Files:** `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqConfirmedChannel.cs`, `RabbitMqOutboxPublisher.cs`, `Princz.Outbox.Test/TestCases/RabbitMqWireFormatTests.cs`

- [ ] **M2:** `ConfirmWaiter.Arm` can throw from `MassTransitEnvelope.Write` for a row id whose time is past year 9999. Test `AnEnvelopeRowWithAnIdOutOfDateRange_IsRejected_AndThePublisherDoesNotThrow` (build the id from raw bytes), then check the id in `TryWire` (`OutboxMessageIds.GetUnixMilliseconds` against `DateTimeOffset.MaxValue`) and return `Rejected`.
- [ ] **M5:** `IsMarked` already reads the clock once; check the message text in `TryWire`'s callers never shows a negative duration (assert with a 1 ms delay).
- [ ] **Commit** when the owner asks.
