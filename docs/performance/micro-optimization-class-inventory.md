# Class-to-struct inventory

Companion to [the micro-optimization audit](micro-optimization-audit.md). This inventory covers tracked C# class and record-class declarations at baseline 74d5d20, including nested classes, tracked EF migrations, tests, samples and benchmarks. Each partial declaration is listed at its own source location. Source locations use the audited checkout and may shift as files change.

Production recommendations are explained with code and lifetime constraints in the audit. Outside production, value-shaped DTOs are candidates only where nullability, the workload and any serialization contract permit. Interface-only consumption, shared ownership, inheritance and stateful lifetimes generally erase or reverse the allocation gain of a mechanical conversion.

736 declarations were reviewed. 79 entries are flagged as applied, potential conversions, or partial conversions.

## benchmarks

| Type | Declaration | Decision |
|---|---|---|
| `Options` | `benchmarks/Experiments/e1-retry-index/Program.cs:24` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Arm` | `benchmarks/Experiments/e1-retry-index/Program.cs:27` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Plan` | `benchmarks/Experiments/e1-retry-index/Program.cs:32` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `TrialResult` | `benchmarks/Experiments/e1-retry-index/Program.cs:35` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Program` | `benchmarks/Experiments/e1-retry-index/Program.cs:90` | Keep · static utility |
| `Program.WorkerStats` | `benchmarks/Experiments/e1-retry-index/Program.cs:593` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Event` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:47` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Trickle` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:52` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `IdleBurst` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:53` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `KillBurst` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:54` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `RestartBurst` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:55` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Settings` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:57` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `PhaseResult` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:63` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `ChildResult` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:65` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:67` | Keep · static utility |
| `Program.Phase` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:621` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Program.Rec` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:662` | Keep · static utility |
| `Program.TimedStore` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:690` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Program.TimedBatch` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:716` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Program.WarningCounter` | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs:741` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Arm` | `benchmarks/Experiments/e12-split-layout/Arms.cs:10` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Cell` | `benchmarks/Experiments/e12-split-layout/Arms.cs:22` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Arms` | `benchmarks/Experiments/e12-split-layout/Arms.cs:29` | Keep · static utility |
| `E12Message` | `benchmarks/Experiments/e12-split-layout/Probes.cs:17` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `RawSerializer` | `benchmarks/Experiments/e12-split-layout/Probes.cs:24` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Payloads` | `benchmarks/Experiments/e12-split-layout/Probes.cs:42` | Keep · static utility |
| `Ledger` | `benchmarks/Experiments/e12-split-layout/Probes.cs:95` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `FakePublisher` | `benchmarks/Experiments/e12-split-layout/Probes.cs:112` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `FakePublisher.InjectedFailure` | `benchmarks/Experiments/e12-split-layout/Probes.cs:122` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Rec` | `benchmarks/Experiments/e12-split-layout/Probes.cs:128` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `TimedStore` | `benchmarks/Experiments/e12-split-layout/Probes.cs:165` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `TimedStore.TimedBatch` | `benchmarks/Experiments/e12-split-layout/Probes.cs:196` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `LogCounter` | `benchmarks/Experiments/e12-split-layout/Probes.cs:221` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Producer` | `benchmarks/Experiments/e12-split-layout/Probes.cs:242` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `HarnessSql` | `benchmarks/Experiments/e12-split-layout/Probes.cs:302` | Keep · static utility |
| `Settings` | `benchmarks/Experiments/e12-split-layout/Program.cs:33` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `RunResult` | `benchmarks/Experiments/e12-split-layout/Program.cs:40` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Experiments/e12-split-layout/Program.cs:46` | Keep · static utility |
| `Results` | `benchmarks/Experiments/e12-split-layout/Results.cs:9` | Keep · static utility |
| `Results.Data` | `benchmarks/Experiments/e12-split-layout/Results.cs:26` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Event` | `benchmarks/Experiments/e13-notify-commit-lock/Program.cs:26` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Run` | `benchmarks/Experiments/e13-notify-commit-lock/Program.cs:32` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Experiments/e13-notify-commit-lock/Program.cs:35` | Keep · static utility |
| `Line` | `benchmarks/Experiments/e14-payload-storage/Program.cs:28` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Event` | `benchmarks/Experiments/e14-payload-storage/Program.cs:37` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `NoopPublisher` | `benchmarks/Experiments/e14-payload-storage/Program.cs:44` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Run` | `benchmarks/Experiments/e14-payload-storage/Program.cs:49` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Experiments/e14-payload-storage/Program.cs:52` | Keep · static utility |
| `Event` | `benchmarks/Experiments/e15-pipeline-allocations/Program.cs:28` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `NoopPublisher` | `benchmarks/Experiments/e15-pipeline-allocations/Program.cs:34` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Program` | `benchmarks/Experiments/e15-pipeline-allocations/Program.cs:39` | Keep · static utility |
| `NoopOwner` | `benchmarks/Experiments/e16-body-owner/Program.cs:18` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Sample` | `benchmarks/Experiments/e16-body-owner/Program.cs:25` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Experiments/e16-body-owner/Program.cs:28` | Keep · static utility |
| `Sample` | `benchmarks/Experiments/e17-kafka-clients/Program.cs:28` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Experiments/e17-kafka-clients/Program.cs:31` | Keep · static utility |
| `Event` | `benchmarks/Experiments/e2-broker-stall/Program.cs:31` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Settings` | `benchmarks/Experiments/e2-broker-stall/Program.cs:37` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Series` | `benchmarks/Experiments/e2-broker-stall/Program.cs:48` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `DbSample` | `benchmarks/Experiments/e2-broker-stall/Program.cs:56` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `RunSummary` | `benchmarks/Experiments/e2-broker-stall/Program.cs:59` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Experiments/e2-broker-stall/Program.cs:61` | Keep · static utility |
| `Settings` | `benchmarks/Experiments/e3-parallelism/Program.cs:34` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `ChildResult` | `benchmarks/Experiments/e3-parallelism/Program.cs:36` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Row` | `benchmarks/Experiments/e3-parallelism/Program.cs:41` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Experiments/e3-parallelism/Program.cs:43` | Keep · static utility |
| `Program.Phase` | `benchmarks/Experiments/e3-parallelism/Program.cs:306` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Program.TimedPublisher` | `benchmarks/Experiments/e3-parallelism/Program.cs:335` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ExperimentStore` | `benchmarks/Experiments/e4-delete-on-complete/ExperimentStore.cs:17` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ExperimentStore.Batch` | `benchmarks/Experiments/e4-delete-on-complete/ExperimentStore.cs:104` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Event` | `benchmarks/Experiments/e4-delete-on-complete/Program.cs:32` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Sample` | `benchmarks/Experiments/e4-delete-on-complete/Program.cs:40` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `CleanupCycle` | `benchmarks/Experiments/e4-delete-on-complete/Program.cs:43` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `RunResult` | `benchmarks/Experiments/e4-delete-on-complete/Program.cs:45` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Experiments/e4-delete-on-complete/Program.cs:54` | Keep · static utility |
| `Event` | `benchmarks/Experiments/e5-autovacuum/Program.cs:24` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `NullPublisher` | `benchmarks/Experiments/e5-autovacuum/Program.cs:31` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Settings` | `benchmarks/Experiments/e5-autovacuum/Program.cs:36` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Window` | `benchmarks/Experiments/e5-autovacuum/Program.cs:51` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `PlanSample` | `benchmarks/Experiments/e5-autovacuum/Program.cs:55` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `RunSummary` | `benchmarks/Experiments/e5-autovacuum/Program.cs:57` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Experiments/e5-autovacuum/Program.cs:63` | Keep · static utility |
| `Event` | `benchmarks/Experiments/e6-open-loop-latency/Program.cs:23` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Pct` | `benchmarks/Experiments/e6-open-loop-latency/Program.cs:32` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `ChildSummary` | `benchmarks/Experiments/e6-open-loop-latency/Program.cs:34` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Experiments/e6-open-loop-latency/Program.cs:39` | Keep · static utility |
| `Event` | `benchmarks/Experiments/e7-listen-notify/Program.cs:26` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `RunResult` | `benchmarks/Experiments/e7-listen-notify/Program.cs:32` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Experiments/e7-listen-notify/Program.cs:35` | Keep · static utility |
| `Settings` | `benchmarks/Experiments/e8-large-payload-alloc/Program.cs:45` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `WaveRow` | `benchmarks/Experiments/e8-large-payload-alloc/Program.cs:65` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `TickRow` | `benchmarks/Experiments/e8-large-payload-alloc/Program.cs:66` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `PoolRow` | `benchmarks/Experiments/e8-large-payload-alloc/Program.cs:67` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `ChildResult` | `benchmarks/Experiments/e8-large-payload-alloc/Program.cs:68` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Process_` | `benchmarks/Experiments/e8-large-payload-alloc/Program.cs:70` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Experiments/e8-large-payload-alloc/Program.cs:77` | Keep · static utility |
| `Child` | `benchmarks/Experiments/e8-large-payload-alloc/Program.cs:185` | Keep · static utility |
| `NoopPublisher` | `benchmarks/Experiments/e8-large-payload-alloc/Program.cs:342` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `RetainedSlabReader` | `benchmarks/Experiments/e8-large-payload-alloc/Program.cs:353` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `AllocationListener` | `benchmarks/Experiments/e8-large-payload-alloc/Program.cs:400` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Probe` | `benchmarks/Experiments/e8-large-payload-alloc/Program.cs:436` | Keep · static utility |
| `Report` | `benchmarks/Experiments/e8-large-payload-alloc/Program.cs:502` | Keep · static utility |
| `Options` | `benchmarks/Experiments/e9-include-split-size/Program.cs:35` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `IndexArm` | `benchmarks/Experiments/e9-include-split-size/Program.cs:38` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Plan` | `benchmarks/Experiments/e9-include-split-size/Program.cs:40` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Explained` | `benchmarks/Experiments/e9-include-split-size/Program.cs:43` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `WalMark` | `benchmarks/Experiments/e9-include-split-size/Program.cs:46` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Wal` | `benchmarks/Experiments/e9-include-split-size/Program.cs:53` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `TrialA` | `benchmarks/Experiments/e9-include-split-size/Program.cs:56` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `TrialB` | `benchmarks/Experiments/e9-include-split-size/Program.cs:89` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Program` | `benchmarks/Experiments/e9-include-split-size/Program.cs:136` | Keep · static utility |
| `Program.WorkerStats` | `benchmarks/Experiments/e9-include-split-size/Program.cs:961` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `OrderPlaced` | `benchmarks/Experiments/e9-include-split-size/Program.cs:1388` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `OrderLine` | `benchmarks/Experiments/e9-include-split-size/Program.cs:1442` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `PgDiagnostics` | `benchmarks/Experiments/Shared/PgDiagnostics.cs:11` | Keep · static utility |
| `PgDiagnostics.ActivitySummary` | `benchmarks/Experiments/Shared/PgDiagnostics.cs:396` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `PgDiagnostics.ActivitySampler` | `benchmarks/Experiments/Shared/PgDiagnostics.cs:410` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `OrderPlaced` | `benchmarks/Experiments/Shared/SyntheticOrderEvent.cs:13` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `OrderStatusChanged` | `benchmarks/Experiments/Shared/SyntheticOrderEvent.cs:35` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Address` | `benchmarks/Experiments/Shared/SyntheticOrderEvent.cs:48` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `OrderLine` | `benchmarks/Experiments/Shared/SyntheticOrderEvent.cs:60` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `OrderTotals` | `benchmarks/Experiments/Shared/SyntheticOrderEvent.cs:76` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `OrderMetadata` | `benchmarks/Experiments/Shared/SyntheticOrderEvent.cs:86` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `SyntheticOrders` | `benchmarks/Experiments/Shared/SyntheticOrderEvent.cs:96` | Keep · static utility |
| `ContentBufferBenchmarks` | `benchmarks/Outbox.Buffers/Program.cs:11` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `ContentBufferBenchmarks.InlineOwner` | `benchmarks/Outbox.Buffers/Program.cs:15` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `Program` | `benchmarks/Outbox.CodecComparison/Program.cs:21` | Keep · static utility |
| `Program.Codec<T>` | `benchmarks/Outbox.CodecComparison/Program.cs:244` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Program.ReusableWriter` | `benchmarks/Outbox.CodecComparison/Program.cs:252` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `EventPayload` | `benchmarks/Outbox.CodecComparison/Program.cs:277` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `PlainPayload` | `benchmarks/Outbox.CodecComparison/Program.cs:283` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `PayloadJsonContext` | `benchmarks/Outbox.CodecComparison/Program.cs:292` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `BrokerComparison` | `benchmarks/Outbox.Comparisons/BrokerComparison.cs:19` | Keep · static utility |
| `ExpectedData` | `benchmarks/Outbox.Comparisons/BrokerComparison.cs:195` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `CapAdapter` | `benchmarks/Outbox.Comparisons/CapAdapter.cs:15` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Program` | `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:33` | Keep · static utility |
| `Program.Sample` | `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:149` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `ComparisonMessage` | `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:152` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Adapter` | `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:158` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `PrinczAdapter` | `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:196` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `EricksonAdapter` | `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:277` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `SlimAdapter` | `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:309` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `WolverineAdapter` | `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:356` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `MassTransitAdapter` | `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:394` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `MassTransitAdapter.ReplicaRead` | `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:421` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `MassTransitContext` | `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:449` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `CrashComparison` | `benchmarks/Outbox.Comparisons/CrashComparison.cs:13` | Keep · static utility |
| `CrashComparison.RoundResult` | `benchmarks/Outbox.Comparisons/CrashComparison.cs:181` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `CrashComparison.RecordingIds` | `benchmarks/Outbox.Comparisons/CrashComparison.cs:184` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `CrashComparison.RecordingPublisher` | `benchmarks/Outbox.Comparisons/CrashComparison.cs:193` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `CrashComparison.RecordingStore` | `benchmarks/Outbox.Comparisons/CrashComparison.cs:199` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `CrashComparison.RecordingStore.Batch` | `benchmarks/Outbox.Comparisons/CrashComparison.cs:210` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `LaneRecorder` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:34` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `StorageComparison` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:56` | Keep · static utility |
| `ProcessComparison` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:128` | Keep · static utility |
| `ProcessComparison.NoopPublisher` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:241` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ProcessComparison.MemoryStore` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:247` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ProcessComparison.MemoryStore.Batch` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:256` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ProcessComparison.EmptyServiceProvider` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:265` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ProcessComparison.NoopBrokerPublisher` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:270` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ProcessComparison.MemoryOutboxRepository` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:276` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `InboxComparison` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:292` | Keep · static utility |
| `InboxComparison.StaticOptionsMonitor<T>` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:421` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `InboxComparison.StrongBox` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:428` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `InboxComparison.ReceiveSignal` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:430` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `InboxComparison.PrinczInboxConsumer` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:446` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `InboxComparison.MassTransitInboxConsumer` | `benchmarks/Outbox.Comparisons/OperationComparisons.cs:452` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `PublisherComparison` | `benchmarks/Outbox.Comparisons/PublisherComparison.cs:19` | Keep · static utility |
| `RetainedMemoryComparison` | `benchmarks/Outbox.Comparisons/RetainedMemoryComparison.cs:9` | Keep · static utility |
| `RetainedMemoryComparison.MemorySnapshot` | `benchmarks/Outbox.Comparisons/RetainedMemoryComparison.cs:55` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `OrderLine` | `benchmarks/Outbox.Comparisons/SerializationComparison.cs:21` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `OrderPlaced` | `benchmarks/Outbox.Comparisons/SerializationComparison.cs:31` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `SerializationComparison` | `benchmarks/Outbox.Comparisons/SerializationComparison.cs:44` | Keep · static utility |
| `SerializationComparison.Row` | `benchmarks/Outbox.Comparisons/SerializationComparison.cs:50` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `SerializationComparison.Sample` | `benchmarks/Outbox.Comparisons/SerializationComparison.cs:52` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `SerializationComparison.Footprint` | `benchmarks/Outbox.Comparisons/SerializationComparison.cs:53` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `SerializationComparison.MessagePackOutboxSerializer` | `benchmarks/Outbox.Comparisons/SerializationComparison.cs:199` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `SerializationComparison.CompressingSerializer` | `benchmarks/Outbox.Comparisons/SerializationComparison.cs:212` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `KafkaEndpoint` | `benchmarks/Outbox.Comparisons/TransportEndpoints.cs:30` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `NatsEndpoint` | `benchmarks/Outbox.Comparisons/TransportEndpoints.cs:97` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `WolverineNativeAdapter` | `benchmarks/Outbox.Comparisons/WolverineNativeAdapter.cs:36` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `DispatchBenchmarks` | `benchmarks/Outbox.Gates/DispatchBenchmarks.cs:19` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `DispatchBenchmarks.CompletedPublisher` | `benchmarks/Outbox.Gates/DispatchBenchmarks.cs:51` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `DispatchBenchmarks.YieldingPublisher` | `benchmarks/Outbox.Gates/DispatchBenchmarks.cs:56` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `DispatchBenchmarks.MemoryStore` | `benchmarks/Outbox.Gates/DispatchBenchmarks.cs:66` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `DispatchBenchmarks.MemoryStore.Batch` | `benchmarks/Outbox.Gates/DispatchBenchmarks.cs:74` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `Program` | `benchmarks/Outbox.Gates/Program.cs:10` | Keep · static utility |
| `Bench` | `benchmarks/Outbox.PayloadCodecs/Benchmarks.cs:8` | Keep · static utility |
| `SerializerBenchmarks` | `benchmarks/Outbox.PayloadCodecs/Benchmarks.cs:15` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `CompressorBenchmarks` | `benchmarks/Outbox.PayloadCodecs/Benchmarks.cs:60` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `Data` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:19` | Keep · static utility |
| `PayloadSerializer` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:50` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `StjSerializer` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:77` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `MsgPackSerializer` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:94` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `MemPackSerializer` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:107` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `MemPackBrotliSerializer` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:121` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Serializers` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:141` | Keep · static utility |
| `Compressor` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:205` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `SnappyCompressor` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:229` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `K4osLz4Compressor` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:236` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `NativeLz4BlockCompressor` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:251` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ZstdSharpCompressor` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:266` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `NativeZstdCompressor` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:283` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `BrotliCodec` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:303` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ArrayStream` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:313` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `StreamCompressor` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:355` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ZLibCompressor` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:369` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `BZip2Compressor` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:386` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `LzmaCompressor` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:405` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Compressors` | `benchmarks/Outbox.PayloadCodecs/Codecs.cs:439` | Keep · static utility |
| `Env` | `benchmarks/Outbox.PayloadCodecs/Program.cs:56` | Keep · static utility |
| `SizeRow` | `benchmarks/Outbox.PayloadCodecs/Program.cs:64` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `SizeReport` | `benchmarks/Outbox.PayloadCodecs/Program.cs:74` | Keep · static utility |
| `SummaryReport` | `benchmarks/Outbox.PayloadCodecs/Program.cs:209` | Keep · static utility |
| `SummaryReport.Measure` | `benchmarks/Outbox.PayloadCodecs/Program.cs:213` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `SummaryReport.Row` | `benchmarks/Outbox.PayloadCodecs/Program.cs:215` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ArrayCommitPrototype` | `benchmarks/Outbox.ProducerComparison/ArrayCommitPrototype.cs:12` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ArrayCommitPrototype.Unit` | `benchmarks/Outbox.ProducerComparison/ArrayCommitPrototype.cs:40` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ProducerEvent` | `benchmarks/Outbox.ProducerComparison/Program.cs:14` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Program` | `benchmarks/Outbox.ProducerComparison/Program.cs:20` | Keep · static utility |
| `Program.SequenceIds` | `benchmarks/Outbox.ProducerComparison/Program.cs:424` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Req` | `benchmarks/Outbox.SampleApps/Program.cs:12` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Msg` | `benchmarks/Outbox.SampleApps/Program.cs:16` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Life` | `benchmarks/Outbox.SampleApps/Program.cs:20` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `PhaseInfo` | `benchmarks/Outbox.SampleApps/Program.cs:23` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Outbox.SampleApps/Program.cs:26` | Keep · static utility |
| `Program.Watcher` | `benchmarks/Outbox.SampleApps/Program.cs:257` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Cpu` | `benchmarks/Outbox.SampleApps/Program.cs:444` | Keep · static utility |
| `Report` | `benchmarks/Outbox.SampleApps/Report.cs:12` | Keep · static utility |
| `ProbeEvent` | `benchmarks/Outbox.Serialization.WriterReuse/Program.cs:151` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ProbeJsonContext` | `benchmarks/Outbox.Serialization.WriterReuse/Program.cs:160` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `RoundResult` | `benchmarks/Outbox.Serialization.WriterReuse/Program.cs:162` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `RetainedSample` | `benchmarks/Outbox.Serialization.WriterReuse/Program.cs:165` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Event` | `benchmarks/Outbox.Tuning/Program.cs:24` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Configuration` | `benchmarks/Outbox.Tuning/Program.cs:30` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Result` | `benchmarks/Outbox.Tuning/Program.cs:36` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `Program` | `benchmarks/Outbox.Tuning/Program.cs:42` | Keep · static utility |
| `Program.QueueCleanup` | `benchmarks/Outbox.Tuning/Program.cs:364` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ReadSplit` | `benchmarks/Outbox.Tuning/ReadSplit.cs:21` | Keep · static utility |
| `ReadSplit.Row` | `benchmarks/Outbox.Tuning/ReadSplit.cs:26` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `TuningDatabase` | `benchmarks/Outbox.Tuning/TuningDatabase.cs:8` | Keep · static utility |
| `TuningDatabase.Evidence` | `benchmarks/Outbox.Tuning/TuningDatabase.cs:10` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |

## Princz.Outbox

| Type | Declaration | Decision |
|---|---|---|
| `InboxConsumerId` | `Princz.Outbox/Inbox/InboxConsumerId.cs:6` | Keep · static utility |
| `OutboxBackgroundService` | `Princz.Outbox/Outbox/BackgroundService/OutboxBackgroundService.cs:12` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxChainedRead` | `Princz.Outbox/Outbox/BackgroundService/OutboxChainedRead.cs:8` | Keep · shared batch handoff ownership |
| `OutboxDispatcher` | `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:24` | Keep · reference identity, shared state, lifecycle or singleton |
| `OutboxDispatcher.PublishWindow` | `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:397` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxDispatcher.PublishWindow.Entry` | `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:400` | Keep · reference identity, shared state, lifecycle or singleton |
| `OutboxNotifier` | `Princz.Outbox/Outbox/BackgroundService/OutboxNotifier.cs:7` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxPhaseDeadline` | `Princz.Outbox/Outbox/BackgroundService/OutboxPhaseDeadline.cs:24` | Keep · reference identity, shared state, lifecycle or singleton |
| `OutboxPipeline` | `Princz.Outbox/Outbox/BackgroundService/OutboxPipeline.cs:15` | Keep · reference identity, shared state, lifecycle or singleton |
| `OutboxPipeline.Drain` | `Princz.Outbox/Outbox/BackgroundService/OutboxPipeline.cs:111` | Keep · reference identity, shared state, lifecycle or singleton |
| `OutboxRetryService` | `Princz.Outbox/Outbox/BackgroundService/OutboxRetryService.cs:13` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxServiceCollectionExtensions` | `Princz.Outbox/Outbox/BackgroundService/OutboxServiceCollectionExtensions.cs:8` | Keep · static utility |
| `OutboxCleanupService` | `Princz.Outbox/Outbox/Cleanup/OutboxCleanupService.cs:11` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxCleanupMarker` | `Princz.Outbox/Outbox/Cleanup/OutboxCleanupService.cs:58` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxOptions` | `Princz.Outbox/Outbox/Options/OutboxOptions.cs:5` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxOptionsValidator` | `Princz.Outbox/Outbox/Options/OutboxOptions.cs:161` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxErrorText` | `Princz.Outbox/Outbox/Storage/OutboxErrorText.cs:5` | Keep · static utility |
| `OutboxMessageBatch` | `Princz.Outbox/Outbox/Storage/OutboxMessageBatch.cs:15` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxPayloadHold` | `Princz.Outbox/Outbox/Storage/OutboxPayloadHold.cs:9` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxWireText` | `Princz.Outbox/Outbox/Storage/OutboxWireText.cs:7` | Keep · static utility |
| `SystemTextJsonOutboxSerializer` | `Princz.Outbox/Serialization/SystemTextJsonOutboxSerializer.cs:8` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `SystemTextJsonOutboxSerializer.WriterPolicy` | `Princz.Outbox/Serialization/SystemTextJsonOutboxSerializer.cs:76` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `SystemTextJsonOutboxSerializer.ParkingBuffer` | `Princz.Outbox/Serialization/SystemTextJsonOutboxSerializer.cs:95` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxInstrumentation` | `Princz.Outbox/Telemetry/OutboxInstrumentation.cs:17` | Keep · static utility |
| `TraceParentUtf8` | `Princz.Outbox/Telemetry/TraceParentUtf8.cs:10` | Keep · static utility |
| `MessageTypeHelper` | `Princz.Outbox/Utils/MessageTypeHelper.cs:8` | Keep · static utility |
| `OutboxEventId` | `Princz.Outbox/Utils/OutboxEventId.cs:11` | Keep · static utility |
| `OutboxLogger` | `Princz.Outbox/Utils/OutboxLogger.cs:5` | Keep · static utility |
| `OutboxThrowHelper` | `Princz.Outbox/Utils/OutboxThrowHelper.cs:9` | Keep · static utility |

## Princz.Outbox.Abstractions

| Type | Declaration | Decision |
|---|---|---|
| `OutboxEvent` | `Princz.Outbox.Abstractions/Outbox/Interface/OutboxEvent.cs:8` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxDeadLetter` | `Princz.Outbox.Abstractions/Outbox/Storage/IOutboxStore.cs:96` | Candidate · public contract change, administrative value row |
| `OutboxContentTypes` | `Princz.Outbox.Abstractions/Serialization/OutboxContentFormat.cs:32` | Keep · static utility |
| `OutboxMessageIds` | `Princz.Outbox.Abstractions/Utils/OutboxMessageIds.cs:14` | Keep · static utility |

## Princz.Outbox.Benchmark

| Type | Declaration | Decision |
|---|---|---|
| `Amqp10MessageBenchmark` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/Amqp10MessageBenchmark.cs:17` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `BatchTimeLimitBenchmark` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/DispatchAllocationBenchmarks.cs:13` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `AmqpTypeNameBenchmark` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/DispatchAllocationBenchmarks.cs:57` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `KafkaClientMessageBenchmark` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/KafkaClientMessageBenchmark.cs:17` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `EfInsertOutboxMessagesBenchmark` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/OutboxDatabase/EfInsertOutboxMessagesBenchmark.cs:21` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `EfInsertOutboxMessagesBenchmark.ReadBackContext` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/OutboxDatabase/EfInsertOutboxMessagesBenchmark.cs:103` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `EfInsertOutboxMessagesBenchmark.SentStateContext` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/OutboxDatabase/EfInsertOutboxMessagesBenchmark.cs:114` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InsertOutboxMessagesInBusinessTransactionBenchmark` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/OutboxDatabase/InsertOutboxMessagesInBusinessTransactionBenchmark.cs:14` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `MarkOutboxMessagesProcessedBenchmark` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/OutboxDatabase/MarkOutboxMessagesProcessedBenchmark.cs:8` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDatabaseBenchmarkBase` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/OutboxDatabase/OutboxDatabaseBenchmarkBase.cs:33` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDatabaseBenchmarkBase.Lane` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/OutboxDatabase/OutboxDatabaseBenchmarkBase.cs:68` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxProcessingStrategyBenchmark` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/OutboxDatabase/OutboxDatabaseBenchmarkBase.cs:264` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `QueryAndMarkProcessedOutboxBatchBenchmark` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/OutboxDatabase/QueryAndMarkProcessedOutboxBatchBenchmark.cs:12` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `QueryPendingOutboxMessagesBenchmark` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/OutboxDatabase/QueryPendingOutboxMessagesBenchmark.cs:9` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RentAndReturnPooledConnectionBenchmark` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/OutboxDatabase/RentAndReturnPooledConnectionBenchmark.cs:16` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `ScheduleOutboxMessageRetriesBenchmark` | `Princz.Outbox.Benchmark/Benchmarks/Outbox/OutboxDatabase/ScheduleOutboxMessageRetriesBenchmark.cs:8` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `GuidBenchmark` | `Princz.Outbox.Benchmark/Benchmarks/Utils/GuidBenchmark.cs:9` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `Program` | `Princz.Outbox.Benchmark/Program.cs:7` | Keep · static utility |

## Princz.Outbox.Compression.Zstd

| Type | Declaration | Decision |
|---|---|---|
| `ZstdDictionaryOutboxSerializer` | `Princz.Outbox.Compression.Zstd/ZstdDictionaryOutboxSerializer.cs:20` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `ZstdDictionaryOutboxSerializer.Policy<T>` | `Princz.Outbox.Compression.Zstd/ZstdDictionaryOutboxSerializer.cs:217` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `ZstdOutboxDictionaries` | `Princz.Outbox.Compression.Zstd/ZstdDictionaryOutboxSerializer.cs:227` | Keep · static utility |
| `ZstdOutboxServiceCollectionExtensions` | `Princz.Outbox.Compression.Zstd/ZstdDictionaryOutboxSerializer.cs:268` | Keep · static utility |

## Princz.Outbox.Persistence.EFCore

| Type | Declaration | Decision |
|---|---|---|
| `OutboxSaveChangesInterceptor` | `Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs:22` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxSaveChangesInterceptor.ContextPendingMessages` | `Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs:291` | Keep · reference identity, shared state, lifecycle or singleton |
| `OutboxSaveChangesInterceptor.SaveAttempt` | `Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs:319` | Keep · reference identity is the claim owner |
| `OutboxSaveChangesInterceptor.PendingMessage` | `Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs:335` | Partial candidate · bound-context entry only, preserve ambient claim identity |
| `EFCoreInboxServiceCollectionExtensions` | `Princz.Outbox.Persistence.EFCore/Inbox/EFCoreInboxServiceCollectionExtensions.cs:8` | Keep · static utility |
| `InboxMessageEntity` | `Princz.Outbox.Persistence.EFCore/Inbox/InboxMessageEntity.cs:7` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `InboxMessageConfiguration` | `Princz.Outbox.Persistence.EFCore/Inbox/InboxMessageEntity.cs:16` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `EFCoreInboxRepository<T>` | `Princz.Outbox.Persistence.EFCore/Inbox/Repository/EFCore/EFCoreInboxRepository.cs:11` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `EFCoreInboxRepository<T>.ProcessingSession` | `Princz.Outbox.Persistence.EFCore/Inbox/Repository/EFCore/EFCoreInboxRepository.cs:58` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `EFCoreInboxProcessingSessionExtensions` | `Princz.Outbox.Persistence.EFCore/Inbox/Repository/IEFCoreInboxProcessingSession.cs:16` | Keep · static utility |
| `OutboxInitialSchema` | `Princz.Outbox.Persistence.EFCore/Migrations/20261109204411_OutboxInitialSchema.cs:9` | Keep · EF migration/model snapshot inheritance |
| `OutboxInitialSchema` | `Princz.Outbox.Persistence.EFCore/Migrations/20261109204411_OutboxInitialSchema.Designer.cs:15` | Keep · EF migration/model snapshot inheritance |
| `OutboxPostCreate` | `Princz.Outbox.Persistence.EFCore/Migrations/20261109204415_OutboxPostCreate.cs:16` | Keep · EF migration/model snapshot inheritance |
| `DesignTimeOutboxDbContextFactory` | `Princz.Outbox.Persistence.EFCore/Migrations/DesignTimeOutboxDbContextFactory.cs:7` | Keep · EF migration/model snapshot inheritance |
| `OutboxDbContextModelSnapshot` | `Princz.Outbox.Persistence.EFCore/Migrations/OutboxDbContextModelSnapshot.cs:13` | Keep · EF migration/model snapshot inheritance |
| `OutboxSplitInitialSchema` | `Princz.Outbox.Persistence.EFCore/Migrations/Split/20261109204414_OutboxSplitInitialSchema.cs:9` | Keep · EF migration/model snapshot inheritance |
| `OutboxSplitInitialSchema` | `Princz.Outbox.Persistence.EFCore/Migrations/Split/20261109204414_OutboxSplitInitialSchema.Designer.cs:15` | Keep · EF migration/model snapshot inheritance |
| `OutboxSplitPostCreate` | `Princz.Outbox.Persistence.EFCore/Migrations/Split/20261109204416_OutboxSplitPostCreate.cs:18` | Keep · EF migration/model snapshot inheritance |
| `DesignTimeOutboxSplitDbContextFactory` | `Princz.Outbox.Persistence.EFCore/Migrations/Split/DesignTimeOutboxSplitDbContextFactory.cs:7` | Keep · EF migration/model snapshot inheritance |
| `OutboxSplitDbContextModelSnapshot` | `Princz.Outbox.Persistence.EFCore/Migrations/Split/OutboxSplitDbContextModelSnapshot.cs:13` | Keep · EF migration/model snapshot inheritance |
| `EFCoreOutboxServiceCollectionExtensions` | `Princz.Outbox.Persistence.EFCore/Outbox/BackgroundService/EFCoreOutboxServiceCollectionExtensions.cs:11` | Keep · static utility |
| `ModelBuilderExtensions` | `Princz.Outbox.Persistence.EFCore/Outbox/Database/ModelBuilderExtensions.cs:10` | Keep · static utility |
| `OutboxDbContext` | `Princz.Outbox.Persistence.EFCore/Outbox/Database/OutboxDbContext.cs:16` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxSplitDbContext` | `Princz.Outbox.Persistence.EFCore/Outbox/Database/OutboxDbContext.cs:50` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxMessageEntity` | `Princz.Outbox.Persistence.EFCore/Outbox/Database/OutboxMessageEntity.cs:12` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxMessageConfiguration` | `Princz.Outbox.Persistence.EFCore/Outbox/Database/OutboxMessageEntity.cs:39` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxMessageConfiguration.ColumnOrder` | `Princz.Outbox.Persistence.EFCore/Outbox/Database/OutboxMessageEntity.cs:211` | Keep · static utility |
| `OutboxMessageEntityType` | `Princz.Outbox.Persistence.EFCore/Outbox/Database/OutboxMessageEntityType.cs:7` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxMessageEntityTypeConfiguration` | `Princz.Outbox.Persistence.EFCore/Outbox/Database/OutboxMessageEntityType.cs:13` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxModelConventions` | `Princz.Outbox.Persistence.EFCore/Outbox/Database/OutboxModelConventions.cs:11` | Keep · static utility |
| `OutboxModelLayout` | `Princz.Outbox.Persistence.EFCore/Outbox/Database/OutboxModelLayout.cs:8` | Keep · static utility |
| `EFCoreOutboxStores` | `Princz.Outbox.Persistence.EFCore/Outbox/Storage/EFCoreOutboxStores.cs:8` | Keep · static utility |
| `EFCoreOutboxUnitOfWork<T>` | `Princz.Outbox.Persistence.EFCore/Outbox/UnitOfWork/EFCore/EFCoreOutboxUnitOfWork.cs:8` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `EFCoreOutboxUnitOfWorkProvider<T>` | `Princz.Outbox.Persistence.EFCore/Outbox/UnitOfWork/EFCore/EFCoreOutboxUnitOfWorkProvider.cs:6` | Keep · inheritance, interface contract, DI, configuration or tracking |

## Princz.Outbox.Persistence.Npgsql

| Type | Declaration | Decision |
|---|---|---|
| `NpgsqlInboxServiceCollectionExtensions` | `Princz.Outbox.Persistence.Npgsql/Inbox/NpgsqlInboxServiceCollectionExtensions.cs:8` | Keep · static utility |
| `NpgsqlInboxInsert` | `Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs:12` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlInboxRepository` | `Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxRepository.cs:13` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlInboxRepository.ProcessingSession` | `Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxRepository.cs:69` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlOutboxNotifier` | `Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlOutboxNotifier.cs:26` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlOutboxServiceCollectionExtensions` | `Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlOutboxServiceCollectionExtensions.cs:12` | Keep · static utility |
| `NpgsqlOutboxServiceCollectionExtensions.CompletionMarker` | `Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlOutboxServiceCollectionExtensions.cs:115` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlOutboxServiceCollectionExtensions.LayoutMarker` | `Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlOutboxServiceCollectionExtensions.cs:132` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlWalOutboxNotifier` | `Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlWalOutboxNotifier.cs:38` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlLaneOutboxStore` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlLaneOutboxStore.cs:29` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlLaneOutboxStore.Lane` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlLaneOutboxStore.cs:82` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlOutboxReadCommand` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxCommands.cs:12` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlOutboxSaveCommand` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxCommands.cs:48` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlOutboxDataSourceExtensions` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxDataSourceExtensions.cs:5` | Keep · static utility |
| `NpgsqlOutboxReadBatch` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxReadBatch.cs:19` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `EmptyOutboxReadBatch` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxReadBatch.cs:240` | Keep · singleton returned as an interface |
| `NpgsqlOutboxStore` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs:19` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlPooledOutboxStore` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlPooledOutboxStore.cs:18` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxPartitioning` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxPartitioning.cs:21` | Keep · reference identity, shared state, lifecycle or singleton |
| `OutboxPartitioning.Pair` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxPartitioning.cs:324` | Candidate · value storage and explicit write-back |
| `OutboxPartitioningValidator` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxPartitioning.cs:655` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxPartitioningMarker` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxPartitioning.cs:664` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxSchema` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxSchema.cs:11` | Keep · static utility |
| `OutboxSchemaCheck` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxSchemaCheck.cs:14` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxLayoutSql` | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs:55` | Keep · reference identity, shared state, lifecycle or singleton |
| `NpgsqlArrayOutboxUnitOfWork` | `Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/NpgsqlArrayOutboxUnitOfWork.cs:9` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlOutboxUnitOfWork` | `Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/NpgsqlOutboxUnitOfWork.cs:14` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlOutboxUnitOfWorkProvider` | `Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/NpgsqlOutboxUnitOfWorkProvider.cs:14` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `OutboxWriterLifetime` | `Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/OutboxWriterLifetime.cs:10` | Keep · reference identity, shared state, lifecycle or singleton |
| `NpgsqlArrayWriteBuffer` | `Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlArrayWriteBuffer.cs:12` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlBatchWriteBuffer` | `Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlBatchWriteBuffer.cs:18` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlBatchWriteBuffer.Insert` | `Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlBatchWriteBuffer.cs:27` | Applied · embedded command and parameter references |
| `NpgsqlCommandPool` | `Princz.Outbox.Persistence.Npgsql/Utils/NpgsqlCommandPool.cs:9` | Keep · static utility |
| `NpgsqlCommandPool.Policy<T>` | `Princz.Outbox.Persistence.Npgsql/Utils/NpgsqlCommandPool.cs:25` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NpgsqlPreparation` | `Princz.Outbox.Persistence.Npgsql/Utils/NpgsqlPreparation.cs:17` | Keep · static utility |

## Princz.Outbox.Serialization.MemoryPack

| Type | Declaration | Decision |
|---|---|---|
| `MemoryPackOutboxSerializer` | `Princz.Outbox.Serialization.MemoryPack/MemoryPackOutboxSerializer.cs:8` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `MemoryPackOutboxServiceCollectionExtensions` | `Princz.Outbox.Serialization.MemoryPack/MemoryPackOutboxServiceCollectionExtensions.cs:7` | Keep · static utility |

## Princz.Outbox.Serialization.MessagePack

| Type | Declaration | Decision |
|---|---|---|
| `MessagePackOutboxSerializer` | `Princz.Outbox.Serialization.MessagePack/MessagePackOutboxSerializer.cs:29` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `MessagePackOutboxSerializer.RawBodyFormatter` | `Princz.Outbox.Serialization.MessagePack/MessagePackOutboxSerializer.cs:179` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `MessagePackOutboxServiceCollectionExtensions` | `Princz.Outbox.Serialization.MessagePack/MessagePackOutboxSerializer.cs:212` | Keep · static utility |

## Princz.Outbox.Test

| Type | Declaration | Decision |
|---|---|---|
| `FirstMicroserviceDbContext` | `Princz.Outbox.Test/ExampleServices/FirstMicroservice/Entities/FirstMicroserviceDbContext.cs:11` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `Product` | `Princz.Outbox.Test/ExampleServices/FirstMicroservice/Entities/Product.cs:7` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `ProductConfiguration` | `Princz.Outbox.Test/ExampleServices/FirstMicroservice/Entities/Product.cs:14` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `ProductAddedEvent` | `Princz.Outbox.Test/ExampleServices/IntegrationEvents/ProductAddedEvent.cs:7` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `LogProductAddedEventConsumer` | `Princz.Outbox.Test/ExampleServices/SecondMicroservice/Consumers/LogProductAddedEventConsumer.cs:7` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SyncProductConsumer` | `Princz.Outbox.Test/ExampleServices/SecondMicroservice/Consumers/SyncProductConsumer.cs:3` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `TestEntityCreatedEventInboxConsumer` | `Princz.Outbox.Test/ExampleServices/SecondMicroservice/Consumers/TestEntityCreatedEventInboxConsumer.cs:9` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `ProductReplica` | `Princz.Outbox.Test/ExampleServices/SecondMicroservice/Entities/ProductReplica.cs:7` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `ProductReplicaConfiguration` | `Princz.Outbox.Test/ExampleServices/SecondMicroservice/Entities/ProductReplica.cs:17` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SecondMicroserviceDbContext` | `Princz.Outbox.Test/ExampleServices/SecondMicroservice/Entities/SecondMicroserviceDbContext.cs:11` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `Amqp10MessagesTests` | `Princz.Outbox.Test/TestCases/Amqp10MessagesTests.cs:9` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `Amqp10OutcomesTests` | `Princz.Outbox.Test/TestCases/Amqp10OutcomesTests.cs:9` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `BringYourOwnDbContextTests` | `Princz.Outbox.Test/TestCases/BringYourOwnDbContextTests.cs:20` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `BringYourOwnDbContextTests.BringYourOwnDbContext` | `Princz.Outbox.Test/TestCases/BringYourOwnDbContextTests.cs:28` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `BringYourOwnDbContextTests.ConsumerParent` | `Princz.Outbox.Test/TestCases/BringYourOwnDbContextTests.cs:141` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `BringYourOwnDbContextTests.ConsumerChild` | `Princz.Outbox.Test/TestCases/BringYourOwnDbContextTests.cs:146` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `BringYourOwnDbContextTests.ByoContextWithOwnForeignKey` | `Princz.Outbox.Test/TestCases/BringYourOwnDbContextTests.cs:157` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `BringYourOwnDbContextTests.DerivedContextWithOwnForeignKey` | `Princz.Outbox.Test/TestCases/BringYourOwnDbContextTests.cs:222` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `BringYourOwnDbContextTests.DerivedContextWithoutBaseCall` | `Princz.Outbox.Test/TestCases/BringYourOwnDbContextTests.cs:248` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxDuplicateRollbackTests` | `Princz.Outbox.Test/TestCases/InboxDuplicateRollbackTests.cs:14` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxEndToEndTests` | `Princz.Outbox.Test/TestCases/InboxEndToEndTests.cs:15` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxEndToEndTests.E2EInboxConsumer` | `Princz.Outbox.Test/TestCases/InboxEndToEndTests.cs:17` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxIdempotencyTests` | `Princz.Outbox.Test/TestCases/InboxIdempotencyTests.cs:15` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxIdempotencyTests.CountingInboxConsumer` | `Princz.Outbox.Test/TestCases/InboxIdempotencyTests.cs:17` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxIdempotencyTests.FirstProductAddedInboxConsumer` | `Princz.Outbox.Test/TestCases/InboxIdempotencyTests.cs:31` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxIdempotencyTests.SecondProductAddedInboxConsumer` | `Princz.Outbox.Test/TestCases/InboxIdempotencyTests.cs:45` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxIdempotencyTests.FailOnceInboxConsumer` | `Princz.Outbox.Test/TestCases/InboxIdempotencyTests.cs:61` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxIdempotencyTests.FailOnceInboxConsumerDefinition` | `Princz.Outbox.Test/TestCases/InboxIdempotencyTests.cs:77` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxProcessingTests` | `Princz.Outbox.Test/TestCases/InboxProcessingTests.cs:17` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxProcessingTests.RepositoryLease` | `Princz.Outbox.Test/TestCases/InboxProcessingTests.cs:483` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxProcessingTests.MessageContextProxy` | `Princz.Outbox.Test/TestCases/InboxProcessingTests.cs:511` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxProcessingTests.TestConsumer` | `Princz.Outbox.Test/TestCases/InboxProcessingTests.cs:523` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxProcessingTests.SessionConsumer` | `Princz.Outbox.Test/TestCases/InboxProcessingTests.cs:529` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `KafkaBatchPublishTests` | `Princz.Outbox.Test/TestCases/KafkaBatchPublishTests.cs:11` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `KafkaDekafTestSupport` | `Princz.Outbox.Test/TestCases/KafkaDekafOutboxPublisherTests.cs:24` | Keep · static utility |
| `KafkaDekafOutboxPublisherTests` | `Princz.Outbox.Test/TestCases/KafkaDekafOutboxPublisherTests.cs:54` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `KafkaDekafHandOverTests` | `Princz.Outbox.Test/TestCases/KafkaDekafOutboxPublisherTests.cs:433` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `KafkaDekafHandOverTests.HeldClient` | `Princz.Outbox.Test/TestCases/KafkaDekafOutboxPublisherTests.cs:443` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `KafkaDekafDispatchTests` | `Princz.Outbox.Test/TestCases/KafkaDekafOutboxPublisherTests.cs:838` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `KafkaCollection` | `Princz.Outbox.Test/TestCases/KafkaOutboxPublisherTests.cs:22` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `KafkaPublisherFixture` | `Princz.Outbox.Test/TestCases/KafkaOutboxPublisherTests.cs:24` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `ObservedProducer` | `Princz.Outbox.Test/TestCases/KafkaOutboxPublisherTests.cs:93` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `KafkaOutboxPublisherTests` | `Princz.Outbox.Test/TestCases/KafkaOutboxPublisherTests.cs:174` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `KafkaDispatchTests` | `Princz.Outbox.Test/TestCases/KafkaOutboxPublisherTests.cs:634` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `MessageIdentityTests` | `Princz.Outbox.Test/TestCases/MessageIdentityTests.cs:18` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `MessagePackOutboxTests` | `Princz.Outbox.Test/TestCases/MessagePackOutboxTests.cs:12` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `MessagePackOutboxTests.PlainEvent` | `Princz.Outbox.Test/TestCases/MessagePackOutboxTests.cs:14` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `MessagePackOutboxTests.Event` | `Princz.Outbox.Test/TestCases/MessagePackOutboxTests.cs:22` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `MessageTypeHelperTests` | `Princz.Outbox.Test/TestCases/MessageTypeHelperTests.cs:5` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `NatsBatchPublishTests` | `Princz.Outbox.Test/TestCases/NatsBatchPublishTests.cs:8` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `NatsPublisherFixture` | `Princz.Outbox.Test/TestCases/NatsOutboxPublisherTests.cs:24` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `NatsTestServer` | `Princz.Outbox.Test/TestCases/NatsOutboxPublisherTests.cs:33` | Keep · static utility |
| `NatsOutboxPublisherTests` | `Princz.Outbox.Test/TestCases/NatsOutboxPublisherTests.cs:102` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `GatedNatsConnection` | `Princz.Outbox.Test/TestCases/NatsOutboxPublisherTests.cs:526` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `NatsDispatchTests` | `Princz.Outbox.Test/TestCases/NatsOutboxPublisherTests.cs:593` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `NpgsqlBatchCommandResetTests` | `Princz.Outbox.Test/TestCases/NpgsqlBatchCommandResetTests.cs:17` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `NpgsqlBatchResetTests` | `Princz.Outbox.Test/TestCases/NpgsqlBatchResetTests.cs:14` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `NpgsqlCommandPoolTests` | `Princz.Outbox.Test/TestCases/NpgsqlCommandPoolTests.cs:7` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `NpgsqlCommandPoolTests.Pooled` | `Princz.Outbox.Test/TestCases/NpgsqlCommandPoolTests.cs:9` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `NpgsqlCommandReuseTests` | `Princz.Outbox.Test/TestCases/NpgsqlCommandReuseTests.cs:15` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxChainedReadTests` | `Princz.Outbox.Test/TestCases/OutboxChainedReadTests.cs:15` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxChainedReadTests.CountingPublisher` | `Princz.Outbox.Test/TestCases/OutboxChainedReadTests.cs:312` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxChainedReadTests.CountingStore` | `Princz.Outbox.Test/TestCases/OutboxChainedReadTests.cs:324` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxChainedReadTests.StopAfterChainedSave` | `Princz.Outbox.Test/TestCases/OutboxChainedReadTests.cs:339` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxChainedReadTests.StopAfterChainedSave.Batch` | `Princz.Outbox.Test/TestCases/OutboxChainedReadTests.cs:347` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SingleTableOutboxChainedReadTests` | `Princz.Outbox.Test/TestCases/OutboxChainedReadTests.cs:365` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitOutboxChainedReadTests` | `Princz.Outbox.Test/TestCases/OutboxChainedReadTests.cs:371` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxChainedReadTestsCollection` | `Princz.Outbox.Test/TestCases/OutboxChainedReadTests.cs:374` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxChurnFillFactorTests` | `Princz.Outbox.Test/TestCases/OutboxChurnFillFactorTests.cs:9` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SingleTableOutboxChurnFillFactorTests` | `Princz.Outbox.Test/TestCases/OutboxChurnFillFactorTests.cs:37` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitOutboxChurnFillFactorTests` | `Princz.Outbox.Test/TestCases/OutboxChurnFillFactorTests.cs:40` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxContentColumnsTests` | `Princz.Outbox.Test/TestCases/OutboxContentColumnsTests.cs:22` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxContentColumnsTests.Factory<T>` | `Princz.Outbox.Test/TestCases/OutboxContentColumnsTests.cs:79` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxContentColumnsTests.CorrelatedEvent` | `Princz.Outbox.Test/TestCases/OutboxContentColumnsTests.cs:186` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxContentColumnsTests.MeasuredCounter` | `Princz.Outbox.Test/TestCases/OutboxContentColumnsTests.cs:365` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatchContractTests` | `Princz.Outbox.Test/TestCases/OutboxDispatchContractTests.cs:19` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatchContractTests.RecordingPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatchContractTests.cs:258` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatchContractTests.AlwaysFailingPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatchContractTests.cs:268` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SingleTableOutboxDispatchContractTests` | `Princz.Outbox.Test/TestCases/OutboxDispatchContractTests.cs:276` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitOutboxDispatchContractTests` | `Princz.Outbox.Test/TestCases/OutboxDispatchContractTests.cs:282` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatchContractTestsCollection` | `Princz.Outbox.Test/TestCases/OutboxDispatchContractTests.cs:285` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatchDataSourceTests` | `Princz.Outbox.Test/TestCases/OutboxDispatchDataSourceTests.cs:17` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatchDataSourceTests.RecordingPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatchDataSourceTests.cs:190` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SingleTableOutboxDispatchDataSourceTests` | `Princz.Outbox.Test/TestCases/OutboxDispatchDataSourceTests.cs:202` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitOutboxDispatchDataSourceTests` | `Princz.Outbox.Test/TestCases/OutboxDispatchDataSourceTests.cs:208` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatchDataSourceTestsCollection` | `Princz.Outbox.Test/TestCases/OutboxDispatchDataSourceTests.cs:211` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherAllocationTests` | `Princz.Outbox.Test/TestCases/OutboxDispatcherAllocationTests.cs:9` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherAllocationTests.DelegatePublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherAllocationTests.cs:260` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherAllocationTests.CompletedPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherAllocationTests.cs:265` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherAllocationTests.ReusableStore` | `Princz.Outbox.Test/TestCases/OutboxDispatcherAllocationTests.cs:271` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherAllocationTests.MemoryStore` | `Princz.Outbox.Test/TestCases/OutboxDispatcherAllocationTests.cs:287` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherBatchPublisherTests` | `Princz.Outbox.Test/TestCases/OutboxDispatcherBatchPublisherTests.cs:9` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherBatchPublisherTests.BatchPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherBatchPublisherTests.cs:167` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherContractTests` | `Princz.Outbox.Test/TestCases/OutboxDispatcherContractTests.cs:17` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherContractTests.GatheringPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherContractTests.cs:343` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherContractTests.SharedChannelFaultPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherContractTests.cs:359` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherContractTests.DelegatePublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherContractTests.cs:454` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherContractTests.BlockingAfterFirstPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherContractTests.cs:459` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherContractTests.SelectivelyFailingPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherContractTests.cs:472` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherContractTests.BlockingPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherContractTests.cs:479` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SingleTableOutboxDispatcherContractTests` | `Princz.Outbox.Test/TestCases/OutboxDispatcherContractTests.cs:493` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitOutboxDispatcherContractTests` | `Princz.Outbox.Test/TestCases/OutboxDispatcherContractTests.cs:499` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherContractTestsCollection` | `Princz.Outbox.Test/TestCases/OutboxDispatcherContractTests.cs:502` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherDeadlineTests` | `Princz.Outbox.Test/TestCases/OutboxDispatcherDeadlineTests.cs:12` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherDeadlineTests.RecordingPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherDeadlineTests.cs:77` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherDeadlineTests.RecordingStore` | `Princz.Outbox.Test/TestCases/OutboxDispatcherDeadlineTests.cs:95` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherWindowTests` | `Princz.Outbox.Test/TestCases/OutboxDispatcherWindowTests.cs:10` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherWindowTests.DelegatePublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherWindowTests.cs:233` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherWindowTests.DirectPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherWindowTests.cs:239` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherWindowTests.RejectingSource` | `Princz.Outbox.Test/TestCases/OutboxDispatcherWindowTests.cs:245` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherWindowTests.CompletedPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherWindowTests.cs:254` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherWindowTests.ThreadPoolPublisher` | `Princz.Outbox.Test/TestCases/OutboxDispatcherWindowTests.cs:263` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherWindowTests.ThreadPoolPublisher.Source` | `Princz.Outbox.Test/TestCases/OutboxDispatcherWindowTests.cs:273` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherWindowTests.ThrowingLogger` | `Princz.Outbox.Test/TestCases/OutboxDispatcherWindowTests.cs:300` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDispatcherWindowTests.ReusableStore` | `Princz.Outbox.Test/TestCases/OutboxDispatcherWindowTests.cs:309` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDrainAndMetricsTests` | `Princz.Outbox.Test/TestCases/OutboxDrainAndMetricsTests.cs:14` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDrainAndMetricsTests.Measured` | `Princz.Outbox.Test/TestCases/OutboxDrainAndMetricsTests.cs:309` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDrainAndMetricsTests.Publisher` | `Princz.Outbox.Test/TestCases/OutboxDrainAndMetricsTests.cs:331` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxDrainAndMetricsTests.Store` | `Princz.Outbox.Test/TestCases/OutboxDrainAndMetricsTests.cs:352` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxIntegrationBundleTests` | `Princz.Outbox.Test/TestCases/OutboxIntegrationBundleTests.cs:13` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxIntegrationBundleTests.FixedClock` | `Princz.Outbox.Test/TestCases/OutboxIntegrationBundleTests.cs:202` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxIntegrationBundleTests.FixedRetention` | `Princz.Outbox.Test/TestCases/OutboxIntegrationBundleTests.cs:207` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxIntegrationBundleTests.ThrowingPublisher` | `Princz.Outbox.Test/TestCases/OutboxIntegrationBundleTests.cs:214` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxIntegrationBundleTests.ResultPublisher` | `Princz.Outbox.Test/TestCases/OutboxIntegrationBundleTests.cs:220` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxIntegrationBundleTests.RecordingLogger` | `Princz.Outbox.Test/TestCases/OutboxIntegrationBundleTests.cs:225` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxIntegrationBundleTests.RowsStore` | `Princz.Outbox.Test/TestCases/OutboxIntegrationBundleTests.cs:237` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxInterceptorLifecycleTests` | `Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:14` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxInterceptorLifecycleTests.RecordCommands` | `Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:252` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxInterceptorLifecycleTests.CancelFirstCommand` | `Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:265` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxLayoutSqlTests` | `Princz.Outbox.Test/TestCases/OutboxLayoutTests.cs:20` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxLayoutContractTests` | `Princz.Outbox.Test/TestCases/OutboxLayoutTests.cs:118` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxLayoutContractTests.RecordingPublisher` | `Princz.Outbox.Test/TestCases/OutboxLayoutTests.cs:285` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SingleTableOutboxLayoutContractTests` | `Princz.Outbox.Test/TestCases/OutboxLayoutTests.cs:297` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitOutboxLayoutContractTests` | `Princz.Outbox.Test/TestCases/OutboxLayoutTests.cs:304` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxLayoutContractTestsCollection` | `Princz.Outbox.Test/TestCases/OutboxLayoutTests.cs:424` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxLayoutCrossTests` | `Princz.Outbox.Test/TestCases/OutboxLayoutTests.cs:428` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxLayoutCrossTests.AllocationLoop` | `Princz.Outbox.Test/TestCases/OutboxLayoutTests.cs:482` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxLayoutCrossTestsCollection` | `Princz.Outbox.Test/TestCases/OutboxLayoutTests.cs:531` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxMessageBatchTests` | `Princz.Outbox.Test/TestCases/OutboxMessageBatchTests.cs:8` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxMessageIdTimeTests` | `Princz.Outbox.Test/TestCases/OutboxMessageIdTimeTests.cs:18` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxMessageIdTimeTests.FixedClock` | `Princz.Outbox.Test/TestCases/OutboxMessageIdTimeTests.cs:283` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxOldestPendingAgeTests` | `Princz.Outbox.Test/TestCases/OutboxOldestPendingAgeTests.cs:8` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxOldestPendingAgeTests.CountingNotifier` | `Princz.Outbox.Test/TestCases/OutboxOldestPendingAgeTests.cs:79` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxOldestPendingAgeTests.ManualClock` | `Princz.Outbox.Test/TestCases/OutboxOldestPendingAgeTests.cs:88` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxOldestPendingAgeTests.OldestStore` | `Princz.Outbox.Test/TestCases/OutboxOldestPendingAgeTests.cs:94` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxOptionsValidatorTests` | `Princz.Outbox.Test/TestCases/OutboxOptionsValidatorTests.cs:9` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxPartitioningTests` | `Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:22` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxPartitioningTests.Db` | `Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:227` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `OutboxPartitioningTests.Part` | `Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:275` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `OutboxPartitioningTests.ManualClock` | `Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:982` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxPartitioningTests.ListLogger` | `Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:989` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxPerformanceOptionsTests` | `Princz.Outbox.Test/TestCases/OutboxPerformanceOptionsTests.cs:16` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxPerformanceOptionsTests.HeldBackPublisher` | `Princz.Outbox.Test/TestCases/OutboxPerformanceOptionsTests.cs:296` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxPerformanceOptionsTests.Overlap` | `Princz.Outbox.Test/TestCases/OutboxPerformanceOptionsTests.cs:333` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxPerformanceOptionsTests.InterruptedPublisher` | `Princz.Outbox.Test/TestCases/OutboxPerformanceOptionsTests.cs:345` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxPerformanceOptionsTests.Publisher` | `Princz.Outbox.Test/TestCases/OutboxPerformanceOptionsTests.cs:368` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxPhaseDeadlineTests` | `Princz.Outbox.Test/TestCases/OutboxPhaseDeadlineTests.cs:6` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxPhysicalSchemaTests` | `Princz.Outbox.Test/TestCases/OutboxPhysicalSchemaTests.cs:17` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxProcessorTests` | `Princz.Outbox.Test/TestCases/OutboxProcessorTests.cs:14` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxPublishResultTests` | `Princz.Outbox.Test/TestCases/OutboxPublishResultTests.cs:5` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxRegistrationCompatibilityTests` | `Princz.Outbox.Test/TestCases/OutboxRegistrationCompatibilityTests.cs:17` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxRegistrationCompatibilityTests.CustomStore` | `Princz.Outbox.Test/TestCases/OutboxRegistrationCompatibilityTests.cs:150` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxRowLockOwnershipTests` | `Princz.Outbox.Test/TestCases/OutboxRowLockOwnershipTests.cs:16` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxRowLockOwnershipTests.CountingPublisher` | `Princz.Outbox.Test/TestCases/OutboxRowLockOwnershipTests.cs:293` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxRowLockOwnershipTests.GatedPublisher` | `Princz.Outbox.Test/TestCases/OutboxRowLockOwnershipTests.cs:304` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SingleTableOutboxRowLockOwnershipTests` | `Princz.Outbox.Test/TestCases/OutboxRowLockOwnershipTests.cs:325` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitOutboxRowLockOwnershipTests` | `Princz.Outbox.Test/TestCases/OutboxRowLockOwnershipTests.cs:331` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxRowLockOwnershipTestsCollection` | `Princz.Outbox.Test/TestCases/OutboxRowLockOwnershipTests.cs:334` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxSchemaScriptTests` | `Princz.Outbox.Test/TestCases/OutboxSchemaScriptTests.cs:14` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxStorageRegressionTests` | `Princz.Outbox.Test/TestCases/OutboxStorageRegressionTests.cs:10` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxStoreContractTests` | `Princz.Outbox.Test/TestCases/OutboxStoreContractTests.cs:14` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `PooledOutboxStoreContractTests` | `Princz.Outbox.Test/TestCases/OutboxStoreContractTests.cs:498` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SingleTablePooledOutboxStoreContractTests` | `Princz.Outbox.Test/TestCases/OutboxStoreContractTests.cs:589` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitPooledOutboxStoreContractTests` | `Princz.Outbox.Test/TestCases/OutboxStoreContractTests.cs:596` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `PooledOutboxStoreContractCollection` | `Princz.Outbox.Test/TestCases/OutboxStoreContractTests.cs:600` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `LaneFromDbContextOutboxStoreContractTests` | `Princz.Outbox.Test/TestCases/OutboxStoreContractTests.cs:603` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SingleTableLaneFromDbContextOutboxStoreContractTests` | `Princz.Outbox.Test/TestCases/OutboxStoreContractTests.cs:611` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitLaneFromDbContextOutboxStoreContractTests` | `Princz.Outbox.Test/TestCases/OutboxStoreContractTests.cs:618` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `LaneFromDbContextOutboxStoreContractCollection` | `Princz.Outbox.Test/TestCases/OutboxStoreContractTests.cs:622` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SingleTableLaneOutboxStoreContractTests` | `Princz.Outbox.Test/TestCases/OutboxStoreContractTests.cs:625` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitLaneOutboxStoreContractTests` | `Princz.Outbox.Test/TestCases/OutboxStoreContractTests.cs:632` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `LaneOutboxStoreContractCollection` | `Princz.Outbox.Test/TestCases/OutboxStoreContractTests.cs:636` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `LaneOutboxStoreContractTests` | `Princz.Outbox.Test/TestCases/OutboxStoreContractTests.cs:638` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `WalDbInDockerFixture` | `Princz.Outbox.Test/TestCases/OutboxWalWatcherTests.cs:15` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWalWatcherTests` | `Princz.Outbox.Test/TestCases/OutboxWalWatcherTests.cs:20` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWorkerAllocationTests` | `Princz.Outbox.Test/TestCases/OutboxWorkerAllocationTests.cs:23` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWorkerAllocationTests.CompletedPublisher` | `Princz.Outbox.Test/TestCases/OutboxWorkerAllocationTests.cs:147` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWorkerAllocationTests.WakeStore` | `Princz.Outbox.Test/TestCases/OutboxWorkerAllocationTests.cs:156` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWorkerAllocationTests.WakeStore.Batch` | `Princz.Outbox.Test/TestCases/OutboxWorkerAllocationTests.cs:201` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWorkerAllocationCollection` | `Princz.Outbox.Test/TestCases/OutboxWorkerAllocationTests.cs:232` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWorkerRegressionTests` | `Princz.Outbox.Test/TestCases/OutboxWorkerRegressionTests.cs:23` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWorkerRegressionTests.ObservedStore` | `Princz.Outbox.Test/TestCases/OutboxWorkerRegressionTests.cs:25` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWorkerRegressionTests.DiagnosticLoggerProvider` | `Princz.Outbox.Test/TestCases/OutboxWorkerRegressionTests.cs:45` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWorkerRegressionTests.DiagnosticLoggerProvider.DiagnosticLogger` | `Princz.Outbox.Test/TestCases/OutboxWorkerRegressionTests.cs:49` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWorkerRegressionTests.OutagePublisher` | `Princz.Outbox.Test/TestCases/OutboxWorkerRegressionTests.cs:148` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWorkerRegressionTests.WorkerClock` | `Princz.Outbox.Test/TestCases/OutboxWorkerRegressionTests.cs:160` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWorkerRegressionTests.WorkerClock.ScheduledTimer` | `Princz.Outbox.Test/TestCases/OutboxWorkerRegressionTests.cs:177` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWorkerRegressionTests.BlockingAfterFirstPublisher` | `Princz.Outbox.Test/TestCases/OutboxWorkerRegressionTests.cs:188` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWriterLifetimeTests` | `Princz.Outbox.Test/TestCases/OutboxWriterLifetimeTests.cs:10` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWriterPerformanceContractTests` | `Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:17` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWriterPerformanceContractTests.FailureCountingLogger` | `Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:328` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWriterPerformanceContractTests.FailingTransactionFactory` | `Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:830` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWriterPerformanceContractTests.FailTransactionStart` | `Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:837` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWriterPerformanceContractTests.RecordingNotifier` | `Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:844` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SingleTableOutboxWriterPerformanceContractTests` | `Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:860` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitOutboxWriterPerformanceContractTests` | `Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:866` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWriterPerformanceContractTestsCollection` | `Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:869` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWriteTests` | `Princz.Outbox.Test/TestCases/OutboxWriteTests.cs:13` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SingleTableOutboxWriteTests` | `Princz.Outbox.Test/TestCases/OutboxWriteTests.cs:141` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitOutboxWriteTests` | `Princz.Outbox.Test/TestCases/OutboxWriteTests.cs:147` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxWriteTestsCollection` | `Princz.Outbox.Test/TestCases/OutboxWriteTests.cs:150` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `PackageBoundaryTests` | `Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:22` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `PackageBoundaryTests.NullPublisher` | `Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:226` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `PackageBoundaryTests.PlainSession` | `Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:231` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `FormatOrderPlaced` | `Princz.Outbox.Test/TestCases/PayloadFormatTests.cs:21` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `FormatAddress` | `Princz.Outbox.Test/TestCases/PayloadFormatTests.cs:37` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `FormatOrderLine` | `Princz.Outbox.Test/TestCases/PayloadFormatTests.cs:47` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `PayloadFormats` | `Princz.Outbox.Test/TestCases/PayloadFormatTests.cs:57` | Keep · static utility |
| `PayloadFormatTests` | `Princz.Outbox.Test/TestCases/PayloadFormatTests.cs:130` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `PayloadFormatRabbitMqTests` | `Princz.Outbox.Test/TestCases/PayloadFormatTests.cs:274` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqAmqp10MessageTests` | `Princz.Outbox.Test/TestCases/RabbitMqAmqp10MessageTests.cs:13` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqAmqp10MessageTests.NoArrayBytes` | `Princz.Outbox.Test/TestCases/RabbitMqAmqp10MessageTests.cs:193` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqAmqp10OutboxPublisherTests` | `Princz.Outbox.Test/TestCases/RabbitMqAmqp10OutboxPublisherTests.cs:16` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqAmqp10DispatchTests` | `Princz.Outbox.Test/TestCases/RabbitMqAmqp10OutboxPublisherTests.cs:965` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqBatchPublishTests` | `Princz.Outbox.Test/TestCases/RabbitMqBatchPublishTests.cs:11` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqClientBodyOwnerTests` | `Princz.Outbox.Test/TestCases/RabbitMqClientBodyOwnerTests.cs:27` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqClientBodyOwnerTests.CountingOwner` | `Princz.Outbox.Test/TestCases/RabbitMqClientBodyOwnerTests.cs:29` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqClientTracingCollection` | `Princz.Outbox.Test/TestCases/RabbitMqClientTracingTests.cs:12` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqClientTracingTests` | `Princz.Outbox.Test/TestCases/RabbitMqClientTracingTests.cs:19` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqOutboxPublisherTests` | `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:24` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `CountingConnection` | `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:438` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `CountingChannel` | `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:476` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OversizedGate` | `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:493` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `GatedConnection` | `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:513` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `GatedChannel` | `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:541` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SharedChannelDispatchTests` | `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:563` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SharedChannelDispatchTests.RetriesWhileOtherBatchSends` | `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:666` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SharedChannelDispatchTests.DeleteExchangeAfterFirstPublish` | `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:743` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SharedChannelDispatchTests.CloseConnectionAfterFirstPublish` | `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:782` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SharedChannelDispatchTests.ReturnOnlyThird` | `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:827` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `BrokerOutageTests` | `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:880` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqPublisherFastPathTests` | `Princz.Outbox.Test/TestCases/RabbitMqPublisherFastPathTests.cs:18` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqPublisherFastPathTests.ReusableStore` | `Princz.Outbox.Test/TestCases/RabbitMqPublisherFastPathTests.cs:165` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqPublisherFastPathTests.FakeConnection` | `Princz.Outbox.Test/TestCases/RabbitMqPublisherFastPathTests.cs:180` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqPublisherFastPathTests.ConnectionProxy` | `Princz.Outbox.Test/TestCases/RabbitMqPublisherFastPathTests.cs:208` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqPublisherFastPathTests.ConfirmingChannel` | `Princz.Outbox.Test/TestCases/RabbitMqPublisherFastPathTests.cs:224` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqPublisherAllocationCollection` | `Princz.Outbox.Test/TestCases/RabbitMqPublisherFastPathTests.cs:385` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqZeroCopyTests` | `Princz.Outbox.Test/TestCases/RabbitMqZeroCopyTests.cs:20` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqZeroCopyTests.CountingLease` | `Princz.Outbox.Test/TestCases/RabbitMqZeroCopyTests.cs:23` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqZeroCopyDispatchTests` | `Princz.Outbox.Test/TestCases/RabbitMqZeroCopyTests.cs:242` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RetentionTests` | `Princz.Outbox.Test/TestCases/RetentionTests.cs:15` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RetentionTests.LaterClock` | `Princz.Outbox.Test/TestCases/RetentionTests.cs:94` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SingleTableRetentionTests` | `Princz.Outbox.Test/TestCases/RetentionTests.cs:147` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitRetentionTests` | `Princz.Outbox.Test/TestCases/RetentionTests.cs:153` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RetentionTestsCollection` | `Princz.Outbox.Test/TestCases/RetentionTests.cs:156` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxCleanupServiceLoopTests` | `Princz.Outbox.Test/TestCases/RetentionTests.cs:159` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxCleanupServiceLoopTests.ThrowingRetention` | `Princz.Outbox.Test/TestCases/RetentionTests.cs:161` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxCleanupServiceLoopTests.TickClock` | `Princz.Outbox.Test/TestCases/RetentionTests.cs:174` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxCleanupServiceLoopTests.TickClock.NoTimer` | `Princz.Outbox.Test/TestCases/RetentionTests.cs:182` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SerializationTests` | `Princz.Outbox.Test/TestCases/SerializationTests.cs:9` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SerializationTests.ArrayOnlySerializer` | `Princz.Outbox.Test/TestCases/SerializationTests.cs:35` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SerializerAllocationTests` | `Princz.Outbox.Test/TestCases/SerializerAllocationTests.cs:11` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SerializerAllocationTests.FlatEvent` | `Princz.Outbox.Test/TestCases/SerializerAllocationTests.cs:18` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SystemTextJsonWriterReuseTests` | `Princz.Outbox.Test/TestCases/SystemTextJsonWriterReuseTests.cs:10` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SystemTextJsonWriterReuseTests.Message` | `Princz.Outbox.Test/TestCases/SystemTextJsonWriterReuseTests.cs:206` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `SystemTextJsonWriterReuseTests.CallbackConverter` | `Princz.Outbox.Test/TestCases/SystemTextJsonWriterReuseTests.cs:208` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SystemTextJsonWriterReuseTests.ThrowingBuffer` | `Princz.Outbox.Test/TestCases/SystemTextJsonWriterReuseTests.cs:214` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `TraceParentUtf8Tests` | `Princz.Outbox.Test/TestCases/TraceParentUtf8Tests.cs:8` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `Amqp10TestBroker` | `Princz.Outbox.Test/TestUtils/Amqp10TestBroker.cs:10` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `FakeOutboxReadBatch` | `Princz.Outbox.Test/TestUtils/FakeOutboxReadBatch.cs:5` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxDurableTestBase` | `Princz.Outbox.Test/TestUtils/InboxDurableTestBase.cs:18` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `InboxDurableTestBase.DuplicateDetectionListener` | `Princz.Outbox.Test/TestUtils/InboxDurableTestBase.cs:69` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `MemoryOutboxStore` | `Princz.Outbox.Test/TestUtils/MemoryOutboxStore.cs:8` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `OutboxTestTables` | `Princz.Outbox.Test/TestUtils/OutboxTestTables.cs:6` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `ParallelTestHelper` | `Princz.Outbox.Test/TestUtils/ParallelTestHelper.cs:3` | Keep · static utility |
| `PausableTcpProxy` | `Princz.Outbox.Test/TestUtils/PausableTcpProxy.cs:11` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `Polling` | `Princz.Outbox.Test/TestUtils/Polling.cs:6` | Keep · static utility |
| `PoolSessions` | `Princz.Outbox.Test/TestUtils/PoolSessions.cs:9` | Keep · static utility |
| `DbInDocker` | `Princz.Outbox.Test/TestUtils/PostgreSql/DbInDocker.cs:12` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `TestDbContext` | `Princz.Outbox.Test/TestUtils/PostgreSql/LayoutDatabases.cs:12` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `SplitTestDbContext` | `Princz.Outbox.Test/TestUtils/PostgreSql/LayoutDatabases.cs:18` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `LayoutDatabases` | `Princz.Outbox.Test/TestUtils/PostgreSql/LayoutDatabases.cs:28` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `LayoutDatabases.Container` | `Princz.Outbox.Test/TestUtils/PostgreSql/LayoutDatabases.cs:30` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `LayoutDbTestBase` | `Princz.Outbox.Test/TestUtils/PostgreSql/LayoutDatabases.cs:70` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `TestDbInDocker` | `Princz.Outbox.Test/TestUtils/PostgreSql/TestDbInDocker.cs:6` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `TestDbInDockerFixture` | `Princz.Outbox.Test/TestUtils/PostgreSql/TestDbInDockerFixture.cs:8` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `TestDbTestBase` | `Princz.Outbox.Test/TestUtils/PostgreSql/TestDbTestBase.cs:11` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `RabbitMqPublisherFixture` | `Princz.Outbox.Test/TestUtils/RabbitMqPublisherFixture.cs:14` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `TestBatches` | `Princz.Outbox.Test/TestUtils/TestBatches.cs:4` | Keep · static utility |
| `TestOutboxSerializerContext` | `Princz.Outbox.Test/TestUtils/TestDataFactory.cs:23` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `TestDataFactory` | `Princz.Outbox.Test/TestUtils/TestDataFactory.cs:28` | Keep · static utility |
| `TestDbContextFactory<TDbContext>` | `Princz.Outbox.Test/TestUtils/TestDbContextFactory.cs:11` | Keep workload/lifecycle · fixture, benchmark or reference-shaped test data |
| `TestLayout` | `Princz.Outbox.Test/TestUtils/TestLayout.cs:10` | Keep · static utility |

## Princz.Outbox.Transport.Kafka

| Type | Declaration | Decision |
|---|---|---|
| `KafkaDeliveryWaiter` | `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaDelivery.cs:11` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `KafkaMessageScratch` | `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaDelivery.cs:118` | Keep · reference identity, shared state, lifecycle or singleton |
| `KafkaMessageScratch.ValueHeader` | `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaDelivery.cs:196` | Keep · would box through IHeader |
| `KafkaOutboxPublisherOptions` | `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaOutboxPublisher.cs:10` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `KafkaOutboxHeaders` | `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaOutboxPublisher.cs:42` | Keep · static utility |
| `KafkaOutboxPublisher` | `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaOutboxPublisher.cs:85` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `KafkaOutboxPublisher.Generation` | `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaOutboxPublisher.cs:88` | Keep · reference identity, shared state, lifecycle or singleton |

## Princz.Outbox.Transport.KafkaDekaf

| Type | Declaration | Decision |
|---|---|---|
| `KafkaDekafRecordHeaders` | `Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafDelivery.cs:14` | Candidate · embed mutable state and preserve async ownership |
| `KafkaDekafDeliveryWaiter` | `Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafDelivery.cs:62` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `KafkaDekafOutboxPublisher` | `Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisher.cs:58` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `KafkaDekafOutboxPublisher.Topic` | `Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisher.cs:61` | Keep · reference identity, shared state, lifecycle or singleton |
| `KafkaDekafOutboxPublisher.Unreachable` | `Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisher.cs:71` | Keep · atomic reference snapshot via Volatile |
| `KafkaDekafOutboxPublisherOptions` | `Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisherOptions.cs:4` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `KafkaDekafOutboxHeaders` | `Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisherOptions.cs:40` | Keep · static utility |

## Princz.Outbox.Transport.MassTransit

| Type | Declaration | Decision |
|---|---|---|
| `InboxConsumer<T>` | `Princz.Outbox.Transport.MassTransit/Inbox/InboxConsumer.cs:9` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `MassTransitOutboxPublisher` | `Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxPublisher.cs:8` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `MassTransitOutboxPublisher.MessageIdPipe` | `Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxPublisher.cs:22` | Keep · would box through IPipe |
| `MassTransitOutboxServiceCollectionExtensions` | `Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxServiceCollectionExtensions.cs:7` | Keep · static utility |

## Princz.Outbox.Transport.Nats

| Type | Declaration | Decision |
|---|---|---|
| `NatsOutboxHeaders` | `Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsOutboxHeaders.cs:4` | Keep · static utility |
| `NatsOutboxPublisher` | `Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsOutboxPublisher.cs:42` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `NatsOutboxPublisherOptions` | `Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsOutboxPublisherOptions.cs:4` | Keep · inheritance, interface contract, DI, configuration or tracking |

## Princz.Outbox.Transport.RabbitMq

| Type | Declaration | Decision |
|---|---|---|
| `RabbitMqConfirmedChannel` | `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqConfirmedChannel.cs:21` | Keep · reference identity, shared state, lifecycle or singleton |
| `RabbitMqConfirmedChannel.ConfirmWaiter` | `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqConfirmedChannel.cs:290` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `RabbitMqOutboxPublisherOptions` | `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs:10` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `RabbitMqOutboxPublisher` | `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs:48` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `RabbitMqOutboxPublisher.ChannelSlot` | `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs:53` | Candidate · fixed slot array with stable index across awaits |

## Princz.Outbox.Transport.RabbitMqAmqp10

| Type | Declaration | Decision |
|---|---|---|
| `Amqp10Messages` | `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/Amqp10Messages.cs:26` | Keep · static utility |
| `Amqp10Outcomes` | `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/Amqp10Outcomes.cs:7` | Keep · static utility |
| `RabbitMqAmqp10OutboxPublisher` | `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs:65` | Keep · inheritance, interface contract, DI, configuration or tracking |
| `RabbitMqAmqp10OutboxPublisher.Sender` | `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs:68` | Keep · reference identity, shared state, lifecycle or singleton |
| `RabbitMqAmqp10OutboxPublisher.FailedOpen` | `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs:78` | Keep · atomic reference snapshot via Volatile |
| `RabbitMqAmqp10OutboxPublisher.Link` | `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs:86` | Keep · reference identity, shared state, lifecycle or singleton |
| `RabbitMqAmqp10OutboxPublisherOptions` | `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisherOptions.cs:13` | Keep · inheritance, interface contract, DI, configuration or tracking |

## samples

| Type | Declaration | Decision |
|---|---|---|
| `BillingDatabase` | `samples/Billing.Service/BillingDatabase.cs:13` | Keep · static utility |
| `BillingSerializers` | `samples/Billing.Service/BillingSerializers.cs:15` | Keep · static utility |
| `OrderPlacedPaymentConsumer` | `samples/Billing.Service/OrderPlacedPaymentConsumer.cs:13` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `OrderPlaced` | `samples/Contracts/OrderPlaced.cs:13` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `OrderCancelled` | `samples/Contracts/OrderPlaced.cs:32` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `OrderTopology` | `samples/Contracts/OrderPlaced.cs:44` | Keep · static utility |
| `PaymentCaptured` | `samples/Contracts/PaymentCaptured.cs:18` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `PaymentTopology` | `samples/Contracts/PaymentCaptured.cs:33` | Keep · static utility |
| `SampleEvents` | `samples/Contracts/PaymentCaptured.cs:39` | Keep · static utility |
| `InitialCreate` | `samples/Orders.Api/Migrations/20261113000153_InitialCreate.cs:9` | Keep · EF migration/model snapshot inheritance |
| `InitialCreate` | `samples/Orders.Api/Migrations/20261113000153_InitialCreate.Designer.cs:16` | Keep · EF migration/model snapshot inheritance |
| `OutboxPostCreate` | `samples/Orders.Api/Migrations/20261113000154_OutboxPostCreate.cs:16` | Keep · EF migration/model snapshot inheritance |
| `OrderStatusAndVersion` | `samples/Orders.Api/Migrations/20261113070240_OrderStatusAndVersion.cs:8` | Keep · EF migration/model snapshot inheritance |
| `OrderStatusAndVersion` | `samples/Orders.Api/Migrations/20261113070240_OrderStatusAndVersion.Designer.cs:16` | Keep · EF migration/model snapshot inheritance |
| `OrdersDbContextModelSnapshot` | `samples/Orders.Api/Migrations/OrdersDbContextModelSnapshot.cs:14` | Keep · EF migration/model snapshot inheritance |
| `OrdersDbContext` | `samples/Orders.Api/OrdersDbContext.cs:12` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Order` | `samples/Orders.Api/OrdersDbContext.cs:33` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `OrderStatus` | `samples/Orders.Api/OrdersDbContext.cs:43` | Keep · static utility |
| `DesignTimeOrdersDbContextFactory` | `samples/Orders.Api/OrdersDbContext.cs:50` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `PlaceOrder` | `samples/Orders.Api/Program.cs:107` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `CancelOrder` | `samples/Orders.Api/Program.cs:112` | Candidate outside production · value-shaped DTO, check null/default/serializer contracts |
| `OrderEvents` | `samples/Orders.Api/Program.cs:114` | Keep · static utility |
| `FaultInjectingPublisher` | `samples/Orders.Worker/FaultInjectingPublisher.cs:21` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `SampleTelemetry` | `samples/Shared/SampleTelemetry.cs:17` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `SampleTelemetryLogger` | `samples/Shared/SampleTelemetry.cs:72` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `SampleTelemetryExtensions` | `samples/Shared/SampleTelemetry.cs:88` | Keep · static utility |
| `InitialCreate` | `samples/Shipping.Consumer/Migrations/20261113000212_InitialCreate.cs:9` | Keep · EF migration/model snapshot inheritance |
| `InitialCreate` | `samples/Shipping.Consumer/Migrations/20261113000212_InitialCreate.Designer.cs:16` | Keep · EF migration/model snapshot inheritance |
| `OutboxPostCreate` | `samples/Shipping.Consumer/Migrations/20261113000213_OutboxPostCreate.cs:16` | Keep · EF migration/model snapshot inheritance |
| `ShipmentStatusVersionPaid` | `samples/Shipping.Consumer/Migrations/20261113070558_ShipmentStatusVersionPaid.cs:9` | Keep · EF migration/model snapshot inheritance |
| `ShipmentStatusVersionPaid` | `samples/Shipping.Consumer/Migrations/20261113070558_ShipmentStatusVersionPaid.Designer.cs:16` | Keep · EF migration/model snapshot inheritance |
| `ShippingDbContextModelSnapshot` | `samples/Shipping.Consumer/Migrations/ShippingDbContextModelSnapshot.cs:14` | Keep · EF migration/model snapshot inheritance |
| `OrderPlacedConsumer` | `samples/Shipping.Consumer/OrderPlacedConsumer.cs:16` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `OrderCancelledConsumer` | `samples/Shipping.Consumer/OrderPlacedConsumer.cs:40` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `PaymentCapturedConsumer` | `samples/Shipping.Consumer/OrderPlacedConsumer.cs:64` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ShippingDbContext` | `samples/Shipping.Consumer/ShippingDbContext.cs:11` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `Shipment` | `samples/Shipping.Consumer/ShippingDbContext.cs:34` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
| `ShipmentStatus` | `samples/Shipping.Consumer/ShippingDbContext.cs:46` | Keep · static utility |
| `DesignTimeShippingDbContextFactory` | `samples/Shipping.Consumer/ShippingDbContext.cs:53` | Keep workload/lifecycle · adapter, service, event, mutable model or other reference-shaped data |
