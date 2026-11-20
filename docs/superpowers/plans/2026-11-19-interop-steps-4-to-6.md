# MassTransit and Wolverine interop, steps 4 to 6: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Every raw publisher honours `OutboxWireFormats`, `MassTransitOutboxPublisher` forwards the trace and keeps an outage free of charge, and a new `Princz.Outbox.Transport.Wolverine` package publishes through a Wolverine bus behind a start-up guard.

**Architecture:** The core registry (`Princz.Outbox/Interop/`, step 2) holds each type's format. A publisher never calls the registry itself: it creates one `OutboxWireCache<TWire>` (`Princz.Outbox/Interop/OutboxWireCache.cs`) with a factory for its own cached shape (step 3's `RabbitMqWireFormat` is the pattern) and calls `TryGet(in message, out wire, out outcome)` per message. The cache validates the registry for the transport when it is created, never stores an unknown type id, and applies the row check. What stays in each publisher: its cached shape, its addressing, how a missing destination is detected, and `Missing(error) => OutboxPublishResult.Failed(error, RetryMissingDestinationAfter)`. Without `WireFormats` every path checks one field and runs as before.

**Tech Stack:** .NET 10, RabbitMQ.AMQP.Client 1.4.1, Confluent.Kafka 2.16.0, Dekaf, NATS.Client 3.3.2, MassTransit 8.5.12, WolverineFx and WolverineFx.RabbitMQ 6.59.1, xUnit 2, Testcontainers.

**Spec:** `docs/superpowers/specs/2026-11-18-masstransit-wolverine-interop-design.md` (sections 2 to 8, 10, 11, "Build order and gates"). Wire facts: `docs/design/2026-11-18-masstransit-wolverine-wire-research.md`. Where things stand: `docs/handover-2026-11-19-interop-step3.md`.

This plan was reviewed on 2026-11-19 against the code, and corrected. Line numbers are those of that day; find the member by name when they have moved.

## Continuation on 2026-11-20

The continuation is in the existing interop worktree on top of `c655f39`. Tasks 1–5 now have transport and consumer coverage. The release build includes Task 7's Wolverine package. Both full storage-layout suites run against the integrated checkout.

- RabbitMQ consumer tests cover Wolverine native, conventional routing, raw JSON, MassTransit interop and a merged registration. Every Wolverine test includes an enum, a decimal and a GUID. Disabling the registry failed the native publish assertion. A MassTransit interface-only consumer must register the concrete type's publish topology in addition to setting `DeployPublishTopology`. Wolverine raw JSON leaves the envelope parent unset by design.
- AMQP 1.0 uses separate links for format addresses and checks the full envelope size before opening a link. Confluent, Dekaf and NATS preserve the selected format through their normal send paths. The Kafka rider and Wolverine tests consume real broker records. The NATS dispatcher test charges a missing format subject without pausing the batch.
- Wolverine 6.59.1 replaces the raw-send callback's parent during correlation. The adapter restores the stored parent in a metadata rule scoped to its own bus. The public sending endpoint health reports disconnects, which the adapter maps to `Unavailable`. `ServerlessWithOutbox` enables confirms and forces RabbitMQ endpoints to durable mode in this version, so the inline guard refuses it. The live tests also pin cancellation before confirmation and confirmed drops from an unroutable queue.
- I03–I06 are registered as construction and header setup benchmarks. Performance measurements and CI are pending.

### Verification of the continuation

| Check | Result |
|---|---|
| Release solution | 0 errors |
| Benchmark harnesses | Tuning, Comparisons, Gates, e12 and e17 built. The micro runner passed 19 checks |
| SingleTable first run | 1345 of 1346 passed. The existing MemoryPack byte comparison failed. All six payload cases passed in isolation |
| SingleTable first retry | Timed out after 40 minutes before writing a test report |
| SingleTable retry with per-test hang detection | 1348 of 1348 passed |
| Split | 1346 of 1346 passed, before the final live-sender guard refinement. Final build: 1348 of 1348 passed |
| Final Wolverine guard and package checks | 35 of 35 passed, including stubbed transports and a type registered after startup |

CI and benchmark measurements are pending.

## Owner decisions that block a task

**Decided by the owner on 2026-11-19, all four as the plan's default:** D1 all four packages may be added (test project
only); D2 an outage wins over `Failed`; D3 document only; D4 treat both as missing. No task text changes, and no task
waits for a decision any more.

Each has a default the plan is written for. A task whose decision is still open does not start.

| # | Decision | Default in this plan | Blocks |
|---|---|---|---|
| D1 | Test packages, each added to `Directory.Packages.props` and `Princz.Outbox.Test.csproj`: `WolverineFx.RuntimeCompilation` 6.59.1, `MassTransit.Kafka` 8.5.12, `WolverineFx.Kafka` 6.59.1, `WolverineFx.Nats` 6.59.1 | Ask before adding each; without one, skip the tests that need it and say so in the handover | Tasks 1, 3, 4, 5 |
| D2 | For a format destination, an outage wins over `Failed` (this narrows the sentence "is not open ... never `Outage`" of spec section 5) | Yes: only "this destination is gone" becomes `Failed` | Tasks 2, 4, 5 |
| D3 | Confluent, missing topic with default settings: the first sends time out as `Unavailable` before the client reports an unknown topic | Document it; change no client setting | Task 3 |
| D4 | Dekaf cannot tell a missing topic from all brokers down for a topic not seen yet (`IsTopicNotFound`) | Treat both as missing for a flagged message, with a `ponytail:` comment and a release-note line | Task 4 |

## Global Constraints

- The outbox never declares topology. A missing destination a format chose is a retried failure (`Failed`), never `Unavailable` (owner decision 3 of the spec). The publisher's own fixed destination keeps today's classification.
- **An outage is never `Failed` (D2).** The dispatcher charges every `Failed`, whether or not the broker is reachable (`OutboxDispatcher.cs`, the `PublishState.Failed` case). A closed connection, an ended session and a client that refuses to send keep today's result for a formatted message too. Each of Tasks 2 to 5 has a test for it.
- `NO_ROUTE` on a `Publish()` destination is `Failed` (owner decision 7 of the spec).
- With `WireFormats`, an unregistered type id is `OutboxPublishResult.UnknownType` and a formatted row not stored as `Json` with no encoding is `Rejected`. Both come from `OutboxWireCache<TWire>.TryGet`; no publisher calls `ResolveAmqp`, `ResolveHeaders`, `Validate` or `RejectReason` itself.
- The cache is created in the publisher's create path, before anything is opened, so a registry the transport cannot send stops the host there. `Wolverine<T>(w => w.MassTransitInterop())` is refused on Kafka and NATS, MassTransit on NATS, and a type whose destinations all belong to another transport everywhere. `.MassTransit<T>()` is not refused on Kafka.
- A cached shape is shared by every thread. It holds constants only: names, and constant values already encoded. Values of the row (id, correlation id, trace) are written per message into per-send or per-thread storage.
- A header whose row value is absent (no correlation id, no trace) is not written. Map `OutboxWireValue` with one arm per value and a `throw` for the rest; a default arm would turn a new value into the trace header.
- Ids on the wire are always `D` GUID text (AMQP 1.0 too, whatever `IdFormat` says).
- Hot paths: no new per-message allocation when warm on the default path; `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]` on async dispatch methods; a `ValueTask` is awaited once. Existing allocation bounds stay unchanged. None of the four publishers of step 4 has a warm allocation bound for a single publish today, so none is asked for.
- No `ConfigureAwait(false)`. Comments say why; a shortcut is `ponytail: <limit>, <when to upgrade>`.
- **Edit C# through a script, not the Edit or Write tool.** On the owner's Windows machine a formatter hook runs after those tools and rewrites unrelated lines (it has removed a parameter and turned public types internal). Check `git diff` after every C# change.
- Every new public member and behaviour change goes in `docs/performance/release-notes.md`, and in `options.md` / `README.md` where users look. Each publisher's docs step lists: the new public `WireFormats` property, `UnknownType` with `WireFormats`, `Failed` for a missing format destination, the transport's README block and its `options.md` section. Performance changes are "not measured" until the owner measures.
- Commit only when the owner asks, one commit unless they ask for a split, explicit paths, no AI attribution lines.
- **Failing first:** add the inert `WireFormats` property first, so the test project compiles. Each test's RED is then a behaviour failure, and the step names it.
- Gate for every task: `dotnet build Princz.Outbox.sln -c Release -nologo -v q` has 0 errors, the affected test classes pass, and the harnesses that use a changed member build (`Outbox.Tuning`, `Outbox.Comparisons`, `e17-kafka-clients`). Gate for every step: the whole suite on both layouts (`OUTBOX_TEST_LAYOUT=Split`), about 12 minutes each, run in the background, after the parallel work is merged.
- Do not build while a `dotnet test --no-build` run is going in the same checkout: it overwrites the DLLs under test.
- Docker: only containers named `outbox-*` (Testcontainers names its own). Run `docker-up` first on the cloud VM.
- Benchmarks: build only, or one Dry job (`--job Dry --filter '*I0n_*'`) that does not touch a database. The owner runs everything longer.
- Each publisher of step 4 touches a hot path, so it gets a micro item (formatted against plain header setup) in a file of its own under `Princz.Outbox.Benchmark/Benchmarks/Micro/` and its line in `ITEMS` of `benchmarks/Outbox.Micro/micro.py`: `I03` AMQP 1.0, `I04` Confluent, `I05` Dekaf, `I06` NATS. Then `python -m unittest test_micro` in `benchmarks/Outbox.Micro` passes. Described as not measured.

### Type ids

`MessageTypeHelper` is process-wide and throws when an id is given to a second type. Each task has a range of its own; the last id of a range stays unregistered for the `UnknownType` test. Each class registers its ids in its own static constructor.

| Task | Ids |
|---|---|
| 1 | 9751 to 9759 |
| 2 | 9761 to 9769 |
| 3 | 9771 to 9779 |
| 4 | 9781 to 9789 |
| 5 | 9791 to 9799 |
| 7 | 9801 to 9809 |
| 6 | 9811 to 9819 (9811 in use) |

In use already: 9301, 9501, 9701 to 9704, 9721 to 9727, 9731 to 9733, 9741, 9742. Do not use `KafkaPublisherFixture.Message()` for formatted rows: it makes `Raw` rows of type id 1, which a format rejects.

### Running the tasks

- Tasks 1, 2, 3, 5 and 6 can run in parallel, one git worktree each. Task 4 follows Task 3 (both change `KafkaClientMessageBenchmark.cs`). Task 7 is last.
- These files are shared by nearly every task: `docs/performance/release-notes.md`, `README.md`, `docs/performance/options.md`, `benchmarks/Outbox.Micro/micro.py`, `Directory.Packages.props`, `Princz.Outbox.Test/Princz.Outbox.Test.csproj`. A task that runs in parallel does not edit them: it returns the text and the package lines in its report, and the coordinator applies them after the merge.
- Order: the open decisions above; Tasks 1, 2, 3, 5, 6; Task 4; merge, shared docs and `ITEMS`, the whole suite on both layouts (this closes steps 4 and 5); Task 7; the whole suite again.

## Review Focus

1. A batch that mixes formatted and plain types where only the formatted destination is missing: the plain messages must end `Published` and dispatch must not pause. Each of Tasks 2 to 5 has the test (`[Published, Failed, Published, Failed]`, as `KafkaBatchPublishTests.cs:173`).
2. `PublishAloneAsync` on Kafka (both clients) must carry exactly the same headers and destination as the batch path (the Kafka publishers copy options by hand into a second instance), and a missing format topic alone is `Failed`. NATS has no path of its own (the default implementation in `IOutboxPublisher`).
3. A format destination on the same address as the publisher's own target (AMQP 1.0): the format's link must be keyed by its address, and a refused format link must not mark the publisher's own target as down.
4. The Confluent producer with `WireFormats` and `AllowAutoCreateTopics` left unset must not create a mistyped topic; with the user's explicit `AllowAutoCreateTopics = true` the user's value wins.
5. A `MassTransitOutboxPublisher` publish during a broker outage must not charge the row, while a serializer bug is still `Failed`.
6. A row value in a shared header set (Task 3): two lanes must never see each other's row id.
7. A cached "this destination is missing" result (Task 4, `Refusal`): a later formatted message inside the window must be `Failed` too, not the cached `Unavailable`.

---

### Task 0: Pre-work after the review (done in `243994c`)

- `OutboxWireCache<TWire>` in the core, with container-free tests in `OutboxWireFormatsTests`; `RabbitMqOutboxPublisher.TryWire` uses it.
- AMQP 0.9.1: once a missing-exchange mark has expired, every message of the exchange is sent again (spec section 5). Before, one message probed and the others failed without a send.
- `OutboxSerializers` reads a row with another serializer of the same format when the type's own cannot read its encoding.
- `MassTransitWireFormat.EntityName` without `Publish()` throws at registration.
- The envelope writes the last date there is as `sentTime` for a row id whose time is past it (deferred minor M2, as a clamp: a rejection would dead-letter the row). M5 has its assertion in `RabbitMqWireFormatTests`.
- `micro.py` and `test_micro.py` read the `I` items.

### Task 1: Wolverine end-to-end tests on RabbitMQ 0.9.1 (needs D1: `WolverineFx.RuntimeCompilation`)

**Files:**
- Modify: `Directory.Packages.props`, `Princz.Outbox.Test/Princz.Outbox.Test.csproj`, `Princz.Outbox.Test/TestCases/RabbitMqWireFormatEndToEndTests.cs`, `README.md` (the sentence "no test here checks it yet", near line 417), `docs/performance/release-notes.md` (the sentence "the test project has no runtime compiler package yet")
- Create: `Princz.Outbox.Test/TestCases/RabbitMqWireFormatWolverineTests.cs`

**Interfaces:**
- Consumes: `RabbitMqOutboxPublisherOptions.WireFormats`; `RabbitMqPublisherFixture`; new contracts in namespace `Princz.Outbox.Test.RabbitWireContracts`.

- [x] **Step 1: Add the package; check `Princz.Outbox.Test` and `Princz.Outbox.Benchmark` restore and build** (NewId CS0433 is already aliased in the benchmark project).
- [x] **Step 2: Write the tests.** One Wolverine host per test (`Host.CreateDefaultBuilder().UseWolverine(o => o.UseRabbitMq(uri)...)`). The handler is a static class with `Handle(T message, Envelope envelope)` that completes a `TaskCompletionSource`. Each host sets `opts.Discovery.DisableConventionalDiscovery().IncludeType(...)` for its own handler; otherwise every host finds every test handler.
  - `WolverineNative_ToAQueue_IsHandled`: `.Wolverine<T>(w => w.SendToQueue(q))`, listener `o.ListenToRabbitQueue(q)`. Assert values equal, `Envelope.Id == row.Id`, `Envelope.CorrelationId == stored`, `Envelope.ParentId` (or `Activity.Current.ParentId`) carries the stored trace id.
  - `WolverineNative_PublishedToTheConventionalExchange_IsHandled`: `.Wolverine<T>(w => w.Publish())`, host with `UseConventionalRouting()`; start the host before publishing.
  - `WolverineRawJson_ToADefaultIncomingMessageListener_IsHandled`: `.RawJson().SendToQueue(q)`, listener `.DefaultIncomingMessage<T>()`.
  - `MassTransitInterop_ToAUseMassTransitInteropListener_IsHandled`: `.MassTransitInterop().SendToQueue(q)`, listener `.UseMassTransitInterop()`.
  - `MergedRegistration_IsHandledByAMassTransitRawEndpointAndAWolverineListener`: `.MassTransit<T>(m => m.ToExchange(x).RawJson()).Wolverine<T>(w => w.ToExchange(x))` with a fanout exchange `x` bound to both queues (the test declares it).
  - `AnEnumADecimalAndAGuid_ArriveEqual_InAWolverineHandler`.
  - Each test asserts `wolverine-dead-letter-queue` stays empty (passive declare; 404 = empty, as in `RabbitMqWireFormatEndToEndTests.MessageCountAsync`).
- [x] **Step 3: Run** `dotnet test Princz.Outbox.Test -c Release --filter "FullyQualifiedName~RabbitMqWireFormatWolverineTests"`. Expected: PASS. Then prove the tests can fail: rerun once with `WireFormats = null` (expected: FAIL, the handler is never called), and restore.
- [x] **Step 4: Also add** `MassTransitInterfaceConsumer_ReceivesAPublishedType_WhenItsBusDeploysPublishTopology` to `RabbitMqWireFormatEndToEndTests` (spec section 10, "Interface consumer"). If `DeployPublishTopology` is not enough, pin the step that works and fix the README sentence.
- [x] **Step 5: Release notes** (record the package).

### Task 2: AMQP 1.0 publisher (`Princz.Outbox.Transport.RabbitMqAmqp10`)

**Files:**
- Create: `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/Amqp10WireFormat.cs`
- Modify: `RabbitMqAmqp10OutboxPublisherOptions.cs` (add `public OutboxWireFormats? WireFormats { get; set; }`), `Amqp10Messages.cs` (`Create`), `Amqp10Outcomes.cs`, `RabbitMqAmqp10OutboxPublisher.cs` (`LinkFor`, `OpenAsync`, the publish path, `DisposeCoreAsync`, `LinkCount`)
- Callers of `Create` to update: `Amqp10MessagesTests.cs`, `Amqp10OutcomesTests.cs`, `RabbitMqAmqp10MessageTests.cs`, `Princz.Outbox.Benchmark/Benchmarks/Outbox/Amqp10MessageBenchmark.cs`
- Test: `Princz.Outbox.Test/TestCases/RabbitMqAmqp10WireFormatTests.cs`

**Interfaces:**
- Consumes: `new OutboxWireCache<Amqp10WireFormat>(formats, format => new Amqp10WireFormat(format))` and its `TryGet`; `MassTransitEnvelope.GetLength/Write`.
- Produces: `internal sealed class Amqp10WireFormat(OutboxAmqpWireFormat format)` with the exchange and key (or the queue), the `x-basic-type` annotation value, content type, header names and constants, envelope, `Missing(string error)` returning `Failed(error, RetryAfter)`.

- [x] **Step 1: Write failing tests**, reading back over AMQP 0.9.1 with `BasicGet` (`Amqp10TestBroker` gives both protocols). RED is a behaviour failure once the inert property exists: the plain body and headers arrive, and a missing format queue is `Unavailable`.
  - `Envelope_ToAQueue_ArrivesAsTheEnvelopeBytes_WithTextIds`: body equals `MassTransitEnvelope.Write`, `message_id` equals `row.Id.ToString("D")`, also with `IdFormat = Uuid` on the options; `correlation_id` and `content_type` asserted.
  - `WolverineNative_SetsTheBasicTypeAnnotation_AndParentIdAsAStringProperty`: 0.9.1 `type` equals the full name, header `parent-id` equals the traceparent.
  - `AFormatLink_IsKeyedByItsAddress_NotByTheTypeId`: two types, same publisher exchange, different format queues: each arrives in its own queue, and a catch-all queue on the publisher's own exchange stays empty.
  - `AFormatDestinationOnThePublishersOwnAddress_HasALinkOfItsOwn` (Review Focus 3).
  - `AMissingFormatQueue_AndAMissingFormatExchange_AreFailed_AndDoNotMarkTheOwnTargetDown`: the next plain message is still `Published`; with `RetryMissingDestinationAfter` the result carries it.
  - `AnUnboundPublishExchange_IsFailed` (Released; owner decision 7 of the spec).
  - `AFormatLink_WhileTheConnectionIsDown_IsAnOutage` (D2).
  - `AMixedBatch_WithOnlyTheFormatDestinationMissing_PublishesThePlainMessages` (Review Focus 1).
  - `AFormatDestination_WinsOverRoutingKeyForType`.
  - `Envelopes_UnderConcurrentPublishes_ArriveIntact` (the pooled buffer).
  - `UnknownType_AndRejected_AsOnRabbitMq091`, and `Create_RefusesARegistryWithATypeItCannotSend`.
  - End to end with a MassTransit default endpoint (copy the harness of `RabbitMqWireFormatEndToEndTests.RunAsync`), and Wolverine-native end to end when Task 1's package is there.
- [x] **Step 2: Run them**, expected FAIL for the reasons above.
- [x] **Step 3: Implement.**
  - Format destinations get links in a separate dictionary keyed by exchange and key (or queue); open them with the client's address builder, `.Exchange(x).Key(k)` or `.Queue(q)`, as `OpenAsync` does today (check that the builder encodes `Ns:Type`). The publisher's own target keeps its keying, and the one-target outage rule counts the own target only (spec section 5, "AMQP 1.0"). Format links are closed in `DisposeCoreAsync` and counted in `LinkCount`.
  - For a format link, only a target-gone code (`Amqp10Outcomes.IsTargetGone`, also in the open-failed path) and a Released outcome become `wire.Missing(...)`. A connection that is not open, an ended session and the client's own refusal keep today's result.
  - Bodies: a pooled envelope buffer returned after the synchronous encode (spec section 6). Compare `Envelope.GetLength(message)` with `MaxMessageBytes`, not the content length alone: an oversized body ends the session.
  - Application properties as strings only (uuid and decimal are dropped or unencodable, research 5).
- [x] **Step 4: Run** the new class and `RabbitMqAmqp10OutboxPublisherTests`, `RabbitMqAmqp10MessageTests`, `Amqp10MessagesTests`, `Amqp10OutcomesTests`. Expected: PASS.
- [x] **Step 5: Docs** (README AMQP 1.0 section, `options.md`, release notes: text ids for formatted types override `IdFormat`) and micro item `I03`.

### Task 3: Kafka Confluent publisher (`Princz.Outbox.Transport.Kafka`) (needs D1 for the end-to-end tests, D3)

**Files:**
- Create: `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaWireFormat.cs`
- Modify: `KafkaOutboxPublisher.cs` (the options class: add `WireFormats`; where the producer settings are assembled: `if (options.WireFormats is not null) settings.TryAdd("allow.auto.create.topics", "false");`; the option copy in `PublishAloneAsync` must copy `WireFormats`; `Classify` takes whether the message is flagged), `KafkaDelivery.cs` (`KafkaMessageScratch.Fill`: topic and header set per format)
- Callers to update: `Princz.Outbox.Benchmark/Benchmarks/Outbox/KafkaClientMessageBenchmark.cs` (the `Fill` call), the `Classify` theories in `KafkaOutboxPublisherTests.cs`
- Test: `Princz.Outbox.Test/TestCases/KafkaWireFormatTests.cs`, with `[Collection(KafkaPublisherFixture.Collection)]`

**Interfaces:**
- Consumes: `new OutboxWireCache<KafkaWireFormat>(formats, OutboxWireTransport.Kafka, format => new KafkaWireFormat(format))` and its `TryGet`.
- Produces: `internal sealed class KafkaWireFormat(OutboxHeaderWireFormat format)`: topic (null = the publisher's own), header names and constant values as `byte[]`, `TypeName` bytes, `Missing(string)`. **Constants only.** The `Headers` lists live in the thread's `KafkaMessageScratch`, keyed by the `KafkaWireFormat` reference (not the type id: two publishers in one process share the scratch) and by the optional-header combination, and they reuse the scratch's id, correlation id and traceparent arrays.

- [x] **Step 1: Failing tests.** RED once the inert property exists: the format's headers are absent, the record is in the publisher's own topic, a missing format topic is `Unavailable`. The tests set `TopicMetadataPropagationMaxMs = 1000`, as the existing unknown-topic tests do.
  - `MassTransitRider_Headers_AreMessageIdCorrelationIdAndActivityId` (values: row id `D`, stored correlation `D`, traceparent).
  - `WolverineNative_Headers_AreMessageTypeIdAndParentId` (`message-type` = full name, `id` = row id).
  - `ARowWithoutACorrelationId_AfterOneWithIt_OnTheSameThread_HasNoCorrelationIdHeader`.
  - `ConcurrentPublishes_FromEightThreads_EachCarryTheirOwnRowId` (Review Focus 6).
  - `TwoPublishers_WithDifferentRegistriesForOneTypeId_OnOneThread_KeepTheirOwnHeaders`.
  - `AFormatTopicThatDoesNotExist_IsFailed_AndTheBrokerHasNoSuchTopicAfterwards`, also alone, and with `RetryMissingDestinationAfter`.
  - `AMixedBatch_WithOnlyTheFormatTopicMissing_PublishesThePlainMessages` (Review Focus 1).
  - `WithWireFormats_TheProducerDoesNotAutoCreateTopics_UnlessTheUserSetIt`.
  - `PublishAlone_CarriesTheSameHeadersAndTopicAsTheBatch` (Review Focus 2).
  - `AFormatTopic_WinsOverTopicForType`.
  - `UnknownType_UntilTheIdIsRegistered_AndRejected_ForARowThatIsNotPlainJson`, on the single, batch and alone paths.
  - `Create_RefusesWolverineMassTransitInterop_AndATypeWithOnlyARabbitMqDestination`.
  - End to end, when D1 allows: a MassTransit rider `TopicEndpoint<T>` (`MassTransit.Kafka`) and a Wolverine Kafka listener (`WolverineFx.Kafka`).
- [x] **Step 2: Run**, expected FAIL for the reasons above.
- [x] **Step 3: Implement.** Only `UnknownTopicOrPart`, `Local_UnknownTopic` and `Local_UnknownPartition` become `Failed` for a flagged message. `Local_MsgTimedOut`, `TopicAuthorizationFailed` and every other code keep today's result. There is no missing-topic mark in this change.
- [x] **Step 4: Run** the new class and `KafkaOutboxPublisherTests`, `KafkaBatchPublishTests`, `KafkaOutboxPublisherBookkeepingTests`. Expected: PASS.
- [x] **Step 5: Docs** and micro item `I04`. Release notes: `AllowAutoCreateTopics` off with `WireFormats` is a behaviour change for the whole producer; with default client settings the first sends to a missing format topic time out as `Unavailable` (`message.timeout.ms` is 20 s here, and the client waits for topic metadata before it reports an unknown topic), so a batch of only those pauses dispatch until the client reports the topic unknown (D3; not measured).

### Task 4: Kafka Dekaf publisher (`Princz.Outbox.Transport.KafkaDekaf`) (after Task 3; needs D4)

**Files:**
- Create: `Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafWireFormat.cs`
- Modify: `KafkaDekafOutboxPublisherOptions.cs` (`WireFormats`), `KafkaDekafDelivery.cs` (`KafkaDekafRecordHeaders.Fill`; the waiter carries the format), `KafkaDekafOutboxPublisher.cs` (the option copy in `PublishAloneAsync`; `Classify`; `Left` and `Refusal`; both send paths, `PublishAsync` and `TryFire`; `FillHeaders`). Topic auto-creation is already off.
- Callers to update: `KafkaClientMessageBenchmark.cs` (the `Fill` call), the `Classify` theories in `KafkaDekafOutboxPublisherTests.cs`
- Test: `Princz.Outbox.Test/TestCases/KafkaDekafWireFormatTests.cs` (use `KafkaDekafTestSupport`; `[Collection(KafkaPublisherFixture.Collection)]`)

**Interfaces:** as Task 3, with Dekaf header sets and the same "constants only" rule. The body stays the stored content, so size checks and buffer lifetime rules do not change.

- [x] **Step 1: Failing tests:** those of Task 3 except auto-creation, with the class prefix, and:
  - `ASecondFormattedMessageInsideTheWindow_IsAlsoFailed`, the twin of the cached-failure test in `KafkaDekafOutboxPublisherTests` (Review Focus 7). RED: the second message is `Unavailable`.
  - `APlainMessageInsideTheWindow_KeepsTheCachedResult`.
- [x] **Step 2: Run**, expected FAIL: headers absent, own topic, `Unavailable` for a missing format topic.
- [x] **Step 3: Implement.** `Left` stores one classified result per topic and `Refusal` hands it to every later send, so changing `Classify` alone leaves every message after the first with the cached `Unavailable`. Carry the format to the waiter (`Arm(topic, probe, wire)`), and let `Refusal` map a cached not-found result to `wire.Missing(...)` for a flagged message and leave it for a plain one. `IsTopicNotFound` also matches brokers that are all down for a topic not seen yet (D4): say so in a `ponytail:` comment.
- [x] **Step 4: Run** the new class and `KafkaDekafOutboxPublisherTests`. Expected: PASS.
- [x] **Step 5: Docs** (including the D4 limit) and micro item `I05`.

### Task 5: NATS JetStream publisher (`Princz.Outbox.Transport.Nats`) (needs D1 for the listener test)

**Files:**
- Create: `Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsWireFormat.cs`
- Modify: `NatsOutboxPublisherOptions.cs` (`WireFormats`), `NatsOutboxPublisher.cs` (`SendAsync`: subject and headers; `Classify(Exception)`: the `NatsNoRespondersException` arm is `wire.Missing(...)` for a flagged message. That arm comes after the connection check, so an outage stays an outage. `Classify(in NatsMsg<PubAckResponse>)` does not change.)
- Test: `Princz.Outbox.Test/TestCases/NatsWireFormatTests.cs`

**Interfaces:** `new OutboxWireCache<NatsWireFormat>(formats, OutboxWireTransport.Nats, format => new NatsWireFormat(format))`; header values as strings.

- [x] **Step 1: Failing tests.** RED: headers absent, own subject, `Unavailable` for a subject with no stream.
  - `WolverineNative_Headers_AreMessageTypeIdAndParentId`.
  - `AFormatSubjectWithNoStream_IsFailed`, also with `RetryMissingDestinationAfter`.
  - `AFormatSubject_WhileTheConnectionIsClosed_IsAnOutage` (D2).
  - `AMixedBatch_WithOnlyTheFormatSubjectMissing_PublishesThePlainMessages`, and one test through a real `OutboxDispatcher`: the row is charged and dispatch is not paused (Review Focus 1).
  - `AFormatSubject_WinsOverSubjectForType`.
  - `ATypeWithATopicAndASubject_GoesToTheSubject` (catches `OutboxWireTransport.Kafka` copied from Task 3).
  - `UnknownType_UntilTheIdIsRegistered_AndRejected_ForARowThatIsNotPlainJson`.
  - `Create_RefusesMassTransit`.
- [x] **Step 2: Run**, expected FAIL for the reasons above.
- [x] **Step 3: Implement.**
- [x] **Step 4: Run** the new class and `NatsOutboxPublisherTests`, `NatsBatchPublishTests`, `NatsDispatchTests`. Expected: PASS. A Wolverine NATS listener test follows spec section 10 and needs `WolverineFx.Nats` and Task 1's package (D1). Try it in process first. A child-process console project is a new project: ask the owner before adding one.
- [x] **Step 5: Docs** and micro item `I06`. README: a mistyped subject that a wildcard stream captures is `Published`.

### Task 6: `MassTransitOutboxPublisher` (step 5, section 7)

**Done in `c655f39`.** Result: neither outage case throws in MassTransit 8.5.12 (the publish waits until its
token ends), so no outage code changed; the tests pin that. The trace needed both ways: the `MT-Activity-Id` header in the
pipe (no listener) and an activity started from the stored traceparent around `Publish` (listener), about 464 B per traced
row. Tests: `MassTransitOutboxPublisherTests`, 7 cases.

**Files:**
- Modify: `Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxPublisher.cs`
- Test: `Princz.Outbox.Test/TestCases/MassTransitOutboxPublisherTests.cs` (create if missing; `BrokerOutageTests` in `RabbitMqOutboxPublisherTests.cs` shows how to start and stop a broker and a bus)

**Interfaces:** `PublishAsync` keeps its signature. `MessageIdPipe` gains the traceparent.

`BrokerOutageTests` already asserts that a dispatch on a stopped broker is `PublisherUnavailable` with no retry for this publisher: the publish waits and the batch deadline ends it. So a test of that case passes today and proves nothing.

- [x] **Step 1: Tests.**
  - Outage cases that can throw, each calling `PublishAsync` directly with a 30-second token: `ABrokerStoppedWhileAPublishAwaitsItsConfirm_IsUnavailable`, `ABusThatNeverConnected_IsUnavailable`. Expected today: an exception or a wait until the token; write down which.
  - `AnExceptionThatIsNoOutage_StillThrows_AndTheDispatcherChargesIt`: for example a type whose serialization throws. `PublishAsync` throws, and the dispatcher makes it `Failed`.
  - `TheConsumer_SeesTheStoredTraceAsItsParent`: the consumer's `Activity.TraceId` equals the stored one, with and without an `ActivityListener` on `MassTransit` in the producer. RED: the trace ids differ.
- [x] **Step 2: Run.** The trace test fails. For the outage tests, record what happens.
- [x] **Step 3: Implement.**
  - Outage: if a case of step 1 throws, catch exactly the exception types seen (record them in a comment) and return `Unavailable`. **If neither throws, change no outage code**, say so in the release notes, and report it to the owner.
  - Trace: set the `MT-Activity-Id` header in the pipe. If only an `Activity` started from the stored traceparent around `Publish` passes both variants of the trace test, use that and record the allocation per message.
- [x] **Step 4: Run** the new tests and `OutboxWorkerRegressionTests`, `MessageIdentityTests`. Expected: PASS.
- [x] **Step 5: Release notes:** each behaviour change applies to every user of this publisher.

### Task 7: `Princz.Outbox.Transport.Wolverine` (step 6, section 8)

No new package: `WolverineFx` and `WolverineFx.RabbitMQ` 6.59.1 are pinned already.

**Files:**
- Create: `Princz.Outbox.Transport.Wolverine/Princz.Outbox.Transport.Wolverine.csproj` (conventions of the MassTransit package csproj), `Global.cs`, `Outbox/BackgroundService/WolverineOutboxPublisher.cs`, `WolverineOutboxPublisherOptions.cs`, `WolverineOutboxGuard.cs` (an `IHostedLifecycleService`), `WolverineOutboxServiceCollectionExtensions.cs`
- Modify: `Princz.Outbox.sln`, `Princz.Outbox/Global.cs` (grant internals), `Princz.Outbox.Test/Princz.Outbox.Test.csproj` (project reference), `Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs` (add the project; Wolverine and JasperFx prefixes for the other projects; the file has one `Specific` array), `CLAUDE.md` ("thirteen projects" becomes fourteen, list the package), `.claude/rules/library.md` ("all six transports"), README, release notes
- Test: `Princz.Outbox.Test/TestCases/WolverineOutboxPublisherTests.cs`

**Interfaces:**
- Produces: `public sealed class WolverineOutboxPublisherOptions { public IDictionary<Type, string> EndpointForType { get; } ; public string? DefaultEndpoint { get; set; } }` (names or `Uri` strings; the builder may add `Uri` overloads), `public sealed class WolverineOutboxPublisher : IOutboxPublisher`, `services.AddWolverineOutboxPublisher(Action<WolverineOutboxPublisherOptions>)`.
- Send path: `IMessageBus.EndpointFor(name).SendRawMessageAsync(byte[], Type, e => { e.Id = row.Id; e.CorrelationId = ...; e.ParentId = traceparent; })`, one `byte[]` copy per message (spec section 8). `SendRawMessageAsync` takes no token: await it with `WaitAsync(ct)`, let the `OperationCanceledException` out, and observe the abandoned task's fault.

- [x] **Step 1: Failing tests** (spec section 10, "WolverineOutboxPublisher"):
  - `APerTypeEndpointAndTheDefaultEndpoint_KeepTheRowId_TheCorrelationIdAndTheParentId`.
  - Start-up refused, one test each: `ANonInlineEndpoint`, `UseSyncRetryBlockOff`, `PublisherConfirmsOff`, `ANonRabbitMqEndpoint` (a local queue; no new package), `ARegisteredTypeWithNoEndpointAndNoDefault`, `AnEndpointTheHostDidNotConfigure` (by name and by URI: check first whether `EndpointFor` builds an endpoint on demand in 6.59.1, which with `AutoProvision` would declare a mistyped queue). The message names the endpoint and the fixing setting.
  - `ServerlessWithOutbox_RefusesADurableEndpointEvenWithAutomaticConfirms`. Wolverine 6.59.1 enforces durable RabbitMQ endpoints in that mode.
  - `BeforeTheGuardHasPassed_EveryMessageIsOutage_AndNothingIsSent` (outbox registered before Wolverine).
  - `ABrokerThatDoesNotConfirm_IsNotPublished` (`PausableTcpProxy`).
  - `AStoppedBroker_IsUnavailable_WhenTheSendingEndpointReportsDisconnected`. The pinned runtime exposes the state publicly on its sending health snapshot.
  - `ASendToAMissingQueueOutsideServerlessWithOutbox_IsConfirmedAndDropped` (pins the documented trap).
  - `UnknownType_ForAnUnregisteredTypeId`, and `ATypeRegisteredAfterTheGuardWithNoEndpoint_IsUnknownType`.
  - `ARowThatIsNotPlainJson_IsRejected`, with an error text of its own (`RejectReason` says "has a wire format", which is wrong here).
- [x] **Step 2: Run.** Initial live tests caught the lost stored trace and the forced durable mode despite explicit inline configuration.
- [x] **Step 3: Implement** per spec section 8. The guard reads public members only (`IWolverineRuntime.DurabilitySettings`, `IWolverineRuntime.Endpoints`, `Endpoint.Mode`, `WolverineOptions.Transports`, `RabbitMqTransport.ChannelCreationOptions`); a setting it cannot read fails the check. 6.59.1 needs `TypeLoadMode.Static` with no handlers in hosts without the runtime compiler (research 3.5).
- [x] **Step 4: Run** the new class and `PackageBoundaryTests`. Expected: PASS.
- [x] **Step 5: Docs, then the whole suite on both layouts.** README: the guard settings and the losses Wolverine cannot prevent; recommend the raw publisher with the Wolverine format where `mandatory` matters.

### Task 8: Deferred minors from the step 3 review

Done in Task 0 (M2 as a clamp, M5 as an assertion). Left from the 2026-11-19 review, each small; do them with the task that touches the file, or when the owner asks:

- [ ] `OutboxWireRegistration.Merge` accepts a third registration after a merge (`Framework` is then "MassTransit and Wolverine", so the equality check never matches). Throw when `first.Framework` contains `second.Framework`; add the test.
- [ ] The start-up check's refusal of a zstd-wrapped JSON serializer has no test (spec section 10 lists one).
- [ ] `OutboxWireRegistration.Describe` prints the RabbitMQ headers only; print the header set of each transport that has a destination.
- [ ] `MassTransitWireFormat`, `WolverineWireFormat` and `OutboxSerializersBuilder` have public constructors nobody can use; make them internal before the first release.
- [ ] `WolverineWireFormat.TypeName` with `RawJson()` and no `Publish()`, and `RetryMissingDestinationAfter` on a format with no destination, are ignored without an error.
- [ ] `AddOutboxWireFormats(formats)` and `options.WireFormats = formats` are two steps; a host that forgets the second logs the formats and sends plain messages. Each publisher's DI helper could take the registered instance.
- [ ] **Commit** when the owner asks.
