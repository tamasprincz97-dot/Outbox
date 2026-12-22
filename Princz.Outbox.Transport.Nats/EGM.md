# Princz.Outbox.Transport.Nats

## Overview
This project is the NuGet package that publishes outbox messages directly to NATS JetStream through the NATS.Net client.
The core package reads rows and decides about retries; this package sends the bytes and reports what the stream
answered. The host supplies the NATS connection and the stream.

The project root contains only `Global.cs`, which holds assembly attributes. All types are under `Outbox`.

## Interface
- Subdirectory Outbox: [./Outbox/EGM.md](./Outbox/EGM.md). The public types are `NatsOutboxPublisher`,
  `NatsOutboxPublisherOptions` and `NatsOutboxHeaders`.
  [Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsOutboxPublisher.cs:NatsOutboxPublisher]
- The package is `Princz.Outbox.Transport.Nats`, version 0.1.0, licensed under MIT.
  [Princz.Outbox.Transport.Nats.csproj:PackageId]
- The target framework is `net10.0`. [Princz.Outbox.Transport.Nats.csproj:TargetFramework]
- The only package dependency is `NATS.Client.JetStream`. Its version is set in `Directory.Packages.props`.
  [Princz.Outbox.Transport.Nats.csproj:PackageReference]
- The only project dependency is [Princz.Outbox](../Princz.Outbox/EGM.md), which brings in
  [Princz.Outbox.Abstractions](../Princz.Outbox.Abstractions/EGM.md), where the publisher interfaces are defined.
  [Princz.Outbox.Transport.Nats.csproj:ProjectReference]
- The package has no registration method. The host creates the publisher and registers it as `IOutboxPublisher`.
  [Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsOutboxPublisher.cs:IOutboxBatchPublisher]

## Invariants
- Exported types must be in the namespace `Princz.Outbox.Transport.Nats`, although the project's root namespace is
  `Princz.Outbox`. A test enforces this.
  [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:EachPackage_DeclaresItsTypesInItsOwnNamespace]
- Among storage, broker and codec libraries, the assembly may reference only the NATS client and the core packages. A
  test enforces this. [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:TransportNats_ReferencesOnlyTheNatsClient]
- The code uses internal types of `Princz.Outbox`, so that assembly must keep this one in its friend list.
  [Princz.Outbox/Global.cs:Princz.Outbox.Transport.Nats]
- The internals of this assembly are visible only to `Princz.Outbox.Test`, `Outbox.Tuning`, `Princz.Outbox.Benchmark`
  and `E12.SplitLayout`. [Global.cs:InternalsVisibleTo]
- The rules for configuration, outcomes and disposal are in [the publisher contract](./Outbox/BackgroundService/EGM.md).
  [Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsOutboxPublisher.cs:Classify]

## Side Effects
- The publisher sends NATS requests on the host's connection. The details are in
  [the publisher contract](./Outbox/BackgroundService/EGM.md). The files in the project root have no side effects.
  [Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsOutboxPublisher.cs:RequestAsync]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. It needs Docker
  (Testcontainers).
- Narrowed run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~NatsOutboxPublisherTests|FullyQualifiedName~NatsOutboxPublisherPreparationTests|FullyQualifiedName~NatsBatchPublishTests|FullyQualifiedName~NatsDispatchTests|FullyQualifiedName~PackageBoundaryTests|FullyQualifiedName~NatsOutboxPublisherInFlightTests|FullyQualifiedName~NatsWireFormatTests"`
