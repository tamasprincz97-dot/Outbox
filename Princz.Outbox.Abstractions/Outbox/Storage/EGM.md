# Outbox Storage Contracts

## Overview
This directory defines what a storage implementation gives to the dispatcher, to the cleanup service and to
administrators. A store hands out messages in batches. Each batch owns one database transaction, one connection and the
pooled memory of its payloads, and it stays open while the messages are published. Saving the batch records the outcomes
and commits. Disposing it without a save rolls back, so the messages become readable again. This gives at-least-once
delivery.

Messages are read from two lanes: `Fresh` for rows that wait for no retry, and `Due` for rows whose retry time has come.

All types are public and are in the namespace `Princz.Outbox`. The built-in implementations are
`NpgsqlPooledOutboxStore` and `NpgsqlLaneOutboxStore` in Princz.Outbox.Persistence.Npgsql. Their abstract base class
`NpgsqlOutboxStore` implements both `IOutboxStore` and `IOutboxRetention`. The rules below are documented obligations
unless they say that the code enforces them.

## Interface
-
  `IOutboxStore.ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)`
  claims up to `batchSize` eligible messages of one lane. [IOutboxStore.cs:ReadBatchAsync]
- `OutboxReadLane` has the values `Fresh` (the default) and `Due`. The built-in stores claim `Fresh` rows by id, and
  `Due` rows by `next_retry_at` and then id. Neither implies commit order. [IOutboxStore.cs:OutboxReadLane]
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs:DueRead]
- `IOutboxStore.GetDeadLettersAsync(int limit, ...)` lists dead-lettered rows, and `ReplayAsync(Guid id, ...)` puts one
  back with no retries spent. `ReplayAsync` returns the number of rows put back. The built-in stores return 0, and do
  not throw, when the id is not a dead letter. For a dead letter older than the replay window they throw
  `OutboxReplayTooOldException` and leave it as it is. [IOutboxStore.cs:ReplayAsync]
  [OutboxReplayTooOldException.cs:OutboxReplayTooOldException]
- `IOutboxStore.CountDeadLettersAsync(OutboxDeadLetterFilter filter, ...)` is the dry run of
  `ReplayManyAsync(OutboxDeadLetterFilter filter, ...)`, which puts back up to 1,000 dead letters and returns their number. Both have a
  default body that throws `NotSupportedException`, so a store written before them still compiles.
  [IOutboxStore.cs:ReplayManyAsync]
- `OutboxDeadLetterFilter` has a required `FailedBefore` and the optional `FailedFrom`, `TypeId` and `ErrorContains`; a letter must
  meet all that are set. [IOutboxStore.cs:OutboxDeadLetterFilter]
- `OutboxDeadLetterCount(Replayable, TooOld, AttemptsLeft, RetriesDue)` is the result of the dry run.
  [IOutboxStore.cs:OutboxDeadLetterCount]
- `IOutboxStore.GetBacklogAsync` returns an `OutboxBacklog`, which the worker exports as gauges.
  [IOutboxStore.cs:GetBacklogAsync]
- `IOutboxReadBatch` is an `IAsyncDisposable` with the `Messages` of one claimed batch.
  [IOutboxStore.cs:IOutboxReadBatch]
- `IOutboxReadBatch.SaveAsync(confirmed, failures, ct)` saves the outcomes, commits and returns the durable counts as
  `OutboxSavedOutcomes`. [IOutboxStore.cs:SaveAsync]
- `IOutboxReadBatch.SaveAndReadNextAsync(confirmed, failures, batchSize, ct)` saves and, where the store supports it,
  claims the next batch of the same lane in the same round trip. It returns both as `OutboxSavedAndNext(Saved, Next)`.
  The default implementation calls `SaveAsync` and returns no next batch. [IOutboxStore.cs:SaveAndReadNextAsync]
- `OutboxStoredMessage` is one stored row: id, type id, content, retry count, format, encoding, traceparent, correlation
  id, metadata and content lease. A store sets `Metadata` to the bytes of the `metadata` column, or leaves it empty.
  `WireId` is the outside id in it, else `Id`: publishers send it as the message id. Read times from `Id`, never from
  `WireId`. [IOutboxStore.cs:OutboxStoredMessage] [IOutboxStore.cs:WireId]
- `OutboxStoredMessage.ReadHeaders()` returns the application's headers and reads `Metadata` again at each call.
  [IOutboxStore.cs:ReadHeaders]
- `OutboxStoredMessage.ReadQueue()` returns the queue that the message names, or null, and reads `Metadata` again at each call.
  [IOutboxStore.cs:ReadQueue]
- `OutboxMetadata` (internal) writes and reads the text of the `metadata` column, `{"v":1,"messageId":"<D guid>"}`. Version 2 adds
  `conversationId`, `initiatorId` and `headers`, and is written only for a row that has one of them. Version 3 adds `queue` and is written only for a row that names one. The headers are sorted, so
  equal values give equal bytes. `v` is
  the format version and always comes first. A higher version than `OutboxMetadata.Version` is newer, anything else that
  does not parse is invalid. Raise the version only when an older dispatcher would send the row wrongly.
  [OutboxMetadata.cs:OutboxMetadata]
- `OutboxRetry(Id, RetryCount, Error, RetryAfter)` is one failed publish to record. [IOutboxStore.cs:OutboxRetry]
- `OutboxDeadLetter` is one dead-lettered row as an administrator sees it. [IOutboxStore.cs:OutboxDeadLetter]
- `IOutboxContentLease.Retain()` keeps the payload memory of a batch valid after the batch has ended, and returns the
  owner to dispose. [IOutboxContentLease.cs:Retain]
- `IOutboxEarlyClaimStore.ClaimEarlyAsync(limit, mark, exceptMarks, after, ct)` claims rows of the retry lane before their time by
  the mark in their error text, and says where it stopped. Optional; only `DestinationTimeout` needs it.
  [IOutboxEarlyClaimStore.cs:ClaimEarlyAsync]
- `IOutboxEarlyClaimStore.CountPausedAsync(limit, ct)` counts the marked rows for a gauge, up to `limit`.
  [IOutboxEarlyClaimStore.cs:CountPausedAsync]
- `IOutboxRetention.PurgeAsync(processedBefore, failedBefore, inboxBefore, batchSize, ct)` deletes old outbox and inbox
  rows and returns the counts as `OutboxPurged`. [IOutboxRetention.cs:PurgeAsync]
- With partitioned tables the built-in store also maintains the partitions. `PartitionsCreated` counts tables, so a new
  Split pair counts as two. `PartitionsDropped` counts time ranges, so a dropped Split pair counts as one. Both are 0
  otherwise. [IOutboxRetention.cs:PartitionsDropped]
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxPartitioning.cs:MaintainAsync]

## Invariants
- Nothing is durable until the save returns. Disposing a batch without a successful save rolls it back.
  [IOutboxStore.cs:IOutboxReadBatch]
- A claimed message belongs to its batch until the batch is saved or disposed, and a concurrent reader skips it. Dispose
  the batch when publishing has finished, and not before. [IOutboxStore.cs:ReadBatchAsync]
- Call exactly one of `SaveAsync` and `SaveAndReadNextAsync`, once per batch. After a failure, dispose the batch and
  read again. Never retry on another connection, because a failed reply does not prove that the commit failed.
  [IOutboxStore.cs:SaveAsync]
- Each id passed to a save must belong to the batch and appear once. The store throws `InvalidOperationException`
  otherwise, and also when an id did not update its row. [IOutboxStore.cs:InvalidOperationException]
- A message that is in neither list stays unchanged and is released when the transaction ends. This is how a message is
  released without spending a retry. [IOutboxStore.cs:SaveAsync]
- `Content`, `TraceParent` and `Metadata` point to pooled memory that is valid only until the batch is disposed. Every publisher
  must finish first, or hold a content lease. [IOutboxStore.cs:Messages]
- A null `ContentLease` means that the store cannot keep the content past the batch. The publisher must then finish
  reading the content before its call returns. [IOutboxStore.cs:ContentLease]
- Call `Retain` before the publish call returns, while the original batch is live. A late call throws
  `ObjectDisposedException` when the lease serves no batch. A pooled lease can already serve a later batch, and the call
  then succeeds without keeping the original payload. [IOutboxContentLease.cs:Retain]
- Dispose the owner that `Retain` returns exactly once, when nothing reads the content any more. A second dispose can
  free memory that another hold still reads. With `OutboxOptions.StrictContentLeases` the second dispose does nothing
  and a late `Retain` always throws. [IOutboxContentLease.cs:StrictContentLeases]
- A cancellation token is valid only for the call that it is passed to. The dispatcher reuses it, so a store or batch
  that keeps it can see a later time limit. [IOutboxStore.cs:ReadBatchAsync]
- In `SaveAndReadNextAsync` the save never depends on the claim. When the claim fails after the commit, the result still
  carries the saved counts, with no next batch. [IOutboxStore.cs:SaveAndReadNextAsync]
- A null `Next` means that nothing was claimed and the caller reads as usual. A `Next` without messages means that the
  lane had no eligible row. The caller owns `Next` and disposes it. [IOutboxStore.cs:Next]
- Await the `ValueTask` of `SaveAndReadNextAsync` exactly once, because the default body uses a pooled async method
  builder. [IOutboxStore.cs:PoolingAsyncValueTaskMethodBuilder]
- The store holds no retry policy. A null `OutboxRetry.RetryAfter` dead-letters the row; otherwise the row is due that
  long after the save. [IOutboxStore.cs:RetryAfter]
- `OutboxRetry.RetryCount` is the count as it was read, before this failure. The store writes `NextRetryCount`, which is that value plus 1.
  [IOutboxStore.cs:RetryCount]
- A deferral (a row put off without spending a retry) gives the count minus one, so the stored count does not change. A row
  never charged gives -1, which a store must accept, and the store writes the given value plus 1 rather than incrementing
  its stored column, which would charge every deferral. [IOutboxStore.cs:OutboxRetry]
- The dispatcher has already removed NUL characters from `OutboxRetry.Error`, cut it to 2,048 characters and replaced
  unpaired surrogates with U+FFFD. The struct does not check this, so another caller of `SaveAsync` must do the same.
  [IOutboxStore.cs:Error]
- `OutboxSavedOutcomes.Retried` counts every failure saved, the dead-lettered ones included. A store should return the
  number of failures it was given: only then does the dispatcher count each retry under its row's `outbox.type_id`. For
  another number it subtracts the dead letters and deferrals and counts `outbox.messages_retried` without the tag.
  [IOutboxStore.cs:OutboxSavedOutcomes]
- `OutboxBacklog.OldestPending` covers only messages that could be dispatched now, and is null when there is none. A
  retry that is still waiting does not count. [IOutboxStore.cs:GetBacklogAsync]
- The built-in stores read `OldestPending` from two rows: the fresh message with the lowest id and the retry that has
  been due longest. An older message among the other due retries is not seen, so the age can be too low.
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs:OldestPending]
- `OutboxBacklog.DeadLetters` is null when the store does not count dead letters. The built-in stores count at most
  10001, so the gauge stops there. [IOutboxStore.cs:OutboxBacklog]
- A dead letter put back by `ReplayAsync` rejoins the `Fresh` lane with no retries spent. One put back by `ReplayManyAsync` joins the
  `Due` lane with one attempt spent. [IOutboxStore.cs:ReplayAsync] [IOutboxStore.cs:ReplayManyAsync]
- A replay of many keeps one filter for all runs. Letters that fail again have a failure time after `FailedBefore`, so the job
  ends. It has ended when `Replayable` is 0, not when a run returns 0, because a run skips locked rows.
  [IOutboxStore.cs:FailedBefore]
- `PurgeAsync` deletes in batches bounded by `batchSize` until a batch comes back short, and must be safe to run on
  several instances at once. [IOutboxRetention.cs:IOutboxRetention]
- `OutboxPurged` does not count the rows of a dropped partition. [IOutboxRetention.cs:OutboxPurged]

## Side Effects
- None

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxStoreContractTests|FullyQualifiedName~OutboxChainedReadTests|FullyQualifiedName~OutboxRetryTests|FullyQualifiedName~RetentionTests|FullyQualifiedName~OutboxMessageBatchTests|FullyQualifiedName~OutboxPartitioningTests|FullyQualifiedName~OutboxLayoutContractTests"`
  from the repository root, for the tests that cover this directory.
