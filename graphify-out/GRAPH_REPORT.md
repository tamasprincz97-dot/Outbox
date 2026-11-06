# Graph Report - Outbox  (2026-11-06)

## Corpus Check
- cluster-only mode — file stats not available

## Summary
- 2549 nodes · 8382 edges · 120 communities (97 shown, 23 thin omitted)
- Extraction: 90% EXTRACTED · 10% INFERRED · 0% AMBIGUOUS · INFERRED: 818 edges (avg confidence: 0.83)
- Token cost: 0 input · 0 output

## Graph Freshness
- Built from commit: `73f4a686`
- Run `git rev-parse HEAD` and compare to check if the graph is stale.
- Run `graphify update .` after code changes (no API cost).

## Community Hubs (Navigation)
- Dispatch Contracts and Redis Inbox
- PostgreSQL and EF Core Inbox Sessions
- EF Core SaveChanges Interceptor Lifecycle
- Outbox Constants and ULID Generation
- Serialization APIs and Benchmark Entry Points
- Outbox Logging and Worker Diagnostics
- Inbox Test Consumers and DI Fixtures
- EF Core Schema and Streaming Read Benchmarks
- Incremental Claims and Npgsql Command Pools
- Inbox Contracts and Idempotency Tests
- Outbox Write and Processor Test Fixtures
- RabbitMQ Publisher Configuration and Contracts
- Worker Options and Cleanup Wiring
- Buffer, GUID, and String Pool Benchmarks
- Writer Performance Contracts and ULIDs
- PostgreSQL Batch Reads and Row Lock Ownership
- Dispatcher Contracts and Publisher Outages
- Comparison Harnesses and Outbox Error Text
- Read Batch Contracts and Incremental Readers
- PostgreSQL Tuning and Database Bridge
- Benchmark Comparison Runner Scripts
- RabbitMQ Channels and Publisher Internals
- Npgsql Units of Work and Writer Lifetime
- MessagePack Integration and Content Types
- Dispatcher Execution, Drain, and Metrics
- Wolverine Native Storage Adapter
- CommandPool Claiming and Store Tests
- Batch Save, Retry, and Timing Contracts
- Benchmark Comparator Unit Tests
- Sample Application Launch Profiles
- Reusable JSON Writers and Buffers
- Pooled Message Buffers and Memory Owners
- Core Outbox Package Dependencies
- Background Worker Scheduling and Recovery
- Codec Comparison and Broker Benchmark
- Npgsql Read Batch and Store Interfaces
- Serializer Comparison and MemoryPack
- Inbox Delivery Comparison
- Bring-Your-Own DbContext Transaction Tests
- Inbox and Outbox Entity Mapping
- System.Text.Json Serialization and Reentrancy
- Storage Comparison and Erickson Adapter
- Inbox Processing Comparison and EF Repository
- Unit-of-Work Providers and Message IDs
- EF Core Outbox Schema Migrations
- MassTransit Inbox Consumption Tests
- Dispatch Pipeline and Publish Concurrency
- Broker and Publisher Comparison Harness
- Durable Inbox End-to-End Tests
- Inbox Runtime and Database-Only Service
- Redis Inbox Registration and Service Tests
- Dispatch Options, FIFO, and Poison Messages
- MassTransit Storage Comparison Adapter
- GitHub Actions Test Workflow
- Unprocessed Message Queries and DTOs
- Retained Memory Comparison
- Crash Recovery Comparison
- Batched Inserts and EF Outbox Service
- Performance Options and Provider Tests
- Comparison Project and Target Frameworks
- Dispatch Comparison Setup and Seed Data
- Producer Comparison Timing and Event Payload
- PostgreSQL, RabbitMQ, and Redis Test Fixtures
- Data Access and Pooled Row Benchmarks
- Outbox Entity Creation and DbContext Writes
- Storage Upgrade and Large Payload Regression Tests
- EF Core Query and Insert Benchmarks
- Princz and CommandPool Comparison Adapters
- Message Metadata, IDs, and Writer Lifetime
- Outbox DI Registration and Worker Notification
- Message Type IDs and Serializer Utilities
- Dispatch Data Source Durability Tests
- Benchmark Result Comparison and Statistics
- Erickson Comparison Database Schema
- Serialization Benchmark Order Payload
- Outbox DbContexts and Design-Time Factory
- Serialization Benchmarks and Pooled Insert Binding
- EF Core Outbox Foreign Key Index Conventions
- In-Memory Erickson Repository
- Dispatcher Allocation Test Doubles
- Slim Outbox Comparison Adapter
- Dead-Letter Store Queries
- Span-Based Deserialization and Content Types
- Npgsql Batch Command Pool Reset
- Comparison Suite Package Dependencies
- Inbox Handler Failure and Deduplication Rollback
- Worker Test Clock and Scheduled Timers
- Npgsql Array Write Buffer Pool
- Single-Message Insert and Type ID Benchmarks
- Benchmark CI Steps and Base Revision
- Benchmark CI Event Triggers
- Benchmark CI Jobs and Permissions
- Benchmark CI RabbitMQ Service
- CommandPool Store Retention Options
- BenchmarkDotNet Entry Point
- Codec and Tuning Project References
- Benchmark CI PostgreSQL Service
- Benchmark CI .NET Setup and Cache
- Solution and Sample Application Projects
- Test Project and Testcontainers Dependencies
- Dispatcher Publish Outcome States
- Outbox Writer Mode Selection
- Benchmark CI Comparison Job
- Benchmark Project Profiler Dependencies
- External Batch and CommandPool Contracts
- Outbox and Inbox PostgreSQL Schema
- Benchmark Probe Event Payload
- Outbox Metrics Instruments
- Sample Weather Forecast Endpoint
- Failing Transaction Test Factory
- Add Outbox Message Interface
- Inbox Repository Lease Test Helper
- CI Reset Script
- CI Runner Script
- Validation Runner Script
- 102. Comparator Test Script Entry Point
- 115. Final Comparison Runner
- 116. Benchmark Summary and Median Script
- 118. Publisher Comparison Runner
- 119. CommandPool Package Build Script

## God Nodes (most connected - your core abstractions)
1. `NpgsqlOutboxStore` - 74 edges
2. `ProductAddedEvent` - 73 edges
3. `OutboxStoredMessage` - 63 edges
4. `OutboxOptions` - 62 edges
5. `Princz.Outbox.Outbox.BackgroundService` - 55 edges
6. `FirstMicroserviceDbContext` - 54 edges
7. `Princz.Outbox.Outbox.Database` - 49 edges
8. `OutboxMessageEntity` - 47 edges
9. `OutboxDispatcher` - 46 edges
10. `IOutboxSerializer` - 45 edges

## Surprising Connections (you probably didn't know these)
- `Batch` --references--> `OutboxStoredMessage`  [EXTRACTED]
  benchmarks/Outbox.Comparisons/CrashComparison.cs → Princz.Outbox/Outbox/Storage/IOutboxStore.cs
- `Batch` --references--> `OutboxStoredMessage`  [EXTRACTED]
  benchmarks/Outbox.Comparisons/OperationComparisons.cs → Princz.Outbox/Outbox/Storage/IOutboxStore.cs
- `MemoryStore` --references--> `OutboxStoredMessage`  [EXTRACTED]
  benchmarks/Outbox.Comparisons/OperationComparisons.cs → Princz.Outbox/Outbox/Storage/IOutboxStore.cs
- `DelegatePublisher` --references--> `OutboxStoredMessage`  [EXTRACTED]
  Princz.Outbox.Test/TestCases/OutboxDispatcherAllocationTests.cs → Princz.Outbox/Outbox/Storage/IOutboxStore.cs
- `MemoryStore` --references--> `OutboxStoredMessage`  [EXTRACTED]
  Princz.Outbox.Test/TestCases/OutboxDispatcherAllocationTests.cs → Princz.Outbox/Outbox/Storage/IOutboxStore.cs

## Import Cycles
- None detected.

## Communities (120 total, 23 thin omitted)

### Community 0 - "Dispatch Contracts and Redis Inbox"
Cohesion: 0.09
Nodes (5): InboxRedisClient, OutboxPublishInterruptedException, OutboxStoredMessage, NoCache, InterruptedPublisher

### Community 1 - "PostgreSQL and EF Core Inbox Sessions"
Cohesion: 0.06
Nodes (16): ReceiveSignal, ProcessingSession, DbContext, Transaction, IInboxProcessingSession, DbContext, Transaction, NpgsqlInboxRepository (+8 more)

### Community 2 - "EF Core SaveChanges Interceptor Lifecycle"
Cohesion: 0.07
Nodes (13): AmbientNode, ContextPendingMessages, Attempt, Pending, OutboxPendingMessage, OutboxSaveChangesInterceptor, PendingMessage, IsConsumed (+5 more)

### Community 3 - "Outbox Constants and ULID Generation"
Cohesion: 0.08
Nodes (11): Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId, Princz.Outbox.Outbox.OutboxMessage, Princz.Outbox.Utils, Princz.Outbox.Outbox.Interface, Princz.Outbox.Outbox.UnitOfWork.Npgsql.Pooling, Princz.Outbox.Outbox.UnitOfWork.EFCore, Princz.Outbox.Benchmark.Benchmarks.Outbox.OutboxMessageDbService, Princz.Outbox.Benchmark.Utils (+3 more)

### Community 4 - "Serialization APIs and Benchmark Entry Points"
Cohesion: 0.10
Nodes (11): PayloadJsonContext, ProbeJsonContext, RetainedSample, Outbox.Comparisons, Princz.Outbox.Serialization, Outbox.CodecComparison, Outbox.StreamingComparison, Princz.Outbox.Serialization.MessagePack (+3 more)

### Community 5 - "Outbox Logging and Worker Diagnostics"
Cohesion: 0.10
Nodes (5): OutboxPublishDeferredException, DiagnosticLogger, DiagnosticLoggerProvider, OutboxLogger, OutboxThrowHelper

### Community 6 - "Inbox Test Consumers and DI Fixtures"
Cohesion: 0.15
Nodes (11): Princz.Outbox.Test.ExampleServices.IntegrationEvents, Princz.Outbox.Test.TestContainers, Princz.Outbox.Test.TestUtils.Redis, Princz.Outbox.Inbox.Repository, Princz.Outbox.Test.TestCases, Princz.Outbox.Test.TestUtils.PostgreSql, Princz.Outbox.Test.TestUtils, Princz.Outbox.EFCore (+3 more)

### Community 7 - "EF Core Schema and Streaming Read Benchmarks"
Cohesion: 0.10
Nodes (6): Princz.Outbox.Outbox.Database, Princz.Outbox.Test.ExampleServices.SecondMicroservice.Entities, Princz.Outbox.Outbox.GetUnprocessedMessages, Princz.Outbox.Migrations, Princz.Outbox.Benchmark.Outbox.BackgroundService, Princz.Outbox.Inbox.Repository.EFCore

### Community 8 - "Incremental Claims and Npgsql Command Pools"
Cohesion: 0.08
Nodes (15): IncrementalClaimReader, ActiveReaders, MetadataReadScopeMilliseconds, OutstandingPayloadBytes, PayloadReadScopeMilliseconds, PayloadRents, PayloadReturns, PeakPayloadBytes (+7 more)

### Community 9 - "Inbox Contracts and Idempotency Tests"
Cohesion: 0.09
Nodes (19): PrinczInboxConsumer, DatabaseOnlyInboxService, IInboxService, InboxConsumer, EFCoreInboxRepository, IInboxRepository, ProductAddedEvent, CreationDate (+11 more)

### Community 10 - "Outbox Write and Processor Test Fixtures"
Cohesion: 0.16
Nodes (15): IOutboxDbService, FirstMicroserviceDbContext, Products, Product, Id, Name, LogProductAddedEventConsumer, OutboxDbServiceTests (+7 more)

### Community 11 - "RabbitMQ Publisher Configuration and Contracts"
Cohesion: 0.12
Nodes (11): RabbitMqOutboxPublisherOptions, ChannelCount, ContentType, Exchange, RoutingKey, Serializer, OutboxRegistrationCompatibilityTests, CloseConnectionAfterFirstPublish (+3 more)

### Community 12 - "Worker Options and Cleanup Wiring"
Cohesion: 0.14
Nodes (6): Princz.Outbox.Logging, Princz.Outbox.Outbox.UnitOfWork, Princz.Outbox.Outbox.Options, Princz.Outbox.Outbox.Cleanup, Princz.Outbox.Outbox.Storage, Princz.Outbox.Outbox.BackgroundService

### Community 13 - "Buffer, GUID, and String Pool Benchmarks"
Cohesion: 0.10
Nodes (7): ContentBufferBenchmarks, InlineContent, InlineOwner, Ulid, GuidBenchmark, StringPoolBenchmark, N

### Community 14 - "Writer Performance Contracts and ULIDs"
Cohesion: 0.18
Nodes (7): CysharpUlidMessageIdGenerator, FailTransactionStart, FixedIdGenerator, OutboxWriterPerformanceContractTests, RecordingNotifier, Calls, VisibleRows

### Community 15 - "PostgreSQL Batch Reads and Row Lock Ownership"
Cohesion: 0.14
Nodes (8): CountingPublisher, Published, GatedPublisher, InFlight, MaxInFlight, OutboxRowLockOwnershipTests, OutboxStoreContractTests, UnstorableErrors

### Community 16 - "Dispatcher Contracts and Publisher Outages"
Cohesion: 0.16
Nodes (17): IOutboxPublisher, OutboxPublisherUnavailableException, IndependentOfMessage, NpgsqlOutboxStore, BlockingAfterFirstPublisher, Blocked, BlockingPublisher, Entered (+9 more)

### Community 18 - "Read Batch Contracts and Incremental Readers"
Cohesion: 0.09
Nodes (16): Batch, Messages, Batch, Messages, MemoryStore, IOutboxReadBatch, Messages, OutboxMessageBatch (+8 more)

### Community 19 - "PostgreSQL Tuning and Database Bridge"
Cohesion: 0.13
Nodes (9): Program, Observation, ProducerEvent, OutboxMessageId, Text, Program, SequenceIds, Evidence (+1 more)

### Community 20 - "Benchmark Comparison Runner Scripts"
Cohesion: 0.14
Nodes (12): main(), sha256(), main(), sha(), main(), save(), cells(), main() (+4 more)

### Community 21 - "RabbitMQ Channels and Publisher Internals"
Cohesion: 0.09
Nodes (10): Broker, Publisher, ChannelSlot, RabbitMqOutboxPublisher, MessageContextProxy, CancellationToken, Message, CountingChannel (+2 more)

### Community 22 - "Npgsql Units of Work and Writer Lifetime"
Cohesion: 0.11
Nodes (17): INpgsqlOutboxUnitOfWork, Connection, Transaction, NpgsqlArrayOutboxUnitOfWork, CommitWithInsert, Connection, Transaction, NpgsqlOutboxUnitOfWork (+9 more)

### Community 23 - "MessagePack Integration and Content Types"
Cohesion: 0.11
Nodes (14): MessagePackOutboxSerializer, Magic, WriteOptions, MessagePackOutboxServiceCollectionExtensions, IOutboxEvent, OutboxMessageId, Event, OutboxMessageId (+6 more)

### Community 24 - "Dispatcher Execution, Drain, and Metrics"
Cohesion: 0.13
Nodes (15): OutboxDispatcher, PublishResult, Measured, Count, Total, OutboxDrainAndMetricsTests, Publisher, Fail (+7 more)

### Community 25 - "Wolverine Native Storage Adapter"
Cohesion: 0.07
Nodes (18): WolverineAdapter, Name, PayloadSelect, Store, Table, WolverineNativeAdapter, BrokerBoundary, HasCallerTransaction (+10 more)

### Community 26 - "CommandPool Claiming and Store Tests"
Cohesion: 0.16
Nodes (4): CommandPoolOutboxStore, RetainedConnectionCount, CompleteSlot, CommandPoolOutboxStoreTests

### Community 27 - "Batch Save, Retry, and Timing Contracts"
Cohesion: 0.16
Nodes (6): InsertSlot, ClaimSlot, RenewSlot, RetrySlot, OutboxRetry, OutboxSavedOutcomes

### Community 28 - "Benchmark Comparator Unit Tests"
Cohesion: 0.25
Nodes (3): CompareResultsTests, rows(), run_rows()

### Community 29 - "Sample Application Launch Profiles"
Cohesion: 0.07
Nodes (29): commandName, environmentVariables, launchBrowser, launchUrl, publishAllPorts, useSSL, ASPNETCORE_ENVIRONMENT, ASPNETCORE_HTTP_PORTS (+21 more)

### Community 30 - "Reusable JSON Writers and Buffers"
Cohesion: 0.10
Nodes (5): ReusableWriter, Capacity, WrittenMemory, ParkingBuffer, ThrowingBuffer

### Community 31 - "Pooled Message Buffers and Memory Owners"
Cohesion: 0.08
Nodes (19): IOutboxMessage, Content, Id, TypeId, PooledOutboxMessageDto, Content, Id, PooledArrayContent (+11 more)

### Community 32 - "Core Outbox Package Dependencies"
Cohesion: 0.07
Nodes (29): Ben.Demystifier, ByteAether.Ulid, CommunityToolkit.Diagnostics, CommunityToolkit.HighPerformance, DotNext, DotNext.IO, DotNext.Threading, DotNext.Unsafe (+21 more)

### Community 33 - "Background Worker Scheduling and Recovery"
Cohesion: 0.17
Nodes (8): OutboxBackgroundService, OutboxCleanupService, ObservedStore, Idle, OutagePublisher, Calls, OutboxWorkerRegressionTests, WorkerClock

### Community 34 - "Codec Comparison and Broker Benchmark"
Cohesion: 0.14
Nodes (17): Codec, ContentType, EventPayload, Id, Number, Text, ICodec, ContentType (+9 more)

### Community 35 - "Npgsql Read Batch and Store Interfaces"
Cohesion: 0.14
Nodes (8): RecordingStore, Count, NativePrepareStore, IOutboxStore, CompletionIdsPolicy, NpgsqlOutboxReadBatch, Connection, Messages

### Community 36 - "Serializer Comparison and MemoryPack"
Cohesion: 0.13
Nodes (11): Codec, Brotli, ZLib, CompressingSerializer, Footprint, Row, Sample, SerializationComparison (+3 more)

### Community 37 - "Inbox Delivery Comparison"
Cohesion: 0.10
Nodes (5): InboxComparison, MassTransitInboxConsumer, StaticOptionsMonitor, CurrentValue, StrongBox

### Community 38 - "Bring-Your-Own DbContext Transaction Tests"
Cohesion: 0.11
Nodes (17): BringYourOwnDbContext, InboxMessages, OutboxMessages, OutboxMessageTypes, BringYourOwnDbContextTests, ByoContextWithOwnForeignKey, Children, InboxMessages (+9 more)

### Community 39 - "Inbox and Outbox Entity Mapping"
Cohesion: 0.11
Nodes (17): InboxMessageConfiguration, InboxMessageEntity, ConsumerType, MessageId, ProcessedOnUtc, ModelBuilderExtensions, OutboxMessageConfiguration, OutboxMessageEntityType (+9 more)

### Community 40 - "System.Text.Json Serialization and Reentrancy"
Cohesion: 0.19
Nodes (5): SystemTextJsonOutboxSerializer, WriterPolicy, CallbackConverter, Message, SystemTextJsonWriterReuseTests

### Community 41 - "Storage Comparison and Erickson Adapter"
Cohesion: 0.12
Nodes (8): EricksonAdapter, Name, PayloadSelect, Table, Program, ConnectionString, Sample, StorageComparison

### Community 42 - "Inbox Processing Comparison and EF Repository"
Cohesion: 0.12
Nodes (5): EmptyServiceProvider, NoopBrokerPublisher, BrokerSystemName, NoopPublisher, ProcessComparison

### Community 43 - "Unit-of-Work Providers and Message IDs"
Cohesion: 0.14
Nodes (8): ArrayCommitPrototype, Unit, Connection, Transaction, IOutboxMessageIdGenerator, EFCoreOutboxUnitOfWork, IOutboxUnitOfWork, NpgsqlOutboxUnitOfWorkProvider

### Community 44 - "EF Core Outbox Schema Migrations"
Cohesion: 0.14
Nodes (5): OutboxInitialSchema, AddLeaseColumnsAndInboxTable, ReliabilityAndPendingIndex, RetentionIndexes, OutboxDbContextModelSnapshot

### Community 45 - "MassTransit Inbox Consumption Tests"
Cohesion: 0.26
Nodes (6): BlockingCompletionCache, MarkEntered, ReleaseMark, InboxProcessingTests, SessionConsumer, TestConsumer

### Community 46 - "Dispatch Pipeline and Publish Concurrency"
Cohesion: 0.16
Nodes (4): OutboxDispatchResult, OutboxDrainResult, OutboxPipeline, OutboxPublishConcurrency

### Community 47 - "Broker and Publisher Comparison Harness"
Cohesion: 0.20
Nodes (4): BrokerComparison, AmqpUri, ComparisonMessage, PublisherComparison

### Community 48 - "Durable Inbox End-to-End Tests"
Cohesion: 0.11
Nodes (7): InboxEndToEndTests, DuplicateDetectionListener, Count, InboxDurableTestBase, TestDbContextFactory, TestDbContextFactory, ConnectionString

### Community 49 - "Inbox Runtime and Database-Only Service"
Cohesion: 0.11
Nodes (3): Princz.Outbox.Inbox, Princz.Outbox.Telemetry, Princz.Outbox.Inbox.Repository.Npgsql

### Community 50 - "Redis Inbox Registration and Service Tests"
Cohesion: 0.15
Nodes (8): IInboxRedisClient, InboxService, RedLockFactoryHelper, ServiceCollectionExtensions, InboxServiceTests, InboxTestBase, RedisConnectionString, ServiceProvider

### Community 51 - "Dispatch Options, FIFO, and Poison Messages"
Cohesion: 0.11
Nodes (17): OutboxOptions, BatchReadTimeout, CommitWithInsert, ConcurrentBatches, FailedRetentionDuration, InboxRetentionDuration, MaxRetries, OutboxProcessorBatchSize (+9 more)

### Community 52 - "MassTransit Storage Comparison Adapter"
Cohesion: 0.16
Nodes (8): MassTransitAdapter, Name, PayloadSelect, PendingCountSql, Table, MassTransitContext, ReplicaRead, LaneRecorder

### Community 53 - "GitHub Actions Test Workflow"
Cohesion: 0.09
Nodes (21): jobs, tests, name, on, pull_request, push, permissions, contents (+13 more)

### Community 54 - "Unprocessed Message Queries and DTOs"
Cohesion: 0.15
Nodes (7): OutboxDbMethods, GetUnprocessedMessagesService, OutboxMessageDto, ByteArrayContent, Content, Id, TypeId

### Community 55 - "Retained Memory Comparison"
Cohesion: 0.14
Nodes (10): Adapter, BrokerBoundary, Db, HasCallerTransaction, Name, PayloadSelect, PendingCountSql, Table (+2 more)

### Community 56 - "Crash Recovery Comparison"
Cohesion: 0.19
Nodes (5): CrashComparison, RecordingIds, RecordingPublisher, RoundResult, RoundResult

### Community 57 - "Batched Inserts and EF Outbox Service"
Cohesion: 0.14
Nodes (7): InsertOutboxMessageBatch, BatchSize, EventsList, TestIndex, TotalItems, OutboxDbService, EFCoreOutboxUnitOfWorkProvider

### Community 58 - "Performance Options and Provider Tests"
Cohesion: 0.35
Nodes (4): IOutboxUnitOfWorkProvider, OutboxPerformanceOptionsTests, Publisher, Ids

### Community 59 - "Comparison Project and Target Frameworks"
Cohesion: 0.15
Nodes (12): BenchmarkDotNet (0.15.8), Npgsql, Npgsql, Microsoft.Extensions.ObjectPool, Npgsql, NpgsqlCommandPool ($(CommandPoolVersion)), Microsoft.NET.Test.Sdk (18.0.1), Testcontainers.PostgreSql (4.9.0) (+4 more)

### Community 60 - "Dispatch Comparison Setup and Seed Data"
Cohesion: 0.17
Nodes (7): ComparisonProgram, Observation, Payload, Id, Number, Text, Result

### Community 61 - "Producer Comparison Timing and Event Payload"
Cohesion: 0.18
Nodes (7): Configuration, Event, OutboxMessageId, Text, Program, ConnectionString, QueueCleanup

### Community 62 - "PostgreSQL, RabbitMQ, and Redis Test Fixtures"
Cohesion: 0.12
Nodes (8): CommandPoolPostgres, ConnectionString, RabbitMqPublisherFixture, ConnectionString, RedisInDocker, ConnectionString, RedisInDockerFixture, RedisInDocker

### Community 63 - "Data Access and Pooled Row Benchmarks"
Cohesion: 0.12
Nodes (9): DataAccessModesBenchmark, BatchSize, EntitiesList, EventsList, TotalItems, PooledOutboxMessageStructDto, Content, Id (+1 more)

### Community 64 - "Outbox Entity Creation and DbContext Writes"
Cohesion: 0.15
Nodes (13): OutboxMessageEntity, Content, Error, FailedPermanentlyOnUtc, Id, LeasedUntil, LockedBy, NextRetryAt (+5 more)

### Community 65 - "Storage Upgrade and Large Payload Regression Tests"
Cohesion: 0.19
Nodes (8): OutboxStorageRegressionTests, CombinedDbRedisFixture, RedisConnectionString, TestDb, DbInDocker, ConnectionString, TestDbInDocker, TestDbContextFactory

### Community 66 - "EF Core Query and Insert Benchmarks"
Cohesion: 0.13
Nodes (5): QueryUnprocessedOutboxMessagesBenchmark, BatchSize, EntitiesList, EventsList, TotalItems

### Community 67 - "Princz and CommandPool Comparison Adapters"
Cohesion: 0.13
Nodes (9): CommandPoolAdapter, Name, PayloadSelect, Table, PrinczAdapter, Name, PayloadSelect, PendingCountSql (+1 more)

### Community 69 - "Outbox DI Registration and Worker Notification"
Cohesion: 0.24
Nodes (4): IOutboxNotifier, OutboxNotifier, ServiceCollectionExtensions, OutboxOptionsValidator

### Community 71 - "Dispatch Data Source Durability Tests"
Cohesion: 0.30
Nodes (3): OutboxDispatchDataSourceTests, RecordingPublisher, Ids

### Community 72 - "Benchmark Result Comparison and Statistics"
Cohesion: 0.24
Nodes (8): compare(), is_ours(), is_reference(), load(), main(), name(), relative(), render()

### Community 73 - "Erickson Comparison Database Schema"
Cohesion: 0.24
Nodes (13): erickson.dead_letters, erickson.idempotency, erickson.messages, erickson.messages_default, erickson.notify_new_message(), outbox_idempotency_purge_idx, outbox_messages_correlation_idx, outbox_messages_created_at_idx (+5 more)

### Community 74 - "Serialization Benchmark Order Payload"
Cohesion: 0.14
Nodes (14): OrderLine, Name, Quantity, Sku, UnitPrice, OrderPlaced, Currency, CustomerId (+6 more)

### Community 75 - "Outbox DbContexts and Design-Time Factory"
Cohesion: 0.18
Nodes (11): DesignTimeOutboxDbContextFactory, IOutboxDbContext, InboxMessages, OutboxMessages, OutboxMessageTypes, OutboxDbContext, InboxMessages, OutboxMessages (+3 more)

### Community 76 - "Serialization Benchmarks and Pooled Insert Binding"
Cohesion: 0.15
Nodes (3): SerailizeOutboxMessageBenchmark, EventsList, TotalItems

### Community 79 - "Dispatcher Allocation Test Doubles"
Cohesion: 0.36
Nodes (5): DelegatePublisher, MemoryStore, Batches, Messages, OutboxDispatcherAllocationTests

### Community 80 - "Slim Outbox Comparison Adapter"
Cohesion: 0.18
Nodes (5): SlimAdapter, Name, PayloadSelect, PendingCountSql, Table

### Community 83 - "Npgsql Batch Command Pool Reset"
Cohesion: 0.29
Nodes (4): NpgsqlBatchCommandPoolingPolicy, TrackingCommandPool, Gets, Returns

### Community 84 - "Comparison Suite Package Dependencies"
Cohesion: 0.20
Nodes (9): MemoryPack (1.21.4), MessagePack (3.1.12), NpgsqlCommandPool ($(CommandPoolVersion)), EricksonLopez.Outbox.Storage.PostgreSql (3.0.0), MassTransit.EntityFrameworkCore (8.5.7), Npgsql.EntityFrameworkCore.PostgreSQL (10.0.2), SlimMessageBus.Host.Outbox.PostgreSql (3.5.0), WolverineFx.Postgresql (6.59.1) (+1 more)

### Community 86 - "Worker Test Clock and Scheduled Timers"
Cohesion: 0.24
Nodes (3): ScheduledTimer, DueTime, Period

### Community 87 - "Npgsql Array Write Buffer Pool"
Cohesion: 0.31
Nodes (5): NpgsqlArrayWriteBuffer, CanRetain, Command, Count, NpgsqlArrayWriteBufferPolicy

### Community 88 - "Single-Message Insert and Type ID Benchmarks"
Cohesion: 0.38
Nodes (3): InsertSingleOutboxMessage, EventsList, TotalItems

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
Cohesion: 0.25
Nodes (6): CommandPoolOutboxStoreOptions, IdleTimeout, MaxRetainedBatchCapacity, MaxRetainedPerCommand, MinRetainedPerCommand, RetentionBudget

### Community 95 - "Codec and Tuning Project References"
Cohesion: 0.29
Nodes (5): MemoryPack, MemoryPack, Npgsql, Princz.Outbox.MessagePack, MessagePack

### Community 96 - "Benchmark CI PostgreSQL Service"
Cohesion: 0.29
Nodes (7): POSTGRES_DB, POSTGRES_PASSWORD, env, image, options, ports, postgres

### Community 97 - "Benchmark CI .NET Setup and Cache"
Cohesion: 0.29
Nodes (7): with, dotnet-version, key, name, path, restore-keys, retention-days

### Community 98 - "Solution and Sample Application Projects"
Cohesion: 0.29
Nodes (5): Microsoft.AspNetCore.OpenApi, Microsoft.VisualStudio.Azure.Containers.Tools.Targets, Swashbuckle.AspNetCore, Princz.Outbox.SampleApplication, Microsoft.NET.Sdk.Web

### Community 99 - "Test Project and Testcontainers Dependencies"
Cohesion: 0.29
Nodes (7): Testcontainers.RabbitMq, Testcontainers.Redis, Princz.Outbox.Test, Microsoft.NET.Test.Sdk, Testcontainers.PostgreSql, xunit, xunit.runner.visualstudio

### Community 100 - "Dispatcher Publish Outcome States"
Cohesion: 0.29
Nodes (7): PublishState, Failed, Interrupted, Outage, Published, Unavailable, Unfinished

### Community 101 - "Outbox Writer Mode Selection"
Cohesion: 0.29
Nodes (6): OutboxWriterMode, Array, Compatibility, Copy, Prepared, PublishAfterCommit

### Community 103 - "Benchmark CI Comparison Job"
Cohesion: 0.33
Nodes (6): env, runs-on, timeout-minutes, DOTNET_CLI_TELEMETRY_OPTOUT, DOTNET_NOLOGO, compare

### Community 104 - "Benchmark Project Profiler Dependencies"
Cohesion: 0.33
Nodes (6): AndersPedersen.BenchmarkDotNet.InstructionLevelProfiler, BenchmarkDotNet.Annotations, BenchmarkDotNet.Diagnostics.Windows, Bogus, Princz.Outbox.Benchmark, BenchmarkDotNet

### Community 106 - "Outbox and Inbox PostgreSQL Schema"
Cohesion: 0.40
Nodes (4): "__EFMigrationsHistory", outbox.inbox_messages, outbox.outbox_message_types, outbox.outbox_messages

### Community 107 - "Benchmark Probe Event Payload"
Cohesion: 0.50
Nodes (4): ProbeEvent, Id, Number, Text

## Knowledge Gaps
- **379 isolated node(s):** `DbContext`, `Transaction`, `DbContext`, `Transaction`, `DbContext` (+374 more)
  These have ≤1 connection - possible missing edges. (Counts symbols only; 670 node(s) total have ≤1 connection when file, concept and rationale nodes are included.)
- **23 thin communities (<3 nodes) omitted from report** — run `graphify query` to explore isolated nodes.

## Suggested Questions
_Questions this graph is uniquely positioned to answer:_

- **Why does `ProductAddedEvent` connect `Inbox Contracts and Idempotency Tests` to `PostgreSQL and EF Core Inbox Sessions`, `EF Core SaveChanges Interceptor Lifecycle`, `Outbox Constants and ULID Generation`, `Outbox Write and Processor Test Fixtures`, `RabbitMQ Publisher Configuration and Contracts`, `Writer Performance Contracts and ULIDs`, `RabbitMQ Channels and Publisher Internals`, `MessagePack Integration and Content Types`, `Background Worker Scheduling and Recovery`, `Npgsql Read Batch and Store Interfaces`, `EF Core Outbox Schema Migrations`, `MassTransit Inbox Consumption Tests`, `Durable Inbox End-to-End Tests`, `Dispatch Options, FIFO, and Poison Messages`, `Batched Inserts and EF Outbox Service`, `Performance Options and Provider Tests`, `Data Access and Pooled Row Benchmarks`, `EF Core Query and Insert Benchmarks`, `Message Type IDs and Serializer Utilities`, `Dispatch Data Source Durability Tests`, `Serialization Benchmarks and Pooled Insert Binding`, `Inbox Handler Failure and Deduplication Rollback`, `Single-Message Insert and Type ID Benchmarks`?**
  _High betweenness centrality (0.068) - this node is a cross-community bridge._
- **What connects `DbContext`, `Transaction`, `DbContext` to the rest of the system?**
  _379 weakly-connected nodes found - possible missing edges._
- **Should `Dispatch Contracts and Redis Inbox` be split into smaller, more focused modules?**
  _Cohesion score 0.09226594301221167 - nodes in this community are weakly interconnected._
- **Why does `Ulid` connect `Buffer, GUID, and String Pool Benchmarks` to `Core Outbox Package Dependencies`?**
  _High betweenness centrality (0.050) - this node is a cross-community bridge._
- **Should `PostgreSQL and EF Core Inbox Sessions` be split into smaller, more focused modules?**
  _Cohesion score 0.057692307692307696 - nodes in this community are weakly interconnected._
- **Why does `Princz.Outbox` connect `Core Outbox Package Dependencies` to `Solution and Sample Application Projects`, `Test Project and Testcontainers Dependencies`, `Benchmark Project Profiler Dependencies`, `Buffer, GUID, and String Pool Benchmarks`, `Comparison Suite Package Dependencies`, `Comparison Project and Target Frameworks`, `Codec and Tuning Project References`?**
  _High betweenness centrality (0.050) - this node is a cross-community bridge._
- **Should `EF Core SaveChanges Interceptor Lifecycle` be split into smaller, more focused modules?**
  _Cohesion score 0.07341269841269842 - nodes in this community are weakly interconnected._