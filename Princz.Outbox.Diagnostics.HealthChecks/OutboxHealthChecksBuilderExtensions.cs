using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Princz.Outbox.Diagnostics.HealthChecks;

/// <summary>Registers the outbox health checks.</summary>
public static class OutboxHealthChecksBuilderExtensions
{
    /// <summary>
    /// Adds three checks over this process's <see cref="OutboxDispatchState"/>. None of them queries the database or the broker.
    /// <list type="bullet">
    /// <item><c>outbox-backlog</c> (tag <c>outbox</c>): <c>Degraded</c> past <see cref="OutboxHealthCheckOptions.DegradedPendingAge"/>, never <c>Unhealthy</c>.</item>
    /// <item><c>outbox-broker</c> (tag <c>outbox</c>): <c>Unhealthy</c> past <see cref="OutboxHealthCheckOptions.UnhealthyOutage"/>,
    /// <c>Degraded</c> past <see cref="OutboxHealthCheckOptions.DegradedPause"/>.
    /// Not tagged <c>ready</c>: every instance shares the broker, so readiness would take every instance out of service at
    /// once while the outbox keeps the producers working. Map it to readiness by name if that is what you want.</item>
    /// <item><c>outbox-worker</c> (tags <c>outbox</c>, <c>live</c>): <c>Unhealthy</c> past <see cref="OutboxHealthCheckOptions.StallAfter"/>;
    /// <c>Healthy</c> when this process runs no worker.</item>
    /// </list>
    /// In a process that runs no worker all three report <c>Healthy</c>: only the worker records the outage and the oldest
    /// pending message.
    /// </summary>
    public static IHealthChecksBuilder AddOutboxChecks(this IHealthChecksBuilder builder, Action<OutboxHealthCheckOptions>? configure = null)
    {
        var options = builder.Services.AddOptions<OutboxHealthCheckOptions>();
        if (configure is not null) options.Configure(configure);
        builder.Services.AddOptions<OutboxOptions>();
        // The same singleton the dispatcher registers, whichever is registered first.
        builder.Services.TryAddSingleton<OutboxDispatchState>();
        builder.Add(new HealthCheckRegistration("outbox-backlog", static sp => new OutboxBacklogHealthCheck(
            sp.GetRequiredService<OutboxDispatchState>(), sp.GetRequiredService<IOptions<OutboxHealthCheckOptions>>(), Clock(sp)),
            null, ["outbox"]));
        builder.Add(new HealthCheckRegistration("outbox-broker", static sp => new OutboxBrokerHealthCheck(
            sp.GetRequiredService<OutboxDispatchState>(), sp.GetRequiredService<IOptions<OutboxHealthCheckOptions>>(), Clock(sp)),
            null, ["outbox"]));
        builder.Add(new HealthCheckRegistration("outbox-worker", static sp => new OutboxWorkerHealthCheck(
            sp.GetRequiredService<OutboxDispatchState>(), sp.GetRequiredService<IOptions<OutboxHealthCheckOptions>>(),
            sp.GetRequiredService<IOptions<OutboxOptions>>(), Clock(sp)), null, ["outbox", "live"]));
        return builder;
    }

    // The worker's clock: a registered one, otherwise the system's, as the core resolves it.
    private static TimeProvider Clock(IServiceProvider services) => services.GetService<TimeProvider>() ?? TimeProvider.System;
}
