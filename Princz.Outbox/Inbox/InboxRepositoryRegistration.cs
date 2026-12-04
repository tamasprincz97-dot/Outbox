using Microsoft.Extensions.DependencyInjection;

namespace Princz.Outbox;

internal sealed class InboxRepositoryRegistration(Type provider, object? dataSource, int? lockWaitMilliseconds, ServiceDescriptor descriptor)
{
    private Type Provider { get; } = provider;
    private object? DataSource { get; } = dataSource;
    private int? LockWaitMilliseconds { get; } = lockWaitMilliseconds;
    private ServiceDescriptor Descriptor { get; } = descriptor;

    internal static IServiceCollection Add(IServiceCollection services, Type provider, object? dataSource,
        int? lockWaitMilliseconds, ServiceDescriptor descriptor)
    {
        var requested = new InboxRepositoryRegistration(provider, dataSource, lockWaitMilliseconds, descriptor);
        var existingDescriptor = services.LastOrDefault(static service => service.ServiceType == typeof(IInboxRepository) && !service.IsKeyedService);
        if (existingDescriptor is not null)
        {
            var existing = services.LastOrDefault(static service => service.ServiceType == typeof(InboxRepositoryRegistration));
            if (existing?.ImplementationInstance is InboxRepositoryRegistration registration &&
                ReferenceEquals(registration.Descriptor, existingDescriptor) && registration.Provider == provider &&
                ReferenceEquals(registration.DataSource, dataSource) && registration.LockWaitMilliseconds == lockWaitMilliseconds)
            {
                return services;
            }

            throw new InvalidOperationException("An inbox repository is already registered with a different provider, data source, or lock-wait timeout.");
        }

        services.Add(ServiceDescriptor.Singleton(requested));
        services.Add(descriptor);
        return services;
    }
}
