# Outbox Options

## Overview
This directory contains `OutboxOptions`, the settings of the writers, the dispatch workers and the cleanup service, and
the validator that checks them. The options are bound through Microsoft.Extensions.Options. The XML comments on each
property give the measurements behind the defaults.

`OutboxOptions` is public. `OutboxOptionsValidator` is internal and is registered by the methods in
[../BackgroundService](../BackgroundService/EGM.md). Most properties only state a rule here; the code that applies it is
in the dispatcher, the writers or the stores.

## Interface
- `PollInterval` (5 seconds), `RetryPollInterval` (1 second) and `CleanupInterval` (5 minutes) are the periods of the
  fresh worker, the retry worker and the cleanup service. [OutboxOptions.cs:PollInterval]
  [OutboxOptions.cs:RetryPollInterval] [OutboxOptions.cs:CleanupInterval]
- `BatchSize` (100) is the number of messages that one batch reads. [OutboxOptions.cs:BatchSize]
- `ConcurrentBatches` (1) is the number of overlapping fresh batches, and `PublishParallelism` (16) the number of
  concurrent publishes in one batch. [OutboxOptions.cs:ConcurrentBatches] [OutboxOptions.cs:PublishParallelism]
- `BatchReadTimeout` and `PublishBatchTimeout` (30 seconds each) limit the read, which includes the wait for a
  connection, and the publish of one batch. [OutboxOptions.cs:BatchReadTimeout] [OutboxOptions.cs:PublishBatchTimeout]
- `RetryIntervals` (5 s, 30 s, 2 min, 10 min, 30 min) are the retry delays, and the read-only `MaxAttempts` is their
  number. [OutboxOptions.cs:RetryIntervals] [OutboxOptions.cs:MaxAttempts]
- `ChargeUnavailableAfter` (null) limits how long the fresh lane treats unavailable results as an outage without
  spending retries. [OutboxOptions.cs:ChargeUnavailableAfter]
- `ProcessedRetentionDuration` (7 days), `FailedRetentionDuration` (30 days) and `InboxRetentionDuration` (32 days) say
  how long finished rows are kept. The inbox value is 2 days above the failed one, so a marker outlives the last replay. [OutboxOptions.cs:ProcessedRetentionDuration]
  [OutboxOptions.cs:FailedRetentionDuration] [OutboxOptions.cs:InboxRetentionDuration]
- `MaxIdClockSkew` (1 minute) and `MaxIdAge` (null) bound the time in an event id at enqueue. An id time before
  2020-01-01 UTC is always rejected, also when `MaxIdAge` is null. [OutboxOptions.cs:MaxIdClockSkew]
  [OutboxOptions.cs:MaxIdAge] [Princz.Outbox.Abstractions/Utils/OutboxMessageIds.cs:MinTimestamp]
- `BatchPublish` (false) hands a whole batch to a publisher that implements `IOutboxBatchPublisher`.
  [OutboxOptions.cs:BatchPublish]
- `ClaimWithSave` (false) lets the save of a full batch claim the next batch in the same round trip.
  [OutboxOptions.cs:ClaimWithSave]
- `CommitWithInsert` (false) sends COMMIT together with the outbox insert. It applies to the Npgsql writers other than
  binary COPY, and the EF writer ignores it; EF Core has `UseCommitWithInsert` instead. [OutboxOptions.cs:CommitWithInsert]
- `StrictContentLeases` (false) makes the built-in PostgreSQL stores detect wrong use of payload holds, at the cost of
  one object per batch and one per hold. [OutboxOptions.cs:StrictContentLeases]
- `MaxBatchSize` (1000), `MaxConcurrentBatches` (16), `MaxRetentionDuration` (36500 days) and `DefaultMaxIdClockSkew`
  (1 minute) are public limits and defaults. Writers that are built without options use the last one.
  [OutboxOptions.cs:DefaultMaxIdClockSkew]
- Internal: `OutboxOptionsValidator.Validate` checks every option that has a range and reports only the first failure.
  The four switches have nothing to check. [OutboxOptions.cs:OutboxOptionsValidator]
- Internal: `ValidateWriterIdOptions` checks only the two id options. Princz.Outbox.Persistence.EFCore calls it for a
  process that only writes. [OutboxOptions.cs:ValidateWriterIdOptions]

## Invariants
The validator enforces the following rules.

- `BatchSize` is 1 to 1000, and `ConcurrentBatches` is 1 to 16. [OutboxOptions.cs:MaxBatchSize]
  [OutboxOptions.cs:MaxConcurrentBatches]
- `PublishParallelism` is greater than 0. There is no upper bound. [OutboxOptions.cs:PublishParallelism]
- The three poll and cleanup intervals are at least 1 millisecond, because `PeriodicTimer` throws below that inside the
  hosted service. [OutboxOptions.cs:ShortestTimer]
- The three intervals and the two batch timeouts are at most about 49.7 days, the limit of the .NET timers.
  [OutboxOptions.cs:longestTimer]
- `BatchReadTimeout` and `PublishBatchTimeout` are positive. `ChargeUnavailableAfter` and `MaxIdAge` are positive when
  set, and `MaxIdClockSkew` is not negative. [OutboxOptions.cs:Validate]
- `RetryIntervals` has at least one entry and no negative entry. A zero delay is allowed.
  [OutboxOptions.cs:RetryIntervals]
- Each retention duration is positive and at most 36500 days. A zero value would delete rows as soon as they finish.
  [OutboxOptions.cs:MaxRetentionDuration]
- `InboxRetentionDuration` is at least `ReplayWindow`, which is `FailedRetentionDuration` when it is not set. Otherwise a replayed dead letter could find its inbox
  row already deleted and be processed twice. [OutboxOptions.cs:InboxRetentionDuration]

The following rules are documented here, and this validator does not check them.

- N retry intervals allow N attempts, the first one included, so the last interval is never waited. One entry means no
  retry. [OutboxOptions.cs:MaxAttempts]
- Budget `ConcurrentBatches` connections for fresh lanes and one more for retries. Backlog queries, dead-letter reads
  and replays each open their own connection. `UseOutboxDispatchSettings` sets the pool maximum to `ConcurrentBatches + 3`
  to leave room for these calls. [OutboxOptions.cs:RetryPollInterval]
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxDataSourceExtensions.cs:ConnectionsBesideFreshLanes]
- One pipeline can have `ConcurrentBatches` times `PublishParallelism` fresh publishes in flight. Nothing caps the
  total across instances. [OutboxOptions.cs:ConcurrentBatches]
- The PostgreSQL setting `idle_in_transaction_session_timeout` must be above `PublishBatchTimeout`. Otherwise the server
  ends the transaction and the messages are sent again. [OutboxOptions.cs:idle_in_transaction_session_timeout]
- Keep `ChargeUnavailableAfter` well above the longest broker stall to ride out, because a longer stall then spends
  retries and can dead-letter messages. [OutboxOptions.cs:ChargeUnavailableAfter]
- With `CommitWithInsert`, the transaction can commit after the caller has stopped waiting. Use it only where a retry of
  the caller is idempotent. [OutboxOptions.cs:CommitWithInsert]
- With partitioned tables, the partitions created ahead must cover `MaxIdClockSkew` plus two `CleanupInterval`. The
  partitioning code in Princz.Outbox.Persistence.Npgsql checks this. [OutboxOptions.cs:CleanupInterval]
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxPartitioning.cs:CleanupsAhead]
- `AddOutboxPartitioning` sets `MaxIdAge` to 1 day when it is null, so that an old id fails at enqueue and not inside
  the business transaction. [OutboxOptions.cs:MaxIdAge]

## Side Effects
- None

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxOptionsValidatorTests|FullyQualifiedName~OutboxPerformanceOptionsTests"`
  from the repository root, for the tests that cover this directory.
