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
    /// <c>outbox-worker</c> reports <c>Unhealthy</c> when no fresh batch has started for longer than this. Null (the default)
    /// means <see cref="OutboxOptions.BatchReadTimeout"/> + <see cref="OutboxOptions.PublishBatchTimeout"/> + 60 seconds +
    /// <see cref="OutboxOptions.PollInterval"/>: one batch's read and publish limits, its 30-second save limit, the longest
    /// pause after an outage or an error (30 seconds), and one poll. 125 seconds at the defaults.
    /// </summary>
    public TimeSpan? StallAfter { get; set; }

    internal static TimeSpan StallLimit(OutboxHealthCheckOptions health, OutboxOptions outbox) =>
        health.StallAfter ?? outbox.BatchReadTimeout + outbox.PublishBatchTimeout + TimeSpan.FromSeconds(60) + outbox.PollInterval;
}
