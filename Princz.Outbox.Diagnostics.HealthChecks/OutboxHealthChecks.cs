using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Princz.Outbox.Diagnostics.HealthChecks;

/// <summary><c>outbox-backlog</c>: degraded while the oldest dispatchable message is older than the threshold.</summary>
internal sealed class OutboxBacklogHealthCheck(OutboxDispatchState state, IOptions<OutboxHealthCheckOptions> options, TimeProvider clock) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var age = state.OldestPendingWrittenAt is { } written ? clock.GetUtcNow() - written : TimeSpan.Zero;
        var limit = options.Value.DegradedPendingAge;
        return Task.FromResult(age > limit
            ? HealthCheckResult.Degraded($"oldest pending message is {age:c} old, limit {limit:c}")
            : HealthCheckResult.Healthy($"oldest pending message is {age:c} old"));
    }
}

/// <summary>
/// <c>outbox-broker</c>: unhealthy while the fresh lane's broker outage has lasted longer than the threshold, otherwise degraded while
/// a destination has been paused for longer than its own.
/// </summary>
internal sealed class OutboxBrokerHealthCheck(OutboxDispatchState state, IOptions<OutboxHealthCheckOptions> options, TimeProvider clock) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var description = "no broker outage";
        if (state.OutageSince is { } since)
        {
            var lasted = now - since;
            var limit = options.Value.UnhealthyOutage;
            description = $"fresh lane in outage for {lasted:c}, limit {limit:c}";
            if (lasted > limit) return Task.FromResult(HealthCheckResult.Unhealthy(description));
        }
        var pauseLimit = options.Value.DegradedPause;
        var paused = string.Join(", ", state.PausedDestinations.Where(p => now - p.Since > pauseLimit).Select(p => $"{p.Name} for {now - p.Since:c}"));
        return Task.FromResult(paused.Length > 0
            ? HealthCheckResult.Degraded($"destinations without an answer: {paused}, limit {pauseLimit:c}; {description}")
            : HealthCheckResult.Healthy(description));
    }
}

/// <summary><c>outbox-worker</c>: unhealthy when the worker started but no fresh batch has started within the stall limit.</summary>
internal sealed class OutboxWorkerHealthCheck(
    OutboxDispatchState state, IOptions<OutboxHealthCheckOptions> options, IOptions<OutboxOptions> outboxOptions, TimeProvider clock) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        // A host that registers only the dispatcher has nothing here to stall.
        if (state.WorkerStartedAt is not { } started) return Task.FromResult(HealthCheckResult.Healthy("worker not running in this process"));
        // The later of the two: a batch dispatched by hand before the worker started says nothing about the worker.
        var since = state.LastFreshBatchStartedAt is { } last && last > started ? last : started;
        var idle = clock.GetUtcNow() - since;
        var limit = options.Value.StallLimit(outboxOptions.Value);
        return Task.FromResult(idle > limit
            ? HealthCheckResult.Unhealthy($"no fresh batch for {idle:c}, limit {limit:c}")
            : HealthCheckResult.Healthy($"last fresh batch {idle:c} ago"));
    }
}
