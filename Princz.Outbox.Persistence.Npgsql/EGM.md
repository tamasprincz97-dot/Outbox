# Princz.Outbox.Persistence.Npgsql

## Overview

This project is the PostgreSQL storage of the outbox library, written directly on Npgsql. It is published as a NuGet
package of the same name. It provides the writers that save messages in a business transaction, the stores that the
dispatcher reads them from, retention and partitioning, two cross-process notifiers, and the inbox that makes consumers
idempotent. The dispatcher itself, the options and the shared telemetry are in `Princz.Outbox`.

The project root contains no types of its own. It holds one file with assembly attributes and two SQL install scripts, one
for each table layout: `outbox.sql` for SingleTable and `outbox-split.sql` for Split. A database uses one layout, and the
layout configured in the application must match it. The trade-offs between the two are described in
[docs/storage-layouts.md](../docs/storage-layouts.md).

The project has no README.md, so the package carries the [repository README](../README.md).

## Interface

Project:

- The target framework is `net10.0`. [Princz.Outbox.Persistence.Npgsql.csproj:TargetFramework]
- The package dependencies are `CommunityToolkit.Diagnostics`, `DotNext`, `Microsoft.Extensions.ObjectPool` and `Npgsql`.
  Their versions are set in `Directory.Packages.props`. [Princz.Outbox.Persistence.Npgsql.csproj:PackageReference]
- The only project dependency is [Princz.Outbox](../Princz.Outbox/EGM.md).
  [Princz.Outbox.Persistence.Npgsql.csproj:ProjectReference]
- All types are in the namespace `Princz.Outbox.Persistence.Npgsql`, whatever their directory, although the project's
  `RootNamespace` is `Princz.Outbox`. New files need the full namespace.
  [Princz.Outbox.Persistence.Npgsql.csproj:RootNamespace]
- The internal types are visible to the `Princz.Outbox.Persistence.EFCore` package, which depends on this project, and to
  the test, tuning and benchmark assemblies. [Global.cs:InternalsVisibleTo]

Install scripts:

- `outbox.sql` creates `outbox_messages`, `outbox_message_types` and `inbox_messages` in schema `outbox`.
  [outbox.sql:outbox_messages]
- `outbox-split.sql` creates `outbox_message_records`, `outbox_message_state`, `outbox_message_types` and `inbox_messages` in
  schema `outbox`. [outbox-split.sql:outbox_message_records]
- Both scripts create `scheduled_messages`, where messages wait until they are due. [outbox.sql:PK_scheduled_messages]
- Both scripts create the SQL functions `outbox.message_time(id)`, which reads the time from a time-ordered id, and
  `outbox.id_upper_bound(t)`, which returns the smallest id for a time. [outbox.sql:id_upper_bound]
- Both scripts are packed in the folder `sql`, which the startup error for a missing table names. `ci/pack-release.sh` checks
  that they are there. [Princz.Outbox.Persistence.Npgsql.csproj:PackagePath]

Subdirectories:

- [Outbox](./Outbox/EGM.md) holds the public registrations, notifiers, stores, schema helpers and writers. The main entry
  point is `AddNpgsqlOutboxServices`.
  [Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlOutboxServiceCollectionExtensions.cs:AddNpgsqlOutboxServices]
- [Inbox](./Inbox/EGM.md) holds the public claim methods and the registration `AddNpgsqlInboxServices`.
  [Princz.Outbox.Persistence.Npgsql/Inbox/NpgsqlInboxServiceCollectionExtensions.cs:AddNpgsqlInboxServices]
- [Utils](./Utils/EGM.md) holds the internal helpers for command pooling and preparation.
  [Princz.Outbox.Persistence.Npgsql/Utils/NpgsqlCommandPool.cs:NpgsqlCommandPool]

## Invariants

- The install scripts are generated from the EF Core migrations in `Princz.Outbox.Persistence.EFCore` with
  `dotnet ef migrations script --idempotent`. Do not edit them by hand; `OutboxSchemaScriptTests` fails when they differ.
  [Princz.Outbox.Test/TestCases/OutboxSchemaScriptTests.cs:idempotent]
- An internal member that the EF Core package uses cannot change on its own. The packages are versioned together, and a
  project reference is packed as an exact version, so that a mixed installation fails at restore.
  [Directory.Build.targets:PinSiblingPackageVersions]
- Npgsql is the only storage, broker or codec library this assembly may reference, next to the library's own runtime and
  abstractions. `PackageBoundaryTests` checks it.
  [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:PersistenceNpgsql_ReferencesOnlyNpgsql]
- An outbox id is the primary key and must not be the empty uuid; a CHECK rejects it.
  [outbox.sql:CK_outbox_messages_id_not_empty]
- An inbox marker is unique per `message_id` and `consumer_id`. This key is what deduplicates deliveries.
  [outbox.sql:PK_inbox_messages]
- `traceparent` is null or exactly 55 bytes long, enforced by a CHECK. [outbox.sql:CK_outbox_messages_traceparent]
- `metadata` is nullable text without a CHECK; the dispatcher reads it. [outbox.sql:metadata]
- The database does not check `type_id` against `outbox_message_types`, because there is no foreign key.
  [outbox.sql:type_id]
- The finished Split schema has no foreign key between state and records. The first migration creates one and the second
  drops it, so the statements in Storage must keep the two tables consistent.
  [outbox-split.sql:FK_outbox_message_state_outbox_message_records_id]
- The partial indexes for fresh messages and due retries match the predicates of the claim statements, and the dead-letter
  index matches the dead-letter queries. A change to one side must be made to the other, or the statements stop using the
  index. [outbox.sql:IX_outbox_messages_fresh]
- Autovacuum on the table that dispatch updates is triggered by row count (1000) instead of by a fraction of the table.
  [outbox.sql:autovacuum_vacuum_threshold]

## Side Effects

- Each script creates the schema `outbox`, its tables, indexes and functions, one transaction per migration. A migration that
  is already recorded is skipped, so a script can be run again. [outbox.sql:pg_namespace]
- Both scripts create and fill `__EFMigrationsHistory` without a schema name, so the table appears in the first schema of the
  session's search path. [outbox.sql:__EFMigrationsHistory]
- The assembly embeds both scripts for `OutboxSchema.CreateSql`. [Princz.Outbox.Persistence.Npgsql.csproj:EmbeddedResource]
- `outbox-split.sql` alters `outbox_message_state` after creating it: it drops the foreign key, adds the fresh index and sets
  the storage parameters. [outbox-split.sql:OutboxSplitPostCreate]
- At run time the package opens PostgreSQL connections and can hold long-lived ones, start background loops and write to the
  schema of the library's tables, `outbox` by default. The subdirectory contracts list each case.
  [Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlOutboxNotifier.cs:ListenAsync]

## Verification

Both commands run from the repository root. The full run needs Docker (Testcontainers); the narrowed one does not.

- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Narrowed, scripts and package boundary: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxSchemaScriptTests|FullyQualifiedName~PackageBoundaryTests"`
