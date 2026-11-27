namespace Princz.Outbox;

/// <summary>
/// A read-only view of this process's fresh lane, for health checks and dashboards: when the worker started, when its last
/// fresh batch started, and since when the broker has been in an outage. A singleton registered by
/// <see cref="OutboxServiceCollectionExtensions.AddOutboxDispatcher"/> and
/// <see cref="OutboxServiceCollectionExtensions.AddOutboxProcessorBackgroundService"/>.
/// </summary>
/// <remarks>
/// Every read is a fresh, lock-free snapshot of one value; two properties read one after the other may come from different
/// moments. Only fresh-lane batches count: the retry lane runs on its own and would hide a fresh lane that hangs.
/// </remarks>
public sealed class OutboxDispatchState(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    // UTC ticks; 0 means "not yet" or "none".
    private long _workerStarted;
    private long _lastFreshBatchStarted;
    private long _outageSince;
    private long _oldestPendingAge; // TimeSpan ticks

    /// <summary>When the background worker of this process started; null when no worker runs here (dispatcher only).</summary>
    public DateTimeOffset? WorkerStartedAt => Read(ref _workerStarted);

    /// <summary>
    /// When the last fresh batch of this process started, empty batches included (an idle worker starts one every
    /// <see cref="OutboxOptions.PollInterval"/>). Null before the first one.
    /// </summary>
    public DateTimeOffset? LastFreshBatchStartedAt => Read(ref _lastFreshBatchStarted);

    /// <summary>When the worker's current broker outage began (its first drain that published nothing); null when there is none.</summary>
    public DateTimeOffset? OutageSince => Read(ref _outageSince);

    /// <summary>
    /// Age of the oldest message dispatchable now (a fresh one, or a retry already due), the value the worker last gave the
    /// <c>outbox.oldest_pending_age</c> gauge: refreshed at most every 5 seconds; zero when nothing is pending, when no worker
    /// runs here, or before its first refresh. A failed refresh keeps the last value. Unlike the gauge, it belongs to this host.
    /// </summary>
    public TimeSpan OldestPendingAge => TimeSpan.FromTicks(Volatile.Read(ref _oldestPendingAge));

    internal void PendingAgeRefreshed(TimeSpan age) => Volatile.Write(ref _oldestPendingAge, age.Ticks);

    internal void WorkerStarted(DateTimeOffset now) => Volatile.Write(ref _workerStarted, now.UtcTicks);

    internal void FreshBatchStarted() => FreshBatchStarted(_clock.GetUtcNow());

    internal void FreshBatchStarted(DateTimeOffset now) => Volatile.Write(ref _lastFreshBatchStarted, now.UtcTicks);

    /// <summary>Keeps the first value while an outage lasts.</summary>
    internal void OutageStarted(DateTimeOffset now) => Interlocked.CompareExchange(ref _outageSince, now.UtcTicks, 0);

    internal void OutageEnded() => Volatile.Write(ref _outageSince, 0);

    private static DateTimeOffset? Read(ref long ticks) =>
        Volatile.Read(ref ticks) is var value and not 0 ? new DateTimeOffset(value, TimeSpan.Zero) : null;
}
