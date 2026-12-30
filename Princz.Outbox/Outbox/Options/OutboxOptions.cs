using Microsoft.Extensions.Options;

namespace Princz.Outbox;

public sealed class OutboxOptions
{
    /// <summary>
    /// How often the fresh-lane worker polls for new messages when no signal woke it. Default: 5 seconds; sub-second values
    /// are allowed (an empty poll is one index probe). A commit in the same process, or through
    /// <c>NpgsqlOutboxNotifier</c> (Princz.Outbox.Persistence.Npgsql) in another one, wakes the worker without waiting for the poll.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How often cleanup purges retained rows and maintains partitions. Default: 5 minutes. Partitioning needs its
    /// partitions ahead (Interval × Ahead) to cover <see cref="MaxIdClockSkew"/> plus two of these.
    /// </summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Maximum number of messages one batch publishes concurrently. Default: 16.
    /// Measured in experiment E3 (docs/performance/experiments-2026-11-08.md): 16 published 2.0x the messages per second of 4,
    /// with confirm p99 at 1.2 ms against 0.85 ms. Duplicates after a broker stall grow with this value: up to this value per
    /// stall, or twice it when the batch had a confirmed publish and charged a retry to each message still in flight. E3's
    /// medians were 16 at 16 and 8 at 4 (2026-11-08, one Windows workstation, local broker). On the default per-message path,
    /// leads from a shared 4-vCPU VM at 16 (two repetitions per build, docs/performance/decision-gates-2026-11-12.md) gave
    /// 16 and 32 on one build and 32 twice on the other. Above 32 the throughput gain is small while the p99.9 tail grows.
    /// Overlapping batches do not share this limit; see <see cref="ConcurrentBatches"/>.
    /// Publishes wait on the broker, so this bounds in-flight messages rather than CPU work or database connections.
    /// Raising it speeds batches, but when a broker stalls after the batch had a confirmed publish, the batch charges a retry to
    /// each of its messages still in flight. A fresh batch with nothing confirmed counts as an outage and spends no retries; a
    /// batch of the retry lane is charged for its <c>Unavailable</c> messages even then, unless this process's fresh lane is
    /// in an outage or the row was only ever deferred. An <c>Outage</c> is always free.
    /// A closed channel republishes what was in flight on it.
    /// </summary>
    public int PublishParallelism { get; set; } = 16;

    /// <summary>
    /// Hands each batch of more than one message to a publisher that implements <c>IOutboxBatchPublisher</c> in one call.
    /// Default: false, one publish call per message. <c>RabbitMqOutboxPublisher</c> has such a path: the batch goes out on one
    /// channel, back to back, and its confirmations are read in sending order.
    /// Measured on 2026-11-12 (docs/performance/experiments-2026-11-12-pr10.md): 10% less allocation per batch at
    /// <see cref="PublishParallelism"/> 16 and 28% less at 64, about 1.1x the per-message rate at 64, and level with it at 16.
    /// The cost: a batch's in-flight messages share one channel, so a message that closes it interrupts up to
    /// <see cref="PublishParallelism"/> messages of its batch, where per-message publishing interrupts those on one of the
    /// publisher's channels. Interrupted messages are sent again. Duplicates after a broker stall were measured on this path once,
    /// before this option existed: run #6 of 2026-11-12 on 6e237ce (GitHub-hosted runner, 2 vCPU, Intel Xeon 6975P-C), five
    /// repetitions, gave 32, 32, 32, 32 and 16 at parallelism 16 and 100 to 128 at 64, so up to twice
    /// <see cref="PublishParallelism"/> (docs/performance/decision-gates-2026-11-12.md). The comparison with the per-message path
    /// and the base commit is still owed (measurement plan A3).
    /// </summary>
    public bool BatchPublish { get; set; }

    /// <summary>
    /// Number of messages read per processor cycle. Default: 100. Allowed: 1 to <see cref="MaxBatchSize"/>; 100 to 1000 is
    /// the useful range. A batch holds its row locks and connection until every message in it is published.
    /// </summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>Upper bound for <see cref="BatchSize"/>, the same as the cleanup batch.</summary>
    public const int MaxBatchSize = 1000;

    /// <summary>
    /// Number of overlapping dispatch batches. Default: 1. Allowed: 1 to <see cref="MaxConcurrentBatches"/>.
    /// Each holds one database connection while it publishes, so the dispatch connection pool needs at
    /// least this many connections. Each batch applies PublishParallelism on its own, so one pipeline can have up to
    /// ConcurrentBatches × PublishParallelism publishes in flight. The retry lane runs one more batch beside it. Across a
    /// deployment that is instances × (ConcurrentBatches + 1) × PublishParallelism, and nothing caps that total.
    /// A broker stall is classified per batch: a fresh batch with nothing confirmed spends no retries, and a batch that had a
    /// confirmed publish charges a retry to its own messages still in flight. A batch of the retry lane charges its
    /// <c>Unavailable</c> messages either way, unless this process's fresh lane is in an outage or the row was only ever
    /// deferred; an <c>Outage</c> spends no retry anywhere.
    /// An interrupted message is republished through <see cref="IOutboxPublisher.PublishAloneAsync"/>;
    /// <c>RabbitMqOutboxPublisher</c> (Princz.Outbox.Transport.RabbitMq) holds back every other send, from all batches, while it runs.
    /// </summary>
    public int ConcurrentBatches { get; set; } = 1;

    /// <summary>
    /// Upper bound for <see cref="ConcurrentBatches"/>. The connection pool does not bound the work: every batch's task is created
    /// before it waits for a connection, so tasks, queued work, pending confirms and memory grow with this setting, not with the pool.
    /// Sixteen batches already hold 16 transactions open (pinning vacuum) and 16 × batch size locked rows per instance; past that,
    /// one dispatch database and broker channel stop gaining throughput, so more instances are the better way to scale.
    /// </summary>
    public const int MaxConcurrentBatches = 16;

    /// <summary>
    /// Sends COMMIT in the same round trip as the outbox insert, for the Npgsql writers other than binary COPY. Default: false.
    /// Saves stay atomic and durable. The EF writer ignores this; EF Core has UseCommitWithInsert() instead.
    /// The cost is a wider ambiguous window: if the client dies, loses its connection, or gives up without a successful
    /// cancel while the insert waits on a lock, the transaction can still commit after the caller stopped waiting.
    /// A caller that retries can repeat its business writes and message, so use this only where retries are idempotent.
    /// </summary>
    public bool CommitWithInsert { get; set; }

    /// <summary>
    /// While a lane drains, a full batch's save also claims the lane's next batch in the same round trip, so each further
    /// batch costs one database round trip instead of two. Default: false. It needs a store whose batches implement
    /// <c>IOutboxReadBatch.SaveAndReadNextAsync</c>; the Npgsql stores do.
    /// Measured on 2026-11-12 (docs/performance/experiments-2026-11-12-pr10.md): level on localhost, and 1.09x the drain rate
    /// with one lane where a round trip costs 0.66 ms (1.03x with four lanes). The gain is one round trip per batch, so it
    /// grows with the distance to the database; 1 ms and more were not measured.
    /// The cost: the claimed rows stay locked until the next dispatch publishes them, and a claimed batch that is not
    /// dispatched (an outage, an error or a stop came first) is rolled back.
    /// </summary>
    public bool ClaimWithSave { get; set; }

    /// <summary>
    /// Guards the holds a zero-copy transport takes on a batch's payload memory. Default: false. With it on, disposing a hold
    /// twice releases it once, and a hold taken after its message's batch has ended throws <see cref="ObjectDisposedException"/>,
    /// also when the store has reused the batch's buffers for a later batch. The cost is one small object per batch and one per
    /// hold; with it off a hold allocates nothing, and both mistakes go unchecked. Applies to the built-in PostgreSQL stores.
    /// </summary>
    public bool StrictContentLeases { get; set; }

    /// <summary>Maximum duration of opening a connection and reading one batch, including waiting for a pooled connection. Default: 30 seconds.</summary>
    public TimeSpan BatchReadTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Maximum duration of publishing one batch, which holds its connection and row locks throughout.
    /// Keep PostgreSQL's <c>idle_in_transaction_session_timeout</c> above this, or the server ends the transaction and its publishes are sent again.
    /// A fresh batch that reaches this with no successful publish counts as a broker outage: dispatch pauses and spends no
    /// retries. A batch with a successful publish charges a retry to each message still in flight when the limit passes, since
    /// such a message counts as <c>Unavailable</c>. A batch of the retry lane does too, unless a fresh batch of this process
    /// met an outage within the last 30 seconds plus this limit, no batch that started to publish after that fresh batch has
    /// published, and no fresh batch has been charged through <see cref="ChargeUnavailableAfter"/> since, or unless the row
    /// was only ever deferred.
    /// The open transaction holds back vacuum database-wide for this long during a broker stall, so keep it short on busy databases.
    /// </summary>
    public TimeSpan PublishBatchTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A time limit on an outage the fresh lane infers only from <c>Unavailable</c> outcomes (publish timeouts included). Default:
    /// null, no limit. A fresh batch with no successful publish counts as an outage and spends no retries, and the lane reads the
    /// same rows again after a pause. As many messages hanging on their own as <see cref="PublishParallelism"/> allows (or a whole
    /// small batch of them) look the same, so without a limit they stall the fresh lane until they are removed. With a limit,
    /// once such batches have published nothing for this long, their <c>Unavailable</c> messages are charged a retry, as on the
    /// retry lane, and move there; such a charged batch also ends the outage that spared the retry lane. A fresh batch with
    /// a success, or a publisher's <c>Outage</c>, restarts the clock; an <c>Outage</c> is never charged. Nothing else restarts it:
    /// if a stall was charged and no fresh batch has published since, the next outage is charged at once. The cost: a real
    /// broker stall that the publisher reports only as <c>Unavailable</c> and that lasts longer than this spends retries and
    /// can dead-letter messages. Keep it well above the longest stall to ride out.
    /// </summary>
    public TimeSpan? ChargeUnavailableAfter { get; set; }

    /// <summary>
    /// How long a send may stay without an answer before the publisher asks whether the broker still answers. If it does, the
    /// message's destination (a queue, a topic, a stream) is paused: its messages wait without spending a retry, and the other
    /// destinations go on. 1 second is the recommended value.
    /// <list type="bullet">
    /// <item>Null, the default: the library decides. Today that means off with every publisher.</item>
    /// <item><see cref="TimeSpan.Zero"/>: off, always.</item>
    /// <item>100 ms up to half of <see cref="PublishBatchTimeout"/>: on. The start of the host fails when the publisher does not
    /// implement <see cref="IOutboxIsolatingPublisher"/> (of the library's, only RabbitMqIsolatingOutboxPublisher does, over
    /// AMQP 0.9.1), when the store does not implement <see cref="IOutboxEarlyClaimStore"/>, when <see cref="BatchPublish"/> is on,
    /// or without the background workers.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// <para>For a destination whose last answer took longer than a third of this, the limit is three times that answer time, at most
    /// half of <see cref="PublishBatchTimeout"/>. A broker whose normal confirmations take longer than that needs this off.</para>
    /// <para>A message of a paused destination goes to the retry lane for 15 minutes, or for 1 hour when its event is older than that,
    /// with the error text <c>Paused:</c> and the name. The process tries one of them after 5, 10, 20, 40 and then every 60
    /// seconds, and sends the others as soon as the destination answers. Such messages never become dead letters while the
    /// destination is silent. New messages overtake the ones that waited.</para>
    /// <para>Switch it on only when every dispatcher runs a version that has it: an older one sends the waiting messages when they are
    /// due and can spend their retries. It takes one more database connection per process.</para>
    /// </remarks>
    public TimeSpan? DestinationTimeout { get; set; }

    /// <summary>
    /// The name of the destination of a type id, for <see cref="DestinationTimeout"/>. Null, the default, or a null result: the
    /// publisher's own name. Give types whose routes end in the same queue one name, so that they are paused together. Asked
    /// once per type and kept.
    /// </summary>
    public Func<int, string?>? DestinationForType { get; set; }

    internal bool IsolatesDestinations => DestinationTimeout > TimeSpan.Zero;

    /// <summary>The fixed times of a pause. Internal: tests shorten them.</summary>
    internal OutboxIsolationTimes IsolationTimes { get; set; } = OutboxIsolationTimes.Default;

    /// <summary>The shortest <see cref="DestinationTimeout"/> that is on.</summary>
    internal static readonly TimeSpan ShortestDestinationTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How often the retry lane looks for retries whose time has come. Default: 1 second. Each poll dispatches due retries one
    /// batch at a time until a batch comes back short, on its own connection, beside the fresh drain. A retry is therefore
    /// sent up to this long after its <see cref="RetryIntervals"/> delay; a zero delay retries on the next poll.
    /// </summary>
    public TimeSpan RetryPollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Retry delays. N entries allow N publish attempts in all, the first one included. After failed attempt k (k &lt; N) the
    /// message waits entry k (1-based); when attempt N fails it is dead-lettered (failed_permanently_on_utc is set) at once, so
    /// the last entry is never waited. The default allows 5 attempts with waits of 5 s, 30 s, 2 min and 10 min. One entry
    /// means a single attempt and no retry.
    /// </summary>
    public TimeSpan[] RetryIntervals { get; set; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)];

    /// <summary>Publish attempts before a message is dead-lettered, the first one included: <c>RetryIntervals.Length</c>.</summary>
    public int MaxAttempts => RetryIntervals.Length;

    /// <summary>
    /// How long published outbox rows are kept before cleanup deletes them. Default: 7 days. It applies to rows marked processed by the
    /// default completion, <c>OutboxCompletion.MarkProcessed</c>, and by <c>DeleteInline</c>; under
    /// <c>AddOutboxCompletion(OutboxCompletion.DeleteMessage)</c> a message is deleted as soon as it is published, so no row
    /// waits for this cutoff. With partitioning it still sets when a partition may be dropped and is checked against
    /// <c>MaxIdAge</c> and the partition count.
    /// </summary>
    public TimeSpan ProcessedRetentionDuration { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How long dead-lettered outbox rows are kept. Default: 30 days. <see cref="ReplayWindow"/> says how old one may be to be sent again.
    /// </summary>
    public TimeSpan FailedRetentionDuration { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// How old a message may be, by the creation time in its id, for <c>IOutboxStore.ReplayAsync</c> to send it again. An older dead
    /// letter is refused with <see cref="OutboxReplayTooOldException"/> and stays stored. Null (the default) means
    /// <see cref="FailedRetentionDuration"/>. Must be at most <see cref="InboxRetentionDuration"/>.
    /// </summary>
    public TimeSpan? ReplayWindow { get; set; }

    internal TimeSpan EffectiveReplayWindow => ReplayWindow ?? FailedRetentionDuration;

    /// <summary>
    /// How long processed inbox rows are kept for deduplication. Default: 32 days, the 30 days of
    /// <see cref="ReplayWindow"/> and 2 days of margin; the cleanup service logs a warning when the margin is smaller.
    /// Must be at least <see cref="ReplayWindow"/>: a replayed message whose inbox row was already deleted is processed twice.
    /// Equal values leave no margin, because the inbox row is written before the message is dead-lettered. The margin is no
    /// guarantee: a message that waits longer than this in a broker queue, or is resent later, finds no inbox row either.
    /// </summary>
    public TimeSpan InboxRetentionDuration { get; set; } = TimeSpan.FromDays(32);

    /// <summary>Upper bound for the three retention durations (100 years): cleanup computes now minus each, which must stay a valid date.</summary>
    public static readonly TimeSpan MaxRetentionDuration = TimeSpan.FromDays(36500);

    /// <summary>Default of <see cref="MaxIdClockSkew"/>, also used by writers built without options.</summary>
    public static readonly TimeSpan DefaultMaxIdClockSkew = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How far into the future (by this process's <see cref="TimeProvider"/>) a message id's time may lie at enqueue.
    /// Default: 1 minute. Every writer rejects ids outside [2020-01-01, now + this]; see
    /// <see cref="IOutboxEvent.OutboxMessageId"/>. It bounds how far a producer whose clock runs ahead can push
    /// its rows behind (in claim order) or in front of others.
    /// </summary>
    public TimeSpan MaxIdClockSkew { get; set; } = DefaultMaxIdClockSkew;

    /// <summary>
    /// Oldest id time accepted at enqueue (now - MaxIdAge, by this process's <see cref="TimeProvider"/>). Null (the default)
    /// keeps only the 2020-01-01 floor. <c>AddOutboxPartitioning</c> sets it to 1 day when null, so an old id fails at enqueue
    /// with an <see cref="ArgumentException"/> instead of with 23514 (no partition) inside the business transaction.
    /// </summary>
    public TimeSpan? MaxIdAge { get; set; }
}

internal sealed class OutboxOptionsValidator : IValidateOptions<OutboxOptions>
{
    // PeriodicTimer truncates its period to whole milliseconds and throws below 1, inside the hosted service.
    private static readonly TimeSpan ShortestTimer = TimeSpan.FromMilliseconds(1);

    public ValidateOptionsResult Validate(string? name, OutboxOptions options)
    {
        if (options.BatchSize is < 1 or > OutboxOptions.MaxBatchSize)
        {
            return ValidateOptionsResult.Fail(
                $"{nameof(OutboxOptions.BatchSize)} must be between 1 and {OutboxOptions.MaxBatchSize}.");
        }

        if (options.ConcurrentBatches is < 1 or > OutboxOptions.MaxConcurrentBatches)
        {
            return ValidateOptionsResult.Fail(
                $"{nameof(OutboxOptions.ConcurrentBatches)} must be between 1 and {OutboxOptions.MaxConcurrentBatches}.");
        }

        var writerIdValidation = ValidateWriterIdOptions(options);
        if (writerIdValidation.Failed)
            return writerIdValidation;

        if (options.PollInterval < ShortestTimer)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.PollInterval)} must be at least 1 millisecond.");

        if (options.CleanupInterval < ShortestTimer)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.CleanupInterval)} must be at least 1 millisecond.");

        if (options.PublishParallelism <= 0)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.PublishParallelism)} must be greater than 0.");

        if (options.BatchReadTimeout <= TimeSpan.Zero)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.BatchReadTimeout)} must be positive.");

        if (options.PublishBatchTimeout <= TimeSpan.Zero)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.PublishBatchTimeout)} must be positive.");

        // Zero would charge a retry to every unavailable fresh batch after the first.
        if (options.ChargeUnavailableAfter <= TimeSpan.Zero)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.ChargeUnavailableAfter)} must be positive when set.");

        if (options.DestinationTimeout is { } limit && limit != TimeSpan.Zero
            && (limit < OutboxOptions.ShortestDestinationTimeout || limit > options.PublishBatchTimeout / 2))
        {
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.DestinationTimeout)} must be zero (off) or between 100 milliseconds and half of {nameof(OutboxOptions.PublishBatchTimeout)}.");
        }

        if (options.RetryPollInterval < ShortestTimer)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.RetryPollInterval)} must be at least 1 millisecond.");

        if (options.RetryIntervals is not { Length: > 0 } || options.RetryIntervals.Any(static interval => interval < TimeSpan.Zero))
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.RetryIntervals)} must contain nonnegative retry delays.");

        // A zero or negative retention puts the cleanup cutoff at or after now, so cleanup deletes rows the moment they finish.
        if (options.ProcessedRetentionDuration <= TimeSpan.Zero)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.ProcessedRetentionDuration)} must be positive.");

        if (options.ProcessedRetentionDuration > OutboxOptions.MaxRetentionDuration)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.ProcessedRetentionDuration)} must be at most {OutboxOptions.MaxRetentionDuration.TotalDays} days.");

        if (options.FailedRetentionDuration <= TimeSpan.Zero)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.FailedRetentionDuration)} must be positive.");

        if (options.FailedRetentionDuration > OutboxOptions.MaxRetentionDuration)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.FailedRetentionDuration)} must be at most {OutboxOptions.MaxRetentionDuration.TotalDays} days.");

        if (options.InboxRetentionDuration <= TimeSpan.Zero)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.InboxRetentionDuration)} must be positive.");

        if (options.InboxRetentionDuration > OutboxOptions.MaxRetentionDuration)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.InboxRetentionDuration)} must be at most {OutboxOptions.MaxRetentionDuration.TotalDays} days.");

        if (options.ReplayWindow <= TimeSpan.Zero)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.ReplayWindow)} must be positive when set.");

        // A replayed dead letter must still find its inbox row, or the consumer processes it a second time.
        if (options.InboxRetentionDuration < options.EffectiveReplayWindow)
        {
            return ValidateOptionsResult.Fail(
                $"{nameof(OutboxOptions.InboxRetentionDuration)} must be at least {nameof(OutboxOptions.ReplayWindow)} ({nameof(OutboxOptions.FailedRetentionDuration)} when it is not set), the age up to which dead letters can be replayed.");
        }

        // PeriodicTimer, Task.Delay and CancelAfter accept at most uint.MaxValue - 1 milliseconds (about 49.7 days). A longer
        // value would fail later, inside the worker.
        var longestTimer = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        if (options.PollInterval > longestTimer || options.CleanupInterval > longestTimer || options.RetryPollInterval > longestTimer
            || options.BatchReadTimeout > longestTimer || options.PublishBatchTimeout > longestTimer)
        {
            return ValidateOptionsResult.Fail(
                $"{nameof(OutboxOptions.PollInterval)}, {nameof(OutboxOptions.CleanupInterval)}, {nameof(OutboxOptions.RetryPollInterval)}, " +
                $"{nameof(OutboxOptions.BatchReadTimeout)} and {nameof(OutboxOptions.PublishBatchTimeout)} must each be at most {longestTimer.TotalDays:0.#} days.");
        }

        return ValidateOptionsResult.Success;
    }

    internal static ValidateOptionsResult ValidateWriterIdOptions(OutboxOptions options)
    {
        if (options.MaxIdClockSkew < TimeSpan.Zero)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.MaxIdClockSkew)} must be nonnegative.");

        if (options.MaxIdAge <= TimeSpan.Zero)
            return ValidateOptionsResult.Fail($"{nameof(OutboxOptions.MaxIdAge)} must be positive when set.");

        return ValidateOptionsResult.Success;
    }
}

