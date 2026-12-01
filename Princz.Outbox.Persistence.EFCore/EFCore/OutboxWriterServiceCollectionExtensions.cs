using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>What <see cref="OutboxWriterServiceCollectionExtensions.AddOutboxWriter"/> registers.</summary>
public sealed class OutboxWriterOptions
{
    /// <summary>Null uses the <see cref="IOutboxSerializer"/> from DI. An explicit serializer must agree with any existing registration.</summary>
    public IOutboxSerializer? Serializer { get; set; }

    /// <summary>
    /// Registers <typeparamref name="T"/> under <paramref name="id"/> in <see cref="MessageTypeHelper"/> at once. The same pair
    /// again is a no-op; a different pairing throws, so a conflict fails at startup.
    /// </summary>
    public OutboxWriterOptions AddType<T>(int id) where T : IOutboxEvent
    {
        MessageTypeHelper.Add(id, typeof(T));
        return this;
    }
}

/// <summary>One registration for EF writers: the serializer, the type ids and the <see cref="OutboxSaveChangesInterceptor"/>.</summary>
public static class OutboxWriterServiceCollectionExtensions
{
    /// <summary>
    /// Registers a singleton <see cref="OutboxSaveChangesInterceptor"/> built from the registered <see cref="IOutboxSerializer"/>,
    /// <see cref="TimeProvider"/>, <see cref="OutboxOptions"/> id checks and, when one is registered, <see cref="IOutboxNotifier"/>.
    /// Attach it to each context with <see cref="UseOutbox"/>; a context without it drops its pending messages silently.
    /// </summary>
    /// <exception cref="InvalidOperationException">The explicit serializer conflicts with a serializer already registered.</exception>
    public static IServiceCollection AddOutboxWriter(this IServiceCollection services, Action<OutboxWriterOptions>? configure = null)
    {
        var options = new OutboxWriterOptions();
        configure?.Invoke(options);
        var configuredSerializer = options.Serializer;
        if (configuredSerializer is not null)
        {
            if (services.Any(descriptor => descriptor.ServiceType == typeof(IOutboxSerializer) && !descriptor.IsKeyedService
                && !ReferenceEquals(descriptor.ImplementationInstance, configuredSerializer)))
                throw new InvalidOperationException("An IOutboxSerializer is already registered. Omit the writer's Serializer option to reuse it.");

            services.TryAddSingleton(configuredSerializer);
        }

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp =>
        {
            var serializer = sp.GetRequiredService<IOutboxSerializer>();
            if (configuredSerializer is not null && !ReferenceEquals(serializer, configuredSerializer))
                throw new InvalidOperationException("The configured outbox writer serializer was replaced. Register one IOutboxSerializer.");

            var outbox = sp.GetService<IOptions<OutboxOptions>>()?.Value;
            if (outbox is not null)
            {
                var validation = OutboxOptionsValidator.ValidateWriterIdOptions(outbox);
                if (validation.Failed)
                    throw new OptionsValidationException(Options.DefaultName, typeof(OutboxOptions), validation.Failures);
            }

            return new OutboxSaveChangesInterceptor(serializer, sp.GetRequiredService<TimeProvider>(),
                outbox?.MaxIdClockSkew, outbox?.MaxIdAge, sp.GetService<IOutboxNotifier>());
        });
        return services;
    }

    /// <summary>Adds the interceptor that <see cref="AddOutboxWriter"/> registered to this context's options.</summary>
    public static DbContextOptionsBuilder UseOutbox(this DbContextOptionsBuilder builder, IServiceProvider serviceProvider) =>
        builder.AddInterceptors(serviceProvider.GetRequiredService<OutboxSaveChangesInterceptor>());
}
