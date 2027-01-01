# Outbox Unit of Work Contracts

## Overview
This directory defines the producer side of the outbox. A producer creates a unit of work, adds events to it and
commits. The events are stored in the same database transaction as the producer's business writes, so either both are
saved or neither is.

Both interfaces are public and are in the namespace `Princz.Outbox`. They expose no connection or `DbContext`. The
Npgsql units expose their connection and transaction through `INpgsqlOutboxUnitOfWork`. The EF Core unit exposes neither
its context nor its transaction. To save business entities with EF Core, use the SaveChanges interceptor, or construct
`EFCoreOutboxUnitOfWork` over your own context and its transaction; the unit then disposes both. The documentation of
the interfaces says very little about disposal, so read the implementation in use before you rely on what disposal
without a commit does.

## Interface
- `IOutboxUnitOfWorkProvider.CreateUnitOfWorkAsync(CancellationToken ct = default)` opens a connection, begins a
  transaction and returns the unit of work. [IOutboxUnitOfWorkProvider.cs:CreateUnitOfWorkAsync]
- `IOutboxUnitOfWork.AddOutboxMessage<TK>(TK message)`, where `TK` implements `IOutboxEvent`, adds one event. It is
  synchronous and returns nothing. [IOutboxUnitOfWork.cs:AddOutboxMessage]
- `IOutboxUnitOfWork.CommitAsync(CancellationToken ct = default)` commits the transaction.
  [IOutboxUnitOfWork.cs:CommitAsync]

- `OutboxCommitUnknownException(eventIds, innerException)` (public, sealed) says that a commit the library sent may have
  committed or may still commit. `EventIds` holds the ids where the call knows them; it is empty after `outbox.CommitAsync`
  and the units of work. It is not transient on purpose. The constructor is public, so an application can test its own
  retry loop. [OutboxCommitUnknownException.cs:OutboxCommitUnknownException]
- `IStandaloneOutbox.PublishInNewTransactionAsync(message, ct)` and `(message, eventId, ct)`, or with an
  `OutboxPublishOptions` in place of the id, store one message without
  business data in a transaction of their own. They return an `OutboxPublishReceipt` with the `EventId` and an
  `OutboxStoreResult`: `Stored` or `AlreadyStored`. The enum has no member for 0, so a default receipt does not read as a
  success. [IStandaloneOutbox.cs:PublishInNewTransactionAsync] [IStandaloneOutbox.cs:OutboxStoreResult]

- `OutboxPublishOptions` (public, sealed) holds the ids of one publishing call: `EventId`, and `MessageId`, the id that
  consumers see instead, the correlation id, the headers and `Queue`, the one queue that gets the message. The calls of `outbox.For(...)` and `IStandaloneOutbox` take it; the units of work
  do not.
  [OutboxPublishOptions.cs:OutboxPublishOptions]
- Internal: `OutboxPublishOptions.To(queue, options)` copies every property, so add a new one there too.
  [OutboxPublishOptions.cs:To]

## Invariants
- `TK` must be the runtime type of the event. Passing an event as its base class or as an interface throws
  `ArgumentException`, because the stored type id comes from `TK`. The implementations check it; this directory only
  documents it. [IOutboxUnitOfWork.cs:ArgumentException]
- In the built-in implementations a unit commits once. After a commit has started, whether it succeeds or fails, a
  second commit and a further `AddOutboxMessage` throw `InvalidOperationException`, and after disposal they throw
  `ObjectDisposedException`.
  [Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/OutboxWriterLifetime.cs:EnsureActive]
- The type of the event must be registered with `MessageTypeHelper.Add` before `AddOutboxMessage` is called. Otherwise
  the built-in implementations throw `InvalidOperationException`.
  [Princz.Outbox/Utils/MessageTypeHelper.cs:ThrowNotRegistered]
- The unit of work commits with the transaction that `CreateUnitOfWorkAsync` began, so it holds a database connection
  from its creation until its disposal. [IOutboxUnitOfWorkProvider.cs:CreateUnitOfWorkAsync]
- A unit of work can only be disposed asynchronously. Use `await using`. [IOutboxUnitOfWork.cs:IAsyncDisposable]

## Side Effects
- None

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxWriteTests|FullyQualifiedName~OutboxWriterLifetimeTests|FullyQualifiedName~MessageIdentityTests"`
  from the repository root, for the tests that cover this directory.
