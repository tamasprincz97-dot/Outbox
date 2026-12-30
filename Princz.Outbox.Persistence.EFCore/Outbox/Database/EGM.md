# EF Core Outbox Model

## Overview
This directory defines how EF Core maps the outbox tables: the entities, their configurations, the model conventions
and two ready-made contexts. There are two layouts. `SingleTable` stores a message in `outbox.outbox_messages`.
`Split` stores the columns that never change in `outbox.outbox_message_records` and the dispatch state in
`outbox.outbox_message_state`.

An application either derives its context from `OutboxDbContext` (or `OutboxSplitDbContext`), or implements
`IOutboxDbContext` on its own context and calls `AddOutboxEntities`. The model must stay in
step with the [migrations](../../Migrations/EGM.md) and with the SQL of the Npgsql store.

## Interface
- `IOutboxDbContext` is public. A context implements it to expose the sets `OutboxMessages`, `OutboxMessageTypes` and
  `InboxMessages`. [OutboxDbContext.cs:IOutboxDbContext]
- `OutboxDbContext` is a public, unsealed context for the single-table layout. Derived contexts use its protected
  constructor, which takes `DbContextOptions`. [OutboxDbContext.cs:OutboxDbContext]
- `StorageLayout` is a protected virtual property that selects the layout of a derived context.
  [OutboxDbContext.cs:StorageLayout]
- `OutboxSplitDbContext` is a public, unsealed context for the split layout. [OutboxDbContext.cs:OutboxSplitDbContext]
- `AddOutboxEntities(modelBuilder, layout, schema)` is a public extension that applies the mappings of the outbox, type and
  inbox tables. The defaults are `SingleTable` and `outbox`. [ModelBuilderExtensions.cs:AddOutboxEntities]
- `UseOutboxSchema(options, schema)` is a public extension that puts the tables of an `OutboxDbContext` in a schema. For the
  two contexts of the package it also moves their migrations and their history table. [OutboxSchemaOptions.cs:UseOutboxSchema]
- `AddOutboxConventions(configurationBuilder)` is a public extension that changes nothing. Up to 0.2.0 it removed EF Core's
  automatic foreign-key indexes from the whole model. It stays so that calls to it still compile.
  [OutboxModelConventions.cs:AddOutboxConventions]
- `OutboxMessageEntity` is public and sealed and represents an outbox row: the message data, and the dispatch state
  `ProcessedOnUtc`, `Error`, `RetryCount`, `NextRetryAt` and `FailedPermanentlyOnUtc`.
  [OutboxMessageEntity.cs:OutboxMessageEntity]
- `OutboxMessageConfiguration` is public and sealed and maps that entity for one layout.
  [OutboxMessageEntity.cs:OutboxMessageConfiguration]
- `OutboxMessageEntityType` and its configuration are public and sealed and map `outbox.outbox_message_types`.
  [OutboxMessageEntityType.cs:OutboxMessageEntityTypeConfiguration]
- `OutboxModelLayout` is internal. It finds the layout and the schema of an EF model for
  [the store registration](../BackgroundService/EGM.md). [OutboxModelLayout.cs:OutboxModelLayout]

## Invariants
- A derived context that overrides `OnModelCreating` must call `base.OnModelCreating`. Otherwise the entity is not
  mapped to the outbox tables, and the store fails when it is resolved. [OutboxDbContext.cs:OnModelCreating]
- A context that does not derive from `OutboxDbContext` must call `AddOutboxEntities` from `OnModelCreating`.
  [ModelBuilderExtensions.cs:AddOutboxEntities]
- The library must not change conventions of the whole model: the application's own entities share it. The outbox and
  inbox tables have no foreign keys that need an index.
  [Princz.Outbox.Test/TestCases/BringYourOwnDbContextTests.cs:AddOutboxConventions_KeepsTheForeignKeyIndexesOfTheApplication]
- The layout must be a constant per context type, because EF caches one model per context type. The schema of
  `UseOutboxSchema` is part of the cache key. [OutboxSchemaOptions.cs:OutboxModelCacheKeyFactory]
  [OutboxDbContext.cs:StorageLayout]
- `OutboxModelLayout` accepts only the table `outbox_messages` or `outbox_message_records`, with the inbox table in the same
  schema that `OutboxSchemaName` accepts. Any other mapping throws `InvalidOperationException`.
  [OutboxModelLayout.cs:ThrowInvalidOperationException]
- EF leaves the five dispatch-state properties out of every insert, whatever the entity holds, so a new row starts
  with the column defaults. Updates of tracked rows still write them. [OutboxMessageEntity.cs:SetBeforeSaveBehavior]
- `RetryCount` must stay `ValueGeneratedNever`. Its default alone would make EF add `RETURNING retry_count` to every
  insert. [OutboxMessageEntity.cs:ValueGeneratedNever]
- The caller supplies `Id`, and a check constraint rejects the all-zero uuid for every writer, raw SQL included.
  [OutboxMessageEntity.cs:CK_outbox_messages_id_not_empty]
- `Id` must be a time-ordered ULID or UUIDv7, because its first 48 bits are the only record of the enqueue time. The
  model does not enforce this. The writers of this library reject an id whose time is out of range.
  [OutboxMessageEntity.cs:Id]
- `TraceParent` must be null or exactly 55 bytes long. A check constraint enforces this.
  [OutboxMessageEntity.cs:TraceParentCheck]
- `Metadata` is `text`, null for a message without an outside id, and has no check constraint.
  [OutboxMessageEntity.cs:Metadata]
- `TypeId`, `Content`, `ContentFormat` and `ContentEncoding` have no column default, so every writer must set them.
  [OutboxMessageEntity.cs:ContentEncoding]
- `TypeId` has no foreign key to `outbox_message_types`. Writers must store only registered ids.
  [OutboxMessageEntity.cs:TypeId]
- Under `Split`, the model alone gives an incomplete schema. `OutboxSchema.PostCreateSql` must run after it to remove
  EF's linking foreign key, create the fresh index and set the autovacuum parameters. The shipped migrations do this.
  `EnsureCreated` does not. For either layout, run post-create SQL before partitioning, not on partitioned parents.
  [OutboxMessageEntity.cs:PostCreateSql] [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxSchema.cs:ALTER INDEX]
- Under `SingleTable`, the model omits only the functions `outbox.message_time` and `outbox.id_upper_bound` and
  fillfactor 100 on the primary key. The store works without them. Run `PostCreateSql` once to match the migrations.
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxSchema.cs:SingleSql]
- Under `Split`, a writer must insert both rows in one statement or transaction, because no foreign key links them.
  [OutboxMessageEntity.cs:SplitToTable]
- Fresh, retry and dead-letter rows each have their own partial index, so that one dispatch stream does not walk past
  the rows of another. Keep payload columns out of these indexes, because wide values can exceed the index tuple
  limit. [OutboxMessageEntity.cs:HasFilter]
- The physical column order puts `id` and the 8-byte columns first, then the 4- and 2-byte ones, and then the rest, to
  avoid alignment padding. Give a new column a place in `ColumnOrder`. [OutboxMessageEntity.cs:ColumnOrder]
- `OutboxMessageEntity` must not carry an `[EntityTypeConfiguration]` attribute, because a split model would then pick
  up the single-table mapping. [OutboxMessageEntity.cs:EntityTypeConfiguration]

## Side Effects
- None at runtime. This code runs no SQL and only builds the EF model, which determines the SQL and the migrations
  that EF generates. [ModelBuilderExtensions.cs:ApplyConfiguration]

## Verification
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~BringYourOwnDbContextTests|FullyQualifiedName~OutboxPhysicalSchemaTests|FullyQualifiedName~OutboxStorageRegressionTests|FullyQualifiedName~OutboxInterceptorLifecycleTests"`
- Full suite: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Run both from the repository root. They need Docker (Testcontainers).
