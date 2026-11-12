using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Princz.Outbox.Serialization.MemoryPack
{
    /// <summary>Registration of the MemoryPack serializer (Princz.Outbox.Serialization.MemoryPack).</summary>
    public static class MemoryPackOutboxServiceCollectionExtensions
    {
        /// <summary>
        /// Registers a MemoryPack-based outbox serializer.
        /// Safe to call multiple times — first registration wins.
        /// </summary>
        public static IServiceCollection AddMemoryPackSerializer(this IServiceCollection services)
        {
            services.TryAddSingleton<IOutboxSerializer, MemoryPackOutboxSerializer>();
            return services;
        }
    }
}
