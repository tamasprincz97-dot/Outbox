# Graph Report - Outbox  (2026-11-08)

## Corpus Check
- 335 files · ~288,636 words
- Verdict: corpus is large enough that graph structure adds value.
- Unclassified: 54 file(s) not represented in the graph (top: .log 37, .csv 9, (none) 4)

## Summary
- 3262 nodes · 9578 edges · 160 communities (130 shown, 30 thin omitted)
- Extraction: 88% EXTRACTED · 12% INFERRED · 0% AMBIGUOUS · INFERRED: 1131 edges (avg confidence: 0.86)
- Token cost: 0 input · 0 output

## Graph Freshness
- Built from commit: `953ba3ae`
- Run `git rev-parse HEAD` and compare to check if the graph is stale.
- Run `graphify update .` after code changes (no API cost).

## Community Hubs (Navigation)
- CancellationToken
- Princz.Outbox.Migrations
- EF Core SaveChanges Interceptor Lifecycle
- Princz.Outbox.Serialization
- system_buffers
- ILogger
- Inbox Test Consumers and DI Fixtures
- PooledArray
- Incremental Claims and Npgsql Command Pools
- InboxProcessingTests
- Outbox Write and Processor Test Fixtures
- RabbitMqOutboxPublisherOptions
- Fact
- Buffer, GUID, and String Pool Benchmarks
- Writer Performance Contracts and ULIDs
- PostgreSQL Batch Reads and Row Lock Ownership
- Dispatcher Contracts and Publisher Outages
- Comparison Harnesses and Outbox Error Text
- Read Batch Contracts and Incremental Readers
- PostgreSQL Tuning and Database Bridge
- CompareResultsTests
- RabbitMqOutboxPublisher
- NpgsqlOutboxUnitOfWork
- MessagePack Integration and Content Types
- Dispatcher Execution, Drain, and Metrics
- Wolverine Native Storage Adapter
- CommandPool Claiming and Store Tests
- TimeSpan
- Unit
- Sample Application Launch Profiles
- AsyncMethodBuilder
- DataAccessModesBenchmark
- Core Outbox Package Dependencies
- Background Worker Scheduling and Recovery
- Codec Comparison and Broker Benchmark
- RabbitMqConfirmedChannel
- Serializer Comparison and MemoryPack
- InboxComparison.Run
- ByoContextWithOwnForeignKey
- Inbox and Outbox Entity Mapping
- System.Text.Json Serialization and Reentrancy
- Storage Comparison and Erickson Adapter
- MassTransitAdapter
- NpgsqlOutboxUnitOfWorkProvider
- IDbContextFactory
- Store
- Remove the Cross-Batch Publish Limiter
- ComparisonMessage
- IDbContextFactory
- microsoft_entityframeworkcore
- Simplification review: PR #6 `perf/dispatch-allocations`
- Dispatch Options, FIFO, and Poison Messages
- OutboxWriterLifetime
- GitHub Actions Test Workflow
- NpgsqlArrayWriteBuffer
- Retained Memory Comparison
- Crash Recovery Comparison
- NpgsqlOutboxUnitOfWorkV2
- Performance Options and Provider Tests
- Princz.Outbox.CommandPool.Tests.csproj
- Dispatch Comparison Setup and Seed Data
- Producer Comparison Timing and Event Payload
- OutboxSaveChangesInterceptor
- QueryUnprocessedOutboxMessagesBenchmark
- Outbox Entity Creation and DbContext Writes
- Task
- OutboxMessageBatch
- PrinczAdapter
- Guid
- IDisposable
- MessageTypeHelper
- MessageIdentityTests
- README.md
- options.md
- Serialization Benchmark Order Payload
- OutboxDbContext
- InsertSingleOutboxMessage
- EF Core Outbox Foreign Key Index Conventions
- Func
- Dispatcher Allocation Test Doubles
- Slim Outbox Comparison Adapter
- Dead-Letter Store Queries
- IOutboxSerializer
- NpgsqlBatchCommand
- Comparison Suite Package Dependencies
- OutboxDbService
- Worker Test Clock and Scheduled Timers
- DiagnosticLogger
- CountingConnection
- Benchmark CI Steps and Base Revision
- Benchmark CI Event Triggers
- Benchmark CI Jobs and Permissions
- Benchmark CI RabbitMQ Service
- CommandPool Store Retention Options
- EFCoreOutboxUnitOfWork
- Princz.Outbox.MessagePack.csproj
- Benchmark CI PostgreSQL Service
- Benchmark CI .NET Setup and Cache
- Solution and Sample Application Projects
- Test Project and Testcontainers Dependencies
- Dispatcher Publish Outcome States
- ProductAddedEvent
- Outbox.DispatchComparison.csproj
- Benchmark CI Comparison Job
- Benchmark Project Profiler Dependencies
- Outbox.StreamingComparison.csproj
- Wolverine performance options
- OutboxPipeline.DrainAsync
- Princz.Outbox.Telemetry
- Sample Weather Forecast Endpoint
- Broker
- OutboxDispatchDataSourceTests
- CommandPoolAdapter
- CI Reset Script
- CI Runner Script
- Validation Runner Script
- npgsql
- Outbox.Buffers.csproj
- Outbox.ProducerComparison.csproj
- Outbox.Serialization.WriterReuse.csproj
- EricksonAdapter
- List
- IInboxRedisClient
- Remaining performance ideas
- Outbox.Tuning/README.md
- Outbox library comparison, 2026-10-31
- BrokerOutageTests.StoppedBroker_BothPublishersReportAnOutageAndSpendNoRetries
- Results and decisions
- Next performance ideas — 2026-11-04
- Handoff: beating Wolverine, and a fair benchmark
- WolverineNativeMode
- SharedChannelDispatchTests
- Actual-library PostgreSQL comparisons
- Stack storage, native allocators and library evaluation — 2026-11-04
- Agent review handoff: Outbox reliability and performance
- Saved local comparison measurements
- Dispatch and read options
- Local performance evaluation, 2026-11-04
- Implementation handoff: remove persisted claims from outbox dispatch
- MessageIdPipe
- TuningDatabase.Prepare
- Dispatcher simplification and row-lock pilot — 2026-11-04
- Princz.Outbox.Benchmark/Program.cs
- options.md
- Performance options introduced after main 3419ffb
- DoesNotReturn
- Princz.Outbox
- ReusableStore
- Row-lock dispatch versus the lease dispatcher (2026-11-05)
- IOutboxSerializer.Serialize
- Outbox.Tuning.csproj
- ProbeEvent
- 2026-10-31-reliability-performance-design.md
- QueryUnprocessedOutboxMessagesBenchmark.md

## God Nodes (most connected - your core abstractions)
1. `NpgsqlOutboxStore` - 86 edges
2. `Princz.Outbox.Outbox.BackgroundService` - 54 edges
3. `OutboxDispatcher` - 53 edges
4. `CommandPoolOutboxStore` - 50 edges
5. `Princz.Outbox.Outbox.Database` - 49 edges
6. `ProductAddedEvent` - 49 edges
7. `IOutboxPublisher` - 47 edges
8. `OutboxMessageEntity` - 46 edges
9. `OutboxOptions` - 45 edges
10. `Princz.Outbox.Outbox.Storage` - 43 edges

## Surprising Connections (you probably didn't know these)
- `Task 6: Metrics and error text (Issues 7, 8, 11)` --references--> `OutboxDispatcherAllocationTests`  [INFERRED]
  docs/superpowers/plans/2026-11-05-pr4-review-and-fixes.md → Princz.Outbox.Test/TestCases/OutboxDispatcherAllocationTests.cs
- `2. Library: non-generic `AddPendingMessage` overload (v1.1.1)` --references--> `OutboxSaveChangesInterceptor`  [INFERRED]
  docs/superpowers/specs/2026-06-13-outbox-phase-b-write-path-design.md → Princz.Outbox/EFCore/OutboxSaveChangesInterceptor.cs
- `Inbox transactions` --references--> `InboxConsumer`  [INFERRED]
  README.md → Princz.Outbox/Inbox/InboxConsumer.cs
- `Size and decoding` --references--> `MassTransitOutboxPublisher`  [INFERRED]
  docs/reviews/2026-11-03-serialization-and-read-options.md → Princz.Outbox/Outbox/BackgroundService/MassTransitOutboxPublisher.cs
- `Risks and costs` --references--> `MassTransitOutboxPublisher`  [INFERRED]
  docs/superpowers/specs/2026-11-07-rabbitmq-caller-correlated-confirms-design.md → Princz.Outbox/Outbox/BackgroundService/MassTransitOutboxPublisher.cs

## Import Cycles
- None detected.

## Communities (160 total, 30 thin omitted)

### Community 0 - "CancellationToken"
Cohesion: 0.09
Nodes (3): MemoryOutboxRepository, OutboxStoredMessage, NoCache

### Community 1 - "Princz.Outbox.Migrations"
Cohesion: 0.10
Nodes (16): Princz.Outbox.Migrations, 2026-11-03: shared channels and retry isolation, Broker outages, Five defect repairs, Follow-up on 2026-11-02, Independent review follow-up, Outbox reliability and performance implementation record, Practical boundaries (+8 more)

### Community 2 - "EF Core SaveChanges Interceptor Lifecycle"
Cohesion: 0.13
Nodes (10): AmbientNode, ContextPendingMessages, Attempt, Pending, OutboxPendingMessage, PendingMessage, IsConsumed, SaveAttempt (+2 more)

### Community 3 - "Princz.Outbox.Serialization"
Cohesion: 0.10
Nodes (11): Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId, Princz.Outbox.Outbox.OutboxMessage, Princz.Outbox.Utils, Princz.Outbox.Outbox.Interface, Princz.Outbox.Outbox.UnitOfWork.Npgsql.Pooling, Princz.Outbox.Outbox.UnitOfWork.EFCore, Princz.Outbox.Benchmark.Benchmarks.Outbox.OutboxMessageDbService, Princz.Outbox.Outbox.UnitOfWork (+3 more)

### Community 4 - "system_buffers"
Cohesion: 0.09
Nodes (11): PayloadJsonContext, ProbeJsonContext, RetainedSample, RoundResult, Outbox.Comparisons, Princz.Outbox.Serialization, Outbox.CodecComparison, Outbox.StreamingComparison (+3 more)

### Community 6 - "Inbox Test Consumers and DI Fixtures"
Cohesion: 0.12
Nodes (11): Princz.Outbox.Test.ExampleServices.IntegrationEvents, Princz.Outbox.Test.TestContainers, Princz.Outbox.Test.TestUtils.Redis, Princz.Outbox.Outbox.Options, Princz.Outbox.Test.TestCases, Princz.Outbox.Test.TestUtils.PostgreSql, Princz.Outbox.Test.TestUtils, Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities (+3 more)

### Community 7 - "PooledArray"
Cohesion: 0.09
Nodes (17): OutboxDbMethods, PooledOutboxMessageDto, Content, Id, PooledArrayContent, RetryCount, TypeId, PooledArray (+9 more)

### Community 8 - "Incremental Claims and Npgsql Command Pools"
Cohesion: 0.12
Nodes (12): IncrementalClaimReader, ActiveReaders, MetadataReadScopeMilliseconds, OutstandingPayloadBytes, PayloadReadScopeMilliseconds, PayloadRents, PayloadReturns, PeakPayloadBytes (+4 more)

### Community 9 - "InboxProcessingTests"
Cohesion: 0.05
Nodes (24): QueueCleanup, DatabaseOnlyInboxService, RedLockFactoryHelper, EFCoreInboxRepository, ProcessingSession, DbContext, Transaction, IInboxProcessingSession (+16 more)

### Community 10 - "Outbox Write and Processor Test Fixtures"
Cohesion: 0.11
Nodes (16): IOutboxDbService, FirstMicroserviceDbContext, Products, Product, Id, Name, ProductConfiguration, OutboxDbServiceTests (+8 more)

### Community 11 - "RabbitMqOutboxPublisherOptions"
Cohesion: 0.20
Nodes (7): RabbitMqOutboxPublisherOptions, ChannelCount, ContentType, Exchange, RoutingKey, Serializer, RabbitMqOutboxPublisherTests

### Community 13 - "Buffer, GUID, and String Pool Benchmarks"
Cohesion: 0.11
Nodes (6): ContentBufferBenchmarks, InlineContent, Ulid, GuidBenchmark, StringPoolBenchmark, N

### Community 14 - "Writer Performance Contracts and ULIDs"
Cohesion: 0.20
Nodes (5): Task 7: Bring in `CommitWithInsert`, OutboxWriterPerformanceContractTests, RecordingNotifier, Calls, VisibleRows

### Community 15 - "PostgreSQL Batch Reads and Row Lock Ownership"
Cohesion: 0.13
Nodes (9): OutboxSavedOutcomes, CountingPublisher, Published, GatedPublisher, InFlight, MaxInFlight, OutboxRowLockOwnershipTests, OutboxStoreContractTests (+1 more)

### Community 16 - "Dispatcher Contracts and Publisher Outages"
Cohesion: 0.12
Nodes (19): IOutboxPublisher, OutboxPublisherUnavailableException, IndependentOfMessage, NpgsqlOutboxStore, BlockingAfterFirstPublisher, Blocked, BlockingPublisher, Entered (+11 more)

### Community 18 - "Read Batch Contracts and Incremental Readers"
Cohesion: 0.09
Nodes (14): Batch, Messages, Batch, Messages, MemoryStore, Build the pinned private dependency, Optional CommandPool storage adapter, Transaction and memory boundaries (+6 more)

### Community 19 - "PostgreSQL Tuning and Database Bridge"
Cohesion: 0.15
Nodes (7): ArrayCommitPrototype, Observation, ProducerEvent, OutboxMessageId, Text, Program, SequenceIds

### Community 20 - "CompareResultsTests"
Cohesion: 0.07
Nodes (23): main(), sha256(), compare(), is_ours(), is_reference(), load(), main(), name() (+15 more)

### Community 21 - "RabbitMqOutboxPublisher"
Cohesion: 0.11
Nodes (10): Codec comparison, Direct RabbitMQ and buffer experiments, Proposal, RabbitMQ Publisher: Caller-Correlated Confirms, Risks and costs, Test plan, Why, ChannelSlot (+2 more)

### Community 22 - "NpgsqlOutboxUnitOfWork"
Cohesion: 0.13
Nodes (11): NpgsqlArrayOutboxUnitOfWork, CommitWithInsert, Connection, Transaction, NpgsqlOutboxUnitOfWork, CommitWithInsert, Connection, Transaction (+3 more)

### Community 23 - "MessagePack Integration and Content Types"
Cohesion: 0.20
Nodes (8): Event, OutboxMessageId, Text, MessagePackOutboxTests, PlainEvent, Count, OutboxMessageId, Text

### Community 24 - "Dispatcher Execution, Drain, and Metrics"
Cohesion: 0.22
Nodes (9): OutboxDispatcher, Measured, Count, Total, OutboxDrainAndMetricsTests, Publisher, Fail, Hold (+1 more)

### Community 25 - "Wolverine Native Storage Adapter"
Cohesion: 0.09
Nodes (11): WolverineAdapter, Name, PayloadSelect, Store, Table, WolverineNativeAdapter, BrokerBoundary, HasCallerTransaction (+3 more)

### Community 26 - "CommandPool Claiming and Store Tests"
Cohesion: 0.11
Nodes (8): ClaimSlot, CommandPoolOutboxStore, RetainedConnectionCount, CompleteSlot, RetrySlot, CommandPoolOutboxStoreTests, CommandPoolPostgres, ConnectionString

### Community 27 - "TimeSpan"
Cohesion: 0.13
Nodes (5): NativePrepareStore, Keep, A. Pool retry outcome values instead of allocating four arrays, RenewSlot, OutboxRetry

### Community 28 - "Unit"
Cohesion: 0.12
Nodes (9): Unit, Connection, Transaction, 1.2.0-preview.1, 1.2.0-preview.2, Implementation steps, INpgsqlOutboxUnitOfWork, Connection (+1 more)

### Community 29 - "Sample Application Launch Profiles"
Cohesion: 0.07
Nodes (29): commandName, environmentVariables, launchBrowser, launchUrl, publishAllPorts, useSSL, ASPNETCORE_ENVIRONMENT, ASPNETCORE_HTTP_PORTS (+21 more)

### Community 30 - "AsyncMethodBuilder"
Cohesion: 0.07
Nodes (13): Adopted contracts and performance work, ExternalBatchContractTests, Descriptor, OutboxMessageBatch, Count, this[], FakeOutboxReadBatch, Confirmed (+5 more)

### Community 31 - "DataAccessModesBenchmark"
Cohesion: 0.06
Nodes (19): DataAccessModesBenchmark, BatchSize, EntitiesList, EventsList, TotalItems, IOutboxMessage, Content, Id (+11 more)

### Community 32 - "Core Outbox Package Dependencies"
Cohesion: 0.10
Nodes (20): Ben.Demystifier, ByteAether.Ulid, CommunityToolkit.Diagnostics, CommunityToolkit.HighPerformance, DotNext, DotNext.Threading, MassTransit.RabbitMQ, MemoryPack (+12 more)

### Community 33 - "Background Worker Scheduling and Recovery"
Cohesion: 0.16
Nodes (10): Task 2: Worker drain (Issues 2, 3, 4), OutboxBackgroundService, OutboxNotifier, OutboxPipeline, ObservedStore, Idle, OutagePublisher, Calls (+2 more)

### Community 34 - "Codec Comparison and Broker Benchmark"
Cohesion: 0.10
Nodes (20): Codec, ContentType, EventPayload, Id, Number, Text, ICodec, ContentType (+12 more)

### Community 35 - "RabbitMqConfirmedChannel"
Cohesion: 0.08
Nodes (7): ConfirmWaiter, Id, Properties, Sequence, RabbitMqConfirmedChannel, Channel, Options

### Community 36 - "Serializer Comparison and MemoryPack"
Cohesion: 0.16
Nodes (7): Codec, Brotli, ZLib, Footprint, MessagePackOutboxSerializer, Sample, SerializationComparison

### Community 37 - "InboxComparison.Run"
Cohesion: 0.09
Nodes (5): InboxComparison, ReceiveSignal, StaticOptionsMonitor, CurrentValue, StrongBox

### Community 38 - "ByoContextWithOwnForeignKey"
Cohesion: 0.08
Nodes (17): BringYourOwnDbContext, InboxMessages, OutboxMessages, OutboxMessageTypes, BringYourOwnDbContextTests, ByoContextWithOwnForeignKey, Children, InboxMessages (+9 more)

### Community 39 - "Inbox and Outbox Entity Mapping"
Cohesion: 0.10
Nodes (21): 5. Produce-site reorder (the atomic part), InboxMessageConfiguration, InboxMessageEntity, ConsumerType, MessageId, ProcessedOnUtc, ModelBuilderExtensions, IOutboxDbContext (+13 more)

### Community 40 - "System.Text.Json Serialization and Reentrancy"
Cohesion: 0.13
Nodes (6): SystemTextJsonOutboxSerializer, WriterPolicy, CallbackConverter, Message, SystemTextJsonWriterReuseTests, ThrowingBuffer

### Community 41 - "Storage Comparison and Erickson Adapter"
Cohesion: 0.25
Nodes (3): Program, ConnectionString, Sample

### Community 42 - "MassTransitAdapter"
Cohesion: 0.13
Nodes (8): MassTransitAdapter, Name, PayloadSelect, PendingCountSql, Table, MassTransitContext, ReplicaRead, LaneRecorder

### Community 43 - "NpgsqlOutboxUnitOfWorkProvider"
Cohesion: 0.10
Nodes (11): EFCoreOutboxUnitOfWorkProvider, NpgsqlOutboxUnitOfWorkProvider, OutboxWriterMode, Array, Compatibility, Copy, Prepared, PublishAfterCommit (+3 more)

### Community 44 - "IDbContextFactory"
Cohesion: 0.13
Nodes (5): Row, MassTransitOutboxPublisher, OutboxDispatchLifetime, ServiceCollectionExtensions, OutboxDbService

### Community 45 - "Store"
Cohesion: 0.18
Nodes (5): Store, Batches, FailSaveAt, Reads, RetryCount

### Community 46 - "Remove the Cross-Batch Publish Limiter"
Cohesion: 0.33
Nodes (4): Acceptance criteria, Behavioral consequences, Goal and decision, Remove the Cross-Batch Publish Limiter

### Community 47 - "ComparisonMessage"
Cohesion: 0.14
Nodes (6): BrokerComparison, AmqpUri, ComparisonMessage, MassTransitInboxConsumer, PrinczInboxConsumer, PublisherComparison

### Community 48 - "IDbContextFactory"
Cohesion: 0.09
Nodes (6): InboxEndToEndTests, CountingInboxConsumer, FailOnceInboxConsumerDefinition, InboxIdempotencyTests, InboxDurableTestBase, TestDbContextFactory

### Community 49 - "microsoft_entityframeworkcore"
Cohesion: 0.08
Nodes (7): Princz.Outbox.Inbox, Princz.Outbox.Outbox.Database, Princz.Outbox.Test.ExampleServices.SecondMicroservice.Entities, Princz.Outbox.Inbox.Repository, Princz.Outbox.EFCore, Princz.Outbox.Inbox.Repository.EFCore, Princz.Outbox.Inbox.Repository.Npgsql

### Community 50 - "Simplification review: PR #6 `perf/dispatch-allocations`"
Cohesion: 0.12
Nodes (15): Architecture diagram, Found by the `/simplify` pass, Method, Outside the library, S-B1: the `Prepared` writer (`NpgsqlOutboxUnitOfWorkV2`) (~170 lines), S-C1: the legacy reader family (~400 lines, 2 packages), S-C2: `IOutboxDbService`, a second write path (~45 lines), S-C3: inbox replay members (~50 lines) (+7 more)

### Community 51 - "Dispatch Options, FIFO, and Poison Messages"
Cohesion: 0.08
Nodes (23): Decisions (locked during brainstorm), Goal, Open coordination item, Out of scope (later phases), Outbox Pilot — Phase B: Write Path (Canary Slice), Pre-merge dependencies (carried from Phase A), Testing (Testcontainers — PostgreSQL), OutboxCleanupService (+15 more)

### Community 52 - "OutboxWriterLifetime"
Cohesion: 0.29
Nodes (3): IOutboxNotifier, OutboxWriterLifetime, Operation

### Community 53 - "GitHub Actions Test Workflow"
Cohesion: 0.09
Nodes (21): jobs, tests, name, on, pull_request, push, permissions, contents (+13 more)

### Community 54 - "NpgsqlArrayWriteBuffer"
Cohesion: 0.22
Nodes (8): Producer database comparison, Run, Validation and measurement boundaries, NpgsqlArrayWriteBuffer, CanRetain, Count, Insert, NpgsqlArrayWriteBufferPolicy

### Community 55 - "Retained Memory Comparison"
Cohesion: 0.10
Nodes (11): Adapter, BrokerBoundary, Db, HasCallerTransaction, Name, PayloadSelect, PendingCountSql, Table (+3 more)

### Community 56 - "Crash Recovery Comparison"
Cohesion: 0.16
Nodes (6): CrashComparison, RecordingIds, RecordingPublisher, RecordingStore, Count, RoundResult

### Community 57 - "NpgsqlOutboxUnitOfWorkV2"
Cohesion: 0.24
Nodes (3): NpgsqlOutboxUnitOfWorkV2, CommitWithInsert, Extensions

### Community 58 - "Performance Options and Provider Tests"
Cohesion: 0.28
Nodes (4): InterruptedPublisher, OutboxPerformanceOptionsTests, Publisher, Ids

### Community 59 - "Princz.Outbox.CommandPool.Tests.csproj"
Cohesion: 0.17
Nodes (9): net10.0, NpgsqlCommandPool ($(CommandPoolVersion)), Microsoft.NET.Sdk, net10.0, Microsoft.NET.Test.Sdk (18.0.1), Testcontainers.PostgreSql (4.9.0), xunit (2.9.3), xunit.runner.visualstudio (3.1.5) (+1 more)

### Community 60 - "Dispatch Comparison Setup and Seed Data"
Cohesion: 0.16
Nodes (6): ComparisonProgram, Observation, Payload, Id, Number, Text

### Community 61 - "Producer Comparison Timing and Event Payload"
Cohesion: 0.14
Nodes (6): Configuration, Program, ConnectionString, Result, IOutboxUnitOfWork, IOutboxUnitOfWorkProvider

### Community 63 - "QueryUnprocessedOutboxMessagesBenchmark"
Cohesion: 0.11
Nodes (9): OutboxMessageRow, Content, Id, TypeId, QueryUnprocessedOutboxMessagesBenchmark, BatchSize, EntitiesList, EventsList (+1 more)

### Community 64 - "Outbox Entity Creation and DbContext Writes"
Cohesion: 0.17
Nodes (11): OutboxMessageEntity, Content, Error, FailedPermanentlyOnUtc, Id, NextRetryAt, OccurredOnUtc, ProcessedOnUtc (+3 more)

### Community 65 - "Task"
Cohesion: 0.07
Nodes (18): OutboxStorageRegressionTests, RabbitMqPublisherFixture, ConnectionString, CombinedDbRedisFixture, RedisConnectionString, TestDb, DbInDocker, ConnectionString (+10 more)

### Community 66 - "OutboxMessageBatch"
Cohesion: 0.07
Nodes (24): 1. Simplify `ConnectionLease` without changing its cleanup contract, 2. Remove obsolete command-parameter reset machinery, 3. Keep the existing message and payload pooling, Allocation-reduction opportunities, in priority order, B. Remove the read-batch release delegate and closure, C. Evaluate reusable outcome command/parameter slots, D. Give the EF-scoped read path useful command reuse, E. Consider pooling batch owner objects only after larger costs are gone (+16 more)

### Community 67 - "PrinczAdapter"
Cohesion: 0.24
Nodes (5): PrinczAdapter, Name, PayloadSelect, PendingCountSql, Table

### Community 68 - "Guid"
Cohesion: 0.12
Nodes (7): Hazards found along the way, S-B2: `ByteAetherUlidMessageIdGenerator` (~29 lines, 1 package), MessageIdGeneratorBenchmark, CysharpUlidMessageIdGenerator, IOutboxMessageIdGenerator, OutboxContentMetadata, Message ids

### Community 70 - "MessageTypeHelper"
Cohesion: 0.24
Nodes (3): S-B3: `MessageTypeHelper` name API (~50 lines), UtilitiesTests, MessageTypeHelper

### Community 72 - "README.md"
Cohesion: 0.18
Nodes (5): Observed results, 2026-10-31, Outbox content buffer experiment, Outbox reliability and performance implementation plan, DataAccessModesBenchmark — 2026-11-08, Previous run (initial commit)

### Community 73 - "options.md"
Cohesion: 0.15
Nodes (9): Interpretation, JSON writer reuse allocation probe, Reproduce, Incremental Npgsql reading comparison, Actual-assembly allocation comparison, JSON writer reuse — 2026-11-04, Measurement scope, Result (+1 more)

### Community 74 - "Serialization Benchmark Order Payload"
Cohesion: 0.08
Nodes (25): OrderLine, Name, Quantity, Sku, UnitPrice, OrderPlaced, Currency, CustomerId (+17 more)

### Community 75 - "OutboxDbContext"
Cohesion: 0.12
Nodes (10): Princz.Outbox review — 2026-10-31, DesignTimeOutboxDbContextFactory, OutboxDbContext, InboxMessages, OutboxMessages, OutboxMessageTypes, GetUnprocessedMessagesService, GetUnprocessedMessagesService (+2 more)

### Community 76 - "InsertSingleOutboxMessage"
Cohesion: 0.09
Nodes (9): InsertOutboxMessageBatch, BatchSize, EventsList, TestIndex, TotalItems, InsertSingleOutboxMessage, EventsList, TotalItems (+1 more)

### Community 78 - "Func"
Cohesion: 0.11
Nodes (5): EmptyServiceProvider, NoopBrokerPublisher, BrokerSystemName, NoopPublisher, ProcessComparison

### Community 79 - "Dispatcher Allocation Test Doubles"
Cohesion: 0.27
Nodes (6): OutboxPublishInterruptedException, DelegatePublisher, MemoryStore, Batches, Messages, OutboxDispatcherAllocationTests

### Community 80 - "Slim Outbox Comparison Adapter"
Cohesion: 0.18
Nodes (5): SlimAdapter, Name, PayloadSelect, PendingCountSql, Table

### Community 82 - "IOutboxSerializer"
Cohesion: 0.09
Nodes (15): Codec evidence, Incremental reading, Large-message allocation fix, RabbitMQ codecs and incremental Npgsql reading — 2026-11-05, Reproduction, builds and validation, Selected changes, Tier D: product decisions, not dead code, Issue 6: Binary payloads labelled as JSON (+7 more)

### Community 83 - "NpgsqlBatchCommand"
Cohesion: 0.29
Nodes (4): NpgsqlBatchCommandPoolingPolicy, TrackingCommandPool, Gets, Returns

### Community 84 - "Comparison Suite Package Dependencies"
Cohesion: 0.17
Nodes (11): net10.0, MemoryPack (1.21.4), MessagePack (3.1.12), Npgsql.EntityFrameworkCore.PostgreSQL (10.0.2), NpgsqlCommandPool ($(CommandPoolVersion)), Microsoft.NET.Sdk, EricksonLopez.Outbox.Storage.PostgreSql (3.0.0), MassTransit.EntityFrameworkCore (8.5.7) (+3 more)

### Community 86 - "Worker Test Clock and Scheduled Timers"
Cohesion: 0.24
Nodes (3): ScheduledTimer, DueTime, Period

### Community 88 - "CountingConnection"
Cohesion: 0.21
Nodes (5): MessageContextProxy, CancellationToken, Message, CountingChannel, CountingConnection

### Community 89 - "Benchmark CI Steps and Base Revision"
Cohesion: 0.22
Nodes (9): steps, BASE_SHA, POSTGRES, RABBITMQ, env, if, name, run (+1 more)

### Community 90 - "Benchmark CI Event Triggers"
Cohesion: 0.22
Nodes (9): on, pull_request, push, schedule, workflow_dispatch, paths, branches, paths (+1 more)

### Community 91 - "Benchmark CI Jobs and Permissions"
Cohesion: 0.25
Nodes (7): concurrency, cancel-in-progress, group, jobs, name, permissions, contents

### Community 92 - "Benchmark CI RabbitMQ Service"
Cohesion: 0.25
Nodes (8): services, RABBITMQ_DEFAULT_PASS, RABBITMQ_DEFAULT_USER, env, image, options, ports, rabbitmq

### Community 93 - "CommandPool Store Retention Options"
Cohesion: 0.29
Nodes (6): CommandPoolOutboxStoreOptions, IdleTimeout, MaxRetainedBatchCapacity, MaxRetainedPerCommand, MinRetainedPerCommand, RetentionBudget

### Community 95 - "Princz.Outbox.MessagePack.csproj"
Cohesion: 0.25
Nodes (6): net10.0, MemoryPack, Microsoft.NET.Sdk, net10.0, MessagePack, Microsoft.NET.Sdk

### Community 96 - "Benchmark CI PostgreSQL Service"
Cohesion: 0.29
Nodes (7): POSTGRES_DB, POSTGRES_PASSWORD, env, image, options, ports, postgres

### Community 97 - "Benchmark CI .NET Setup and Cache"
Cohesion: 0.29
Nodes (7): with, dotnet-version, key, name, path, restore-keys, retention-days

### Community 98 - "Solution and Sample Application Projects"
Cohesion: 0.22
Nodes (6): Microsoft.AspNetCore.OpenApi, Microsoft.VisualStudio.Azure.Containers.Tools.Targets, Swashbuckle.AspNetCore, Princz.Outbox.SampleApplication, net10.0, Microsoft.NET.Sdk.Web

### Community 99 - "Test Project and Testcontainers Dependencies"
Cohesion: 0.18
Nodes (10): EFCore.BulkExtensions.PostgreSql, Microsoft.NET.Test.Sdk, Serilog.Extensions.Logging, Testcontainers.PostgreSql, Testcontainers.RabbitMq, Testcontainers.Redis, xunit, xunit.runner.visualstudio (+2 more)

### Community 100 - "Dispatcher Publish Outcome States"
Cohesion: 0.29
Nodes (7): PublishState, Failed, Interrupted, Outage, Published, Unavailable, Unfinished

### Community 101 - "ProductAddedEvent"
Cohesion: 0.07
Nodes (17): Outcome (applied 2026-11-08, uncommitted), SerailizeOutboxMessageBenchmark, EventsList, TotalItems, IInboxService, InboxConsumer, ProductAddedEvent, CreationDate (+9 more)

### Community 102 - "Outbox.DispatchComparison.csproj"
Cohesion: 0.33
Nodes (3): net10.0, Npgsql, Microsoft.NET.Sdk

### Community 103 - "Benchmark CI Comparison Job"
Cohesion: 0.33
Nodes (6): env, runs-on, timeout-minutes, DOTNET_CLI_TELEMETRY_OPTOUT, DOTNET_NOLOGO, compare

### Community 104 - "Benchmark Project Profiler Dependencies"
Cohesion: 0.22
Nodes (8): AndersPedersen.BenchmarkDotNet.InstructionLevelProfiler, BenchmarkDotNet, BenchmarkDotNet.Annotations, BenchmarkDotNet.Diagnostics.Windows, Bogus, DotNext.Unsafe, net10.0, Microsoft.NET.Sdk

### Community 105 - "Outbox.StreamingComparison.csproj"
Cohesion: 0.40
Nodes (3): net10.0, Npgsql, Microsoft.NET.Sdk

### Community 106 - "Wolverine performance options"
Cohesion: 0.11
Nodes (18): End to end, GitHub runner results, Ideas not built, Inbox and per-message work, Method, Open risks, Option 1: dispatch on an async-commit data source, Option 2: publish parallelism 64 (+10 more)

### Community 107 - "OutboxPipeline.DrainAsync"
Cohesion: 0.06
Nodes (34): `CommitWithInsert` measurements, File Structure, Global Constraints, Issue 10: Lease renewal cost grows with the backlog, Issue 11: Exception text built and never read, Issue 12: Retry-waiting rows are scanned on every claim, Issue 1: Single-dispatcher mode silently loses option validation, Issue 2: Wave barrier stalls every lane behind the slowest batch (+26 more)

### Community 111 - "OutboxDispatchDataSourceTests"
Cohesion: 0.10
Nodes (8): OutboxDispatchResult, InboxServiceTests, OutboxDispatchDataSourceTests, RecordingPublisher, Ids, InboxTestBase, RedisConnectionString, ServiceProvider

### Community 112 - "CommandPoolAdapter"
Cohesion: 0.22
Nodes (4): CommandPoolAdapter, Name, PayloadSelect, Table

### Community 120 - "npgsql"
Cohesion: 0.06
Nodes (8): Princz.Outbox.Outbox.GetUnprocessedMessages, Princz.Outbox.CommandPool.Tests, Princz.Outbox.Benchmark.Utils, Princz.Outbox.Outbox.Storage, Princz.Outbox.Benchmark.Outbox.BackgroundService, Princz.Outbox.Benchmark.Benchmarks.Utils, Outbox.DispatchComparison, OutboxErrorText

### Community 121 - "Outbox.Buffers.csproj"
Cohesion: 0.50
Nodes (3): net10.0, BenchmarkDotNet (0.15.8), Microsoft.NET.Sdk

### Community 122 - "Outbox.ProducerComparison.csproj"
Cohesion: 0.50
Nodes (3): net10.0, Npgsql, Microsoft.NET.Sdk

### Community 123 - "Outbox.Serialization.WriterReuse.csproj"
Cohesion: 0.50
Nodes (3): net10.0, Microsoft.Extensions.ObjectPool, Microsoft.NET.Sdk

### Community 124 - "EricksonAdapter"
Cohesion: 0.22
Nodes (4): EricksonAdapter, Name, PayloadSelect, Table

### Community 125 - "List"
Cohesion: 0.29
Nodes (3): InsertSlot, RecordingPublisher, PublishedOutboxMessageIds

### Community 127 - "IInboxRedisClient"
Cohesion: 0.15
Nodes (3): IInboxRedisClient, InboxRedisClient, InboxService

### Community 128 - "Remaining performance ideas"
Cohesion: 0.14
Nodes (14): 1. Improve the measurement baseline, 2. Finish configuration selection, 3. Validate the dispatch prototypes under failures and pressure, 4. Refine codecs and compression, 5. Reduce allocations and investigate larger payloads, 6. Re-evaluate CommandPool fairly, 7. Tune PostgreSQL maintenance before changing the schema, 8. Distributed wakeups and architectural alternatives (+6 more)

### Community 129 - "Outbox.Tuning/README.md"
Cohesion: 0.24
Nodes (6): Build and run, Four strategies, Isolated dispatch storage comparison, Measurement and checks, Fresh-process COPY and CommandPool comparison, Outbox tuning harness

### Community 130 - "Outbox library comparison, 2026-10-31"
Cohesion: 0.17
Nodes (12): Broker-inclusive adapter workflow, Decision, Frozen-source final producer observations, Initial V1 baseline, Measured work and correctness, Optional user CommandPool, Outbox library comparison, 2026-10-31, Packages and primary sources (+4 more)

### Community 132 - "Results and decisions"
Cohesion: 0.17
Nodes (12): Confirmed delivery, COPY batch size, entropy and larger payloads, COPY, one-trip insertion and CommandPool — 2026-11-04, Correctness and environment, Decisions, Isolated dispatch storage, Measurement method, Producer: initial screen (+4 more)

### Community 133 - "Next performance ideas — 2026-11-04"
Cohesion: 0.17
Nodes (12): 1. Native ArrayPool capacity is a larger lead than another custom allocator, 2. JSON serialization can avoid its per-message writer allocation, 3. One-trip producer commit now has runtime correctness evidence, 4. Fuse completion and the next claim under sustained backlog, 5. Use the existing producer-buffer ownership transfer, 6. Reuse native RabbitMQ properties before writing a confirm tracker, 7. Continuous workers are more promising than another layer of scheduling, 8. Native pooled async builders are a small, conditional win (+4 more)

### Community 134 - "Handoff: beating Wolverine, and a fair benchmark"
Cohesion: 0.17
Nodes (11): Checks the stopped builder never reported, Earlier measurements, Files to read first, Goal, Handoff: beating Wolverine, and a fair benchmark, Measurement environment, Remaining steps, Repository and branches (+3 more)

### Community 135 - "WolverineNativeMode"
Cohesion: 0.29
Nodes (7): WolverineNativeMode, Confirmed, Flush, Pass, Publish, PublishThenEnlist, StoreBatch

### Community 136 - "SharedChannelDispatchTests"
Cohesion: 0.35
Nodes (3): CloseConnectionAfterFirstPublish, DeleteExchangeAfterFirstPublish, SharedChannelDispatchTests

### Community 137 - "Actual-library PostgreSQL comparisons"
Cohesion: 0.18
Nodes (11): Actual-library PostgreSQL comparisons, CI, Crash test, Frozen final run and publisher replacement, How the comparison stands, Important measurement limits, Optional user CommandPool candidate, Retained-memory diagnostic (+3 more)

### Community 138 - "Stack storage, native allocators and library evaluation — 2026-11-04"
Cohesion: 0.18
Nodes (11): Actual asynchronous SQL and RabbitMQ boundary, Buffer measurements, Decisions, Evidence and reproducibility, FastEnum: no applicable hot path, Native allocators: actual builds and tests, Next implementation priorities, Nino: tested, but no reason to add a production dependency yet (+3 more)

### Community 139 - "Agent review handoff: Outbox reliability and performance"
Cohesion: 0.18
Nodes (11): Agent review handoff: Outbox reliability and performance, Changes to review, Compatibility and release boundaries, Findings already reproduced and fixed, Highest-value review questions, Performance evidence and limits, Pre-push verification later on 2026-10-31, Read first (+3 more)

### Community 140 - "Saved local comparison measurements"
Cohesion: 0.18
Nodes (11): array-candidate, baseline-v1, broker-final, broker-isolated, commandpool-candidate, copy-candidate, pooled-v2, producer-final (+3 more)

### Community 141 - "Dispatch and read options"
Cohesion: 0.13
Nodes (15): Crash test, Delete on complete, Dispatch and read options, Hot-path send, Limits, Recommendation, Reproducing, Serialization and compression (+7 more)

### Community 142 - "Local performance evaluation, 2026-11-04"
Cohesion: 0.20
Nodes (10): 8 KB investigation, CommandPool, Correctness validation, Durable classic-queue finalists, High-entropy control, Local performance evaluation, 2026-11-04, Quorum sensitivity check, Reproduction and provenance (+2 more)

### Community 143 - "Implementation handoff: remove persisted claims from outbox dispatch"
Cohesion: 0.20
Nodes (10): Current state to replace, Dispatcher, modes and schema changes, Implementation handoff: remove persisted claims from outbox dispatch, Incremental reading and performance scope, Objective and completion boundary, Ownership API, Performance acceptance and handoff deliverables, PostgreSQL read and transaction lifecycle (+2 more)

### Community 145 - "TuningDatabase.Prepare"
Cohesion: 0.32
Nodes (3): Program, Evidence, TuningDatabase

### Community 146 - "Dispatcher simplification and row-lock pilot — 2026-11-04"
Cohesion: 0.25
Nodes (8): Actual compiled-code allocation comparison, Benchmark-only row-lock design, Dispatcher simplification and row-lock pilot — 2026-11-04, Implemented production changes, Live pilot against claiming, Measurement corrections and provenance, Next useful experiment, Validation

### Community 148 - "options.md"
Cohesion: 0.13
Nodes (12): Changes to the ongoing performance work, eragoo: RabbitMQ publishing strategies, M. S. Dousti: PostgreSQL Outbox Revamped, part 1, M. S. Dousti: PostgreSQL Outbox Revamped, part 2, Milan Jovanović: Scaling the Outbox Pattern, Review of the supplied outbox performance articles, Not checked, One-trip commit and publish-after-commit rows: results, 2026-11-04 (+4 more)

### Community 149 - "Performance options introduced after main 3419ffb"
Cohesion: 0.17
Nodes (9): Bounded overlapping dispatch batches, Committing in the insert's round trip, Direct RabbitMQ binary default and explicit codecs, Measurement and acceptance, Payload reads and allocation work, Performance options introduced after main 3419ffb, Producer selection, Publishing committed bytes from memory (removed) (+1 more)

### Community 151 - "Princz.Outbox"
Cohesion: 0.25
Nodes (8): Build, Direct RabbitMQ publishing, Faster dispatch commits, Inbox transactions, Performance choices and evidence, Princz.Outbox, Projects, Synchronization context

### Community 152 - "ReusableStore"
Cohesion: 0.40
Nodes (3): CompletedPublisher, ReusableStore, Messages

### Community 153 - "Row-lock dispatch versus the lease dispatcher (2026-11-05)"
Cohesion: 0.33
Nodes (5): Method, Not covered, Reading, Results, Row-lock dispatch versus the lease dispatcher (2026-11-05)

### Community 155 - "Outbox.Tuning.csproj"
Cohesion: 0.40
Nodes (4): net10.0, MemoryPack, Npgsql, Microsoft.NET.Sdk

### Community 157 - "ProbeEvent"
Cohesion: 0.50
Nodes (4): ProbeEvent, Id, Number, Text

## Knowledge Gaps
- **408 isolated node(s):** `TotalItems`, `BatchSize`, `TestIndex`, `EventsList`, `TotalItems` (+403 more)
  These have ≤1 connection - possible missing edges or undocumented components. (Counts symbols only; 1001 node(s) total have ≤1 connection when file, concept and rationale nodes are included.)
- **30 thin communities (<3 nodes) omitted from report** — run `graphify query` to explore isolated nodes.

## Suggested Questions
_Questions this graph is uniquely positioned to answer:_

- **Why does `NpgsqlOutboxStore` connect `Dispatcher Contracts and Publisher Outages` to `CancellationToken`, `Outbox.Tuning/README.md`, `BrokerOutageTests.StoppedBroker_BothPublishersReportAnOutageAndSpendNoRetries`, `Incremental Claims and Npgsql Command Pools`, `InboxProcessingTests`, `Outbox Write and Processor Test Fixtures`, `SharedChannelDispatchTests`, `PostgreSQL Batch Reads and Row Lock Ownership`, `Read Batch Contracts and Incremental Readers`, `PostgreSQL Tuning and Database Bridge`, `Dispatcher Execution, Drain, and Metrics`, `CommandPool Claiming and Store Tests`, `TimeSpan`, `Unit`, `AsyncMethodBuilder`, `DataAccessModesBenchmark`, `Background Worker Scheduling and Recovery`, `Serializer Comparison and MemoryPack`, `Storage Comparison and Erickson Adapter`, `IDbContextFactory`, `Store`, `Crash Recovery Comparison`, `Performance Options and Provider Tests`, `Dispatch Comparison Setup and Seed Data`, `QueryUnprocessedOutboxMessagesBenchmark`, `Outbox Entity Creation and DbContext Writes`, `OutboxMessageBatch`, `PrinczAdapter`, `Guid`, `IDisposable`, `InsertSingleOutboxMessage`, `Func`, `Dead-Letter Store Queries`, `OutboxDbService`, `npgsql`?**
  _High betweenness centrality (0.051) - this node is a cross-community bridge._
- **What connects `TotalItems`, `BatchSize`, `TestIndex` to the rest of the system?**
  _408 weakly-connected nodes found - possible documentation gaps or missing edges._
- **Should `CancellationToken` be split into smaller, more focused modules?**
  _Cohesion score 0.0931899641577061 - nodes in this community are weakly interconnected._
- **Why does `Ulid` connect `Buffer, GUID, and String Pool Benchmarks` to `Core Outbox Package Dependencies`?**
  _High betweenness centrality (0.051) - this node is a cross-community bridge._
- **Should `Princz.Outbox.Migrations` be split into smaller, more focused modules?**
  _Cohesion score 0.10188261351052048 - nodes in this community are weakly interconnected._
- **Why does `ProductAddedEvent` connect `ProductAddedEvent` to `Background Worker Scheduling and Recovery`, `BrokerOutageTests.StoppedBroker_BothPublishersReportAnOutageAndSpendNoRetries`, `Guid`, `system_buffers`, `MessageTypeHelper`, `Serialization Benchmark Order Payload`, `Outbox Write and Processor Test Fixtures`, `RabbitMqOutboxPublisherOptions`, `OutboxDispatchDataSourceTests`, `IDbContextFactory`, `Dispatcher Contracts and Publisher Outages`, `DataAccessModesBenchmark`, `QueryUnprocessedOutboxMessagesBenchmark`?**
  _High betweenness centrality (0.028) - this node is a cross-community bridge._
- **Should `EF Core SaveChanges Interceptor Lifecycle` be split into smaller, more focused modules?**
  _Cohesion score 0.1339031339031339 - nodes in this community are weakly interconnected._