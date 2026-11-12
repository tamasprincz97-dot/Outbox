using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Princz.Outbox.Transport.MassTransit
{
    /// <summary>Registrations of the MassTransit integration (Princz.Outbox.Transport.MassTransit).</summary>
    public static class MassTransitOutboxServiceCollectionExtensions
    {
        /// <summary>
        /// Publishes outbox messages through MassTransit's <see cref="global::MassTransit.IBus"/>, its singleton publish endpoint, so
        /// one publisher serves the singleton dispatcher. Call it before or after the outbox registrations. A publisher
        /// registered earlier wins.
        /// </summary>
        public static IServiceCollection AddMassTransitOutboxPublisher(this IServiceCollection services)
        {
            services.TryAddSingleton<IOutboxPublisher>(sp => new MassTransitOutboxPublisher(
                sp.GetRequiredService<global::MassTransit.IBus>(), sp.GetRequiredService<IOutboxSerializer>()));
            return services;
        }
    }
}
