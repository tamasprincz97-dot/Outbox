using System.Diagnostics.Metrics;

namespace Princz.Outbox.Telemetry
{
    /// <summary>
    /// <c>System.Diagnostics.Metrics</c> instrumentation for <c>Princz.Outbox</c>.
    /// </summary>
    /// <remarks>
    /// Subscribe via OpenTelemetry:
    /// <code>
    /// builder.Services.AddOpenTelemetry()
    ///     .WithMetrics(m => m.AddMeter(OutboxInstrumentation.MeterName));
    /// </code>
    /// Or via <c>MeterListener</c> directly.
    /// </remarks>
    public static class OutboxInstrumentation
    {
        /// <summary>
        /// The meter name to use when subscribing in OpenTelemetry or <c>MeterListener</c>.
        /// Value: <c>"Princz.Outbox"</c>.
        /// </summary>
        public const string MeterName = "Princz.Outbox";

        internal static readonly Meter Meter = new(MeterName, "1.0.0");

        public static readonly Counter<long> MessagesAcquired = Meter.CreateCounter<long>("outbox.messages_acquired", "messages");
        public static readonly Histogram<double> OutboxPublishDuration = Meter.CreateHistogram<double>("outbox.publish_duration", "ms");
        public static readonly Histogram<double> OutboxReadDuration = Meter.CreateHistogram<double>("outbox.read_duration", "ms");
        public static readonly Histogram<double> OutboxSaveDuration = Meter.CreateHistogram<double>("outbox.save_duration", "ms");
        public static readonly Histogram<double> OutboxRollbackDuration = Meter.CreateHistogram<double>("outbox.rollback_duration", "ms");
        /// <summary>How long one batch held its connection and row locks, from before the connection was opened until it was returned.</summary>
        public static readonly Histogram<double> OutboxTransactionDuration = Meter.CreateHistogram<double>("outbox.transaction_duration", "ms");

        /// <summary>
        /// Number of outbox messages successfully published to the message broker.
        /// Instrument name: <c>outbox.messages_published</c>.
        /// </summary>
        public static readonly Counter<long> MessagesPublished =
            Meter.CreateCounter<long>(
                "outbox.messages_published",
                unit: "messages",
                description: "Outbox messages successfully published to the broker.");

        /// <summary>
        /// Number of outbox messages scheduled for retry after a publish failure.
        /// Instrument name: <c>outbox.messages_retried</c>.
        /// </summary>
        public static readonly Counter<long> MessagesRetried =
            Meter.CreateCounter<long>(
                "outbox.messages_retried",
                unit: "messages",
                description: "Outbox messages scheduled for retry after a publish failure.");

        /// <summary>
        /// Number of dispatch attempts that found the broker unavailable and spent no retries.
        /// Instrument name: <c>outbox.publisher_outages</c>.
        /// </summary>
        public static readonly Counter<long> PublisherOutages =
            Meter.CreateCounter<long>(
                "outbox.publisher_outages",
                unit: "attempts",
                description: "Dispatch attempts that found the broker unavailable and spent no retries.");

        /// <summary>
        /// Number of outbox messages that have permanently failed (max retries exhausted).
        /// Instrument name: <c>outbox.messages_failed_permanently</c>.
        /// </summary>
        public static readonly Counter<long> MessagesFailedPermanently =
            Meter.CreateCounter<long>(
                "outbox.messages_failed_permanently",
                unit: "messages",
                description: "Outbox messages permanently failed after exhausting all retry intervals.");

        /// <summary>
        /// Number of inbox messages suppressed as duplicates.
        /// Counts both Redis fast-path hits and durable DB dedup hits.
        /// Instrument name: <c>inbox.duplicates_detected</c>.
        /// </summary>
        public static readonly Counter<long> InboxDuplicatesDetected =
            Meter.CreateCounter<long>(
                "inbox.duplicates_detected",
                unit: "messages",
                description: "Inbox messages suppressed as duplicates (both Redis cache and DB dedup).");

        /// <summary>
        /// Duration of outbox unprocessed-message query execution in milliseconds.
        /// Instrument name: <c>outbox.query_unprocessed_duration</c>.
        /// </summary>
        [Obsolete("Recorded only by the legacy readers; dispatch records outbox.read_duration. Removed in 2.0.")]
        public static readonly Histogram<double> OutboxQueryUnprocessedDuration =
            Meter.CreateHistogram<double>(
                "outbox.query_unprocessed_duration",
                unit: "ms",
                description: "Duration of the query that fetches unprocessed outbox messages.");

        /// <summary>
        /// Duration of the inbox Redis duplicate check in milliseconds.
        /// Instrument name: <c>inbox.redis_check_duration</c>.
        /// </summary>
        public static readonly Histogram<double> InboxRedisCheckDuration =
            Meter.CreateHistogram<double>(
                "inbox.redis_check_duration",
                unit: "ms",
                description: "Duration of the inbox Redis fast-path duplicate check.");

        /// <summary>
        /// Duration of the inbox message handler execution in milliseconds.
        /// Instrument name: <c>inbox.handler_duration</c>.
        /// </summary>
        public static readonly Histogram<double> InboxHandlerDuration =
            Meter.CreateHistogram<double>(
                "inbox.handler_duration",
                unit: "ms",
                description: "Duration of the inbox consumer message handler.");

        /// <summary>
        /// Duration of the inbox Redis mark-as-processed operation in milliseconds.
        /// Instrument name: <c>inbox.redis_mark_duration</c>.
        /// </summary>
        public static readonly Histogram<double> InboxRedisMarkDuration =
            Meter.CreateHistogram<double>(
                "inbox.redis_mark_duration",
                unit: "ms",
                description: "Duration of the inbox Redis mark-as-processed cache update.");
    }
}

