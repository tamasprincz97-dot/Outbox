using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Princz.Outbox.Serialization.MemoryPack;

/// <summary>Registration of the MemoryPack serializer (Princz.Outbox.Serialization.MemoryPack).</summary>
public static class MemoryPackOutboxServiceCollectionExtensions
{
    /// <summary>Registers a MemoryPack-based outbox serializer. Calling it again changes nothing.</summary>
    /// <exception cref="InvalidOperationException">Another <see cref="IOutboxSerializer"/> is already registered.</exception>
    public static IServiceCollection AddMemoryPackSerializer(this IServiceCollection services)
    {
        // The outbox resolves one unkeyed serializer, so a second one would be ignored and the writers would store the
        // first one's format. A keyed serializer is the application's own.
        if (services.Any(static d => d.ServiceType == typeof(IOutboxSerializer) && !d.IsKeyedService
            && d.ImplementationType != typeof(MemoryPackOutboxSerializer)))
        {
            throw new InvalidOperationException($"An {nameof(IOutboxSerializer)} is already registered. Register one serializer, " +
                "or call AddOutboxSerializers instead of the serializer registrations to give a type a serializer of its own.");
        }
        services.TryAddSingleton<IOutboxSerializer, MemoryPackOutboxSerializer>();
        return services;
    }
}
