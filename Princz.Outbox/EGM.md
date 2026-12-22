# Princz.Outbox

## Overview
This project is the core runtime of the library, which implements the transactional outbox and inbox patterns. On the
producer side, an event is stored in the database in the same transaction as the business data. The workers in this
project then read the stored events and send them through a publisher. On the consumer side, the inbox processor skips
messages for which the consumer already has a committed marker.

The project contains the dispatcher, the hosted services, the transport-neutral inbox processor, the JSON serializer,
the wire formats for other messaging frameworks, and the telemetry. It contains no SQL and no broker client. Storage
comes from [Princz.Outbox.Persistence.Npgsql](../Princz.Outbox.Persistence.Npgsql/EGM.md) or
[Princz.Outbox.Persistence.EFCore](../Princz.Outbox.Persistence.EFCore/EGM.md), and publishers come from the Transport
packages. The contracts between them are in [Princz.Outbox.Abstractions](../Princz.Outbox.Abstractions/EGM.md).

- Target framework: `net10.0`. [Princz.Outbox.csproj:net10.0]
- Package dependencies: `CommunityToolkit.Diagnostics`, `Microsoft.Extensions.Hosting.Abstractions`,
  `Microsoft.Extensions.ObjectPool` and `Microsoft.Extensions.Options`. [Princz.Outbox.csproj:PackageReference]
- Project dependencies: [Princz.Outbox.Abstractions](../Princz.Outbox.Abstractions/EGM.md).
  [Princz.Outbox.csproj:ProjectReference]
- The project is packed as `Princz.Outbox`. It has no README.md of its own, so the package carries the
  [repository README](../README.md).

The only source file in the project root is `Global.cs`, which holds assembly attributes. Public and internal types of
the subdirectories are named in their own contracts. All of them use the namespace `Princz.Outbox`, except those in
Threading. The subdirectories run hosted services, write metrics and logs, and keep static caches; their contracts list
these side effects.

## Interface
- The project root declares no types. `Global.cs` makes the internal types visible to the two persistence packages, the
  seven transport packages, the test project and four tuning and benchmark assemblies. [Global.cs:InternalsVisibleTo]
- Subdirectory [Outbox](./Outbox/EGM.md) contains the dispatcher, the workers, the cleanup service, the options and the
  dependency injection entry points.
- Subdirectory [Inbox](./Inbox/EGM.md) contains `InboxProcessor`, which deduplicates deliveries, and the default
  consumer ids.
- Subdirectory [Serialization](./Serialization/EGM.md) contains the JSON serializer and the selection of a serializer
  per message type.
- Subdirectory [Interop](./Interop/EGM.md) contains the wire formats with which the direct publishers reach MassTransit
  and Wolverine consumers.
- Subdirectory [Telemetry](./Telemetry/EGM.md) contains the metrics and the activity source.
- Subdirectory [Threading](./Threading/EGM.md) contains the internal async method builder with a shared pool.
- Subdirectory [Utils](./Utils/EGM.md) contains the message type registry, the enqueue checks and the log messages.

## Invariants
- Only the 14 assemblies that `Global.cs` names can use internal types. A new or renamed package, test or benchmark
  assembly that needs them must get its own entry. [Global.cs:InternalsVisibleTo]
- All packages of the repository are built, versioned and released together, because they use each other's internal
  members. The build pins the dependency between them to the exact version, so do not mix versions. [Global.cs:released]
  [Directory.Build.targets:PinSiblingPackageVersions]
- A change to an internal member can break another package of the repository. Search all projects for callers before you
  change one. [Global.cs:internals]
- This project must not reference a persistence, transport or codec package. `PackageBoundaryTests` checks the
  references of each assembly. [Princz.Outbox.csproj:ProjectReference]
  [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:Runtime_ReferencesOnlyTheAbstractions]
- `THIRD-PARTY-NOTICES.md` is packed at the root of the package, because the licenses of adapted code must travel with
  it. See [THIRD-PARTY-NOTICES.md](./THIRD-PARTY-NOTICES.md). [Princz.Outbox.csproj:PackagePath]

## Side Effects
- None

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~PackageBoundaryTests|FullyQualifiedName~OutboxRegistrationCompatibilityTests"`
  from the repository root, for the tests that cover this directory.
