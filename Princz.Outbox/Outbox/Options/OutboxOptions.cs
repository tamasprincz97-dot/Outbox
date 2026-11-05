using Microsoft.Extensions.Options;

namespace Princz.Outbox.Outbox.Options
{
    public sealed class OutboxOptions
    {
        /// <summary>How often the outbox processor polls for new messages, in seconds. Default: 5.</summary>
        public int OutboxProcessorFrequencySeconds { get; set; } = 5;

        /// <summary>
        /// Maximum number of messages published concurrently per processor instance. Default: 4.
        /// Publishes wait on the broker, so this bounds in-flight messages rather than CPU work or database connections.
        /// Raising it speeds batches, but a broker stall after a success charges a retry to everything in flight.
        /// A closed channel republishes what was in flight on it.
        /// </summary>
        public int OutboxProcessorMaxParalleism { get; set; } = 4;

        /// <summary>Number of messages leased per processor cycle. Default: 100.</summary>
        public int OutboxProcessorBatchSize { get; set; } = 100;

        /// <summary>Number of overlapping dispatch batches. Each has its own scope; total in-flight publishes remain bounded by OutboxProcessorMaxParalleism.</summary>
        public int ConcurrentBatches { get; set; } = 1;

        /// <summary>Maximum batches reserved or retained by the publish-after-commit queue.</summary>
        public int CommittedBatchCapacity { get; set; } = 8;

        /// <summary>Maximum serialized bytes retained per committed batch; larger writes use ordinary polling.</summary>
        public int MaxCommittedBatchBytes { get; set; } = 1024 * 1024;

        /// <summary>
        /// Sends COMMIT in the same round trip as the outbox insert, for the Npgsql writers other than binary COPY. Default: false.
        /// Saves stay atomic and durable, and the EF writer ignores this. The cost is a wider ambiguous window: if the client dies, loses its
        /// connection, or gives up without a successful cancel while the insert waits on a lock, the transaction can still commit after the
        /// caller stopped waiting. A caller that retries can repeat its business writes and message, so use this only where retries are idempotent.
        /// </summary>
        public bool CommitWithInsert { get; set; }

        /// <summary>How long a message stays leased before being re-acquirable by another instance after a crash.</summary>
        public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Maximum duration of publishing one batch. The dispatcher renews its lease during this interval.
        /// A batch that reaches this with no successful publish counts as a broker outage: dispatch pauses and spends no retries.
        /// </summary>
        public TimeSpan PublishBatchTimeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>Retry delay intervals. Length determines max retry count. After exhaustion, message is dead-lettered.</summary>
        public TimeSpan[] RetryIntervals { get; set; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)];

        /// <summary>Max retries derived from RetryIntervals.Length. After this, failed_permanently_on_utc is set.</summary>
        public int MaxRetries => RetryIntervals.Length;

        public TimeSpan ProcessedRetentionDuration { get; set; } = TimeSpan.FromDays(7);
        public TimeSpan FailedRetentionDuration { get; set; } = TimeSpan.FromDays(30);
        public TimeSpan InboxRetentionDuration { get; set; } = TimeSpan.FromDays(7);
    }

    internal sealed class OutboxOptionsValidator : IValidateOptions<OutboxOptions>
    {
        public ValidateOptionsResult Validate(string? name, OutboxOptions options)
        {
            if (options.OutboxProcessorBatchSize <= 0)
                return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.OutboxProcessorBatchSize)} must be greater than 0.");

            if (options.ConcurrentBatches is < 1 or > 4)
                return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.ConcurrentBatches)} must be between 1 and 4.");
            if (options.CommittedBatchCapacity <= 0 || options.MaxCommittedBatchBytes <= 0)
                return ValidateOptionsResult.Fail("Committed batch capacity and byte limit must be positive.");

            if (options.OutboxProcessorFrequencySeconds <= 0)
                return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.OutboxProcessorFrequencySeconds)} must be greater than 0.");

            if (options.OutboxProcessorMaxParalleism <= 0)
                return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.OutboxProcessorMaxParalleism)} must be greater than 0.");

            if (options.LeaseDuration <= TimeSpan.Zero)
                return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.LeaseDuration)} must be positive.");

            if (options.PublishBatchTimeout <= TimeSpan.Zero)
                return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.PublishBatchTimeout)} must be positive.");

            if (options.RetryIntervals is not { Length: > 0 } || options.RetryIntervals.Any(static interval => interval < TimeSpan.Zero))
                return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.RetryIntervals)} must contain nonnegative retry delays.");

            return ValidateOptionsResult.Success;
        }
    }
}

