using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Princz.Outbox;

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
    private const string MessagesUnit = "messages";

    /// <summary>
    /// The meter name to use when subscribing in OpenTelemetry or <c>MeterListener</c>.
    /// Value: <c>"Princz.Outbox"</c>.
    /// </summary>
    public const string MeterName = "Princz.Outbox";

    internal static readonly Meter Meter = new(MeterName, "1.0.0");

    /// <summary>
    /// The ActivitySource of the per-batch dispatch span (<c>outbox.dispatch</c>), which links the traceparents stored with
    /// the batch's messages. Value: <c>"Princz.Outbox"</c>. Without a listener no span or link is created.
    /// </summary>
    public const string ActivitySourceName = "Princz.Outbox";

    internal static readonly ActivitySource ActivitySource = new(ActivitySourceName, "1.0.0");

    /// <summary>
    /// Messages committed to the outbox by the writers (inflow, to compare with <see cref="MessagesPublished"/>). The EF
    /// interceptor counts at SaveChanges, inside any enclosing transaction, and <c>NpgsqlOutboxWriter</c> at its insert, before
    /// the caller commits; both count messages that a later rollback removes. Instrument name: <c>outbox.messages_enqueued</c>.
    /// </summary>
    public static readonly Counter<long> MessagesEnqueued =
        Meter.CreateCounter<long>("outbox.messages_enqueued", unit: MessagesUnit, description: "Outbox messages committed by the writers.");

    /// <summary>
    /// Rows removed by retention, tagged <c>kind</c> = <c>processed</c>, <c>failed</c> or <c>inbox</c>.
    /// Instrument name: <c>outbox.messages_purged</c>.
    /// </summary>
    public static readonly Counter<long> MessagesPurged =
        Meter.CreateCounter<long>("outbox.messages_purged", unit: MessagesUnit, description: "Outbox and inbox rows removed by retention.");

    // Bucket limits in seconds for the two message ages. OpenTelemetry's default limits start at 5, which would put every
    // age up to 5 s into one bucket and hide a 100 ms target. Declared before the histograms that read it.
    private static readonly InstrumentAdvice<double> AgeAdvice = new()
    {
        HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300, 1800],
    };

    /// <summary>
    /// Seconds from enqueue (the time in the message id) to its saved completion, per completed message. It inherits the
    /// producer's clock offset. Instrument name: <c>outbox.message_age_at_publish</c>.
    /// </summary>
    public static readonly Histogram<double> MessageAgeAtPublish =
        Meter.CreateHistogram("outbox.message_age_at_publish", unit: "s", description: "Time from enqueue to completed publish.",
            tags: null, advice: AgeAdvice);

    // Bucket limits in seconds for the commit time, finer than the ages around a 100 ms limit before the commit.
    private static readonly InstrumentAdvice<double> CommitAdvice = new()
    {
        HistogramBucketBoundaries = [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.15, 0.25, 0.5, 1, 2.5, 5, 10],
    };

    /// <summary>
    /// Seconds a producer's commit took, one value per successful commit that saved at least one message; failed and
    /// canceled commits record nothing. A unit of work (Npgsql or EF Core) measures from the start of <c>CommitAsync</c> to
    /// the end of COMMIT, so its business statements sent before <c>CommitAsync</c> are not included; the business command
    /// overload includes its command. A unit counts only the messages added through it, so a commit whose messages all
    /// came from the interceptor records nothing. The EF Core interceptor measures from the start of its SavingChanges work
    /// to SavedChanges, and only for a save that EF committed itself: a save inside the application's transaction (EF's, a
    /// TransactionScope, or one the context was enlisted in) records nothing. The interceptor's value includes the wait for
    /// a pooled connection when EF opens the connection for the save; a unit's value does not, because the unit has its
    /// connection before <c>CommitAsync</c>. <c>NpgsqlOutboxWriter</c> records nothing, because the application sends the
    /// COMMIT. Not included either way: the wait in the application's own queue and the
    /// notifier. The clock is read only while the histogram has a listener. Instrument name: <c>outbox.commit_duration</c>.
    /// </summary>
    public static readonly Histogram<double> CommitDuration =
        Meter.CreateHistogram("outbox.commit_duration", unit: "s", description: "Time a producer's commit with outbox messages took.",
            tags: null, advice: CommitAdvice);

    /// <summary>A start for <see cref="RecordCommit"/>: the timestamp, or 0 when nobody listens.</summary>
    internal static long StartCommit() => CommitDuration.Enabled ? Stopwatch.GetTimestamp() : 0;

    /// <summary>Records the time since <paramref name="started"/>; nothing for a start of 0 (no listener at the start). Never throws.</summary>
    internal static void RecordCommit(long started)
    {
        if (started == 0) return;
        try { CommitDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds); }
        catch (Exception)
        {
            // A listener runs inside this call. The commit is done, so its error must not invite a duplicate retry.
        }
    }

    /// <summary>Adds to <see cref="MessagesEnqueued"/>. Never throws, because the messages can be committed already.</summary>
    internal static void CountEnqueued(int messages)
    {
        try { MessagesEnqueued.Add(messages); }
        catch (Exception)
        {
            // As in RecordCommit.
        }
    }

    private const long UnknownDeadLetterCount = -1;
    private static long s_deadLetters = UnknownDeadLetterCount;

    internal static void RecordDeadLetterCount(long? count) =>
        Volatile.Write(ref s_deadLetters, count ?? UnknownDeadLetterCount);

    private static IEnumerable<Measurement<long>> ReadDeadLetters()
    {
        var count = Volatile.Read(ref s_deadLetters);
        return count == UnknownDeadLetterCount ? [] : [new Measurement<long>(count)];
    }

    /// <summary>
    /// Dead letters currently stored (rows with failed_permanently_on_utc set), refreshed with
    /// <see cref="OldestPendingAge"/> at most every 5 seconds. No sample is emitted when the count is unavailable.
    /// Instrument name: <c>outbox.dead_letters</c>.
    /// </summary>
    public static readonly ObservableGauge<long> DeadLetters =
        Meter.CreateObservableGauge("outbox.dead_letters", static () => ReadDeadLetters(), unit: MessagesUnit,
            description: "Dead-lettered outbox messages still stored, from a value the worker caches.");

    private static double s_partitionHeadroomSeconds = double.NaN;

    /// <summary>The cached headroom the gauge reports; NaN (nothing reported) until this process maintained partitions.</summary>
    internal static double PartitionHeadroomSeconds
    {
        get => Volatile.Read(ref s_partitionHeadroomSeconds);
        set => Volatile.Write(ref s_partitionHeadroomSeconds, value);
    }

    /// <summary>
    /// Time left until inserts run past the newest attached partition (newest upper bound minus now), in seconds, from the
    /// last partition maintenance of this process. Reported only by processes that maintain partitions. Alert when it falls
    /// below one partition Interval. Instrument name: <c>outbox.partition.headroom</c>.
    /// </summary>
    public static readonly ObservableGauge<double> PartitionHeadroom =
        Meter.CreateObservableGauge("outbox.partition.headroom", static () => ReadPartitionHeadroom(), unit: "s",
            description: "Time until the newest outbox partition is full, from the last maintenance in this process.");

    private static IEnumerable<Measurement<double>> ReadPartitionHeadroom()
    {
        var seconds = PartitionHeadroomSeconds;
        return double.IsNaN(seconds) ? [] : [new Measurement<double>(seconds)];
    }

    public static readonly Counter<long> MessagesAcquired = Meter.CreateCounter<long>("outbox.messages_acquired", MessagesUnit);
    public static readonly Histogram<double> OutboxPublishDuration = Meter.CreateHistogram<double>("outbox.publish_duration", "ms");
    public static readonly Histogram<double> OutboxReadDuration = Meter.CreateHistogram<double>("outbox.read_duration", "ms");
    public static readonly Histogram<double> OutboxSaveDuration = Meter.CreateHistogram<double>("outbox.save_duration", "ms");
    public static readonly Histogram<double> OutboxRollbackDuration = Meter.CreateHistogram<double>("outbox.rollback_duration", "ms");
    /// <summary>How long one batch held its connection and row locks, from before the connection was opened until it was returned.</summary>
    public static readonly Histogram<double> OutboxTransactionDuration = Meter.CreateHistogram<double>("outbox.transaction_duration", "ms");

    /// <summary>
    /// Messages the worker found because the poll woke it while it was idle, and not a commit's signal: the first batch after
    /// such a wake. Tagged <c>outbox.id_age</c> with the time since the id was made: <c>under_1s</c>, <c>1s_to_10s</c> or
    /// <c>over_10s</c>. Under steady load a poll often comes just before a signal, which counts young messages here. An older
    /// one was not announced, or not in time, but is no proof of a lost signal: its transaction may have committed late, or it
    /// may have waited behind a backlog. Messages found at startup, and the retry lane's, are not counted.
    /// Instrument name: <c>outbox.messages_found_by_poll</c>.
    /// </summary>
    public static readonly Counter<long> MessagesFoundByPoll =
        Meter.CreateCounter<long>("outbox.messages_found_by_poll", unit: MessagesUnit,
            description: "Messages of the first batch after a poll woke an idle worker, by the age of their id.");

    /// <summary>
    /// 1 while the connection that hears commits is up, 0 while it is not and the worker only polls; tagged <c>kind</c> =
    /// <c>listen_notify</c> or <c>wal</c>. With several in one process, 1 only when all of them are up. No sample when the
    /// process has no such connection, as with the in-process notifier. Instrument name: <c>outbox.wake_connected</c>.
    /// </summary>
    public static readonly ObservableGauge<int> WakeConnected =
        Meter.CreateObservableGauge("outbox.wake_connected", static () => OutboxWakeConnection.Read(),
            description: "1 while the connection that hears commits is up, 0 while the worker only polls.");

    private sealed record OldestPending(DateTime Written, TimeProvider Clock);

    private static OldestPending? s_oldestPending;

    internal static void RecordOldestPending(DateTime? written, TimeProvider clock) =>
        Volatile.Write(ref s_oldestPending, written is { } time ? new OldestPending(time, clock) : null);

    /// <summary>Computes age from the last successful observation, without querying the database.</summary>
    internal static double OldestPendingAgeSeconds
    {
        get
        {
            var pending = Volatile.Read(ref s_oldestPending);
            return pending is null ? 0 : Math.Max(0, (pending.Clock.GetUtcNow().UtcDateTime - pending.Written).TotalSeconds);
        }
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
            unit: MessagesUnit,
            description: "Outbox messages successfully published to the broker.");

    /// <summary>
    /// Number of outbox messages scheduled for retry after a publish failure, tagged with <c>outbox.type_id</c>. A custom
    /// store whose <c>Retried</c> differs from the number of failures it was given is counted without the tag.
    /// Instrument name: <c>outbox.messages_retried</c>.
    /// </summary>
    public static readonly Counter<long> MessagesRetried =
        Meter.CreateCounter<long>(
            "outbox.messages_retried",
            unit: MessagesUnit,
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
    /// Channels and connections that gave no answer although the broker did, so that the publisher replaced them; only with
    /// <see cref="OutboxOptions.DestinationTimeout"/>. Tagged <c>outbox.path</c>: <c>channel</c> or <c>connection</c>. Instrument name:
    /// <c>outbox.paths_replaced</c>.
    /// </summary>
    public static readonly Counter<long> PathsReplaced =
        Meter.CreateCounter<long>("outbox.paths_replaced", unit: "paths",
            description: "Channels and connections replaced because they gave no answer although the broker did.");

    /// <summary>
    /// Messages that RabbitMQ (AMQP 0.9.1) returned as unroutable and that fit no message in flight. Expected 0. A message whose
    /// publish number such a return carries is sent again, not published. Instrument name: <c>outbox.unmatched_returns</c>.
    /// </summary>
    public static readonly Counter<long> UnmatchedReturns =
        Meter.CreateCounter<long>(
            "outbox.unmatched_returns",
            unit: MessagesUnit,
            description: "Messages RabbitMQ returned as unroutable that fit no message in flight.");

    /// <summary>
    /// Headers of a consumed message that could not be stored with a message published while it was handled, so the new message
    /// goes out without them. Instrument name: <c>outbox.copied_headers_dropped</c>.
    /// </summary>
    public static readonly Counter<long> CopiedHeadersDropped =
        Meter.CreateCounter<long>(
            "outbox.copied_headers_dropped",
            unit: "headers",
            description: "Headers of a consumed message that could not be copied to a message published while it was handled.");

    /// <summary>
    /// Number of outbox rows this process could not publish because it has no type registered for their type id, tagged with
    /// <c>outbox.type_id</c>; they are released or deferred without spending a retry. Expected briefly during a rolling
    /// deploy; alert when it keeps rising, because no running version can publish those rows.
    /// Instrument name: <c>outbox.unknown_type</c>.
    /// </summary>
    public static readonly Counter<long> UnknownTypes =
        Meter.CreateCounter<long>(
            "outbox.unknown_type",
            unit: MessagesUnit,
            description: "Outbox rows released or deferred without a retry because this process does not know their type id.");

    /// <summary>
    /// Number of outbox rows deferred: put off for one to fifteen minutes without spending a retry,
    /// because this process cannot send them (an unknown type, or a destination the transport says is missing) and they
    /// would otherwise stay first in their lane. A retry-lane row without a spent attempt whose send was unavailable (a
    /// publish timeout, say) is deferred and counted here too. Not counted in <c>outbox.messages_retried</c>. Tagged with
    /// <c>outbox.type_id</c>. Counted once the save that records it has succeeded. Instrument name:
    /// <c>outbox.messages_deferred</c>.
    /// </summary>
    public static readonly Counter<long> MessagesDeferred =
        Meter.CreateCounter<long>(
            "outbox.messages_deferred",
            unit: MessagesUnit,
            description: "Outbox messages put off without spending a retry because this process cannot send them now.");

    internal const string DestinationTag = "outbox.destination";

    /// <summary>
    /// For each destination that this process has paused, the seconds since the pause began, tagged <c>outbox.destination</c>.
    /// No sample without a pause. Alert above 300. A restart starts it again.
    /// Instrument name: <c>outbox.destinations_paused</c>.
    /// </summary>
    public static readonly ObservableGauge<double> DestinationsPaused =
        Meter.CreateObservableGauge("outbox.destinations_paused", static () => OutboxIsolation.ReadPauses(), unit: "s",
            description: "Time since a destination was paused because it gives no answer while the broker does.");

    /// <summary>
    /// Messages in the outbox that wait for a paused destination, whichever process put them off, counted up to 10,001 about
    /// once a minute. They count neither in <see cref="OldestPendingAge"/> nor as retries. The count looks at the first 100,000 waiting
    /// rows. No sample before the first count, after a failed one, or without <see cref="OutboxOptions.DestinationTimeout"/>.
    /// Instrument name: <c>outbox.messages_paused</c>.
    /// </summary>
    public static readonly ObservableGauge<long> MessagesPaused =
        Meter.CreateObservableGauge("outbox.messages_paused", static () => OutboxIsolation.ReadPausedMessages(), unit: MessagesUnit,
            description: "Outbox messages that wait for a paused destination, counted up to 10,001.");

    /// <summary>
    /// Number of times a message was put off without spending a retry because its destination is paused, tagged
    /// <c>outbox.destination</c>. A message counts again when its time comes and the pause still lasts. Not counted in
    /// <see cref="MessagesDeferred"/>. Counted once the save that records it has succeeded.
    /// Instrument name: <c>outbox.messages_put_off</c>.
    /// </summary>
    public static readonly Counter<long> MessagesPutOff =
        Meter.CreateCounter<long>("outbox.messages_put_off", unit: MessagesUnit,
            description: "Outbox messages put off without spending a retry because their destination is paused.");

    /// <summary>
    /// Claims of waiting messages before their time: the probes of a paused destination, the batches after its pause, and the
    /// search each minute for messages that another process put off. Tagged <c>outbox.result</c>: <c>confirmed</c> (at least one message was
    /// published), <c>failed</c> (none was, and an error was stored), <c>no_answer</c> (silence, nothing stored) or <c>empty</c>
    /// (no message found). Instrument name: <c>outbox.early_claims</c>.
    /// </summary>
    public static readonly Counter<long> EarlyClaims =
        Meter.CreateCounter<long>("outbox.early_claims", unit: "claims",
            description: "Claims of messages that wait for a paused destination, by result.");

    /// <summary>Adds one early claim to <see cref="EarlyClaims"/>. Never throws: what follows can end a pause.</summary>
    internal static void CountEarlyClaim(int claimed, in OutboxDispatchResult result)
    {
        var name = claimed == 0 ? "empty" : result.Acknowledged > 0 ? "confirmed" : result.Retried > 0 ? "failed" : "no_answer";
        try { EarlyClaims.Add(1, new KeyValuePair<string, object?>("outbox.result", name)); }
        catch (Exception)
        {
            // As in RecordCommit.
        }
    }

    /// <summary>
    /// Number of outbox messages that were dead-lettered: their attempts are used up, or the publisher rejected them, on
    /// whichever attempt, tagged with <c>outbox.type_id</c>. Counted once the save that records it has succeeded.
    /// Instrument name: <c>outbox.messages_failed_permanently</c>.
    /// </summary>
    public static readonly Counter<long> MessagesFailedPermanently =
        Meter.CreateCounter<long>(
            "outbox.messages_failed_permanently",
            unit: MessagesUnit,
            description: "Outbox messages permanently failed after exhausting all retry intervals.");

    /// <summary>
    /// Number of inbox messages suppressed as duplicates.
    /// Instrument name: <c>inbox.duplicates_detected</c>.
    /// </summary>
    public static readonly Counter<long> InboxDuplicatesDetected =
        Meter.CreateCounter<long>(
            "inbox.duplicates_detected",
            unit: MessagesUnit,
            description: "Inbox messages suppressed as duplicates by the database dedup marker.");

    /// <summary>
    /// Duration in milliseconds of the inbox message handler and the commit after it, one sample per attempt that claimed its
    /// marker, also when the attempt fails. A group of messages is one attempt.
    /// Instrument name: <c>inbox.handler_duration</c>.
    /// </summary>
    public static readonly Histogram<double> InboxHandlerDuration =
        Meter.CreateHistogram<double>(
            "inbox.handler_duration",
            unit: "ms",
            description: "Duration of the inbox consumer message handler.");

    /// <summary>
    /// New inbox messages of each attempt that started its handler, also when the attempt fails: one for a delivery, the
    /// new messages for a group. Divided by the count of <see cref="InboxHandlerDuration"/>, it gives the mean group size.
    /// Instrument name: <c>inbox.messages_processed</c>.
    /// </summary>
    public static readonly Counter<long> InboxMessagesProcessed =
        Meter.CreateCounter<long>(
            "inbox.messages_processed",
            unit: MessagesUnit,
            description: "New inbox messages whose handler started, failed attempts included.");

    /// <summary>
    /// Seconds from the time in the message id to just before its handler starts, one value per new message, also in a
    /// group. The <c>InboxProcessor</c> overloads that take a sent time read that time instead and never the id; a message
    /// without a known time counts in <see cref="InboxMessageAgeUnknown"/>. It includes the producer's transaction, so it is an upper bound for the enqueue-to-handler time, apart from
    /// the offset between the producer's clock and this host's. Ids whose time is before
    /// <see cref="OutboxMessageIds.MinTimestamp"/> or more than a minute ahead record nothing; an id up to a minute ahead
    /// records 0. This skips almost all random ids (UUIDv4) from other systems; about 0.08% of them fall between the two
    /// limits and record a meaningless age, which the sent-time overloads avoid. Instrument name:
    /// <c>inbox.message_age_at_handler</c>.
    /// </summary>
    public static readonly Histogram<double> InboxMessageAgeAtHandler =
        Meter.CreateHistogram<double>(
            "inbox.message_age_at_handler",
            unit: "s",
            description: "Time from the message id to the start of its inbox handler.",
            tags: null,
            advice: AgeAdvice);

    /// <summary>
    /// New inbox messages whose age is not known, one per message just before its handler starts, also in a group: no sent
    /// time was given, the sent time or the time in the id is more than a minute ahead, or the id carries no time. These
    /// messages record nothing in <see cref="InboxMessageAgeAtHandler"/>. Instrument name: <c>inbox.message_age_unknown</c>.
    /// </summary>
    public static readonly Counter<long> InboxMessageAgeUnknown =
        Meter.CreateCounter<long>(
            "inbox.message_age_unknown",
            unit: MessagesUnit,
            description: "New inbox messages without a known time, so without a value in inbox.message_age_at_handler.");

    /// <summary>
    /// Deliveries with a message name that has no handler here, given back for an instance that has one, without a count towards the
    /// delivery limit. One message counts again each time it comes back. The name is no label, because it comes from outside. Only the
    /// receivers of Princz.Messaging record this. Instrument name: <c>inbox.unknown_names_returned</c>.
    /// </summary>
    public static readonly Counter<long> InboxUnknownNamesReturned =
        Meter.CreateCounter<long>("inbox.unknown_names_returned", unit: MessagesUnit,
            description: "Deliveries with an unknown message name that went back uncounted.");

    /// <summary>
    /// As <see cref="InboxUnknownNamesReturned"/>, for those whose attempt counts, because the event is too old or has no name. At the
    /// delivery limit they are dead letters. Instrument name: <c>inbox.unknown_names_counted</c>.
    /// </summary>
    public static readonly Counter<long> InboxUnknownNamesCounted =
        Meter.CreateCounter<long>("inbox.unknown_names_counted", unit: MessagesUnit,
            description: "Deliveries with an unknown message name whose attempt counts towards the delivery limit.");

    /// <summary>
    /// Deliveries above the largest message that the receiver takes. They are dead letters. Tagged with the queue as
    /// <c>messaging.destination.name</c>. Only the receivers of Princz.Messaging record this. Instrument name: <c>inbox.messages_too_large</c>.
    /// </summary>
    public static readonly Counter<long> InboxMessagesTooLarge =
        Meter.CreateCounter<long>("inbox.messages_too_large", unit: MessagesUnit,
            description: "Deliveries that were dead-lettered because of their size.");

    /// <summary>
    /// Deliveries whose message id is missing or no GUID. They are dead letters. Tagged with the queue as <c>messaging.destination.name</c>.
    /// Only the receivers of Princz.Messaging record this. Instrument name: <c>inbox.messages_without_id</c>.
    /// </summary>
    public static readonly Counter<long> InboxMessagesWithoutId =
        Meter.CreateCounter<long>("inbox.messages_without_id", unit: MessagesUnit,
            description: "Deliveries that were dead-lettered because their message id is no GUID.");

    /// <summary>
    /// Dead letters whose <c>Faulted&lt;T&gt;</c> could not be stored, so that no subscriber is told. Tagged with the queue as
    /// <c>messaging.destination.name</c>. Only the receivers of Princz.Messaging record this. Instrument name: <c>inbox.faults_not_stored</c>.
    /// </summary>
    public static readonly Counter<long> InboxFaultsNotStored =
        Meter.CreateCounter<long>("inbox.faults_not_stored", unit: MessagesUnit,
            description: "Dead letters whose fault event could not be stored.");

    /// <summary>
    /// Messages that a filter left out, so that their handler did not run and never will. Tagged with the queue as
    /// <c>messaging.destination.name</c>. Only the receivers of Princz.Messaging record this. Instrument name: <c>inbox.messages_skipped</c>.
    /// </summary>
    public static readonly Counter<long> InboxMessagesSkipped =
        Meter.CreateCounter<long>("inbox.messages_skipped", unit: MessagesUnit,
            description: "Messages that a filter left out.");

    /// <summary>
    /// Handlers that ignored their cancellation and still run. Tagged with the queue as <c>messaging.destination.name</c>. At eight the queue is no
    /// longer received from. Only the receivers of Princz.Messaging record this. Instrument name: <c>inbox.handlers_left_behind</c>.
    /// </summary>
    public static readonly UpDownCounter<long> InboxHandlersLeftBehind =
        Meter.CreateUpDownCounter<long>("inbox.handlers_left_behind", unit: "{handler}",
            description: "Handlers that ignored their cancellation and still run.");
}
