# EF Core Connection Source for the Outbox Store

## Overview
The Npgsql outbox stores normally open connections from an `NpgsqlDataSource`. An EF Core application has a
`DbContext` factory instead. This directory closes that gap: it turns a context factory into a source of one unopened
connection, which the store clones for every batch. A batch therefore holds a connection and not a whole context.

## Interface
- `EFCoreOutboxStores` is internal and static. This directory has no public types.
  [EFCoreOutboxStores.cs:EFCoreOutboxStores]
- `ConnectionTemplate(createContext)` is internal and returns a `Func<NpgsqlConnection>`. Each call of that function
  creates a context, clones its connection and returns the clone. [EFCoreOutboxStores.cs:ConnectionTemplate]
- The caller is `AddOutboxServices<T>` in [BackgroundService](../BackgroundService/EGM.md), which passes the function
  to the store's constructor.
  [Princz.Outbox.Persistence.EFCore/Outbox/BackgroundService/EFCoreOutboxServiceCollectionExtensions.cs:ConnectionTemplate]

## Invariants
- The context must use an `NpgsqlConnection`. Otherwise the returned function throws `NotSupportedException` when it
  is called, not when `ConnectionTemplate` is called. [EFCoreOutboxStores.cs:ThrowNotSupportedException]
- The connection must be cloned before any context opens it, so that its connection string still carries the password.
  This is documented and not checked. [EFCoreOutboxStores.cs:ConnectionTemplate]
- `createContext` must come from the singleton context factory, not from a request scope, because one store serves
  concurrent batches for the life of the application. This is documented and not checked.
  [EFCoreOutboxStores.cs:createContext]
- The temporary context is disposed before the function returns, and only the clone survives. The caller owns the
  clone. [EFCoreOutboxStores.cs:Clone]

## Side Effects
- Each call of the returned function creates and disposes one `DbContext` and allocates one unopened connection. No
  connection is opened. [EFCoreOutboxStores.cs:createContext]

## Verification
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxStoreContractTests|FullyQualifiedName~OutboxDispatchContractTests"`
- Full suite: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Run both from the repository root. They need Docker (Testcontainers).
