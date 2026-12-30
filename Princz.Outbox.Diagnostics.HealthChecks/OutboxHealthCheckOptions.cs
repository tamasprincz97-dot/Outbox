namespace Princz.Outbox.Diagnostics.HealthChecks;

/// <summary>Thresholds of the outbox health checks. The defaults are chosen, not measured.</summary>
public sealed class OutboxHealthCheckOptions
{
    /// <summary>
    /// <c>outbox-backlog</c> reports <c>Degraded</c> when the oldest dispatchable message is older than this. It never reports
    /// <c>Unhealthy</c>: a backlog is shared by every instance, and failing a probe would take away the instances draining it.
    /// Default 5 minutes.
    /// </summary>
    public TimeSpan DegradedPendingAge { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary><c>outbox-broker</c> reports <c>Unhealthy</c> when the fresh lane's broker outage has lasted longer. Default 2 minutes.</summary>
    public TimeSpan UnhealthyOutage { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// <c>outbox-broker</c> reports <c>Degraded</c>, with the names, when this process has paused a destination for longer
    /// (<see cref="OutboxOptions.DestinationTimeout"/>). Never <c>Unhealthy</c>: a restart does not make a queue answer. Default 5
    /// minutes, the alert value of <c>outbox.destinations_paused</c>.
    /// </summary>
    public TimeSpan DegradedPause { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// <c>outbox-worker</c> reports <c>Unhealthy</c> when no fresh batch has started for longer than this. Null (the default)
    /// means the longest gap a working worker leaves between two fresh batch starts, plus slack. The terms:
    /// <list type="bullet">
    /// <item><see cref="OutboxOptions.BatchReadTimeout"/>, <see cref="OutboxOptions.PublishBatchTimeout"/> and 30 seconds (the
    /// save limit): the time limits of one batch.</item>
    /// <item>5 seconds: the longest pause after a worker error or an outage. The next batch starts right after it.</item>
    /// <item><see cref="OutboxOptions.PollInterval"/>: the wait for the next poll after a drain that ended idle.</item>
    /// <item>55 seconds of margin for what has no limit of its own: a batch's rollback and connection return, the database
    /// driver's cancellation grace, and building the publisher for the first batch.</item>
    /// </list>
    /// 155 seconds at the defaults. With <see cref="OutboxOptions.ConcurrentBatches"/> above 1, a slow batch holds only its
    /// lane: a wake starts a batch in a free one, so the gap is shorter, not longer.
    /// </summary>
    public TimeSpan? StallAfter { get; set; }

    private static readonly TimeSpan SaveLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(55);

    internal TimeSpan StallLimit(OutboxOptions outbox) =>
        StallAfter ?? outbox.BatchReadTimeout + outbox.PublishBatchTimeout + SaveLimit + LongestPause + outbox.PollInterval + Margin;
}
