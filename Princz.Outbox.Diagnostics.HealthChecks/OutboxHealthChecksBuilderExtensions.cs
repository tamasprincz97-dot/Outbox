using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Princz.Outbox.Diagnostics.HealthChecks;

public static class OutboxHealthChecksBuilderExtensions
{
    /// <summary>
    /// Adds three checks over this process's <see cref="OutboxDispatchState"/>. None of them queries the database or the broker.
    /// <list type="bullet">
    /// <item><c>outbox-backlog</c> (tag <c>outbox</c>): <c>Degraded</c> past <see cref="OutboxHealthCheckOptions.DegradedPendingAge"/>, never <c>Unhealthy</c>.</item>
    /// <item><c>outbox-broker</c> (tags <c>outbox</c>, <c>ready</c>): <c>Unhealthy</c> past <see cref="OutboxHealthCheckOptions.UnhealthyOutage"/>.</item>
    /// <item><c>outbox-worker</c> (tags <c>outbox</c>, <c>live</c>): <c>Unhealthy</c> past <see cref="OutboxHealthCheckOptions.StallAfter"/>;
    /// <c>Healthy</c> when this process runs no worker.</item>
    /// </list>
    /// Map the <c>live</c> and <c>ready</c> tags to separate endpoints with a predicate.
    /// </summary>
    public static IHealthChecksBuilder AddOutboxChecks(this IHealthChecksBuilder builder, Action<OutboxHealthCheckOptions>? configure = null)
    {
        var options = builder.Services.AddOptions<OutboxHealthCheckOptions>();
        if (configure is not null) options.Configure(configure);
        builder.Services.AddOptions<OutboxOptions>();
        builder.Services.TryAddSingleton(TimeProvider.System);
        // The same singleton the dispatcher registers, whichever is registered first.
        builder.Services.TryAddSingleton<OutboxDispatchState>();
        builder.Services.TryAddSingleton<OutboxBacklogHealthCheck>();
        builder.Services.TryAddSingleton<OutboxBrokerHealthCheck>();
        builder.Services.TryAddSingleton<OutboxWorkerHealthCheck>();
        builder.Add(new HealthCheckRegistration("outbox-backlog", sp => sp.GetRequiredService<OutboxBacklogHealthCheck>(), null, ["outbox"]));
        builder.Add(new HealthCheckRegistration("outbox-broker", sp => sp.GetRequiredService<OutboxBrokerHealthCheck>(), null, ["outbox", "ready"]));
        builder.Add(new HealthCheckRegistration("outbox-worker", sp => sp.GetRequiredService<OutboxWorkerHealthCheck>(), null, ["outbox", "live"]));
        return builder;
    }
}
