using Microsoft.Extensions.Logging;

namespace Princz.Outbox.Logging
{
    internal static partial class OutboxLogger
    {
        public const string InboxUniqueCheckLogMessage = "Performed InboxConsumer message id unique check";

        [LoggerMessage(Level = LogLevel.Warning, Message = "Inbox message with messageId: {MessageId} was already processed, skipping message")]
        internal static partial void LogInboxDuplicateMessage(ILogger logger, string messageId);

        [LoggerMessage(Level = LogLevel.Information, Message = "OutboxBackgroundService starting...")]
        internal static partial void LogStarting(ILogger logger);

        [LoggerMessage(Level = LogLevel.Information, Message = "Starting iteration {IterationCount}")]
        internal static partial void LogStartingIteration(ILogger logger, int iterationCount);

        [LoggerMessage(Level = LogLevel.Information, Message = "Iteration {IterationCount} completed. Processed {ProcessedMessages} messages. Total processed: {TotalProcessedMessages}")]
        internal static partial void LogIterationCompleted(ILogger logger, int iterationCount, int processedMessages, int totalProcessedMessages);

        [LoggerMessage(Level = LogLevel.Information, Message = "OutboxBackgroundService operation cancelled.")]
        internal static partial void LogOperationCancelled(ILogger logger);

        [LoggerMessage(Level = LogLevel.Error, Message = "An error occurred in OutboxBackgroundService")]
        internal static partial void LogError(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Information, Message = "OutboxBackgroundService finished. Total iterations: {IterationCount}, Total processed messages: {TotalProcessedMessages}")]
        internal static partial void LogFinished(ILogger logger, int iterationCount, int totalProcessedMessages);

        [LoggerMessage(Level = LogLevel.Information, Message = "Outbox processing completed. Total time: {TotalTime}ms, Query time: {QueryTime}ms, Publish time: {PublishTime}ms, Update time: {UpdateTime}ms, Messages processed: {MessageCount}")]
        internal static partial void LogProcessingPerformance(ILogger logger, long totalTime, long queryTime, long publishTime, long updateTime, int messageCount);

        [LoggerMessage(Level = LogLevel.Error, Message = "Outbox processor tick failed (consecutive errors: {Count})")]
        internal static partial void LogProcessorTickFailed(ILogger logger, Exception exception, int count);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Broker unavailable; outbox dispatch is paused and spends no retries (consecutive attempts: {Count})")]
        internal static partial void LogPublisherUnavailable(ILogger logger, int count);

        [LoggerMessage(Level = LogLevel.Information, Message = "Outbox dispatch resumed after {Count} broker-unavailable attempts")]
        internal static partial void LogPublisherRecovered(ILogger logger, int count);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Message {MessageId} dead-lettered after {RetryCount} retries")]
        internal static partial void LogMessageDeadLettered(ILogger logger, Guid messageId, int retryCount);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Inbox Redis lock unavailable for message {MessageId} — proceeding without lock; DB dedup ensures correctness")]
        internal static partial void LogInboxRedisLockUnavailable(ILogger logger, string messageId, Exception exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to mark message {MessageId} as processed in Redis — message was processed via DB dedup, next redelivery will be deduplicated by DB")]
        internal static partial void LogMarkAsProcessedFailed(ILogger logger, string messageId, Exception exception);

        [LoggerMessage(Level = LogLevel.Error, Message = "Failed to remove inbox dedup record for message {MessageId} after a handler failure — redelivery may be suppressed and the message lost")]
        internal static partial void LogInboxDedupRemovalFailed(ILogger logger, string messageId, Exception exception);

        [LoggerMessage(Level = LogLevel.Error, Message = "Unexpected error while consuming message")]
        internal static partial void LogConsumeFailed(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to release {Count} unpublished outbox messages")]
        internal static partial void LogReleaseFailed(ILogger logger, Exception exception, int count);

        [LoggerMessage(Level = LogLevel.Error, Message = "Failed to publish outbox message {MessageId}")]
        internal static partial void LogPublishFailed(ILogger logger, Exception exception, Guid messageId);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox lease ownership was lost while publishing: {Owned} of {Expected} messages remain owned")]
        internal static partial void LogLeaseOwnershipLost(ILogger logger, int owned, int expected);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox lease renewal failed; retrying on the next renewal")]
        internal static partial void LogRenewalRetrying(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Error, Message = "Outbox lease renewal kept failing; abandoning the batch")]
        internal static partial void LogRenewalAbandoned(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Error, Message = "Outbox cleanup iteration failed")]
        internal static partial void LogCleanupFailed(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Information, Message = "Outbox cleanup: {Processed} processed, {Failed} failed, {Inbox} inbox records deleted")]
        internal static partial void LogCleanupCompleted(ILogger logger, int processed, int failed, int inbox);

        [LoggerMessage(Level = LogLevel.Information, Message = "This instance is now the active outbox dispatcher")]
        internal static partial void LogDispatchLockAcquired(ILogger logger);

        [LoggerMessage(Level = LogLevel.Debug, Message = "The outbox dispatch lock ended with its session")]
        internal static partial void LogDispatchLockEnded(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Lost the outbox dispatch lock with its database session")]
        internal static partial void LogDispatchLockLost(ILogger logger, Exception exception);
    }
}
