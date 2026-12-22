# EF Core Outbox Registration

## Overview
This directory holds the service registration of the outbox dispatcher for applications that use EF Core.
`AddOutboxServices<T>` reads the table layout from the model of the application's `DbContext` and builds an Npgsql
store on connections cloned from that context's configuration. The store itself is in the Npgsql project. EF Core does
not run the dispatch queries.

## Interface
- `EFCoreOutboxServiceCollectionExtensions` is public and static, and is the only type here.
  [EFCoreOutboxServiceCollectionExtensions.cs:EFCoreOutboxServiceCollectionExtensions]
- `AddOutboxServices<T>(services, connections)` registers the store, retention and the dispatcher. It requires
  `T : DbContext, IOutboxDbContext`. [EFCoreOutboxServiceCollectionExtensions.cs:AddOutboxServices]
- The `connections` parameter is `Pooled` by default, which rents a connection per batch. `Lanes` holds connections
  open and is marked obsolete, but it still works.
  [EFCoreOutboxServiceCollectionExtensions.cs:OutboxDispatchConnections]
- The call does not start dispatching. The hosted services come from `AddOutboxProcessorBackgroundService` in the
  Princz.Outbox project. The serializer, the publisher and the EF writers are also registered separately.
  [Princz.Outbox/Outbox/BackgroundService/OutboxServiceCollectionExtensions.cs:AddOutboxProcessorBackgroundService]

## Invariants
- `IDbContextFactory<T>` must be registered. Otherwise resolving `IOutboxStore` throws.
  [EFCoreOutboxServiceCollectionExtensions.cs:IDbContextFactory]
- The layout comes from the EF model. If `AddOutboxStorageLayout` registered a different one, resolving `IOutboxStore`
  throws `InvalidOperationException`. [EFCoreOutboxServiceCollectionExtensions.cs:ModelLayout]
- The model must map `OutboxMessageEntity` to one of the two supported layouts, otherwise resolving the store throws.
  See [Database](../Database/EGM.md). [EFCoreOutboxServiceCollectionExtensions.cs:OutboxModelLayout]
- These checks run when the store is first resolved, not when `AddOutboxServices` is called. In a host, that is at
  startup at the latest, because `OutboxSchemaCheck` resolves the store.
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxSchemaCheck.cs:StartAsync]
- The first `IOutboxStore` registration wins. A repeated call is safe, but its `connections` value is ignored.
  [EFCoreOutboxServiceCollectionExtensions.cs:TryAddSingleton]
- One singleton store serves every batch, on connections that are independent of the application's contexts.
  [EFCoreOutboxServiceCollectionExtensions.cs:ConnectionTemplate]
- `Lanes` clears the pool of its data source when a lane breaks, so give it a dedicated dispatch data source. This is
  documented and not enforced. [EFCoreOutboxServiceCollectionExtensions.cs:connections]
- An `OutboxDispatcher` that is already registered must be a singleton, otherwise the call throws
  `InvalidOperationException`.
  [Princz.Outbox/Outbox/BackgroundService/OutboxServiceCollectionExtensions.cs:EnsureSingletonDispatcherIfRegistered]
- A custom `IOutboxStore` that does not implement `IOutboxRetention` needs its own `IOutboxRetention` registration,
  otherwise resolving retention throws.
  [Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlOutboxServiceCollectionExtensions.cs:AddRetention]

## Side Effects
- The service collection gets a singleton `IOutboxStore`, which is an `NpgsqlPooledOutboxStore` or an
  `NpgsqlLaneOutboxStore`. [EFCoreOutboxServiceCollectionExtensions.cs:IOutboxStore]
- It also gets a singleton `IOutboxRetention` and the hosted service `OutboxSchemaCheck`, which queries the database
  catalog once when the host starts and stops startup on an unusable schema. If the database cannot be reached, it logs
  a warning and startup continues.
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxSchemaCheck.cs:OutboxSchemaCheck]
- `AddOutboxDispatcher` adds the options with their validator, the default notifier, the dispatcher, its state and the
  pipeline. [EFCoreOutboxServiceCollectionExtensions.cs:AddOutboxDispatcher]
- The first resolve of the store creates and disposes one context to read its model. It opens no connection.
  [EFCoreOutboxServiceCollectionExtensions.cs:CreateDbContext]
- The store creates and disposes another context when it opens its first connection, to get the connection that it
  clones. [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs:_createTemplate]

## Verification
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxRegistrationCompatibilityTests|FullyQualifiedName~BringYourOwnDbContextTests"`
- Full suite: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Run both from the repository root. They need Docker (Testcontainers).
