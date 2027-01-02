# Outbox Telemetry

## Overview
This directory defines every metric and the tracing source of the library in one static class, `OutboxInstrumentation`.
Other directories and the persistence packages record into these instruments, so the names, units and tags below are
what an operator sees. `TraceParentUtf8` parses the W3C traceparent that is stored with a message as UTF-8 bytes,
without creating a string.

`OutboxInstrumentation` and its instruments are public. Its `Meter`, its `ActivitySource` and the methods that set the
cached gauge values are internal, and so is `TraceParentUtf8`.

## Interface
- `OutboxInstrumentation.MeterName` and `ActivitySourceName` are both `Princz.Outbox`. Pass them to OpenTelemetry to
  collect the metrics and spans. [OutboxInstrumentation.cs:MeterName] [OutboxInstrumentation.cs:ActivitySourceName]
- `outbox.messages_enqueued` counts messages saved by writers. The dispatcher counts `outbox.messages_acquired`
  and `outbox.messages_published` before saving outcomes. If that save fails, reading and sending those messages
  again counts them again. Published messages are not a count of durable completions.
  [OutboxInstrumentation.cs:MessagesEnqueued]
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:MessagesAcquired]
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:MessagesPublished]
- Only after a successful save does the dispatcher count `outbox.messages_retried` (rows waiting for another
  attempt after a charged failure), `outbox.messages_failed_permanently` (dead letters, whether attempts ran out or the
  publisher rejected the message outright) and `outbox.messages_deferred` (rows put off without
  a charge, because this process cannot send them). Each row is counted with the tag `outbox.type_id`, its type id, as
  on `outbox.unknown_type`; a series per type id, so a total sums over the tag. A series appears with the first
  failure of its type id and starts at that count, with no zero before it, so `rate()` misses that first step. A store that reports another number of
  saved failures than it was given gets an untagged retry count, clamped at zero. [OutboxInstrumentation.cs:MessagesFailedPermanently]
  [OutboxInstrumentation.cs:MessagesDeferred]
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:CountFailures]
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:MessagesRetried]
- `outbox.publisher_outages` counts batches in which at least one message was released without a charge because the
  broker was unavailable. Other messages of that batch can still have spent a retry. It is counted before the save, so a
  batch whose save fails counts too. [OutboxInstrumentation.cs:PublisherOutages]
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:PublisherOutages]
- `outbox.unknown_type`, with the tag `outbox.type_id`, counts rows that were released or deferred because this process
  does not know their type, their payload encoding or the version of their metadata. It can rise for a short time in a rolling deploy; alert when it keeps rising.
  [OutboxInstrumentation.cs:UnknownTypes]
- With `OutboxOptions.DestinationTimeout` on, the gauge `outbox.destinations_paused` (tag `outbox.destination`) gives the seconds of
  each pause, and `outbox.messages_paused` the waiting rows up to 10,001. `outbox.messages_put_off` (same tag) counts rows put off
  after the save, and `outbox.early_claims` (tag `outbox.result`) the probes, releases and sweeps. The gauges report only while the
  loop that ends the pauses runs. [OutboxInstrumentation.cs:DestinationsPaused] [OutboxInstrumentation.cs:CountEarlyClaim]
  [Princz.Outbox/Outbox/BackgroundService/OutboxIsolation.cs:ReadPauses]
- `outbox.paths_replaced`, with the tag `outbox.path` (`channel` or `connection`), counts the RabbitMQ paths that an isolating
  publisher replaced because they gave no answer although the broker did. [OutboxInstrumentation.cs:PathsReplaced]
- `outbox.unmatched_returns` counts messages that RabbitMQ returned and that fit no message in flight. Expected 0.
  [OutboxInstrumentation.cs:UnmatchedReturns]
- `outbox.copied_headers_dropped` counts headers of a consumed message that a message published meanwhile could not take over.
  [OutboxInstrumentation.cs:CopiedHeadersDropped]
- `outbox.messages_purged`, tagged by `kind` (`processed`, `failed` or `inbox`), counts individual row deletions.
  It excludes rows removed by dropping a partition. A flat counter alone does not mean cleanup has stalled.
  [OutboxInstrumentation.cs:MessagesPurged]
  [Princz.Outbox.Abstractions/Outbox/Storage/IOutboxRetention.cs:PartitionsDropped]
- `inbox.duplicates_detected` counts suppressed duplicates, and `inbox.handler_duration` measures an inbox handler and
  its commit in milliseconds. Each attempt that claims a marker contributes one sample, even on failure. A group is
  one attempt, not one sample per message. [OutboxInstrumentation.cs:InboxDuplicatesDetected]
  [OutboxInstrumentation.cs:InboxHandlerDuration] [Princz.Outbox/Inbox/InboxProcessor.cs:InboxHandlerDuration]
- `inbox.messages_processed` counts the new messages of those attempts, so divided by the count of
  `inbox.handler_duration` it gives the mean group size. `inbox.message_age_at_handler` measures, in seconds, the time
  from the id to just before the handler, one sample per new message; ids before `MinTimestamp` or more than a minute
  ahead record nothing, which skips almost all random ids (about 0.08% of UUIDv4 ids still record a meaningless age).
  The inbox overloads that take a sent time measure from it and never from the id.
  [OutboxInstrumentation.cs:InboxMessagesProcessed] [OutboxInstrumentation.cs:InboxMessageAgeAtHandler]
- `inbox.faults_not_stored` counts the dead letters of `Princz.Messaging` whose `Faulted<T>` the database refused, tagged with the queue.
  [OutboxInstrumentation.cs:InboxFaultsNotStored] [Princz.Messaging/GroupProcessor.Faults.cs:CountNotStored]
- `inbox.messages_without_id` counts the messages of `Princz.Messaging` whose id is missing or no GUID, tagged with the queue.
  [OutboxInstrumentation.cs:InboxMessagesWithoutId] [Princz.Messaging.RabbitMq/RabbitMqReceiver.cs:Read]
- `inbox.messages_skipped` counts the messages of `Princz.Messaging` that a filter left out, tagged with the queue.
  [OutboxInstrumentation.cs:InboxMessagesSkipped] [Princz.Messaging/GroupProcessor.cs:CountSkipped]
- `inbox.message_age_unknown` counts the new messages that record no age: no sent time, a time more than a minute
  ahead, or an id without a time. [OutboxInstrumentation.cs:InboxMessageAgeUnknown]
- The histograms `outbox.read_duration`, `outbox.publish_duration`, `outbox.save_duration`, `outbox.rollback_duration`
  and `outbox.transaction_duration` measure the phases of a batch in milliseconds. The last one runs from the dispatch
  of a batch to its disposal, so it includes the wait for a connection. An empty read records no `transaction_duration`.
  [OutboxInstrumentation.cs:OutboxTransactionDuration]
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:OutboxTransactionDuration]
- With `ClaimWithSave`, the claim of a chained batch is counted in the `save_duration` of the batch before it. The
  chained batch records no `read_duration`, and its `transaction_duration` starts at its dispatch, after its rows were
  locked. [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:OutboxReadDuration]
- `outbox.message_age_at_publish` measures the time from enqueue to the saved completion in seconds.
  [OutboxInstrumentation.cs:MessageAgeAtPublish]
- `outbox.commit_duration` measures a producer's commit in seconds, one value per successful commit that saved at least
  one message. The units of work measure from the start of `CommitAsync` to the end of COMMIT; the EF interceptor from
  the start of its SavingChanges work to SavedChanges, only for a save that EF committed itself. It has no tag, so a
  process that uses both paths mixes them in one series. A unit counts only the messages added through it: a commit
  whose messages all came from the interceptor records nothing. `NpgsqlOutboxWriter` records nothing, because the
  application sends the COMMIT.
  [OutboxInstrumentation.cs:CommitDuration]
  [Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/OutboxWriterLifetime.cs:Committed]
  [Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs:FinishSave]
- Internal: `StartCommit` returns the start of a commit, or 0 when nobody listens to `outbox.commit_duration`, and
  `RecordCommit` records the time since a start that is not 0. [OutboxInstrumentation.cs:StartCommit]
  [OutboxInstrumentation.cs:RecordCommit]
- The gauge `outbox.wake_connected`, tagged by `kind` (`listen_notify` or `wal`), is 1 while the connection that hears
  commits is up and 0 while the worker only polls. [OutboxInstrumentation.cs:WakeConnected]
- `outbox.messages_found_by_poll` counts the messages of the first batch after a poll woke an idle worker, tagged
  `outbox.id_age` (`under_1s`, `1s_to_10s` or `over_10s`). An old one is no proof of a lost signal: it may have committed
  late or waited behind a backlog. [OutboxInstrumentation.cs:MessagesFoundByPoll]
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:CountFoundByPoll]
- Internal: a notifier's loop holds one `OutboxWakeConnection` while it runs and calls `Set` at each change.
  [OutboxWakeConnection.cs:Set]
- Internal: writers count through `CountEnqueued`. It and `RecordCommit` swallow what a metrics listener throws, because
  the messages can be committed already. [OutboxInstrumentation.cs:CountEnqueued]
- The gauges `outbox.oldest_pending_age` (seconds) and `outbox.dead_letters` show the backlog. With the built-in stores
  the dead-letter gauge stops at 10001, so read that value as 10001 or more. [OutboxInstrumentation.cs:OldestPendingAge]
  [OutboxInstrumentation.cs:DeadLetters]
- The gauge `outbox.partition.headroom` shows how many seconds remain until inserts run past the newest partition. Alert
  when it falls below one partition interval. [OutboxInstrumentation.cs:PartitionHeadroom]
- Internal: `RecordOldestPending`, `RecordDeadLetterCount` and `PartitionHeadroomSeconds` set the values behind the
  gauges. The fresh worker and the partition maintenance call them. [OutboxInstrumentation.cs:RecordOldestPending]
  [OutboxInstrumentation.cs:PartitionHeadroomSeconds]
- Internal: `TraceParentUtf8.TryParse(ReadOnlySpan<byte> utf8, out ActivityContext context)` parses a stored
  traceparent. [TraceParentUtf8.cs:TryParse]

## Invariants
- Units differ: phase and handler durations are in milliseconds, while message age, pending age, partition headroom and
  the commit time are in seconds. [OutboxInstrumentation.cs:OutboxPublishDuration]
- `outbox.commit_duration` leaves out the wait in the application's own queue, business statements sent before
  `CommitAsync`, and the notifier. A unit's value leaves out the wait for a pooled connection; the interceptor's includes
  it when EF opens the connection for the save. Failed and canceled commits, and a save inside a transaction of the
  application (EF's, a `TransactionScope` or an enlisted one), record nothing. Its bucket advice is 0.001 to 10 s with eight limits at or below 0.1.
  The clock is read only while the histogram has a listener; without one the cost is that check.
  [OutboxInstrumentation.cs:CommitAdvice] [OutboxInstrumentation.cs:StartCommit]
- Reading a gauge never queries the database. The worker refreshes the pending age and the dead-letter count at most
  every 5 seconds. The partition headroom comes from the last partition maintenance of this process and does not shrink
  between two passes. [OutboxInstrumentation.cs:OldestPendingAgeSeconds] [OutboxInstrumentation.cs:PartitionHeadroom]
- The pending age is computed at read time from a cached timestamp, so it keeps growing when the dispatcher is stuck. It
  is never negative. It is 0 when nothing is pending, and also in a process that has not read the backlog yet or runs no
  worker, so a 0 from such a process says nothing. [OutboxInstrumentation.cs:OldestPendingAgeSeconds]
- The built-in stores estimate pending age from the ids of the first fresh row and the longest-due retry. Retries
  not yet due are excluded, and another due retry can be older than the estimate.
  [Princz.Outbox.Abstractions/Outbox/Storage/IOutboxStore.cs:GetBacklogAsync]
- `outbox.wake_connected` emits no sample for a kind of which no notifier runs in the process. With several of one kind it
  is 1 only when all are connected. [OutboxWakeConnection.cs:Read]
- `outbox.dead_letters` emits no sample while the count is unavailable, and `outbox.partition.headroom` none in a
  process that has not maintained partitions. Do not read a missing sample as zero.
  [OutboxInstrumentation.cs:UnknownDeadLetterCount] [OutboxInstrumentation.cs:ReadPartitionHeadroom]
- The EF interceptor counts `outbox.messages_enqueued` at `SaveChanges`. A later rollback of an enclosing transaction is
  not subtracted. [OutboxInstrumentation.cs:MessagesEnqueued]
- `outbox.message_age_at_publish` uses the time in the message id, so it includes the clock offset of the producer.
  [OutboxInstrumentation.cs:MessageAgeAtPublish]
- `outbox.message_age_at_publish` and `inbox.message_age_at_handler` share one bucket advice in seconds, 0.005 up to
  1800 with six limits at or below 0.1, because OpenTelemetry's default limits would put every age up to 5 s into one
  bucket. A view that sets its own limits or another aggregation replaces it, a view that only renames the metric or
  limits its tags keeps it; the histograms in milliseconds give no advice.
  [OutboxInstrumentation.cs:AgeAdvice]
- `inbox.message_age_at_handler` also includes the producer's transaction and the time on the broker, so it is an upper
  bound for the end-to-end time, apart from the offset between the two clocks. It is never negative.
  [OutboxInstrumentation.cs:InboxMessageAgeAtHandler]
- `TryParse` returns false for anything that is not a valid traceparent of exactly 55 bytes with lowercase hex fields,
  and never throws. A malformed value then costs only the trace link and not the batch.
  [TraceParentUtf8.cs:Version00Length]
- `TryParse` rejects the version `ff` and ids that are all zeros. It does not check the three separator bytes.
  [TraceParentUtf8.cs:IsAllZeros]

## Side Effects
- The class creates one `Meter` and one `ActivitySource` for the process and never disposes them.
  [OutboxInstrumentation.cs:Meter] [OutboxInstrumentation.cs:ActivitySource]
- The cached gauge values are static. When several workers run in one process, the last writer wins.
  [OutboxInstrumentation.cs:s_oldestPending] [OutboxInstrumentation.cs:s_deadLetters]
  [OutboxInstrumentation.cs:s_partitionHeadroomSeconds]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~TraceParentUtf8Tests|FullyQualifiedName~OutboxOldestPendingAgeTests|FullyQualifiedName~OutboxIntegrationBundleTests|FullyQualifiedName~OutboxDrainAndMetricsTests|FullyQualifiedName~OutboxDispatcherDetailTests|FullyQualifiedName~InboxProcessingTests|FullyQualifiedName~OutboxContentColumnsTests|FullyQualifiedName~OutboxWriterPerformanceContractTests.CommitDuration"`
  from the repository root, for the tests that cover this directory.
