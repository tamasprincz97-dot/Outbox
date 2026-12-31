using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Princz.Messaging.RabbitMq;

/// <summary>Registers the health check of the receivers.</summary>
public static class MessagingHealthChecksBuilderExtensions
{
    /// <summary>
    /// Adds <c>messaging-receivers</c> (tag <c>messaging</c>), which reads the state of the receivers of this host and asks neither the broker
    /// nor the database.
    /// <list type="bullet">
    /// <item><c>Healthy</c>: every queue is received from.</item>
    /// <item><c>Degraded</c>: a connection was lost and is tried again.</item>
    /// <item><c>Unhealthy</c>: the host has not begun to receive, has stopped, or was refused by the broker for one of its queues. After a
    /// refusal it does not try again until it is started again.</item>
    /// </list>
    /// Not tagged <c>ready</c>: all instances share the broker, so readiness would take an API out of service together with it. Map it to
    /// readiness by name in a host that only receives.
    /// </summary>
    public static IHealthChecksBuilder AddMessagingChecks(this IHealthChecksBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Add(new HealthCheckRegistration("messaging-receivers", static services => new ReceiversHealthCheck(services.GetRequiredService<RabbitMqReceivers>()), null, ["messaging"]));
    }

    private sealed class ReceiversHealthCheck(RabbitMqReceivers receivers) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) => Task.FromResult(receivers.Health());
    }
}
