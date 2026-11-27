using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Princz.Outbox.Diagnostics.HealthChecks;

/// <summary><c>outbox-backlog</c>: degraded while the oldest dispatchable message is older than the threshold.</summary>
internal sealed class OutboxBacklogHealthCheck(OutboxDispatchState state, IOptions<OutboxHealthCheckOptions> options) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var age = state.OldestPendingAge;
        var limit = options.Value.DegradedPendingAge;
        return Task.FromResult(age > limit
            ? HealthCheckResult.Degraded($"oldest pending message is {age:c} old, limit {limit:c}")
            : HealthCheckResult.Healthy($"oldest pending message is {age:c} old"));
    }
}

/// <summary><c>outbox-broker</c>: unhealthy while the fresh lane's broker outage has lasted longer than the threshold.</summary>
internal sealed class OutboxBrokerHealthCheck(OutboxDispatchState state, IOptions<OutboxHealthCheckOptions> options, TimeProvider clock) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (state.OutageSince is not { } since) return Task.FromResult(HealthCheckResult.Healthy("no broker outage"));
        var lasted = clock.GetUtcNow() - since;
        var limit = options.Value.UnhealthyOutage;
        var description = $"fresh lane in outage for {lasted:c}, limit {limit:c}";
        return Task.FromResult(lasted > limit ? HealthCheckResult.Unhealthy(description) : HealthCheckResult.Healthy(description));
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
        var idle = clock.GetUtcNow() - (state.LastFreshBatchStartedAt ?? started);
        var limit = OutboxHealthCheckOptions.StallLimit(options.Value, outboxOptions.Value);
        return Task.FromResult(idle > limit
            ? HealthCheckResult.Unhealthy($"no fresh batch for {idle:c}, limit {limit:c}")
            : HealthCheckResult.Healthy($"last fresh batch {idle:c} ago"));
    }
}
