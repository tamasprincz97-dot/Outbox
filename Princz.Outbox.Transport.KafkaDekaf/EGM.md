# Princz.Outbox.Transport.KafkaDekaf

## Overview
This project is the NuGet package that publishes outbox messages directly to Kafka through Dekaf, a Kafka client written
in C#. It is an alternative to [Princz.Outbox.Transport.Kafka](../Princz.Outbox.Transport.Kafka/EGM.md) for hosts that
do not want a native library. Both packages write the same headers and values, so consumers can read messages from
either one.

The project root contains only `Global.cs`, which holds assembly attributes. All types are under `Outbox`.

## Interface
- Subdirectory Outbox: [./Outbox/EGM.md](./Outbox/EGM.md). The public types are `KafkaDekafOutboxPublisher`,
  `KafkaDekafOutboxPublisherOptions` and `KafkaDekafOutboxHeaders`.
  [Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisher.cs:KafkaDekafOutboxPublisher]
- The package is `Princz.Outbox.Transport.KafkaDekaf`, version 0.1.0, licensed under MIT.
  [Princz.Outbox.Transport.KafkaDekaf.csproj:PackageId]
- The target framework is `net10.0`. [Princz.Outbox.Transport.KafkaDekaf.csproj:TargetFramework]
- The only package dependency is `Dekaf`. Its version is set in `Directory.Packages.props`.
  [Princz.Outbox.Transport.KafkaDekaf.csproj:PackageReference]
- The only project dependency is [Princz.Outbox](../Princz.Outbox/EGM.md), which brings in
  [Princz.Outbox.Abstractions](../Princz.Outbox.Abstractions/EGM.md), where the publisher interfaces are defined.
  [Princz.Outbox.Transport.KafkaDekaf.csproj:ProjectReference]
- The package has no registration method. The host creates the publisher and registers it as `IOutboxPublisher`.
  [Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisher.cs:IOutboxBatchPublisher]

## Invariants
- Exported types must be in the namespace `Princz.Outbox.Transport.KafkaDekaf`, although the project's root namespace is
  `Princz.Outbox`. A test enforces this.
  [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:EachPackage_DeclaresItsTypesInItsOwnNamespace]
- The assembly must not reference the Confluent package, so that a host that chose Dekaf ships no native library. A test
  enforces this. [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:TransportKafkaDekaf_ReferencesOnlyTheDekafClient]
- The header names and values must stay equal to those of the Confluent publisher, so that consumers can read both.
  [Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisherOptions.cs:KafkaDekafOutboxHeaders]
- The code relies on internal behaviour of Dekaf 1.29.0, such as its request size limit and its flush. Check the notes
  in the publisher before changing the version.
  [Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisher.cs:ShouldDeferPartialBatchSeal]
- The code uses internal types of `Princz.Outbox`, so that assembly must keep this one in its friend list.
  [Princz.Outbox/Global.cs:Princz.Outbox.Transport.KafkaDekaf]
- The internals of this assembly are visible only to `Princz.Outbox.Test`, `Outbox.Tuning`, `Princz.Outbox.Benchmark`
  and `E12.SplitLayout`. [Global.cs:InternalsVisibleTo]
- The rules for configuration, delivery outcomes and disposal are in
  [the publisher contract](./Outbox/BackgroundService/EGM.md).
  [Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisher.cs:Classify]

## Side Effects
- The publisher connects to Kafka on the first publish and sends records. The details are in
  [the publisher contract](./Outbox/BackgroundService/EGM.md). The files in the project root have no side effects.
  [Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisher.cs:InitializeAsync]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. It needs Docker
  (Testcontainers).
- Narrowed run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~KafkaDekafOutboxPublisherTests|FullyQualifiedName~KafkaDekafHandOverTests|FullyQualifiedName~KafkaDekafDispatchTests|FullyQualifiedName~PackageBoundaryTests"`
