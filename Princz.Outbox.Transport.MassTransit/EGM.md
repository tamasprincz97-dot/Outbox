# Princz.Outbox.Transport.MassTransit

## Overview
This project is the NuGet package that connects the outbox and the inbox to MassTransit. On the sending side it
publishes stored rows through the MassTransit bus. On the receiving side it offers base classes and a filter that
deduplicate deliveries by message and consumer id.

The project root contains only `Global.cs`, which holds assembly attributes. The types are under `Outbox` and `Inbox`.
The two sides can be used separately: a service that only consumes needs only the inbox types.

## Interface
- Subdirectory Outbox: [./Outbox/EGM.md](./Outbox/EGM.md). It holds the public `MassTransitOutboxPublisher` and its
  registration method `AddMassTransitOutboxPublisher`.
  [Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxServiceCollectionExtensions.cs:AddMassTransitOutboxPublisher]
- Subdirectory Inbox: [./Inbox/EGM.md](./Inbox/EGM.md). It holds the public `InboxConsumer<T>`, `InboxBatchConsumer<T>`
  and `InboxFilter<T>`. [Princz.Outbox.Transport.MassTransit/Inbox/InboxConsumer.cs:InboxConsumer]
- The package is `Princz.Outbox.Transport.MassTransit`, version 0.1.0, licensed under MIT.
  [Princz.Outbox.Transport.MassTransit.csproj:PackageId]
- The target framework is `net10.0`. [Princz.Outbox.Transport.MassTransit.csproj:TargetFramework]
- The package dependencies are `MassTransit` and `CommunityToolkit.Diagnostics`. Their versions are set in
  `Directory.Packages.props`. [Princz.Outbox.Transport.MassTransit.csproj:PackageReference]
- The only project dependency is [Princz.Outbox](../Princz.Outbox/EGM.md), which brings in
  [Princz.Outbox.Abstractions](../Princz.Outbox.Abstractions/EGM.md).
  [Princz.Outbox.Transport.MassTransit.csproj:ProjectReference]
- The inbox types need an `IInboxRepository`, which comes from
  [Princz.Outbox.Persistence.EFCore](../Princz.Outbox.Persistence.EFCore/EGM.md) or
  [Princz.Outbox.Persistence.Npgsql](../Princz.Outbox.Persistence.Npgsql/EGM.md).
  [Princz.Outbox.Transport.MassTransit/Inbox/InboxConsumer.cs:IInboxRepository]

## Invariants
- The MassTransit version must stay in the range from 8.3.6 up to, but not including, 9.0. Version 9 needs a paid
  licence. [Directory.Packages.props:MassTransitFloor]
- Exported types must be in the namespace `Princz.Outbox.Transport.MassTransit`, although the project's root namespace
  is `Princz.Outbox`. A test enforces this.
  [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:EachPackage_DeclaresItsTypesInItsOwnNamespace]
- Among storage, broker and codec libraries, the assembly may reference only MassTransit and the core packages. In
  particular it must not reference a persistence package. A test enforces this.
  [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:TransportMassTransit_ReferencesOnlyMassTransit]
- The message id that the publisher sends and the `OutboxMessageId` that the inbox reads must be the same outbox row id.
  [Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxPublisher.cs:MessageIdPipe]
- The code uses internal types of `Princz.Outbox`, so that assembly must keep this one in its friend list.
  [Princz.Outbox/Global.cs:Princz.Outbox.Transport.MassTransit]
- The internals of this assembly are visible only to `Princz.Outbox.Test`, `Outbox.Tuning`, `Princz.Outbox.Benchmark`
  and `E12.SplitLayout`. [Global.cs:InternalsVisibleTo]
- The detailed rules are in [the publisher contract](./Outbox/BackgroundService/EGM.md) and
  [the inbox contract](./Inbox/EGM.md). [Princz.Outbox.Transport.MassTransit/Inbox/InboxFilter.cs:InboxFilter]

## Side Effects
- The publisher sends messages through the host's MassTransit bus.
  [Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxPublisher.cs:Publish]
- The inbox types write marker rows through the inbox repository. The files in the project root have no side effects.
  [Princz.Outbox.Transport.MassTransit/Inbox/InboxConsumer.cs:ProcessAsync]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. It needs Docker
  (Testcontainers).
- Narrowed run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~MassTransitOutboxPublisherTests|FullyQualifiedName~InboxFilterTests|FullyQualifiedName~InboxConsumerIdTests|FullyQualifiedName~InboxEndToEndTests|FullyQualifiedName~PackageBoundaryTests|FullyQualifiedName~InboxProcessingTests|FullyQualifiedName~InboxIdempotencyTests"`
