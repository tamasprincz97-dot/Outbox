using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wolverine.Runtime;

namespace Princz.Outbox.Transport.Wolverine;

/// <summary>Registers the Wolverine outbox publisher and its startup check.</summary>
public static class WolverineOutboxServiceCollectionExtensions
{
    /// <summary>
    /// Publishes through the configured Wolverine RabbitMQ endpoints. Configure them to send inline, enable
    /// <c>UseSyncRetryBlock</c>, and enable both publisher confirmation flags. Wolverine 6.59.1 makes RabbitMQ endpoints durable in
    /// <c>ServerlessWithOutbox</c>, which fails the inline check. Every message sent through these endpoints is persistent, also
    /// one that the application sends itself. A sending failure rule on them gives a warning at the start.
    /// </summary>
    public static IServiceCollection AddWolverineOutboxPublisher(this IServiceCollection services,
        Action<WolverineOutboxPublisherOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(IOutboxPublisher))) return services;
        var options = new WolverineOutboxPublisherOptions();
        configure(options);
        services.AddSingleton(sp => new WolverineOutboxGuard(sp.GetRequiredService<IWolverineRuntime>(), options));
        services.AddHostedService(static sp => sp.GetRequiredService<WolverineOutboxGuard>());
        services.TryAdd(ServiceDescriptor.Singleton<IOutboxPublisher, WolverineOutboxPublisher>(static sp =>
            new WolverineOutboxPublisher(sp.GetRequiredService<WolverineOutboxGuard>())));
        return services;
    }
}
