# EF Core Inbox Session

## Overview
This directory holds the public session type of the EF Core inbox. A handler that receives an
`IInboxProcessingSession` uses these types to reach the `DbContext` whose transaction holds the inbox marker, so that
its business changes commit with the marker. The repository that creates the sessions is in the `EFCore` subdirectory.

## Interface
- `IEFCoreInboxProcessingSession` is public. It extends `IInboxProcessingSession` from Princz.Outbox.Abstractions with
  a non-null `DbContext` property. [IEFCoreInboxProcessingSession.cs:IEFCoreInboxProcessingSession]
- `EFCoreInboxProcessingSessionExtensions` is public. It adds the extension property `DbContext` to every
  `IInboxProcessingSession`, so a handler can write `session.DbContext` without a cast.
  [IEFCoreInboxProcessingSession.cs:EFCoreInboxProcessingSessionExtensions]
- `GetDbContext<TContext>()` is a public extension method of every `IInboxProcessingSession`. It returns the context of the
  session as `TContext`, for `outbox.For(session.GetDbContext<TContext>()).Stage(message)` in a handler.
  [IEFCoreInboxProcessingSession.cs:GetDbContext]
- Subdirectory: [EFCore](./EFCore/EGM.md) contains the internal repository that claims messages and creates the
  sessions. [Princz.Outbox.Persistence.EFCore/Inbox/Repository/EFCore/EFCoreInboxRepository.cs:EFCoreInboxRepository]

## Invariants
- The session owns the transaction of its `DbContext`. Callers must not commit or dispose it. This is documented and
  not enforced. [IEFCoreInboxProcessingSession.cs:DbContext]
- Business changes must be tracked by this `DbContext`, or be written with commands on the session's `Transaction`, and
  completed with `CommitAsync`. Changes made outside that transaction do not commit atomically with the marker.
  [Princz.Outbox.Abstractions/Inbox/Repository/IInboxProcessingSession.cs:Transaction]
- The extension property is nullable. It returns null, and does not throw, when the session is not an EF Core one, for
  example a direct Npgsql session. [IEFCoreInboxProcessingSession.cs:EFCoreInboxProcessingSessionExtensions]
- `GetDbContext<TContext>()` throws `InvalidOperationException` when the session is not an EF Core one, or when its context
  is not a `TContext`. [IEFCoreInboxProcessingSession.cs:GetDbContext]

## Side Effects
- None

## Verification
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~InboxProcessingTests|FullyQualifiedName~PackageBoundaryTests|FullyQualifiedName~DbContextOutboxTests"`
- Full suite: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Run both from the repository root. They need Docker (Testcontainers).
