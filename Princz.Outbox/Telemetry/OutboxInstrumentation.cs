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

        private static double s_oldestPendingAgeSeconds;

        /// <summary>The cached value the gauge reports. The worker refreshes it; the gauge never queries the database.</summary>
        internal static double OldestPendingAgeSeconds
        {
            get => Volatile.Read(ref s_oldestPendingAgeSeconds);
            set => Volatile.Write(ref s_oldestPendingAgeSeconds, value);
        }

        /// <summary>
        /// Age of the oldest message that could be dispatched now (a fresh one, or a retry already due), in seconds; 0 when
        /// there is none. Retries still waiting for their time do not count. Rate counters go quiet when the relay is stuck,
        /// but this keeps growing. The worker refreshes it at most every 5 seconds.
        /// Instrument name: <c>outbox.oldest_pending_age</c>.
        /// </summary>
        public static readonly ObservableGauge<double> OldestPendingAge =
            Meter.CreateObservableGauge(
                "outbox.oldest_pending_age",
                static () => OldestPendingAgeSeconds,
                unit: "s",
                description: "Age of the oldest outbox message dispatchable now (fresh or retry due), from a value the worker caches.");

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
        /// Number of outbox rows released because this process has no type registered for their type id, tagged with
        /// <c>outbox.type_id</c>. Expected briefly during a rolling deploy; alert when it keeps rising, because no running
        /// version can publish those rows. Instrument name: <c>outbox.unknown_type</c>.
        /// </summary>
        public static readonly Counter<long> UnknownTypes =
            Meter.CreateCounter<long>(
                "outbox.unknown_type",
                unit: "messages",
                description: "Outbox rows released without a retry because this process does not know their type id.");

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
        /// Instrument name: <c>inbox.duplicates_detected</c>.
        /// </summary>
        public static readonly Counter<long> InboxDuplicatesDetected =
            Meter.CreateCounter<long>(
                "inbox.duplicates_detected",
                unit: "messages",
                description: "Inbox messages suppressed as duplicates by the database dedup marker.");

        /// <summary>
        /// Duration of the inbox message handler execution in milliseconds.
        /// Instrument name: <c>inbox.handler_duration</c>.
        /// </summary>
        public static readonly Histogram<double> InboxHandlerDuration =
            Meter.CreateHistogram<double>(
                "inbox.handler_duration",
                unit: "ms",
                description: "Duration of the inbox consumer message handler.");
    }
}

