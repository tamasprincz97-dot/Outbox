# Princz.Outbox.Transport.Kafka

## Overview
This project is the NuGet package that publishes outbox messages directly to Kafka through the Confluent.Kafka client. A
host uses it when it wants Kafka without a messaging framework. The core package reads rows and decides about retries;
this package sends the bytes and reports what happened to each message.

The project root contains only `Global.cs`, which holds assembly attributes. All types are under `Outbox`.

## Interface
- Subdirectory Outbox: [./Outbox/EGM.md](./Outbox/EGM.md). The public types are `KafkaOutboxPublisher`,
  `KafkaOutboxPublisherOptions` and `KafkaOutboxHeaders`.
  [Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaOutboxPublisher.cs:KafkaOutboxPublisher]
- The package is `Princz.Outbox.Transport.Kafka`, version 0.1.0, licensed under MIT.
  [Princz.Outbox.Transport.Kafka.csproj:PackageId]
- The target framework is `net10.0`. [Princz.Outbox.Transport.Kafka.csproj:TargetFramework]
- The only package dependency is `Confluent.Kafka`. Its version is set in `Directory.Packages.props`.
  [Princz.Outbox.Transport.Kafka.csproj:PackageReference]
- The only project dependency is [Princz.Outbox](../Princz.Outbox/EGM.md), which brings in
  [Princz.Outbox.Abstractions](../Princz.Outbox.Abstractions/EGM.md), where the publisher interfaces are defined.
  [Princz.Outbox.Transport.Kafka.csproj:ProjectReference]
- The package has no registration method. The host creates the publisher and registers it as `IOutboxPublisher`.
  [Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaOutboxPublisher.cs:IOutboxBatchPublisher]

## Invariants
- Exported types must be in the namespace `Princz.Outbox.Transport.Kafka`, although the project's root namespace is
  `Princz.Outbox`. A test enforces this.
  [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:EachPackage_DeclaresItsTypesInItsOwnNamespace]
- Among storage, broker and codec libraries, the assembly may reference only Confluent.Kafka and the core packages. A
  test enforces this. [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:TransportKafka_ReferencesOnlyTheKafkaClient]
- The code uses internal types of `Princz.Outbox`, so that assembly must keep this one in its friend list.
  [Princz.Outbox/Global.cs:Princz.Outbox.Transport.Kafka]
- The internals of this assembly are visible only to `Princz.Outbox.Test`, `Outbox.Tuning`, `Princz.Outbox.Benchmark`
  and `E12.SplitLayout`. [Global.cs:InternalsVisibleTo]
- The rules for configuration, delivery outcomes and disposal are in
  [the publisher contract](./Outbox/BackgroundService/EGM.md).
  [Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaOutboxPublisher.cs:Classify]

## Side Effects
- The publisher opens Kafka producers and sends records. The details are in
  [the publisher contract](./Outbox/BackgroundService/EGM.md). The files in the project root have no side effects.
  [Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaOutboxPublisher.cs:TryProduce]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. It needs Docker
  (Testcontainers).
- Narrowed run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~KafkaOutboxPublisherTests|FullyQualifiedName~KafkaOutboxPublisherBookkeepingTests|FullyQualifiedName~KafkaBatchPublishTests|FullyQualifiedName~KafkaDispatchTests|FullyQualifiedName~PackageBoundaryTests"`
