using Microsoft.Extensions.Logging;

namespace Princz.Outbox;

internal static partial class OutboxLogger
{
    /// <summary>Adds the message id to every log entry of a consume, with any logging provider that supports scopes.</summary>
    internal static readonly Func<ILogger, Guid, IDisposable?> BeginMessageScope =
        LoggerMessage.DefineScope<Guid>("OutboxMessageId: {OutboxMessageId}");

    [LoggerMessage(Level = LogLevel.Debug, Message = "Inbox message with messageId: {MessageId} was already processed, skipping message")]
    internal static partial void LogInboxDuplicateMessage(ILogger logger, Guid messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Inbox consumer {ConsumerType} has no fixed name, so its id {ConsumerId} changes when the class is renamed or moved, and messages that it processed run again. To keep the id, call InboxConsumerId.Name(typeof(...), \"{Name}\") at startup")]
    internal static partial void LogInboxConsumerUnnamed(ILogger logger, Type consumerType, int consumerId, string name);

    [LoggerMessage(Level = LogLevel.Information, Message = "OutboxBackgroundService starting...")]
    internal static partial void LogStarting(ILogger logger);

    // Debug: one line per drain is noise at Information; the metrics carry throughput.
    [LoggerMessage(Level = LogLevel.Debug, Message = "Drain {IterationCount} completed. Processed {ProcessedMessages} messages. Total processed: {TotalProcessedMessages}")]
    internal static partial void LogIterationCompleted(ILogger logger, long iterationCount, int processedMessages, long totalProcessedMessages);

    [LoggerMessage(Level = LogLevel.Information, Message = "OutboxBackgroundService finished. Total iterations: {IterationCount}, Total processed messages: {TotalProcessedMessages}")]
    internal static partial void LogFinished(ILogger logger, long iterationCount, long totalProcessedMessages);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox processor tick failed (consecutive errors: {Count})")]
    internal static partial void LogProcessorTickFailed(ILogger logger, Exception exception, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Broker unavailable; outbox dispatch is paused (consecutive attempts: {Count}). An Outage result spends no retry; an Unavailable result is charged in a batch where another message was published, and on the retry lane unless this process's fresh lane is in an outage or the row was only ever deferred; a destination reported missing in a batch where nothing was published counts as unavailable too")]
    internal static partial void LogPublisherUnavailable(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Outbox dispatch resumed after {Count} broker-unavailable attempts")]
    internal static partial void LogPublisherRecovered(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Destination {Destination} does not answer, the broker does. Its messages wait.")]
    internal static partial void LogDestinationPaused(ILogger logger, string destination);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Destination {Destination} has not answered for {Duration}, the broker does. Its messages wait.")]
    internal static partial void LogDestinationStillPaused(ILogger logger, string destination, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Information, Message = "Destination {Destination} answers again after {Duration}.")]
    internal static partial void LogDestinationAnswers(ILogger logger, string destination, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Information, Message = "No message waits for destination {Destination} any more, so its pause ended after {Duration} without an answer.")]
    internal static partial void LogPauseWithoutMessages(ILogger logger, string destination, TimeSpan duration);

    // Once per reason: logged again only when the reason changes or after a batch that published.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox dispatch stopped at an outage: {Reason} (first released: message {MessageId} of type {TypeId})")]
    internal static partial void LogDispatchOutage(ILogger logger, string reason, Guid messageId, int typeId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox message {MessageId} of type {TypeId} is dead-lettered after {Attempts} attempts: {Error}")]
    internal static partial void LogDeadLettered(ILogger logger, Guid messageId, int typeId, int attempts, string error);


    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to publish outbox message {MessageId}")]
    internal static partial void LogPublishFailed(ILogger logger, Exception exception, Guid messageId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to publish outbox message {MessageId}: the publisher reported {Status}: {Error}")]
    internal static partial void LogPublishReported(ILogger logger, Guid messageId, OutboxPublishStatus status, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox rows with type id {TypeId} have no registered type or route in this process; they are released, or deferred for up to 15 minutes, without spending a retry (logged once per type id, counted in outbox.unknown_type)")]
    internal static partial void LogUnknownMessageType(ILogger logger, int typeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox rows with payload encoding {Encoding} were written by a newer version of the library than this process runs; they are released, or deferred for up to 15 minutes, without spending a retry (logged once per encoding, counted in outbox.unknown_type)")]
    internal static partial void LogUnknownEncoding(ILogger logger, short encoding);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox rows have metadata written by a newer version of the library than this process runs; they are released, or deferred for up to 15 minutes, without spending a retry (logged once, counted in outbox.unknown_type)")]
    internal static partial void LogNewerMetadata(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An outbox row names a queue that this process cannot send to: {Reason} Such rows are released, or deferred for up to 15 minutes, without spending a retry (logged once per queue for up to 256 names, counted in outbox.unknown_type)")]
    internal static partial void LogQueueNotSent(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Queue names are registered in this process, but this outbox publisher cannot send to a named queue. Queue-targeted rows wait for a capable dispatcher.")]
    internal static partial void LogPublisherCannotSendToQueues(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "InboxRetentionDuration ({InboxRetention}) is less than 2 days longer than the replay window ({ReplayWindow}). A replayed message that waits longer than the difference finds its inbox row deleted and is processed twice")]
    internal static partial void LogReplayMarginShort(ILogger logger, TimeSpan inboxRetention, TimeSpan replayWindow);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox cleanup iteration failed")]
    internal static partial void LogCleanupFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Outbox cleanup: {Processed} processed, {Failed} failed, {Inbox} inbox records deleted; {PartitionsCreated} partitions created, {PartitionsDropped} dropped")]
    internal static partial void LogCleanupCompleted(ILogger logger, int processed, int failed, int inbox, int partitionsCreated, int partitionsDropped);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An outbox claim asked for {Asked} rows and took {Fitted}, because the payloads of a batch must fit in one array of about 2 GiB. Such a claim reads its rows twice; lower OutboxOptions.BatchSize (logged once)")]
    internal static partial void LogClaimCutShort(ILogger logger, int asked, int fitted);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The outbox tables are partitioned but this store has no OutboxPartitioning; partitions are maintained with the defaults (Interval {Interval}, Ahead {Ahead}). Call AddOutboxPartitioning with the values EnableSql used")]
    internal static partial void LogPartitioningDefaultsUsed(ILogger logger, TimeSpan interval, int ahead);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox partition headroom is {Headroom}, below one Interval ({Interval}); inserts fail with 23514 from {FailingAt:O} unless partitions are created")]
    internal static partial void LogPartitionHeadroomLow(ILogger logger, TimeSpan headroom, TimeSpan interval, DateTime failingAt);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Count} outbox partitions are attached, more than MaxPartitions ({MaxPartitions}). Partitions past retention kept alive by pending rows or dead letters: {Partitions}")]
    internal static partial void LogPartitionCountHigh(ILogger logger, int count, int maxPartitions, string partitions);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Outbox partition step {Step} on {Partition} skipped ({Reason})")]
    internal static partial void LogPartitionStepSkipped(ILogger logger, string step, string partition, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox partition {Partition} lacks a column of its parent table, or a column has another type (42804), so it cannot be attached again; step {Step} is skipped in every cleanup and its pending messages are not sent. On PostgreSQL 18 a partition whose detach is not finished also stops the detach of every other partition of that parent. Add the missing columns to the named table, with the parent's types. PostgreSQL: {Error}")]
    internal static partial void LogPartitionColumnMissing(ILogger logger, string partition, string step, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox partition step {Step} on {Partition} took longer than DetachTimeout ({Limit}) and was skipped; the next cleanup tries again. Raise DetachTimeout if this repeats")]
    internal static partial void LogPartitionScanTimedOut(ILogger logger, string step, string partition, TimeSpan limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox partition step {Step} on {Partition} was canceled by the server and was skipped; the next cleanup tries again. A statement_timeout of the role, the database or the connection also limits this scan: keep it above DetachTimeout. PostgreSQL: {Error}")]
    internal static partial void LogPartitionScanCanceled(ILogger logger, string step, string partition, string error);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Outbox tables are partitioned but this process neither maintains partitions nor declares that another process does (AddOutboxPartitioning(runCleanupService: false)); inserts fail with 23514 at {NewestBound:O}")]
    internal static partial void LogPartitionsNotMaintained(ILogger logger, DateTime? newestBound);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Outbox partition headroom is {Headroom}, below one Interval ({Interval}); inserts fail with 23514 from {FailingAt:O}")]
    internal static partial void LogPartitionHeadroomCritical(ILogger logger, TimeSpan headroom, TimeSpan interval, DateTime? failingAt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox schema check could not reach the database; it runs again when the database answers")]
    internal static partial void LogSchemaCheckSkipped(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Critical, Message = "This host started while its database was away, and the outbox schema check now fails: {Reason}")]
    internal static partial void LogLateSchemaCheckFailed(ILogger logger, string reason, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Registration} is registered for the outbox at {Registered}, but this host dispatches the outbox at {Dispatched}. A host dispatches one outbox: messages saved in the other are never sent unless another host dispatches them")]
    internal static partial void LogOutboxNotDispatched(ILogger logger, string registration, string registered, string dispatched);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not check that {Registration} is registered for the outbox this host dispatches; skipped")]
    internal static partial void LogOutboxTargetCheckSkipped(ILogger logger, Exception exception, string registration);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The outbox LISTEN connection on channel {Channel} failed; the worker polls until it reconnects in {Delay}")]
    internal static partial void LogListenFailed(ILogger logger, Exception exception, string channel, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The outbox NOTIFY on channel {Channel} failed; the listeners find the committed messages at their next poll")]
    internal static partial void LogNotifyFailed(ILogger logger, Exception exception, string channel);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The outbox WAL watcher on publication {Publication} failed; the worker polls until it reconnects in {Delay}")]
    internal static partial void LogWalWatchFailed(ILogger logger, Exception exception, string publication, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Information, Message = "The outbox LISTEN connection on channel {Channel} is up again after {Failures} failed attempts")]
    internal static partial void LogListenReconnected(ILogger logger, string channel, int failures);

    [LoggerMessage(Level = LogLevel.Information, Message = "The outbox WAL watcher on publication {Publication} is up again after {Failures} failed attempts")]
    internal static partial void LogWalWatchReconnected(ILogger logger, string publication, int failures);

    [LoggerMessage(Level = LogLevel.Information, Message = "Outbox settings: library {Version}, worker {Worker}, wake {Wake}, poll {PollInterval}, publisher {Publisher}, completion {Completion}, layout {Layout}, partitioned {Partitioned}, cleanup {Cleanup} every {CleanupInterval}, retention: processed {ProcessedRetention}, failed {FailedRetention}, inbox {InboxRetention}")]
    internal static partial void LogSettings(ILogger logger, string version, bool worker, string wake, string pollInterval, string publisher,
        string completion, string layout, bool partitioned, bool cleanup, string cleanupInterval, string processedRetention,
        string failedRetention, string inboxRetention);

    [LoggerMessage(Level = LogLevel.Information, Message = "Library tables of this service: {Tables}. Two services must never share an inbox table: one would take an event that only the other has processed for a duplicate and skip it. Give each service on this database a schema of its own")]
    internal static partial void LogTables(ILogger logger, string tables);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the schema of the inbox table from {Registration} at the start; its first delivery checks it")]
    internal static partial void LogInboxSchemaCheckSkipped(ILogger logger, Exception exception, string registration);

    [LoggerMessage(Level = LogLevel.Error, Message = "Moving the due scheduled messages to the outbox failed ({ConsecutiveErrors} consecutive errors); trying again in {Delay}")]
    internal static partial void LogScheduleMoveFailed(ILogger logger, Exception exception, int consecutiveErrors, TimeSpan delay);
}
