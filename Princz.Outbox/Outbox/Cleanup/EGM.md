# Outbox Cleanup

## Overview
This directory contains the hosted service that deletes old outbox and inbox rows. At start, and then once per
`OutboxOptions.CleanupInterval`, it computes three cutoff times and calls the registered `IOutboxRetention`, which does
the database work. With partitioned tables the built-in retention also creates and drops partitions in the same pass, so
partitioned deployments depend on this service, or on another process that runs it.

`OutboxCleanupService` is public. `OutboxCleanupMarker` is internal. Both are registered by `AddOutboxCleanupService` in
[../BackgroundService](../BackgroundService/EGM.md).

## Interface
- `OutboxCleanupService` is a `BackgroundService` that takes an `IOutboxRetention`, `IOptions<OutboxOptions>`, a
  `TimeProvider` and a logger. [OutboxCleanupService.cs:OutboxCleanupService]
- Internal: `CleanupAsync(CancellationToken ct = default)` runs one pass. The tests call it directly.
  [OutboxCleanupService.cs:CleanupAsync]
- Internal: `OutboxCleanupMarker` is an empty type whose registration says that this process runs retention. The schema
  check of Princz.Outbox.Persistence.Npgsql looks for it to decide whether partitions are maintained.
  [OutboxCleanupService.cs:OutboxCleanupMarker]
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxSchemaCheck.cs:OutboxCleanupMarker]

## Invariants
- The first pass runs at start and not after the first interval, so that partitions exist before they are needed.
  [OutboxCleanupService.cs:ExecuteAsync]
- Passes never overlap in one service instance, because each pass is awaited before the next tick.
  [OutboxCleanupService.cs:WaitForNextTickAsync]
- A failed pass is logged and does not stop the service. The next attempt is at the next tick, with no earlier retry.
  [OutboxCleanupService.cs:LogCleanupFailed]
- An `OperationCanceledException` ends the loop only when the host is stopping. Otherwise it counts as a failed pass.
  [OutboxCleanupService.cs:IsCancellationRequested]
- The cutoffs are the current UTC time minus `ProcessedRetentionDuration`, `FailedRetentionDuration` and
  `InboxRetentionDuration`. The clock is the injected `TimeProvider`, read once per pass.
  [OutboxCleanupService.cs:CleanupAsync]
- The batch size is a constant 1000 rows per DELETE statement. It keeps lock footprint and WAL growth of a statement
  small. Repeating until nothing is left is the job of the retention implementation.
  [OutboxCleanupService.cs:DeleteBatchSize]
- Options are read once, when the service is created. Later configuration changes have no effect.
  [OutboxCleanupService.cs:_options]

## Side Effects
- Each pass deletes rows through `IOutboxRetention.PurgeAsync`. This directory contains no SQL.
  [OutboxCleanupService.cs:PurgeAsync]
- With the built-in PostgreSQL store, a pass deletes from the outbox tables and from `outbox.inbox_messages`.
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs:InboxPurgeSql]
- After a successful pass the counter `outbox.messages_purged` is increased for the kinds `processed`, `failed` and
  `inbox`. A pass that throws records nothing, even when it already deleted rows.
  [OutboxCleanupService.cs:MessagesPurged]
- Outbox rows that disappear with a dropped partition are not counted. For those, the log line shows only the number of
  dropped partitions, where a Split pair counts as one. [OutboxCleanupService.cs:LogCleanupCompleted]
  [Princz.Outbox.Abstractions/Outbox/Storage/IOutboxRetention.cs:PartitionsDropped]
- A successful pass logs its counts at Information level, and a failed one logs the exception at Error level.
  [OutboxCleanupService.cs:LogCleanupCompleted] [OutboxCleanupService.cs:LogCleanupFailed]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxCleanupServiceLoopTests|FullyQualifiedName~RetentionTests|FullyQualifiedName~OutboxIntegrationBundleTests"`
  from the repository root, for the tests that cover this directory.
