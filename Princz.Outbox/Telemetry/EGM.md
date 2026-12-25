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
  a charge, because this process cannot send them). [OutboxInstrumentation.cs:MessagesFailedPermanently]
  [OutboxInstrumentation.cs:MessagesDeferred]
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:MessagesRetried]
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:MessagesFailedPermanently]
- `outbox.publisher_outages` counts batches in which at least one message was released without a charge because the
  broker was unavailable. Other messages of that batch can still have spent a retry. It is counted before the save, so a
  batch whose save fails counts too. [OutboxInstrumentation.cs:PublisherOutages]
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:PublisherOutages]
- `outbox.unknown_type`, with the tag `outbox.type_id`, counts rows that were released or deferred because this process
  does not know their type. It can rise for a short time in a rolling deploy; alert when it keeps rising.
  [OutboxInstrumentation.cs:UnknownTypes]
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
  [OutboxInstrumentation.cs:InboxMessagesProcessed] [OutboxInstrumentation.cs:InboxMessageAgeAtHandler]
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
- Units differ: phase and handler durations are in milliseconds, while message age, pending age and partition headroom
  are in seconds. [OutboxInstrumentation.cs:OutboxPublishDuration]
- Reading a gauge never queries the database. The worker refreshes the pending age and the dead-letter count at most
  every 5 seconds. The partition headroom comes from the last partition maintenance of this process and does not shrink
  between two passes. [OutboxInstrumentation.cs:OldestPendingAgeSeconds] [OutboxInstrumentation.cs:PartitionHeadroom]
- The pending age is computed at read time from a cached timestamp, so it keeps growing when the dispatcher is stuck. It
  is never negative. It is 0 when nothing is pending, and also in a process that has not read the backlog yet or runs no
  worker, so a 0 from such a process says nothing. [OutboxInstrumentation.cs:OldestPendingAgeSeconds]
- The built-in stores estimate pending age from the ids of the first fresh row and the longest-due retry. Retries
  not yet due are excluded, and another due retry can be older than the estimate.
  [Princz.Outbox.Abstractions/Outbox/Storage/IOutboxStore.cs:GetBacklogAsync]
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
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~TraceParentUtf8Tests|FullyQualifiedName~OutboxOldestPendingAgeTests|FullyQualifiedName~OutboxIntegrationBundleTests|FullyQualifiedName~OutboxDrainAndMetricsTests|FullyQualifiedName~OutboxDispatcherDetailTests|FullyQualifiedName~InboxProcessingTests|FullyQualifiedName~OutboxContentColumnsTests"`
  from the repository root, for the tests that cover this directory.
