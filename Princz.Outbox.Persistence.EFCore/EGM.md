# Princz.Outbox.Persistence.EFCore

## Overview
This project integrates the outbox and the inbox with EF Core on PostgreSQL. It lets an application write outbox
messages in the same transaction as its entities, deduplicate received messages through its own `DbContext`, and
create the tables with EF migrations.

EF Core is used for the writing side, the inbox sessions and the schema. Dispatch, which reads messages and records
their outcomes, uses the SQL of the Npgsql project, on connections that this project supplies. The type contracts come
from the projects below it.

A typical application derives its context from `OutboxDbContext`, calls `AddOutboxWriter` and `UseOutbox` to write
messages, `AddOutboxServices<T>` to dispatch them, and `AddInboxServices<T>` to consume them.

## Interface
- Target framework: `net10.0`. The package is `Princz.Outbox.Persistence.EFCore`, version 0.2.0. The root namespace is
  `Princz.Outbox`, which differs from the project name. [Princz.Outbox.Persistence.EFCore.csproj:TargetFramework]
- Project dependency: [Princz.Outbox.Persistence.Npgsql](../Princz.Outbox.Persistence.Npgsql/EGM.md), which is the
  only project reference. [Princz.Outbox.Persistence.EFCore.csproj:ProjectReference]
- Package dependencies: `CommunityToolkit.Diagnostics`, `Npgsql.EntityFrameworkCore.PostgreSQL`,
  `Microsoft.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.Relational` and, for development only,
  `Microsoft.EntityFrameworkCore.Design`. [Princz.Outbox.Persistence.EFCore.csproj:PackageReference]
- The project root declares no public or internal types. Its only source file grants other assemblies access to
  internals. [Global.cs:InternalsVisibleTo]
- Subdirectory: [EFCore](./EFCore/EGM.md) contains the public `SaveChanges` interceptor that writes buffered messages,
  with `AddOutboxWriter` and `UseOutbox`.
  [Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs:OutboxSaveChangesInterceptor]
- Subdirectory: [Inbox](./Inbox/EGM.md) contains the public inbox claim on the caller's transaction, the
  `AddInboxServices` and `AddInboxServicesOnSharedContext` registrations and the marker entity.
  [Princz.Outbox.Persistence.EFCore/Inbox/EFCoreInbox.cs:EFCoreInbox]
- Subdirectory: [Migrations](./Migrations/EGM.md) contains the migration sets of the single-table and split layouts.
  [Princz.Outbox.Persistence.EFCore/Migrations/20261109204411_OutboxInitialSchema.cs:OutboxInitialSchema]
- Subdirectory: [Outbox](./Outbox/EGM.md) contains the public contexts and entity model, the unit of work and the
  `AddOutboxServices` registration.
  [Princz.Outbox.Persistence.EFCore/Outbox/Database/OutboxDbContext.cs:OutboxDbContext]

## Invariants
- Only the assemblies `Princz.Outbox.Test`, `Outbox.Tuning`, `Princz.Outbox.Benchmark` and `E12.SplitLayout` can use
  the internals of this project. No other library project can. [Global.cs:InternalsVisibleTo]
- `Microsoft.EntityFrameworkCore.Design` must stay private to the project, so that it does not become a dependency of
  the applications that use the package. [Princz.Outbox.Persistence.EFCore.csproj:PrivateAssets]
- The entity model, the migrations, the SQL scripts and the store's SQL describe the same tables. Change them
  together. `OutboxSchemaScriptTests` checks that the scripts match the migrations, and `OutboxStorageRegressionTests`
  checks that the model matches them.
  [Princz.Outbox.Test/TestCases/OutboxStorageRegressionTests.cs:HasPendingModelChanges]
- The packed NuGet package depends on the exact version of the Npgsql package, so the packages must be released and
  updated together. [Directory.Build.targets:PinSiblingPackageVersions]

## Side Effects
- The project root itself has none. The subdirectories write to the PostgreSQL schema `outbox`, open transactions on
  the application's contexts, and signal the outbox notifier after a save or commit. Their contracts give the details.
  [Princz.Outbox.Persistence.EFCore/Outbox/Database/OutboxMessageEntity.cs:ToTable]
- Building the project also creates its NuGet package.
  [Princz.Outbox.Persistence.EFCore.csproj:GeneratePackageOnBuild]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Package boundaries and registrations only:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~PackageBoundaryTests|FullyQualifiedName~OutboxRegistrationCompatibilityTests"`
- Run both from the repository root. The suite needs Docker (Testcontainers).
