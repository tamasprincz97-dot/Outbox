# Princz.Outbox.Transport.RabbitMq

## Overview
This package publishes outbox rows directly to RabbitMQ over AMQP 0.9.1, without a messaging framework. It implements the
publisher contract of the outbox with `RabbitMqOutboxPublisher`, which tracks a broker confirm for each message. The host
supplies an open connection, or a function that opens one on the first publish, and the outbox dispatcher supplies the rows. For AMQP 1.0, see the sibling package
[Princz.Outbox.Transport.RabbitMqAmqp10](../Princz.Outbox.Transport.RabbitMqAmqp10/EGM.md).

Project facts, from `Princz.Outbox.Transport.RabbitMq.csproj`:
- The target framework is `net10.0` and the package version is 0.2.0.
- The only package dependency is `RabbitMQ.Client`. Its version is set in `Directory.Packages.props` at the repository root.
- The only project dependency is [Princz.Outbox](../Princz.Outbox/EGM.md).
- The project has no README of its own, so the package contains the repository's README.

## Interface
- The public types are `RabbitMqOutboxPublisher`, `RabbitMqOutboxPublisherOptions` and
  `RabbitMqOutboxServiceCollectionExtensions`, whose `AddRabbitMqOutboxPublisher` registers a publisher that connects on
  its first publish.
  [Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs:RabbitMqOutboxPublisher]
  [Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxServiceCollectionExtensions.cs:AddRabbitMqOutboxPublisher]
- `Global.cs` is the only source file in this directory. It declares no types and only grants other assemblies access to the
  internal types. [Global.cs:InternalsVisibleTo]
- Subdirectory Outbox: [./Outbox/EGM.md](./Outbox/EGM.md) - It contains the publisher, its options and its confirm tracking.

## Invariants
- Public types must be in the namespace `Princz.Outbox.Transport.RabbitMq`, although the project's root namespace is
  `Princz.Outbox`. A test checks this.
  [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:EachPackage_DeclaresItsTypesInItsOwnNamespace]
- Of the storage, broker, codec and outbox packages, the assembly may reference only `Princz.Outbox`,
  `Princz.Outbox.Abstractions` and `RabbitMQ.Client`. A test checks this.
  [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:TransportRabbitMq_ReferencesOnlyTheRabbitMqClient]
- The internal types are visible to `Princz.Outbox.Test`, `Outbox.Tuning`, `Princz.Outbox.Benchmark` and `E12.SplitLayout`,
  so a change to an internal member can break those projects. [Global.cs:InternalsVisibleTo]

The rules for publishing, isolation and disposal are in the
[publisher contract](./Outbox/BackgroundService/EGM.md).

## Side Effects
- The code in this directory itself has none. The publisher opens channels on the host's connection, or on the one its
  `connect` function returns, and publishes to the broker, as its [contract](./Outbox/BackgroundService/EGM.md) describes.
  [Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs:CreateChannelAsync]

## Verification
The library has one test project, and it needs Docker (Testcontainers). Run from the repository root:
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Publisher tests only:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqOutboxPublisherTests|FullyQualifiedName~RabbitMqBatchPublishTests|FullyQualifiedName~RabbitMqPublisherFastPathTests|FullyQualifiedName~SharedChannelDispatchTests|FullyQualifiedName~BrokerOutageTests|FullyQualifiedName~RabbitMqConnectOnFirstUse|FullyQualifiedName~RabbitMqStalledDestination|FullyQualifiedName~RabbitMqConfirmRingTests"`
- Package boundary tests only:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~PackageBoundaryTests"`
