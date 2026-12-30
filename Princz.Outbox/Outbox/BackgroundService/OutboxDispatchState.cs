namespace Princz.Outbox;

/// <summary>
/// What this process's fresh lane has done lately, for health checks and dashboards: when the background worker started,
/// when the last fresh batch started, since when the broker has been in an outage, and when the oldest dispatchable message
/// was written. A singleton registered by <see cref="OutboxServiceCollectionExtensions.AddOutboxDispatcher"/> and
/// <see cref="OutboxServiceCollectionExtensions.AddOutboxProcessorBackgroundService"/>. Reading it queries nothing.
/// </summary>
/// <remarks>
/// Each property is a lock-free read of one value, so two properties read one after the other may come from different
/// moments. Only fresh-lane batches count: the retry lane runs on its own and would hide a fresh lane that hangs. The times
/// are UTC, from the registered <see cref="TimeProvider"/>.
/// </remarks>
public sealed class OutboxDispatchState
{
    // UTC ticks; 0 means "not yet" or "none".
    private long _workerStarted;
    private long _lastFreshBatchStarted;
    private long _outageSince;
    private long _oldestPendingWritten;

    /// <summary>When the background worker of this process started; null when no worker runs here (dispatcher only).</summary>
    public DateTimeOffset? WorkerStartedAt => Read(ref _workerStarted);

    /// <summary>
    /// When the last fresh batch of this process started, empty batches included (an idle worker starts one every
    /// <see cref="OutboxOptions.PollInterval"/>). Null before the first one.
    /// </summary>
    public DateTimeOffset? LastFreshBatchStartedAt => Read(ref _lastFreshBatchStarted);

    /// <summary>
    /// When the worker's current broker outage began, stamped when the first drain that found the broker unavailable ended,
    /// so up to one batch late. Null when there is none, and always null in a process that runs no worker.
    /// </summary>
    /// <remarks>
    /// It ends with a drain that acknowledges a message, or with a drain that reads nothing once no drain has found the
    /// broker unavailable for <see cref="OutboxOptions.PublishBatchTimeout"/> + 30 seconds of margin: with
    /// several instances, another one may hold the rows in a slow failing publish while this one reads nothing. A read error
    /// never ends it. While it lasts, a drain that read rows and acknowledged none counts as the broker still being down: a
    /// batch charged under <see cref="OutboxOptions.ChargeUnavailableAfter"/> reports no outage of its own, and the drain
    /// result cannot tell it from a batch whose messages all failed.
    /// </remarks>
    public DateTimeOffset? OutageSince => Read(ref _outageSince);

    /// <summary>
    /// When the oldest message dispatchable now (a fresh one, or a retry already due) was written, as the worker last saw it
    /// for the <c>outbox.oldest_pending_age</c> gauge: refreshed at most every 5 seconds, kept when a refresh fails. Null when
    /// nothing is pending, when no worker runs here, or before the first refresh. Unlike the gauge, it belongs to this host.
    /// </summary>
    public DateTimeOffset? OldestPendingWrittenAt => Read(ref _oldestPendingWritten);

    /// <summary>
    /// The destinations that this process has paused because they give no answer while the broker does
    /// (<see cref="OutboxOptions.DestinationTimeout"/>); empty without that setting. Another process can pause others.
    /// </summary>
    public IReadOnlyList<OutboxPausedDestination> PausedDestinations => Isolation?.Paused() ?? [];

    /// <summary>Set once, when the loop starts that ends the pauses.</summary>
    internal OutboxIsolation? Isolation { get; set; }

    internal void WorkerStarted(DateTimeOffset now) => Volatile.Write(ref _workerStarted, now.UtcTicks);

    /// <summary>
    /// The last write wins: concurrent batches may record out of order by microseconds, which no stall limit notices, and a
    /// clock stepped back is followed at once.
    /// </summary>
    internal void FreshBatchStarted(DateTimeOffset now) => Volatile.Write(ref _lastFreshBatchStarted, now.UtcTicks);

    /// <summary>Keeps the first value while an outage lasts.</summary>
    internal void OutageStarted(DateTimeOffset now) => Interlocked.CompareExchange(ref _outageSince, now.UtcTicks, 0);

    internal void OutageEnded() => Volatile.Write(ref _outageSince, 0);

    /// <summary>The store's oldest pending timestamp (UTC), or null when nothing is pending.</summary>
    internal void OldestPendingObserved(DateTime? written) => Volatile.Write(ref _oldestPendingWritten, written?.Ticks ?? 0);

    private static DateTimeOffset? Read(ref long ticks) =>
        Volatile.Read(ref ticks) is var value and not 0 ? new DateTimeOffset(value, TimeSpan.Zero) : null;
}

/// <summary>A destination that is paused, by the name its publisher or <see cref="OutboxOptions.DestinationForType"/> gives it.</summary>
/// <param name="Name">The name.</param>
/// <param name="Since">When the pause began (UTC). A restart of the process starts it again.</param>
public sealed record OutboxPausedDestination(string Name, DateTimeOffset Since);
