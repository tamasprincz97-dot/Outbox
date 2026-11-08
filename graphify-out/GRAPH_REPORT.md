# Graph Report - Outbox  (2026-11-08)

## Corpus Check
- 327 files · ~219,617 words
- Verdict: corpus is large enough that graph structure adds value.
- Unclassified: 54 file(s) not represented in the graph (top: .log 37, .csv 9, (none) 4)

## Summary
- 3181 nodes · 9637 edges · 161 communities (132 shown, 29 thin omitted)
- Extraction: 88% EXTRACTED · 12% INFERRED · 0% AMBIGUOUS · INFERRED: 1190 edges (avg confidence: 0.85)
- Token cost: 0 input · 0 output

## Graph Freshness
- Built from commit: `c7d4ab70`
- Run `git rev-parse HEAD` and compare to check if the graph is stale.
- Run `graphify update .` after code changes (no API cost).

## Community Hubs (Navigation)
- CancellationToken
- DateTime
- EF Core SaveChanges Interceptor Lifecycle
- Princz.Outbox.Serialization
- system_buffers
- ILogger
- Inbox Test Consumers and DI Fixtures
- Princz.Outbox.Migrations
- Incremental Claims and Npgsql Command Pools
- IInboxRepository
- Outbox Write and Processor Test Fixtures
- RabbitMqOutboxPublisherOptions
- Fact
- Buffer, GUID, and String Pool Benchmarks
- Writer Performance Contracts and ULIDs
- PostgreSQL Batch Reads and Row Lock Ownership
- Dispatcher Contracts and Publisher Outages
- Read Batch Contracts and Incremental Readers
- PostgreSQL Tuning and Database Bridge
- run-database-comparison.py
- RabbitMqOutboxPublisher
- Npgsql Units of Work and Writer Lifetime
- MessagePack Integration and Content Types
- Dispatcher Execution, Drain, and Metrics
- Wolverine Native Storage Adapter
- CommandPool Claiming and Store Tests
- TimeSpan
- Benchmark Comparator Unit Tests
- Sample Application Launch Profiles
- DataAccessModesBenchmark
- Core Outbox Package Dependencies
- Background Worker Scheduling and Recovery
- Codec Comparison and Broker Benchmark
- RabbitMqConfirmedChannel
- Serializer Comparison and MemoryPack
- Inbox Delivery Comparison
- ByoContextWithOwnForeignKey
- Inbox and Outbox Entity Mapping
- System.Text.Json Serialization and Reentrancy
- Storage Comparison and Erickson Adapter
- MassTransitAdapter
- NpgsqlOutboxUnitOfWorkProvider
- IOutboxSerializer
- MassTransit Inbox Consumption Tests
- OutboxPipeline
- ComparisonMessage
- IDbContextFactory
- Inbox Runtime and Database-Only Service
- ServiceCollectionExtensions.AddRedisServices
- Dispatch Options, FIFO, and Poison Messages
- compare_results.py
- GitHub Actions Test Workflow
- Unprocessed Message Queries and DTOs
- Retained Memory Comparison
- Crash Recovery Comparison
- Performance Options and Provider Tests
- Princz.Outbox.CommandPool.Tests.csproj
- Dispatch Comparison Setup and Seed Data
- Producer Comparison Timing and Event Payload
- OutboxSaveChangesInterceptor
- QueryUnprocessedOutboxMessagesBenchmark
- Outbox Entity Creation and DbContext Writes
- TestDbInDockerFixture
- OutboxMessageBatch
- Princz and CommandPool Comparison Adapters
- Guid
- Message Type IDs and Serializer Utilities
- NpgsqlOutboxStore
- README.md
- options.md
- Serialization Benchmark Order Payload
- OutboxDbContext
- ProductAddedEvent
- EF Core Outbox Foreign Key Index Conventions
- In-Memory Erickson Repository
- Dispatcher Allocation Test Doubles
- Slim Outbox Comparison Adapter
- Dead-Letter Store Queries
- MessagePackOutboxSerializer
- NpgsqlArrayWriteBuffer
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
- benchmarkdotnet_attributes
- Princz.Outbox.MessagePack.csproj
- Benchmark CI PostgreSQL Service
- Benchmark CI .NET Setup and Cache
- Solution and Sample Application Projects
- Test Project and Testcontainers Dependencies
- Dispatcher Publish Outcome States
- Task
- Outbox.DispatchComparison.csproj
- Benchmark CI Comparison Job
- Benchmark Project Profiler Dependencies
- Outbox.StreamingComparison.csproj
- Wolverine performance options
- OutboxPipeline.DrainAsync
- Princz.Outbox.Outbox.BackgroundService
- Sample Weather Forecast Endpoint
- Broker
- OutboxDispatchDataSourceTests
- IOutboxEvent
- CI Reset Script
- CI Runner Script
- Validation Runner Script
- npgsql
- Outbox.Buffers.csproj
- Outbox.ProducerComparison.csproj
- Outbox.Serialization.WriterReuse.csproj
- IAsyncLifetime
- ConfirmWaiter
- IInboxRedisClient
- Remaining performance ideas
- Outbox.Tuning/README.md
- Outbox library comparison, 2026-10-31
- TestDbTestBase
- Results and decisions
- Next performance ideas — 2026-11-04
- Handoff: beating Wolverine, and a fair benchmark
- 2026-11-05-pr4-review-and-fixes.md
- SharedChannelDispatchTests
- Actual-library PostgreSQL comparisons
- Stack storage, native allocators and library evaluation — 2026-11-04
- Agent review handoff: Outbox reliability and performance
- Saved local comparison measurements
- Dispatch and read options
- Local performance evaluation, 2026-11-04
- Implementation handoff: remove persisted claims from outbox dispatch
- File Structure
- TuningDatabase.Prepare
- Dispatcher simplification and row-lock pilot — 2026-11-04
- Princz.Outbox.Benchmark/Program.cs
- One-trip commit and publish-after-commit rows: results, 2026-11-04
- Performance options introduced after main 3419ffb
- DoesNotReturn
- Princz.Outbox
- Review of the supplied outbox performance articles
- Row-lock dispatch versus the lease dispatcher (2026-11-05)
- Memory
- JSON writer reuse — 2026-11-04
- DataAccessModesBenchmark.EfCoreRawSqlAsyncEnumerable
- Observation
- 2026-10-31-reliability-performance-design.md
- QueryUnprocessedOutboxMessagesBenchmark.md

## God Nodes (most connected - your core abstractions)
1. `NpgsqlOutboxStore` - 85 edges
2. `ProductAddedEvent` - 70 edges
3. `OutboxStoredMessage` - 66 edges
4. `OutboxOptions` - 63 edges
5. `Princz.Outbox.Outbox.BackgroundService` - 53 edges
6. `IOutboxSerializer` - 53 edges
7. `FirstMicroserviceDbContext` - 52 edges
8. `OutboxDispatcher` - 52 edges
9. `CommandPoolOutboxStore` - 50 edges
10. `Princz.Outbox.Outbox.Database` - 49 edges

## Surprising Connections (you probably didn't know these)
- `Task 6: Metrics and error text (Issues 7, 8, 11)` --references--> `OutboxDispatcherAllocationTests`  [INFERRED]
  docs/superpowers/plans/2026-11-05-pr4-review-and-fixes.md → Princz.Outbox.Test/TestCases/OutboxDispatcherAllocationTests.cs
- `Task 4: Content type (Issue 6)` --references--> `RabbitMqOutboxPublisherTests`  [INFERRED]
  docs/superpowers/plans/2026-11-05-pr4-review-and-fixes.md → Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs
- `2. Library: non-generic `AddPendingMessage` overload (v1.1.1)` --references--> `OutboxSaveChangesInterceptor`  [INFERRED]
  docs/superpowers/specs/2026-06-13-outbox-phase-b-write-path-design.md → Princz.Outbox/EFCore/OutboxSaveChangesInterceptor.cs
- `Inbox transactions` --references--> `InboxConsumer`  [INFERRED]
  README.md → Princz.Outbox/Inbox/InboxConsumer.cs
- `Risks and costs` --references--> `MassTransitOutboxPublisher`  [INFERRED]
  docs/superpowers/specs/2026-11-07-rabbitmq-caller-correlated-confirms-design.md → Princz.Outbox/Outbox/BackgroundService/MassTransitOutboxPublisher.cs

## Import Cycles
- None detected.

## Communities (161 total, 29 thin omitted)

### Community 0 - "CancellationToken"
Cohesion: 0.09
Nodes (3): PublishResult, OutboxStoredMessage, NoCache

### Community 1 - "DateTime"
Cohesion: 0.12
Nodes (6): OutboxInitialSchema, AddLeaseColumnsAndInboxTable, ReliabilityAndPendingIndex, RetentionIndexes, DropLegacyLeaseColumns, OutboxDbContextModelSnapshot

### Community 2 - "EF Core SaveChanges Interceptor Lifecycle"
Cohesion: 0.14
Nodes (10): AmbientNode, ContextPendingMessages, Attempt, Pending, OutboxPendingMessage, PendingMessage, IsConsumed, SaveAttempt (+2 more)

### Community 3 - "Princz.Outbox.Serialization"
Cohesion: 0.13
Nodes (9): Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId, Princz.Outbox.Utils, Princz.Outbox.Outbox.Interface, Princz.Outbox.Outbox.UnitOfWork.EFCore, Princz.Outbox.Benchmark.Benchmarks.Outbox.OutboxMessageDbService, Princz.Outbox.Serialization, Princz.Outbox.Benchmark.Benchmarks.Outbox.Serializer, Princz.Outbox.Outbox.UnitOfWork.Npgsql (+1 more)

### Community 4 - "system_buffers"
Cohesion: 0.09
Nodes (10): PayloadJsonContext, ProbeJsonContext, RetainedSample, Outbox.Comparisons, Outbox.CodecComparison, Outbox.StreamingComparison, Princz.Outbox.Serialization.MessagePack, Outbox.DispatchComparison (+2 more)

### Community 6 - "Inbox Test Consumers and DI Fixtures"
Cohesion: 0.10
Nodes (12): Princz.Outbox.Test.ExampleServices.IntegrationEvents, Princz.Outbox.Test.TestContainers, Princz.Outbox.Outbox.Database, Princz.Outbox.Test.TestUtils.Redis, Princz.Outbox.Test.ExampleServices.SecondMicroservice.Entities, Princz.Outbox.Test.TestCases, Princz.Outbox.Test.TestUtils.PostgreSql, Princz.Outbox.Test.TestUtils (+4 more)

### Community 8 - "Incremental Claims and Npgsql Command Pools"
Cohesion: 0.12
Nodes (12): IncrementalClaimReader, ActiveReaders, MetadataReadScopeMilliseconds, OutstandingPayloadBytes, PayloadReadScopeMilliseconds, PayloadRents, PayloadReturns, PeakPayloadBytes (+4 more)

### Community 9 - "IInboxRepository"
Cohesion: 0.05
Nodes (22): PrinczInboxConsumer, DatabaseOnlyInboxService, IInboxService, InboxConsumer, ProcessingSession, DbContext, Transaction, IInboxProcessingSession (+14 more)

### Community 10 - "Outbox Write and Processor Test Fixtures"
Cohesion: 0.14
Nodes (13): IOutboxDbService, FirstMicroserviceDbContext, Products, Product, Id, Name, LogProductAddedEventConsumer, OutboxDbServiceTests (+5 more)

### Community 11 - "RabbitMqOutboxPublisherOptions"
Cohesion: 0.19
Nodes (8): RabbitMqOutboxPublisherOptions, ChannelCount, ContentType, Exchange, RoutingKey, Serializer, this[], RabbitMqOutboxPublisherTests

### Community 13 - "Buffer, GUID, and String Pool Benchmarks"
Cohesion: 0.11
Nodes (6): ContentBufferBenchmarks, InlineContent, Ulid, GuidBenchmark, StringPoolBenchmark, N

### Community 14 - "Writer Performance Contracts and ULIDs"
Cohesion: 0.22
Nodes (6): Task 7: Bring in `CommitWithInsert`, FixedIdGenerator, OutboxWriterPerformanceContractTests, RecordingNotifier, Calls, VisibleRows

### Community 15 - "PostgreSQL Batch Reads and Row Lock Ownership"
Cohesion: 0.22
Nodes (6): CountingPublisher, Published, GatedPublisher, InFlight, MaxInFlight, OutboxRowLockOwnershipTests

### Community 16 - "Dispatcher Contracts and Publisher Outages"
Cohesion: 0.17
Nodes (12): IOutboxPublisher, OutboxPublisherUnavailableException, IndependentOfMessage, BlockingAfterFirstPublisher, Blocked, BlockingPublisher, Entered, Release (+4 more)

### Community 18 - "Read Batch Contracts and Incremental Readers"
Cohesion: 0.10
Nodes (14): Batch, Messages, Batch, Messages, MemoryStore, IOutboxReadBatch, Messages, FakeOutboxReadBatch (+6 more)

### Community 19 - "PostgreSQL Tuning and Database Bridge"
Cohesion: 0.18
Nodes (5): ProducerEvent, OutboxMessageId, Text, Program, SequenceIds

### Community 20 - "run-database-comparison.py"
Cohesion: 0.17
Nodes (11): main(), sha256(), main(), sha(), main(), save(), cells(), main() (+3 more)

### Community 21 - "RabbitMqOutboxPublisher"
Cohesion: 0.09
Nodes (17): Codec comparison, 2026-11-03: shared channels and retry isolation, Adopted contracts and performance work, Broker outages, Five defect repairs, Follow-up on 2026-11-02, Independent review follow-up, Outbox reliability and performance implementation record (+9 more)

### Community 22 - "Npgsql Units of Work and Writer Lifetime"
Cohesion: 0.07
Nodes (27): ArrayCommitPrototype, Unit, Connection, Transaction, Required changes before taking it, IOutboxNotifier, IOutboxMessageIdGenerator, EFCoreOutboxUnitOfWork (+19 more)

### Community 23 - "MessagePack Integration and Content Types"
Cohesion: 0.18
Nodes (8): Event, OutboxMessageId, Text, MessagePackOutboxTests, PlainEvent, Count, OutboxMessageId, Text

### Community 24 - "Dispatcher Execution, Drain, and Metrics"
Cohesion: 0.14
Nodes (15): 1.2.0-preview.2, OutboxDispatcher, Measured, Count, Total, OutboxDrainAndMetricsTests, Publisher, Fail (+7 more)

### Community 25 - "Wolverine Native Storage Adapter"
Cohesion: 0.07
Nodes (18): WolverineAdapter, Name, PayloadSelect, Store, Table, WolverineNativeAdapter, BrokerBoundary, HasCallerTransaction (+10 more)

### Community 26 - "CommandPool Claiming and Store Tests"
Cohesion: 0.10
Nodes (13): CommandPoolOutboxStore, RetainedConnectionCount, CompleteSlot, Build the pinned private dependency, Optional CommandPool storage adapter, Transaction and memory boundaries, Use the adapter, Validation and comparison (+5 more)

### Community 27 - "TimeSpan"
Cohesion: 0.14
Nodes (6): NativePrepareStore, ClaimSlot, RenewSlot, RetrySlot, OutboxRetry, OutboxSavedOutcomes

### Community 28 - "Benchmark Comparator Unit Tests"
Cohesion: 0.25
Nodes (3): CompareResultsTests, rows(), run_rows()

### Community 29 - "Sample Application Launch Profiles"
Cohesion: 0.07
Nodes (29): commandName, environmentVariables, launchBrowser, launchUrl, publishAllPorts, useSSL, ASPNETCORE_ENVIRONMENT, ASPNETCORE_HTTP_PORTS (+21 more)

### Community 31 - "DataAccessModesBenchmark"
Cohesion: 0.06
Nodes (27): DataAccessModesBenchmark, BatchSize, EntitiesList, EventsList, TotalItems, OutboxDbMethods, IOutboxMessage, Content (+19 more)

### Community 32 - "Core Outbox Package Dependencies"
Cohesion: 0.07
Nodes (28): Ben.Demystifier, ByteAether.Ulid, CommunityToolkit.Diagnostics, CommunityToolkit.HighPerformance, DotNext, DotNext.IO, DotNext.Threading, DotNext.Unsafe (+20 more)

### Community 33 - "Background Worker Scheduling and Recovery"
Cohesion: 0.16
Nodes (11): Task 2: Worker drain (Issues 2, 3, 4), OutboxBackgroundService, OutboxNotifier, IOutboxStore, OutboxRegistrationCompatibilityTests, ObservedStore, Idle, OutagePublisher (+3 more)

### Community 34 - "Codec Comparison and Broker Benchmark"
Cohesion: 0.10
Nodes (20): Codec, ContentType, EventPayload, Id, Number, Text, ICodec, ContentType (+12 more)

### Community 35 - "RabbitMqConfirmedChannel"
Cohesion: 0.13
Nodes (3): RabbitMqConfirmedChannel, Channel, Options

### Community 36 - "Serializer Comparison and MemoryPack"
Cohesion: 0.11
Nodes (9): Codec, Brotli, ZLib, CompressingSerializer, Footprint, MessagePackOutboxSerializer, Row, Sample (+1 more)

### Community 37 - "Inbox Delivery Comparison"
Cohesion: 0.18
Nodes (4): InboxComparison, StaticOptionsMonitor, CurrentValue, StrongBox

### Community 38 - "ByoContextWithOwnForeignKey"
Cohesion: 0.11
Nodes (17): BringYourOwnDbContext, InboxMessages, OutboxMessages, OutboxMessageTypes, BringYourOwnDbContextTests, ByoContextWithOwnForeignKey, Children, InboxMessages (+9 more)

### Community 39 - "Inbox and Outbox Entity Mapping"
Cohesion: 0.12
Nodes (17): 5. Produce-site reorder (the atomic part), InboxMessageConfiguration, InboxMessageEntity, ConsumerType, MessageId, ProcessedOnUtc, ModelBuilderExtensions, IOutboxDbContext (+9 more)

### Community 40 - "System.Text.Json Serialization and Reentrancy"
Cohesion: 0.15
Nodes (6): SystemTextJsonOutboxSerializer, WriterPolicy, CallbackConverter, Message, SystemTextJsonWriterReuseTests, ThrowingBuffer

### Community 41 - "Storage Comparison and Erickson Adapter"
Cohesion: 0.15
Nodes (7): EricksonAdapter, Name, PayloadSelect, Table, Program, ConnectionString, Sample

### Community 42 - "MassTransitAdapter"
Cohesion: 0.08
Nodes (13): MassTransitAdapter, Name, PayloadSelect, PendingCountSql, Table, MassTransitContext, ReplicaRead, EmptyServiceProvider (+5 more)

### Community 43 - "NpgsqlOutboxUnitOfWorkProvider"
Cohesion: 0.11
Nodes (13): 1.2.0-preview.1, CysharpUlidMessageIdGenerator, EFCoreOutboxUnitOfWorkProvider, NpgsqlOutboxUnitOfWorkProvider, OutboxWriterMode, Array, Compatibility, Copy (+5 more)

### Community 44 - "IOutboxSerializer"
Cohesion: 0.19
Nodes (10): Direct RabbitMQ binary default and explicit codecs, Serialization and compression, Size and decoding, Speed at batch 100, What adopting a format costs, MassTransitOutboxPublisher, OutboxDispatchLifetime, ServiceCollectionExtensions (+2 more)

### Community 45 - "MassTransit Inbox Consumption Tests"
Cohesion: 0.21
Nodes (7): EFCoreInboxRepository, BlockingCompletionCache, MarkEntered, ReleaseMark, InboxProcessingTests, SessionConsumer, TestConsumer

### Community 46 - "OutboxPipeline"
Cohesion: 0.14
Nodes (8): Dispatcher, modes and schema changes, Acceptance criteria, Behavioral consequences, Goal and decision, Implementation steps, Remove the Cross-Batch Publish Limiter, OutboxDispatchResult, OutboxPipeline

### Community 47 - "ComparisonMessage"
Cohesion: 0.16
Nodes (3): ComparisonMessage, MassTransitInboxConsumer, PublisherComparison

### Community 48 - "IDbContextFactory"
Cohesion: 0.06
Nodes (9): InboxEndToEndTests, FailOnceInboxConsumerDefinition, InboxIdempotencyTests, DuplicateDetectionListener, Count, InboxDurableTestBase, TestDbContextFactory, TestDbContextFactory (+1 more)

### Community 49 - "Inbox Runtime and Database-Only Service"
Cohesion: 0.10
Nodes (4): Princz.Outbox.Inbox, Princz.Outbox.Inbox.Repository, Princz.Outbox.Inbox.Repository.EFCore, Princz.Outbox.Inbox.Repository.Npgsql

### Community 50 - "ServiceCollectionExtensions.AddRedisServices"
Cohesion: 0.16
Nodes (6): RedLockFactoryHelper, ServiceCollectionExtensions, InboxServiceTests, InboxTestBase, RedisConnectionString, ServiceProvider

### Community 51 - "Dispatch Options, FIFO, and Poison Messages"
Cohesion: 0.10
Nodes (18): Out of scope (later phases), OutboxCleanupService, OutboxOptions, BatchReadTimeout, CommitWithInsert, ConcurrentBatches, FailedRetentionDuration, InboxRetentionDuration (+10 more)

### Community 52 - "compare_results.py"
Cohesion: 0.16
Nodes (9): compare(), is_ours(), is_reference(), load(), main(), name(), relative(), render() (+1 more)

### Community 53 - "GitHub Actions Test Workflow"
Cohesion: 0.09
Nodes (21): jobs, tests, name, on, pull_request, push, permissions, contents (+13 more)

### Community 54 - "Unprocessed Message Queries and DTOs"
Cohesion: 0.18
Nodes (7): GetUnprocessedMessagesService, OutboxMessageDto, ByteArrayContent, Content, Id, RetryCount, TypeId

### Community 55 - "Retained Memory Comparison"
Cohesion: 0.10
Nodes (13): BrokerComparison, AmqpUri, Adapter, BrokerBoundary, Db, HasCallerTransaction, Name, PayloadSelect (+5 more)

### Community 56 - "Crash Recovery Comparison"
Cohesion: 0.17
Nodes (6): CrashComparison, RecordingPublisher, RecordingStore, Count, RoundResult, RoundResult

### Community 58 - "Performance Options and Provider Tests"
Cohesion: 0.28
Nodes (5): IOutboxUnitOfWorkProvider, InterruptedPublisher, OutboxPerformanceOptionsTests, Publisher, Ids

### Community 59 - "Princz.Outbox.CommandPool.Tests.csproj"
Cohesion: 0.17
Nodes (9): net10.0, NpgsqlCommandPool ($(CommandPoolVersion)), Microsoft.NET.Sdk, net10.0, Microsoft.NET.Test.Sdk (18.0.1), Testcontainers.PostgreSql (4.9.0), xunit (2.9.3), xunit.runner.visualstudio (3.1.5) (+1 more)

### Community 60 - "Dispatch Comparison Setup and Seed Data"
Cohesion: 0.16
Nodes (6): ComparisonProgram, Observation, Payload, Id, Number, Text

### Community 61 - "Producer Comparison Timing and Event Payload"
Cohesion: 0.14
Nodes (8): Configuration, Event, OutboxMessageId, Text, Program, ConnectionString, QueueCleanup, Result

### Community 63 - "QueryUnprocessedOutboxMessagesBenchmark"
Cohesion: 0.09
Nodes (8): QueryUnprocessedOutboxMessagesBenchmark, BatchSize, EntitiesList, EventsList, TotalItems, SlicedMemoryOwner, ActualCount, MemoryOwner

### Community 64 - "Outbox Entity Creation and DbContext Writes"
Cohesion: 0.16
Nodes (11): OutboxMessageEntity, Content, Error, FailedPermanentlyOnUtc, Id, NextRetryAt, OccurredOnUtc, ProcessedOnUtc (+3 more)

### Community 65 - "TestDbInDockerFixture"
Cohesion: 0.14
Nodes (10): OutboxStorageRegressionTests, CombinedDbRedisFixture, RedisConnectionString, TestDb, DbInDocker, ConnectionString, TestDbInDocker, TestDbContextFactory (+2 more)

### Community 66 - "OutboxMessageBatch"
Cohesion: 0.05
Nodes (28): 1. Simplify `ConnectionLease` without changing its cleanup contract, 2. Remove obsolete command-parameter reset machinery, 3. Keep the existing message and payload pooling, A. Pool retry outcome values instead of allocating four arrays, Allocation-reduction opportunities, in priority order, B. Remove the read-batch release delegate and closure, C. Evaluate reusable outcome command/parameter slots, D. Give the EF-scoped read path useful command reuse (+20 more)

### Community 67 - "Princz and CommandPool Comparison Adapters"
Cohesion: 0.10
Nodes (10): CommandPoolAdapter, Name, PayloadSelect, Table, InsertSlot, PrinczAdapter, Name, PayloadSelect (+2 more)

### Community 68 - "Guid"
Cohesion: 0.15
Nodes (6): RecordingIds, ProbeEvent, Id, Number, Text, MessageIdGeneratorBenchmark

### Community 70 - "Message Type IDs and Serializer Utilities"
Cohesion: 0.13
Nodes (3): MemoryPackOutboxSerializer, UtilitiesTests, MessageTypeHelper

### Community 71 - "NpgsqlOutboxStore"
Cohesion: 0.24
Nodes (3): NpgsqlOutboxStore, OutboxStoreContractTests, UnstorableErrors

### Community 72 - "README.md"
Cohesion: 0.18
Nodes (5): Observed results, 2026-10-31, Outbox content buffer experiment, Outbox reliability and performance implementation plan, DataAccessModesBenchmark — 2026-11-08, Previous run (initial commit)

### Community 73 - "options.md"
Cohesion: 0.18
Nodes (5): Interpretation, JSON writer reuse allocation probe, Reproduce, Incremental Npgsql reading comparison, Optional MessagePack serializer

### Community 74 - "Serialization Benchmark Order Payload"
Cohesion: 0.14
Nodes (14): OrderLine, Name, Quantity, Sku, UnitPrice, OrderPlaced, Currency, CustomerId (+6 more)

### Community 75 - "OutboxDbContext"
Cohesion: 0.10
Nodes (14): Princz.Outbox review — 2026-10-31, DesignTimeOutboxDbContextFactory, OutboxDbContext, InboxMessages, OutboxMessages, OutboxMessageTypes, TestEntityCreatedEventInboxConsumer, ProductReplica (+6 more)

### Community 76 - "ProductAddedEvent"
Cohesion: 0.08
Nodes (18): InsertOutboxMessageBatch, BatchSize, EventsList, TestIndex, TotalItems, InsertSingleOutboxMessage, EventsList, TotalItems (+10 more)

### Community 79 - "Dispatcher Allocation Test Doubles"
Cohesion: 0.24
Nodes (7): OutboxPublishInterruptedException, CompletedPublisher, DelegatePublisher, MemoryStore, Batches, Messages, OutboxDispatcherAllocationTests

### Community 80 - "Slim Outbox Comparison Adapter"
Cohesion: 0.13
Nodes (5): SlimAdapter, Name, PayloadSelect, PendingCountSql, Table

### Community 81 - "Dead-Letter Store Queries"
Cohesion: 0.27
Nodes (3): OutboxDeadLetter, ReusableStore, Messages

### Community 82 - "MessagePackOutboxSerializer"
Cohesion: 0.13
Nodes (11): Codec evidence, Incremental reading, Large-message allocation fix, RabbitMQ codecs and incremental Npgsql reading — 2026-11-05, Reproduction, builds and validation, Selected changes, Issue 6: Binary payloads labelled as JSON, MessagePackOutboxSerializer (+3 more)

### Community 83 - "NpgsqlArrayWriteBuffer"
Cohesion: 0.12
Nodes (10): Extensions, NpgsqlArrayWriteBuffer, CanRetain, Count, Insert, NpgsqlArrayWriteBufferPolicy, NpgsqlBatchCommandPoolingPolicy, TrackingCommandPool (+2 more)

### Community 84 - "Comparison Suite Package Dependencies"
Cohesion: 0.17
Nodes (11): net10.0, MemoryPack (1.21.4), MessagePack (3.1.12), Npgsql.EntityFrameworkCore.PostgreSQL (10.0.2), NpgsqlCommandPool ($(CommandPoolVersion)), Microsoft.NET.Sdk, EricksonLopez.Outbox.Storage.PostgreSql (3.0.0), MassTransit.EntityFrameworkCore (8.5.7) (+3 more)

### Community 86 - "Worker Test Clock and Scheduled Timers"
Cohesion: 0.24
Nodes (3): ScheduledTimer, DueTime, Period

### Community 88 - "CountingConnection"
Cohesion: 0.20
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

### Community 94 - "benchmarkdotnet_attributes"
Cohesion: 0.22
Nodes (3): Princz.Outbox.Benchmark.Utils, Princz.Outbox.Benchmark.Benchmarks.Utils, OutboxErrorText

### Community 95 - "Princz.Outbox.MessagePack.csproj"
Cohesion: 0.15
Nodes (10): net10.0, MemoryPack, Microsoft.NET.Sdk, net10.0, MemoryPack, Npgsql, Microsoft.NET.Sdk, net10.0 (+2 more)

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
Cohesion: 0.20
Nodes (10): EFCore.BulkExtensions.PostgreSql, Testcontainers.RabbitMq, Testcontainers.Redis, Princz.Outbox.Test, net10.0, Microsoft.NET.Test.Sdk, Testcontainers.PostgreSql, xunit (+2 more)

### Community 100 - "Dispatcher Publish Outcome States"
Cohesion: 0.29
Nodes (7): PublishState, Failed, Interrupted, Outage, Published, Unavailable, Unfinished

### Community 102 - "Outbox.DispatchComparison.csproj"
Cohesion: 0.33
Nodes (3): net10.0, Npgsql, Microsoft.NET.Sdk

### Community 103 - "Benchmark CI Comparison Job"
Cohesion: 0.33
Nodes (6): env, runs-on, timeout-minutes, DOTNET_CLI_TELEMETRY_OPTOUT, DOTNET_NOLOGO, compare

### Community 104 - "Benchmark Project Profiler Dependencies"
Cohesion: 0.25
Nodes (8): AndersPedersen.BenchmarkDotNet.InstructionLevelProfiler, BenchmarkDotNet.Annotations, BenchmarkDotNet.Diagnostics.Windows, Bogus, Princz.Outbox.Benchmark, net10.0, BenchmarkDotNet, Microsoft.NET.Sdk

### Community 105 - "Outbox.StreamingComparison.csproj"
Cohesion: 0.40
Nodes (3): net10.0, Npgsql, Microsoft.NET.Sdk

### Community 106 - "Wolverine performance options"
Cohesion: 0.11
Nodes (18): End to end, GitHub runner results, Ideas not built, Inbox and per-message work, Method, Open risks, Option 1: dispatch on an async-commit data source, Option 2: publish parallelism 64 (+10 more)

### Community 107 - "OutboxPipeline.DrainAsync"
Cohesion: 0.12
Nodes (14): Issue 10: Lease renewal cost grows with the backlog, Issue 11: Exception text built and never read, Issue 12: Retry-waiting rows are scanned on every claim, Issue 1: Single-dispatcher mode silently loses option validation, Issue 2: Wave barrier stalls every lane behind the slowest batch, Issue 3: One failed batch discards sibling results, Issue 4: Every partial batch triggers a wasted claim, Issue 5: Saves keep taking leases after the dispatcher stops (+6 more)

### Community 108 - "Princz.Outbox.Outbox.BackgroundService"
Cohesion: 0.15
Nodes (7): Princz.Outbox.Logging, Princz.Outbox.Outbox.UnitOfWork, Princz.Outbox.Outbox.Options, Princz.Outbox.Outbox.Cleanup, Princz.Outbox.Outbox.BackgroundService, Princz.Outbox.Telemetry, OutboxInstrumentation

### Community 110 - "Broker"
Cohesion: 0.14
Nodes (6): Broker, Publisher, GatheringPublisher, Gathered, InFlight, Release

### Community 111 - "OutboxDispatchDataSourceTests"
Cohesion: 0.30
Nodes (3): OutboxDispatchDataSourceTests, RecordingPublisher, Ids

### Community 112 - "IOutboxEvent"
Cohesion: 0.14
Nodes (14): 1. `MessagePackOutboxSerializer : IOutboxSerializer` (batchqr, new), 2. Library: non-generic `AddPendingMessage` overload (v1.1.1), 3. `OutboxBackedMessageProducer : IMessageProducer` (batchqr, new), 4. `NewBatchRequestPackageMessage` implements `IOutboxEvent`, 6. DI registration, Components, Decisions (locked during brainstorm), Goal (+6 more)

### Community 120 - "npgsql"
Cohesion: 0.07
Nodes (7): Princz.Outbox.Outbox.OutboxMessage, Princz.Outbox.Outbox.UnitOfWork.Npgsql.Pooling, Princz.Outbox.Outbox.GetUnprocessedMessages, Princz.Outbox.CommandPool.Tests, Princz.Outbox.Outbox.Storage, Princz.Outbox.Benchmark.Outbox.BackgroundService, ExternalBatchContractTests

### Community 121 - "Outbox.Buffers.csproj"
Cohesion: 0.50
Nodes (3): net10.0, BenchmarkDotNet (0.15.8), Microsoft.NET.Sdk

### Community 122 - "Outbox.ProducerComparison.csproj"
Cohesion: 0.50
Nodes (3): net10.0, Npgsql, Microsoft.NET.Sdk

### Community 123 - "Outbox.Serialization.WriterReuse.csproj"
Cohesion: 0.50
Nodes (3): net10.0, Microsoft.Extensions.ObjectPool, Microsoft.NET.Sdk

### Community 125 - "IAsyncLifetime"
Cohesion: 0.14
Nodes (6): RabbitMqPublisherFixture, ConnectionString, RedisInDocker, ConnectionString, RedisInDockerFixture, RedisInDocker

### Community 126 - "ConfirmWaiter"
Cohesion: 0.15
Nodes (4): ConfirmWaiter, Id, Properties, Sequence

### Community 127 - "IInboxRedisClient"
Cohesion: 0.17
Nodes (3): IInboxRedisClient, InboxRedisClient, InboxService

### Community 128 - "Remaining performance ideas"
Cohesion: 0.14
Nodes (14): 1. Improve the measurement baseline, 2. Finish configuration selection, 3. Validate the dispatch prototypes under failures and pressure, 4. Refine codecs and compression, 5. Reduce allocations and investigate larger payloads, 6. Re-evaluate CommandPool fairly, 7. Tune PostgreSQL maintenance before changing the schema, 8. Distributed wakeups and architectural alternatives (+6 more)

### Community 129 - "Outbox.Tuning/README.md"
Cohesion: 0.18
Nodes (9): Build and run, Four strategies, Isolated dispatch storage comparison, Measurement and checks, Producer database comparison, Run, Validation and measurement boundaries, Fresh-process COPY and CommandPool comparison (+1 more)

### Community 130 - "Outbox library comparison, 2026-10-31"
Cohesion: 0.15
Nodes (13): Broker-inclusive adapter workflow, Decision, Direct RabbitMQ and buffer experiments, Frozen-source final producer observations, Initial V1 baseline, Measured work and correctness, Optional user CommandPool, Outbox library comparison, 2026-10-31 (+5 more)

### Community 131 - "TestDbTestBase"
Cohesion: 0.17
Nodes (4): OutboxSignalWakeupTests, BrokerOutageTests, TestDbTestBase, TestDbContextFactory

### Community 132 - "Results and decisions"
Cohesion: 0.17
Nodes (12): Confirmed delivery, COPY batch size, entropy and larger payloads, COPY, one-trip insertion and CommandPool — 2026-11-04, Correctness and environment, Decisions, Isolated dispatch storage, Measurement method, Producer: initial screen (+4 more)

### Community 133 - "Next performance ideas — 2026-11-04"
Cohesion: 0.17
Nodes (12): 1. Native ArrayPool capacity is a larger lead than another custom allocator, 2. JSON serialization can avoid its per-message writer allocation, 3. One-trip producer commit now has runtime correctness evidence, 4. Fuse completion and the next claim under sustained backlog, 5. Use the existing producer-buffer ownership transfer, 6. Reuse native RabbitMQ properties before writing a confirm tracker, 7. Continuous workers are more promising than another layer of scheduling, 8. Native pooled async builders are a small, conditional win (+4 more)

### Community 134 - "Handoff: beating Wolverine, and a fair benchmark"
Cohesion: 0.17
Nodes (11): Checks the stopped builder never reported, Earlier measurements, Files to read first, Goal, Handoff: beating Wolverine, and a fair benchmark, Measurement environment, Remaining steps, Repository and branches (+3 more)

### Community 135 - "2026-11-05-pr4-review-and-fixes.md"
Cohesion: 0.17
Nodes (11): `CommitWithInsert` measurements, Global Constraints, Measurements at `66d16f7`, Part 1: Verdict and evidence, Part 3: Performance improvements, Part 4: Local-only commits, Part 5: Ponytail cuts, PR #4 Review and Fixes Implementation Plan (+3 more)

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
Cohesion: 0.18
Nodes (11): Crash test, Delete on complete, Dispatch and read options, Hot-path send, Limits, Recommendation, Reproducing, Serialization, compression and read options (+3 more)

### Community 142 - "Local performance evaluation, 2026-11-04"
Cohesion: 0.20
Nodes (10): 8 KB investigation, CommandPool, Correctness validation, Durable classic-queue finalists, High-entropy control, Local performance evaluation, 2026-11-04, Quorum sensitivity check, Reproduction and provenance (+2 more)

### Community 143 - "Implementation handoff: remove persisted claims from outbox dispatch"
Cohesion: 0.22
Nodes (9): Current state to replace, Implementation handoff: remove persisted claims from outbox dispatch, Incremental reading and performance scope, Objective and completion boundary, Ownership API, Performance acceptance and handoff deliverables, PostgreSQL read and transaction lifecycle, Required correctness checks (+1 more)

### Community 144 - "File Structure"
Cohesion: 0.22
Nodes (9): File Structure, Part 6: Implementation plan, Self-review notes, Task 0: Create the working branch, Task 1: Validator registration (Issue 1), Task 3: Stop leasing on worker stop (Issue 5), Task 4: Content type (Issue 6), Task 5: Renew by id (Issue 10) (+1 more)

### Community 145 - "TuningDatabase.Prepare"
Cohesion: 0.32
Nodes (3): Program, Evidence, TuningDatabase

### Community 146 - "Dispatcher simplification and row-lock pilot — 2026-11-04"
Cohesion: 0.25
Nodes (8): Actual compiled-code allocation comparison, Benchmark-only row-lock design, Dispatcher simplification and row-lock pilot — 2026-11-04, Implemented production changes, Live pilot against claiming, Measurement corrections and provenance, Next useful experiment, Validation

### Community 148 - "One-trip commit and publish-after-commit rows: results, 2026-11-04"
Cohesion: 0.29
Nodes (6): Not checked, One-trip commit and publish-after-commit rows: results, 2026-11-04, Saving a message, Sending a message after the save, The save and send together, What changes in the research's estimates

### Community 149 - "Performance options introduced after main 3419ffb"
Cohesion: 0.29
Nodes (7): Bounded overlapping dispatch batches, Committing in the insert's round trip, Measurement and acceptance, Payload reads and allocation work, Performance options introduced after main 3419ffb, Producer selection, Publishing committed bytes from memory (removed)

### Community 151 - "Princz.Outbox"
Cohesion: 0.29
Nodes (7): Build, Faster dispatch commits, Inbox transactions, Performance choices and evidence, Princz.Outbox, Projects, Retired options

### Community 152 - "Review of the supplied outbox performance articles"
Cohesion: 0.33
Nodes (6): Changes to the ongoing performance work, eragoo: RabbitMQ publishing strategies, M. S. Dousti: PostgreSQL Outbox Revamped, part 1, M. S. Dousti: PostgreSQL Outbox Revamped, part 2, Milan Jovanović: Scaling the Outbox Pattern, Review of the supplied outbox performance articles

### Community 153 - "Row-lock dispatch versus the lease dispatcher (2026-11-05)"
Cohesion: 0.33
Nodes (5): Method, Not covered, Reading, Results, Row-lock dispatch versus the lease dispatcher (2026-11-05)

### Community 156 - "JSON writer reuse — 2026-11-04"
Cohesion: 0.40
Nodes (5): Actual-assembly allocation comparison, JSON writer reuse — 2026-11-04, Measurement scope, Result, Validation

### Community 157 - "DataAccessModesBenchmark.EfCoreRawSqlAsyncEnumerable"
Cohesion: 0.40
Nodes (4): OutboxMessageRow, Content, Id, TypeId

## Knowledge Gaps
- **411 isolated node(s):** `TotalItems`, `BatchSize`, `EntitiesList`, `EventsList`, `Id` (+406 more)
  These have ≤1 connection - possible missing edges or undocumented components. (Counts symbols only; 972 node(s) total have ≤1 connection when file, concept and rationale nodes are included.)
- **29 thin communities (<3 nodes) omitted from report** — run `graphify query` to explore isolated nodes.

## Suggested Questions
_Questions this graph is uniquely positioned to answer:_

- **Why does `Ulid` connect `Buffer, GUID, and String Pool Benchmarks` to `Core Outbox Package Dependencies`?**
  _High betweenness centrality (0.055) - this node is a cross-community bridge._
- **What connects `TotalItems`, `BatchSize`, `EntitiesList` to the rest of the system?**
  _411 weakly-connected nodes found - possible documentation gaps or missing edges._
- **Should `CancellationToken` be split into smaller, more focused modules?**
  _Cohesion score 0.09417249417249417 - nodes in this community are weakly interconnected._
- **Why does `CommandPoolOutboxStore` connect `CommandPool Claiming and Store Tests` to `CancellationToken`, `Outbox.Tuning/README.md`, `Outbox library comparison, 2026-10-31`, `OutboxMessageBatch`, `Princz and CommandPool Comparison Adapters`, `Background Worker Scheduling and Recovery`, `NpgsqlOutboxStore`, `Actual-library PostgreSQL comparisons`, `OutboxPipeline.DrainAsync`, `File Structure`, `IDbContextFactory`, `Dead-Letter Store Queries`, `RabbitMqOutboxPublisher`, `npgsql`, `TimeSpan`, `Dispatch Comparison Setup and Seed Data`?**
  _High betweenness centrality (0.041) - this node is a cross-community bridge._
- **Should `DateTime` be split into smaller, more focused modules?**
  _Cohesion score 0.11822660098522167 - nodes in this community are weakly interconnected._
- **Why does `ProductAddedEvent` connect `ProductAddedEvent` to `DateTime`, `Princz.Outbox.Serialization`, `IInboxRepository`, `Outbox Write and Processor Test Fixtures`, `Fact`, `Writer Performance Contracts and ULIDs`, `DataAccessModesBenchmark`, `Background Worker Scheduling and Recovery`, `NpgsqlOutboxUnitOfWorkProvider`, `MassTransit Inbox Consumption Tests`, `IDbContextFactory`, `Performance Options and Provider Tests`, `QueryUnprocessedOutboxMessagesBenchmark`, `Guid`, `Message Type IDs and Serializer Utilities`, `OutboxDbContext`, `CountingConnection`, `Task`, `OutboxDispatchDataSourceTests`, `IOutboxEvent`?**
  _High betweenness centrality (0.040) - this node is a cross-community bridge._
- **Should `EF Core SaveChanges Interceptor Lifecycle` be split into smaller, more focused modules?**
  _Cohesion score 0.14153846153846153 - nodes in this community are weakly interconnected._