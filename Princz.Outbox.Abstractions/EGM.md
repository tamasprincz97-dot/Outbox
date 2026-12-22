# Princz.Outbox.Abstractions

## Overview
This project is the contract package of the library. It contains the event interfaces and ids, and the interfaces that a
storage, a publisher, a serializer or an inbox repository implements. It has no hosting, database or broker dependency,
so an assembly that only defines events, or a custom storage or transport, can reference it alone. The project root has
no source files.

All types are public, and all use the namespace `Princz.Outbox`, whatever their directory. The code here is interfaces,
value types and a few helpers; the runtime is in [Princz.Outbox](../Princz.Outbox/EGM.md), which depends on this
project.

- Target framework: `net10.0`. [Princz.Outbox.Abstractions.csproj:net10.0]
- Package dependencies: `ByteAether.Ulid`, which generates the event ids.
  [Princz.Outbox.Abstractions.csproj:ByteAether.Ulid]
- Project dependencies: none. `PackageBoundaryTests` checks which assemblies each package references.
- `AllowUnsafeBlocks` is on only because `[SkipLocalsInit]` needs it. The project has no unsafe code.
  [Princz.Outbox.Abstractions.csproj:AllowUnsafeBlocks]
- The project is packed as `Princz.Outbox.Abstractions`. It has no README.md of its own, so the package carries the
  [repository README](../README.md).

## Subdirectories & Boundaries
- Outbox: [./Outbox/EGM.md](./Outbox/EGM.md) - The event, unit of work, storage, publisher and notifier contracts. They
  define how a message is written, claimed, published and completed.
- Inbox: [./Inbox/EGM.md](./Inbox/EGM.md) - The repository and session contracts for deduplicating deliveries,
  and the exception for a timed-out claim.
- Serialization: [./Serialization/EGM.md](./Serialization/EGM.md) - The serializer contracts, the stored format and
  encoding values, and their mapping to AMQP headers.
- Utils: [./Utils/EGM.md](./Utils/EGM.md) - `OutboxMessageIds`, which creates, reads and checks the time-ordered event
  ids.

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~PackageBoundaryTests"`
  from the repository root, for the tests that cover this directory.
