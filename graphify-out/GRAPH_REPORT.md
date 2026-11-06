# Graph Report - Outbox  (2026-11-06)

## Corpus Check
- 284 files · ~213,252 words
- Verdict: corpus is large enough that graph structure adds value.
- Unclassified: 55 file(s) not represented in the graph (top: .log 37, .csv 9, (none) 5)

## Summary
- 2587 nodes · 8445 edges · 126 communities (97 shown, 29 thin omitted)
- Extraction: 90% EXTRACTED · 10% INFERRED · 0% AMBIGUOUS · INFERRED: 821 edges (avg confidence: 0.83)
- Token cost: 0 input · 0 output

## Graph Freshness
- Built from commit: `a155d9c1`
- Run `git rev-parse HEAD` and compare to check if the graph is stale.
- Run `graphify update .` after code changes (no API cost).

## Community Hubs (Navigation)
- CancellationToken
- IInboxProcessingSession
- EF Core SaveChanges Interceptor Lifecycle
- Princz.Outbox.Outbox.BackgroundService
- Serialization APIs and Benchmark Entry Points
- Outbox Logging and Worker Diagnostics
- Inbox Test Consumers and DI Fixtures
- microsoft_entityframeworkcore_infrastructure
- Incremental Claims and Npgsql Command Pools
- IInboxRepository
- Outbox Write and Processor Test Fixtures
- RabbitMQ Publisher Configuration and Contracts
- Fact
- Buffer, GUID, and String Pool Benchmarks
- Writer Performance Contracts and ULIDs
- PostgreSQL Batch Reads and Row Lock Ownership
- Dispatcher Contracts and Publisher Outages
- Read Batch Contracts and Incremental Readers
- PostgreSQL Tuning and Database Bridge
- DateTime
- RabbitMqOutboxPublisher
- Npgsql Units of Work and Writer Lifetime
- MessagePack Integration and Content Types
- Dispatcher Execution, Drain, and Metrics
- Wolverine Native Storage Adapter
- CommandPool Claiming and Store Tests
- Batch Save, Retry, and Timing Contracts
- Benchmark Comparator Unit Tests
- Sample Application Launch Profiles
- ValueTask
- Pooled Message Buffers and Memory Owners
- Core Outbox Package Dependencies
- Background Worker Scheduling and Recovery
- Codec Comparison and Broker Benchmark
- Serializer Comparison and MemoryPack
- Inbox Delivery Comparison
- Bring-Your-Own DbContext Transaction Tests
- Inbox and Outbox Entity Mapping
- System.Text.Json Serialization and Reentrancy
- Storage Comparison and Erickson Adapter
- Inbox Processing Comparison and EF Repository
- NpgsqlOutboxUnitOfWorkProvider
- List
- MassTransit Inbox Consumption Tests
- Dispatch Pipeline and Publish Concurrency
- Broker and Publisher Comparison Harness
- InboxIdempotencyTests
- Inbox Runtime and Database-Only Service
- Redis Inbox Registration and Service Tests
- Dispatch Options, FIFO, and Poison Messages
- MassTransit Storage Comparison Adapter
- GitHub Actions Test Workflow
- Unprocessed Message Queries and DTOs
- Retained Memory Comparison
- Crash Recovery Comparison
- InsertOutboxMessageBatch
- Performance Options and Provider Tests
- Princz.Outbox.CommandPool.Tests.csproj
- Dispatch Comparison Setup and Seed Data
- Producer Comparison Timing and Event Payload
- NativePrepareStore
- DataAccessModesBenchmark
- Outbox Entity Creation and DbContext Writes
- Task
- OutboxMessageBatch
- Princz and CommandPool Comparison Adapters
- Guid
- Message Type IDs and Serializer Utilities
- OutboxStoreContractTests
- BringYourOwnDbContext
- Erickson Comparison Database Schema
- Serialization Benchmark Order Payload
- ProductReplica
- ProductAddedEvent
- EF Core Outbox Foreign Key Index Conventions
- In-Memory Erickson Repository
- Dispatcher Allocation Test Doubles
- Slim Outbox Comparison Adapter
- Dead-Letter Store Queries
- IOutboxSerializer
- Npgsql Batch Command Pool Reset
- Comparison Suite Package Dependencies
- MessageTypeHelper.Add
- Worker Test Clock and Scheduled Timers
- Npgsql Array Write Buffer Pool
- EFCoreInboxRepository
- Benchmark CI Steps and Base Revision
- Benchmark CI Event Triggers
- Benchmark CI Jobs and Permissions
- Benchmark CI RabbitMQ Service
- CommandPool Store Retention Options
- InsertSingleOutboxMessage.cs
- Princz.Outbox.MessagePack.csproj
- Benchmark CI PostgreSQL Service
- Benchmark CI .NET Setup and Cache
- Solution and Sample Application Projects
- Test Project and Testcontainers Dependencies
- Dispatcher Publish Outcome States
- BlockingCompletionCache
- Outbox.DispatchComparison.csproj
- Benchmark CI Comparison Job
- Benchmark Project Profiler Dependencies
- Outbox.StreamingComparison.csproj
- Outbox and Inbox PostgreSQL Schema
- Benchmark Probe Event Payload
- Outbox Metrics Instruments
- Sample Weather Forecast Endpoint
- Outbox.Tuning.csproj
- Add Outbox Message Interface
- NpgsqlConnection
- CI Reset Script
- CI Runner Script
- Validation Runner Script
- GetUnprocessedMessagesService.AsyncEnumerable.cs
- Outbox.Buffers.csproj
- Outbox.ProducerComparison.csproj
- Outbox.Serialization.WriterReuse.csproj
- SyncProductConsumer.cs

## God Nodes (most connected - your core abstractions)
1. `NpgsqlOutboxStore` - 74 edges
2. `ProductAddedEvent` - 73 edges
3. `OutboxStoredMessage` - 64 edges
4. `OutboxOptions` - 62 edges
5. `Princz.Outbox.Outbox.BackgroundService` - 55 edges
6. `FirstMicroserviceDbContext` - 54 edges
7. `OutboxDispatcher` - 49 edges
8. `Princz.Outbox.Outbox.Database` - 49 edges
9. `OutboxMessageEntity` - 47 edges
10. `IOutboxSerializer` - 45 edges

## Surprising Connections (you probably didn't know these)
- `DataAccessModesBenchmark` --references--> `IOutboxDbService`  [EXTRACTED]
  Princz.Outbox.Benchmark/Benchmarks/Outbox/BackgroundService/DataAccessModesBenchmark.cs → Princz.Outbox/Outbox/Database/IOutboxDbService.cs
- `DataAccessModesBenchmark` --references--> `FirstMicroserviceDbContext`  [EXTRACTED]
  Princz.Outbox.Benchmark/Benchmarks/Outbox/BackgroundService/DataAccessModesBenchmark.cs → Princz.Outbox.Test/ExampleServices/FirstMicroservice/Entities/FirstMicroserviceDbContext.cs
- `DataAccessModesBenchmark` --references--> `Product`  [EXTRACTED]
  Princz.Outbox.Benchmark/Benchmarks/Outbox/BackgroundService/DataAccessModesBenchmark.cs → Princz.Outbox.Test/ExampleServices/FirstMicroservice/Entities/Product.cs
- `DataAccessModesBenchmark` --references--> `ProductAddedEvent`  [EXTRACTED]
  Princz.Outbox.Benchmark/Benchmarks/Outbox/BackgroundService/DataAccessModesBenchmark.cs → Princz.Outbox.Test/ExampleServices/IntegrationEvents/ProductAddedEvent.cs
- `QueryUnprocessedOutboxMessagesBenchmark` --references--> `IOutboxDbService`  [EXTRACTED]
  Princz.Outbox.Benchmark/Benchmarks/Outbox/BackgroundService/QueryUnprocessedOutboxMessagesBenchmark.cs → Princz.Outbox/Outbox/Database/IOutboxDbService.cs

## Import Cycles
- None detected.

## Communities (126 total, 29 thin omitted)

### Community 1 - "IInboxProcessingSession"
Cohesion: 0.15
Nodes (6): ProcessingSession, DbContext, Transaction, IInboxProcessingSession, DbContext, Transaction

### Community 2 - "EF Core SaveChanges Interceptor Lifecycle"
Cohesion: 0.09
Nodes (11): AmbientNode, ContextPendingMessages, Attempt, Pending, OutboxPendingMessage, OutboxSaveChangesInterceptor, PendingMessage, IsConsumed (+3 more)

### Community 3 - "Princz.Outbox.Outbox.BackgroundService"
Cohesion: 0.10
Nodes (12): Outbox.Comparisons, Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId, Princz.Outbox.Utils, Princz.Outbox.Outbox.Interface, Princz.Outbox.Outbox.UnitOfWork.Npgsql.Pooling, Princz.Outbox.Outbox.UnitOfWork.EFCore, Princz.Outbox.Outbox.UnitOfWork, Princz.Outbox.Serialization (+4 more)

### Community 4 - "Serialization APIs and Benchmark Entry Points"
Cohesion: 0.06
Nodes (14): PayloadJsonContext, ProbeJsonContext, RetainedSample, Princz.Outbox.Outbox.OutboxMessage, Princz.Outbox.CommandPool.Tests, Outbox.CodecComparison, Outbox.StreamingComparison, Princz.Outbox.Outbox.Storage (+6 more)

### Community 5 - "Outbox Logging and Worker Diagnostics"
Cohesion: 0.08
Nodes (7): ReceiveSignal, OutboxPublishDeferredException, ChannelSlot, DiagnosticLogger, ParallelTestHelper, OutboxLogger, OutboxThrowHelper

### Community 6 - "Inbox Test Consumers and DI Fixtures"
Cohesion: 0.10
Nodes (14): Princz.Outbox.Test.ExampleServices.IntegrationEvents, Princz.Outbox.Test.TestContainers, Princz.Outbox.Outbox.Database, Princz.Outbox.Test.TestUtils.Redis, Princz.Outbox.Test.ExampleServices.SecondMicroservice.Entities, Princz.Outbox.Inbox.Repository, Princz.Outbox.Outbox.Options, Princz.Outbox.Test.TestCases (+6 more)

### Community 8 - "Incremental Claims and Npgsql Command Pools"
Cohesion: 0.14
Nodes (12): IncrementalClaimReader, ActiveReaders, MetadataReadScopeMilliseconds, OutstandingPayloadBytes, PayloadReadScopeMilliseconds, PayloadRents, PayloadReturns, PeakPayloadBytes (+4 more)

### Community 9 - "IInboxRepository"
Cohesion: 0.12
Nodes (8): PrinczInboxConsumer, InboxConsumer, IInboxRepository, E2EInboxConsumer, InboxEndToEndTests, FailOnceInboxConsumer, FirstProductAddedInboxConsumer, SecondProductAddedInboxConsumer

### Community 10 - "Outbox Write and Processor Test Fixtures"
Cohesion: 0.14
Nodes (17): IOutboxDbService, FirstMicroserviceDbContext, Products, Product, Id, Name, LogProductAddedEventConsumer, OutboxDbServiceTests (+9 more)

### Community 11 - "RabbitMQ Publisher Configuration and Contracts"
Cohesion: 0.08
Nodes (17): Broker, Publisher, RabbitMqOutboxPublisherOptions, ChannelCount, ContentType, Exchange, RoutingKey, Serializer (+9 more)

### Community 12 - "Fact"
Cohesion: 0.21
Nodes (3): CancelFirstCommand, OutboxInterceptorLifecycleTests, OutboxRegistrationCompatibilityTests

### Community 13 - "Buffer, GUID, and String Pool Benchmarks"
Cohesion: 0.11
Nodes (6): ContentBufferBenchmarks, InlineContent, Ulid, GuidBenchmark, StringPoolBenchmark, N

### Community 14 - "Writer Performance Contracts and ULIDs"
Cohesion: 0.15
Nodes (8): CysharpUlidMessageIdGenerator, EFCoreOutboxUnitOfWorkProvider, FailTransactionStart, FixedIdGenerator, OutboxWriterPerformanceContractTests, RecordingNotifier, Calls, VisibleRows

### Community 15 - "PostgreSQL Batch Reads and Row Lock Ownership"
Cohesion: 0.24
Nodes (6): CountingPublisher, Published, GatedPublisher, InFlight, MaxInFlight, OutboxRowLockOwnershipTests

### Community 16 - "Dispatcher Contracts and Publisher Outages"
Cohesion: 0.16
Nodes (17): IOutboxPublisher, OutboxPublisherUnavailableException, IndependentOfMessage, NpgsqlOutboxStore, BlockingAfterFirstPublisher, Blocked, BlockingPublisher, Entered (+9 more)

### Community 18 - "Read Batch Contracts and Incremental Readers"
Cohesion: 0.10
Nodes (14): Batch, Messages, Batch, Messages, MemoryStore, IOutboxReadBatch, Messages, FakeOutboxReadBatch (+6 more)

### Community 19 - "PostgreSQL Tuning and Database Bridge"
Cohesion: 0.14
Nodes (9): Program, Observation, ProducerEvent, OutboxMessageId, Text, Program, SequenceIds, Evidence (+1 more)

### Community 20 - "DateTime"
Cohesion: 0.06
Nodes (24): main(), sha256(), compare(), is_ours(), is_reference(), load(), main(), name() (+16 more)

### Community 22 - "Npgsql Units of Work and Writer Lifetime"
Cohesion: 0.09
Nodes (20): IOutboxNotifier, EFCoreOutboxUnitOfWork, IOutboxUnitOfWork, INpgsqlOutboxUnitOfWork, Connection, Transaction, NpgsqlArrayOutboxUnitOfWork, CommitWithInsert (+12 more)

### Community 23 - "MessagePack Integration and Content Types"
Cohesion: 0.13
Nodes (10): IOutboxEvent, OutboxMessageId, Event, OutboxMessageId, Text, MessagePackOutboxTests, PlainEvent, Count (+2 more)

### Community 24 - "Dispatcher Execution, Drain, and Metrics"
Cohesion: 0.13
Nodes (15): OutboxDispatcher, PublishResult, Measured, Count, Total, OutboxDrainAndMetricsTests, Publisher, Fail (+7 more)

### Community 25 - "Wolverine Native Storage Adapter"
Cohesion: 0.07
Nodes (18): WolverineAdapter, Name, PayloadSelect, Store, Table, WolverineNativeAdapter, BrokerBoundary, HasCallerTransaction (+10 more)

### Community 26 - "CommandPool Claiming and Store Tests"
Cohesion: 0.19
Nodes (5): CommandPoolOutboxStore, RetainedConnectionCount, CommandPoolOutboxStoreTests, CommandPoolPostgres, ConnectionString

### Community 27 - "Batch Save, Retry, and Timing Contracts"
Cohesion: 0.19
Nodes (6): OutboxRetry, OutboxSavedOutcomes, NpgsqlOutboxReadBatch, Connection, Messages, Extensions

### Community 28 - "Benchmark Comparator Unit Tests"
Cohesion: 0.25
Nodes (3): CompareResultsTests, rows(), run_rows()

### Community 29 - "Sample Application Launch Profiles"
Cohesion: 0.07
Nodes (29): commandName, environmentVariables, launchBrowser, launchUrl, publishAllPorts, useSSL, ASPNETCORE_ENVIRONMENT, ASPNETCORE_HTTP_PORTS (+21 more)

### Community 31 - "Pooled Message Buffers and Memory Owners"
Cohesion: 0.10
Nodes (15): PooledOutboxMessageDto, Content, Id, PooledArrayContent, TypeId, PooledArray, Array, Empty (+7 more)

### Community 32 - "Core Outbox Package Dependencies"
Cohesion: 0.07
Nodes (28): Ben.Demystifier, ByteAether.Ulid, CommunityToolkit.Diagnostics, CommunityToolkit.HighPerformance, DotNext, DotNext.IO, DotNext.Threading, DotNext.Unsafe (+20 more)

### Community 33 - "Background Worker Scheduling and Recovery"
Cohesion: 0.15
Nodes (9): BatchProgress, OutboxBackgroundService, DiagnosticLoggerProvider, ObservedStore, Idle, OutagePublisher, Calls, OutboxWorkerRegressionTests (+1 more)

### Community 34 - "Codec Comparison and Broker Benchmark"
Cohesion: 0.10
Nodes (20): Codec, ContentType, EventPayload, Id, Number, Text, ICodec, ContentType (+12 more)

### Community 36 - "Serializer Comparison and MemoryPack"
Cohesion: 0.12
Nodes (9): Codec, Brotli, ZLib, CompressingSerializer, Footprint, MessagePackOutboxSerializer, Sample, SerializationComparison (+1 more)

### Community 37 - "Inbox Delivery Comparison"
Cohesion: 0.10
Nodes (5): InboxComparison, MassTransitInboxConsumer, StaticOptionsMonitor, CurrentValue, StrongBox

### Community 38 - "Bring-Your-Own DbContext Transaction Tests"
Cohesion: 0.18
Nodes (10): ByoContextWithOwnForeignKey, Children, InboxMessages, OutboxMessages, OutboxMessageTypes, Parents, ConsumerChild, Id (+2 more)

### Community 39 - "Inbox and Outbox Entity Mapping"
Cohesion: 0.11
Nodes (17): InboxMessageConfiguration, InboxMessageEntity, ConsumerType, MessageId, ProcessedOnUtc, ModelBuilderExtensions, IOutboxDbContext, InboxMessages (+9 more)

### Community 40 - "System.Text.Json Serialization and Reentrancy"
Cohesion: 0.12
Nodes (7): ParkingBuffer, SystemTextJsonOutboxSerializer, WriterPolicy, CallbackConverter, Message, SystemTextJsonWriterReuseTests, ThrowingBuffer

### Community 41 - "Storage Comparison and Erickson Adapter"
Cohesion: 0.15
Nodes (7): EricksonAdapter, Name, PayloadSelect, Table, Program, ConnectionString, Sample

### Community 42 - "Inbox Processing Comparison and EF Repository"
Cohesion: 0.17
Nodes (6): EmptyServiceProvider, LaneRecorder, NoopBrokerPublisher, BrokerSystemName, NoopPublisher, ProcessComparison

### Community 43 - "NpgsqlOutboxUnitOfWorkProvider"
Cohesion: 0.12
Nodes (13): ArrayCommitPrototype, Unit, Connection, Transaction, ServiceCollectionExtensions, IOutboxMessageIdGenerator, NpgsqlOutboxUnitOfWorkProvider, OutboxWriterMode (+5 more)

### Community 44 - "List"
Cohesion: 0.15
Nodes (7): ClaimSlot, CompleteSlot, RenewSlot, RetrySlot, CompletionIdsPolicy, RecordingPublisher, PublishedOutboxMessageIds

### Community 45 - "MassTransit Inbox Consumption Tests"
Cohesion: 0.35
Nodes (3): InboxProcessingTests, SessionConsumer, TestConsumer

### Community 46 - "Dispatch Pipeline and Publish Concurrency"
Cohesion: 0.15
Nodes (4): OutboxDispatchResult, OutboxDrainResult, OutboxPipeline, OutboxPublishConcurrency

### Community 48 - "InboxIdempotencyTests"
Cohesion: 0.08
Nodes (10): CountingInboxConsumer, FailOnceInboxConsumerDefinition, InboxIdempotencyTests, DuplicateDetectionListener, Count, InboxDurableTestBase, TestDbContextFactory, InboxTestBase (+2 more)

### Community 49 - "Inbox Runtime and Database-Only Service"
Cohesion: 0.08
Nodes (5): Princz.Outbox.Logging, Princz.Outbox.Inbox, Princz.Outbox.Inbox.Repository.EFCore, Princz.Outbox.Inbox.Repository.Npgsql, OutboxProcessorConfig

### Community 50 - "Redis Inbox Registration and Service Tests"
Cohesion: 0.17
Nodes (8): DatabaseOnlyInboxService, IInboxRedisClient, IInboxService, InboxRedisClient, InboxService, RedLockFactoryHelper, ServiceCollectionExtensions, InboxServiceTests

### Community 51 - "Dispatch Options, FIFO, and Poison Messages"
Cohesion: 0.11
Nodes (16): MassTransitOutboxPublisher, OutboxNotifier, OutboxOptions, BatchReadTimeout, CommitWithInsert, ConcurrentBatches, FailedRetentionDuration, InboxRetentionDuration (+8 more)

### Community 52 - "MassTransit Storage Comparison Adapter"
Cohesion: 0.15
Nodes (7): MassTransitAdapter, Name, PayloadSelect, PendingCountSql, Table, MassTransitContext, ReplicaRead

### Community 53 - "GitHub Actions Test Workflow"
Cohesion: 0.09
Nodes (21): jobs, tests, name, on, pull_request, push, permissions, contents (+13 more)

### Community 54 - "Unprocessed Message Queries and DTOs"
Cohesion: 0.11
Nodes (12): DesignTimeOutboxDbContextFactory, OutboxDbContext, InboxMessages, OutboxMessages, OutboxMessageTypes, OutboxDbMethods, GetUnprocessedMessagesService, OutboxMessageDto (+4 more)

### Community 55 - "Retained Memory Comparison"
Cohesion: 0.11
Nodes (13): BrokerComparison, AmqpUri, Adapter, BrokerBoundary, Db, HasCallerTransaction, Name, PayloadSelect (+5 more)

### Community 56 - "Crash Recovery Comparison"
Cohesion: 0.21
Nodes (6): CrashComparison, RecordingPublisher, RecordingStore, Count, RoundResult, RoundResult

### Community 57 - "InsertOutboxMessageBatch"
Cohesion: 0.15
Nodes (5): InsertOutboxMessageBatch, BatchSize, EventsList, TestIndex, TotalItems

### Community 58 - "Performance Options and Provider Tests"
Cohesion: 0.27
Nodes (6): IOutboxUnitOfWorkProvider, InterruptedPublisher, OutboxPerformanceOptionsTests, Publisher, Ids, BrokerOutageTests

### Community 59 - "Princz.Outbox.CommandPool.Tests.csproj"
Cohesion: 0.17
Nodes (9): net10.0, NpgsqlCommandPool ($(CommandPoolVersion)), Microsoft.NET.Sdk, net10.0, Microsoft.NET.Test.Sdk (18.0.1), Testcontainers.PostgreSql (4.9.0), xunit (2.9.3), xunit.runner.visualstudio (3.1.5) (+1 more)

### Community 60 - "Dispatch Comparison Setup and Seed Data"
Cohesion: 0.19
Nodes (7): ComparisonProgram, Observation, Payload, Id, Number, Text, IOutboxStore

### Community 61 - "Producer Comparison Timing and Event Payload"
Cohesion: 0.17
Nodes (8): Configuration, Event, OutboxMessageId, Text, Program, ConnectionString, QueueCleanup, Result

### Community 63 - "DataAccessModesBenchmark"
Cohesion: 0.07
Nodes (16): DataAccessModesBenchmark, BatchSize, EntitiesList, EventsList, TotalItems, QueryUnprocessedOutboxMessagesBenchmark, BatchSize, EntitiesList (+8 more)

### Community 64 - "Outbox Entity Creation and DbContext Writes"
Cohesion: 0.13
Nodes (13): OutboxMessageEntity, Content, Error, FailedPermanentlyOnUtc, Id, LeasedUntil, LockedBy, NextRetryAt (+5 more)

### Community 65 - "Task"
Cohesion: 0.08
Nodes (19): OutboxDispatchDataSourceTests, RecordingPublisher, Ids, OutboxStorageRegressionTests, RabbitMqPublisherFixture, ConnectionString, CombinedDbRedisFixture, RedisConnectionString (+11 more)

### Community 67 - "Princz and CommandPool Comparison Adapters"
Cohesion: 0.13
Nodes (9): CommandPoolAdapter, Name, PayloadSelect, Table, PrinczAdapter, Name, PayloadSelect, PendingCountSql (+1 more)

### Community 68 - "Guid"
Cohesion: 0.11
Nodes (8): InsertSlot, RecordingIds, OutboxDbContextModelSnapshot, PooledOutboxMessageStructDto, Content, Id, TypeId, OutboxContentMetadata

### Community 72 - "BringYourOwnDbContext"
Cohesion: 0.25
Nodes (7): BringYourOwnDbContext, InboxMessages, OutboxMessages, OutboxMessageTypes, BringYourOwnDbContextTests, ConsumerParent, Id

### Community 73 - "Erickson Comparison Database Schema"
Cohesion: 0.24
Nodes (13): erickson.dead_letters, erickson.idempotency, erickson.messages, erickson.messages_default, erickson.notify_new_message(), outbox_idempotency_purge_idx, outbox_messages_correlation_idx, outbox_messages_created_at_idx (+5 more)

### Community 74 - "Serialization Benchmark Order Payload"
Cohesion: 0.14
Nodes (14): OrderLine, Name, Quantity, Sku, UnitPrice, OrderPlaced, Currency, CustomerId (+6 more)

### Community 75 - "ProductReplica"
Cohesion: 0.25
Nodes (7): TestEntityCreatedEventInboxConsumer, ProductReplica, Id, Name, OriginalEntityId, SecondMicroserviceDbContext, ReplicaProducts

### Community 76 - "ProductAddedEvent"
Cohesion: 0.10
Nodes (12): InsertSingleOutboxMessage, EventsList, TotalItems, SerailizeOutboxMessageBenchmark, EventsList, TotalItems, ProductAddedEvent, CreationDate (+4 more)

### Community 79 - "Dispatcher Allocation Test Doubles"
Cohesion: 0.33
Nodes (6): OutboxPublishInterruptedException, DelegatePublisher, MemoryStore, Batches, Messages, OutboxDispatcherAllocationTests

### Community 80 - "Slim Outbox Comparison Adapter"
Cohesion: 0.18
Nodes (5): SlimAdapter, Name, PayloadSelect, PendingCountSql, Table

### Community 81 - "Dead-Letter Store Queries"
Cohesion: 0.22
Nodes (3): OutboxDeadLetter, ConnectionLease, Connection

### Community 82 - "IOutboxSerializer"
Cohesion: 0.14
Nodes (7): Row, MessagePackOutboxSerializer, Magic, WriteOptions, MessagePackOutboxServiceCollectionExtensions, IOutboxSerializer, MemoryPackOutboxSerializer

### Community 83 - "Npgsql Batch Command Pool Reset"
Cohesion: 0.29
Nodes (4): NpgsqlBatchCommandPoolingPolicy, TrackingCommandPool, Gets, Returns

### Community 84 - "Comparison Suite Package Dependencies"
Cohesion: 0.17
Nodes (11): net10.0, MemoryPack (1.21.4), MessagePack (3.1.12), NpgsqlCommandPool ($(CommandPoolVersion)), Microsoft.NET.Sdk, EricksonLopez.Outbox.Storage.PostgreSql (3.0.0), MassTransit.EntityFrameworkCore (8.5.7), Npgsql.EntityFrameworkCore.PostgreSQL (10.0.2) (+3 more)

### Community 86 - "Worker Test Clock and Scheduled Timers"
Cohesion: 0.24
Nodes (3): ScheduledTimer, DueTime, Period

### Community 87 - "Npgsql Array Write Buffer Pool"
Cohesion: 0.17
Nodes (9): IOutboxMessage, Content, Id, TypeId, NpgsqlArrayWriteBuffer, CanRetain, Command, Count (+1 more)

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

### Community 94 - "InsertSingleOutboxMessage.cs"
Cohesion: 0.08
Nodes (7): Princz.Outbox.Benchmark.Benchmarks.Outbox.OutboxMessageDbService, Princz.Outbox.Benchmark.Utils, Princz.Outbox.Benchmark.Benchmarks.Outbox.Serializer, Princz.Outbox.Benchmark.Benchmarks.Utils, Princz.Outbox.Benchmark, Program, OutboxErrorText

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
Cohesion: 0.22
Nodes (9): Testcontainers.RabbitMq, Testcontainers.Redis, Princz.Outbox.Test, net10.0, Microsoft.NET.Test.Sdk, Testcontainers.PostgreSql, xunit, xunit.runner.visualstudio (+1 more)

### Community 100 - "Dispatcher Publish Outcome States"
Cohesion: 0.29
Nodes (7): PublishState, Failed, Interrupted, Outage, Published, Unavailable, Unfinished

### Community 101 - "BlockingCompletionCache"
Cohesion: 0.33
Nodes (3): BlockingCompletionCache, MarkEntered, ReleaseMark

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

### Community 106 - "Outbox and Inbox PostgreSQL Schema"
Cohesion: 0.40
Nodes (4): "__EFMigrationsHistory", outbox.inbox_messages, outbox.outbox_message_types, outbox.outbox_messages

### Community 107 - "Benchmark Probe Event Payload"
Cohesion: 0.50
Nodes (4): ProbeEvent, Id, Number, Text

### Community 110 - "Outbox.Tuning.csproj"
Cohesion: 0.40
Nodes (4): net10.0, MemoryPack, Npgsql, Microsoft.NET.Sdk

### Community 112 - "NpgsqlConnection"
Cohesion: 0.20
Nodes (6): NpgsqlInboxRepository, ProcessingSession, DbContext, Transaction, RepositoryLease, Repository

### Community 121 - "Outbox.Buffers.csproj"
Cohesion: 0.50
Nodes (3): net10.0, BenchmarkDotNet (0.15.8), Microsoft.NET.Sdk

### Community 122 - "Outbox.ProducerComparison.csproj"
Cohesion: 0.50
Nodes (3): net10.0, Npgsql, Microsoft.NET.Sdk

### Community 123 - "Outbox.Serialization.WriterReuse.csproj"
Cohesion: 0.50
Nodes (3): net10.0, Microsoft.Extensions.ObjectPool, Microsoft.NET.Sdk

## Knowledge Gaps
- **406 isolated node(s):** `TotalItems`, `BatchSize`, `EntitiesList`, `EventsList`, `TotalItems` (+401 more)
  These have ≤1 connection - possible missing edges. (Counts symbols only; 696 node(s) total have ≤1 connection when file, concept and rationale nodes are included.)
- **29 thin communities (<3 nodes) omitted from report** — run `graphify query` to explore isolated nodes.

## Suggested Questions
_Questions this graph is uniquely positioned to answer:_

- **Why does `Ulid` connect `Buffer, GUID, and String Pool Benchmarks` to `Core Outbox Package Dependencies`?**
  _High betweenness centrality (0.059) - this node is a cross-community bridge._
- **What connects `TotalItems`, `BatchSize`, `EntitiesList` to the rest of the system?**
  _406 weakly-connected nodes found - possible missing edges._
- **Should `IInboxProcessingSession` be split into smaller, more focused modules?**
  _Cohesion score 0.14705882352941177 - nodes in this community are weakly interconnected._
- **Why does `ProductAddedEvent` connect `ProductAddedEvent` to `IInboxProcessingSession`, `Outbox Logging and Worker Diagnostics`, `IInboxRepository`, `Outbox Write and Processor Test Fixtures`, `RabbitMQ Publisher Configuration and Contracts`, `Fact`, `Writer Performance Contracts and ULIDs`, `DateTime`, `Npgsql Units of Work and Writer Lifetime`, `MessagePack Integration and Content Types`, `Background Worker Scheduling and Recovery`, `MassTransit Inbox Consumption Tests`, `InboxIdempotencyTests`, `InsertOutboxMessageBatch`, `Performance Options and Provider Tests`, `DataAccessModesBenchmark`, `Task`, `Guid`, `Message Type IDs and Serializer Utilities`, `ProductReplica`, `InsertSingleOutboxMessage.cs`?**
  _High betweenness centrality (0.055) - this node is a cross-community bridge._
- **Should `EF Core SaveChanges Interceptor Lifecycle` be split into smaller, more focused modules?**
  _Cohesion score 0.09487179487179487 - nodes in this community are weakly interconnected._
- **Why does `OutboxMessageEntity` connect `Outbox Entity Creation and DbContext Writes` to `EF Core SaveChanges Interceptor Lifecycle`, `Inbox Test Consumers and DI Fixtures`, `Outbox Write and Processor Test Fixtures`, `RabbitMQ Publisher Configuration and Contracts`, `Fact`, `Writer Performance Contracts and ULIDs`, `PostgreSQL Batch Reads and Row Lock Ownership`, `Dispatcher Contracts and Publisher Outages`, `DateTime`, `Npgsql Units of Work and Writer Lifetime`, `CommandPool Claiming and Store Tests`, `Background Worker Scheduling and Recovery`, `Bring-Your-Own DbContext Transaction Tests`, `Inbox and Outbox Entity Mapping`, `Unprocessed Message Queries and DTOs`, `Performance Options and Provider Tests`, `Task`, `Guid`, `OutboxStoreContractTests`, `BringYourOwnDbContext`?**
  _High betweenness centrality (0.032) - this node is a cross-community bridge._
- **Should `Princz.Outbox.Outbox.BackgroundService` be split into smaller, more focused modules?**
  _Cohesion score 0.1013116236996834 - nodes in this community are weakly interconnected._