# Princz.Outbox.Transport.Wolverine

## Overview
This project is the NuGet package that publishes outbox messages through Wolverine to RabbitMQ. A host uses it when it
already configures its RabbitMQ endpoints in Wolverine and wants the outbox to send through them. The package covers
publishing only and contains no inbox types, although its package tags include `inbox`.

The project root contains only `Global.cs`, which holds assembly attributes. All types are under `Outbox`.

## Interface
- Subdirectory Outbox: [./Outbox/EGM.md](./Outbox/EGM.md). The public types are
  `WolverineOutboxServiceCollectionExtensions`, `WolverineOutboxPublisherOptions` and `WolverineOutboxPublisher`.
  [Princz.Outbox.Transport.Wolverine/Outbox/BackgroundService/WolverineOutboxPublisher.cs:WolverineOutboxPublisher]
- Hosts start with `AddWolverineOutboxPublisher`, because the publisher has no public constructor.
  [Princz.Outbox.Transport.Wolverine/Outbox/BackgroundService/WolverineOutboxServiceCollectionExtensions.cs:AddWolverineOutboxPublisher]
- The package is `Princz.Outbox.Transport.Wolverine`, version 0.1.0, licensed under MIT.
  [Princz.Outbox.Transport.Wolverine.csproj:PackageId]
- The target framework is `net10.0`. [Princz.Outbox.Transport.Wolverine.csproj:TargetFramework]
- The package dependencies are `WolverineFx` and `WolverineFx.RabbitMQ`. Their versions are set in
  `Directory.Packages.props`. [Princz.Outbox.Transport.Wolverine.csproj:PackageReference]
- The only project dependency is [Princz.Outbox](../Princz.Outbox/EGM.md), which brings in
  [Princz.Outbox.Abstractions](../Princz.Outbox.Abstractions/EGM.md), where the publisher interface is defined.
  [Princz.Outbox.Transport.Wolverine.csproj:ProjectReference]

## Invariants
- Exported types must be in the namespace `Princz.Outbox.Transport.Wolverine`, although the project's root namespace is
  `Princz.Outbox`. A test enforces this.
  [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:EachPackage_DeclaresItsTypesInItsOwnNamespace]
- Among storage, broker and codec libraries, the assembly may reference only Wolverine, its RabbitMQ transport and the
  core packages. A test rejects other known libraries of these kinds. It matches by name prefix, so it does not catch a
  reference to another `Wolverine.*` or `Princz.Outbox.*` assembly.
  [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:TransportWolverine_ReferencesOnlyWolverineAndTheCore]
- The documentation of the startup check describes the endpoint modes of Wolverine 6.59.1. Check that behaviour again
  before changing the version. `WolverineGuardFactsTests` tests the Wolverine behaviour that the check relies on.
  [Princz.Outbox.Test/TestCases/WolverineGuardFactsTests.cs:6.59.1]
- The code uses internal types of `Princz.Outbox`, so that assembly must keep this one in its friend list.
  [Princz.Outbox/Global.cs:Princz.Outbox.Transport.Wolverine]
- The internals of this assembly are visible only to `Princz.Outbox.Test`, `Outbox.Tuning`, `Princz.Outbox.Benchmark`
  and `E12.SplitLayout`. [Global.cs:InternalsVisibleTo]
- The required Wolverine settings and the publishing rules are in
  [the publisher contract](./Outbox/BackgroundService/EGM.md).
  [Princz.Outbox.Transport.Wolverine/Outbox/BackgroundService/WolverineOutboxGuard.cs:StartedAsync]

## Side Effects
- The package sends messages through Wolverine's RabbitMQ endpoints and adds a metadata rule to the host's Wolverine
  options. The details are in [the publisher contract](./Outbox/BackgroundService/EGM.md). The files in the project root
  have no side effects.
  [Princz.Outbox.Transport.Wolverine/Outbox/BackgroundService/WolverineOutboxGuard.cs:MetadataRules]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. It needs Docker
  (Testcontainers).
- Narrowed run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~WolverineOutboxPublisherTests|FullyQualifiedName~WolverineSendMetadataTests|FullyQualifiedName~WolverineGuardFactsTests|FullyQualifiedName~PackageBoundaryTests"`
