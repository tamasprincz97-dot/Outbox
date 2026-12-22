# Princz.Outbox.Transport.RabbitMqAmqp10

## Overview
This package publishes outbox rows directly to RabbitMQ over AMQP 1.0. It implements the publisher contract of the outbox
with `RabbitMqAmqp10OutboxPublisher`, which reports the broker's outcome and reason for each message. Unlike the AMQP 0.9.1
package, [Princz.Outbox.Transport.RabbitMq](../Princz.Outbox.Transport.RabbitMq/EGM.md), it opens and owns its connection
and has no batch publish method.

Project facts, from `Princz.Outbox.Transport.RabbitMqAmqp10.csproj`:
- The target framework is `net10.0` and the package version is 0.1.0.
- The only package dependency is `RabbitMQ.AMQP.Client`. Its version is set in `Directory.Packages.props` at the repository
  root.
- The only project dependency is [Princz.Outbox](../Princz.Outbox/EGM.md).
- The project has no README of its own, so the package contains the repository's README.

## Interface
- The public types are `RabbitMqAmqp10OutboxPublisher`, `RabbitMqAmqp10OutboxPublisherOptions` and the enum
  `RabbitMqAmqp10IdFormat`.
  [Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisherOptions.cs:RabbitMqAmqp10IdFormat]
- `Global.cs` is the only source file in this directory. It declares no types and only grants other assemblies access to the
  internal types. [Global.cs:InternalsVisibleTo]
- Subdirectory Outbox: [./Outbox/EGM.md](./Outbox/EGM.md) - It contains the publisher, its options, its message building and
  its outcome mapping.

## Invariants
- Public types must be in the namespace `Princz.Outbox.Transport.RabbitMqAmqp10`, although the project's root namespace is
  `Princz.Outbox`. A test checks this.
  [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:EachPackage_DeclaresItsTypesInItsOwnNamespace]
- Of the storage, broker, codec and outbox packages, the assembly may reference only `Princz.Outbox`,
  `Princz.Outbox.Abstractions`, `RabbitMQ.AMQP.Client` and the `Amqp.Net` assembly that the client brings. A test checks
  this. [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:TransportRabbitMqAmqp10_ReferencesOnlyTheAmqp10Client]
- The internal types are visible to `Princz.Outbox.Test`, `Outbox.Tuning`, `Princz.Outbox.Benchmark` and `E12.SplitLayout`,
  so a change to an internal member can break those projects. [Global.cs:InternalsVisibleTo]

The rules for publishing, links, outcomes and client package updates are in the
[publisher contract](./Outbox/BackgroundService/EGM.md).

## Side Effects
- The code in this directory itself has none. The publisher opens a connection and sender links to the broker, as its
  [contract](./Outbox/BackgroundService/EGM.md) describes.
  [Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs:AmqpConnection]

## Verification
The library has one test project, and it needs Docker (Testcontainers). Run from the repository root:
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- All AMQP 1.0 tests:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqAmqp10|FullyQualifiedName~Amqp10MessagesTests|FullyQualifiedName~Amqp10OutcomesTests"`
- Package boundary tests only:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~PackageBoundaryTests"`
