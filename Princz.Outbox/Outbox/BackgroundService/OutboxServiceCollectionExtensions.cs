using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Princz.Outbox;

public static class OutboxServiceCollectionExtensions
{
    /// <summary>
    /// Registers the outbox background processor: the fresh-lane drain and the retry lane
    /// (<see cref="OutboxOptions.RetryPollInterval"/>), as two hosted services, and options validation.
    /// Safe to call multiple times — uses <c>TryAdd*</c> semantics.
    /// </summary>
    public static IServiceCollection AddOutboxProcessorBackgroundService(this IServiceCollection services)
    {
        EnsureSingletonDispatcherIfRegistered(services);
        services.TryAddSingleton(new OutboxWorkerMarker());
        services.TryAddSingleton<IOutboxNotifier, OutboxNotifier>();
        services.TryAddSingleton<OutboxDispatchState>();
        services.TryAddSingleton<OutboxPipeline>();
        // First: the others must not dispatch before it has switched isolation on.
        services.AddHostedService<OutboxIsolationService>();
        services.AddHostedService<OutboxBackgroundService>();
        services.AddHostedService<OutboxRetryService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>, OutboxOptionsValidator>());
        return services;
    }

    /// <summary>
    /// Registers dispatch over the application's selected <see cref="IOutboxStore"/> and <see cref="IOutboxPublisher"/>.
    /// Register the publisher yourself, as a singleton: <c>AddMassTransitOutboxPublisher()</c> from Princz.Outbox.Transport.MassTransit,
    /// a <c>RabbitMqOutboxPublisher</c> from Princz.Outbox.Transport.RabbitMq, or your own. Without one the host fails at startup
    /// only when its service provider is validated on build (the default in Development). Otherwise it starts, nothing is
    /// dispatched, and the workers log the error and try again.
    /// </summary>
    public static IServiceCollection AddOutboxDispatcher(this IServiceCollection services)
    {
        EnsureSingletonDispatcherIfRegistered(services);
        services.AddOptions<OutboxOptions>();
        services.TryAddSingleton<IOutboxNotifier, OutboxNotifier>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>, OutboxOptionsValidator>());
        // One dispatcher serves every batch: it keeps no per-batch state. A registered store and publisher must be singletons.
        services.TryAddSingleton<OutboxDispatcher>();
        services.TryAddSingleton<OutboxDispatchState>();
        services.TryAddSingleton<OutboxPipeline>();
        // Here too, for its check at the start: a host that dispatches without the workers cannot use DestinationTimeout.
        services.AddHostedService<OutboxIsolationService>();
        return services;
    }

    private static void EnsureSingletonDispatcherIfRegistered(IServiceCollection services)
    {
        var dispatcher = services.LastOrDefault(static service => service.ServiceType == typeof(OutboxDispatcher) && !service.IsKeyedService);
        if (dispatcher is { Lifetime: not ServiceLifetime.Singleton })
        {
            ThrowHelper.ThrowInvalidOperationException("OutboxDispatcher must be registered as a singleton. Use AddOutboxDispatcher or register a singleton dispatcher.");
        }
    }

    /// <summary>Registers a <see cref="System.Text.Json"/>-based outbox serializer.</summary>
    /// <exception cref="InvalidOperationException">Another <see cref="IOutboxSerializer"/> is already registered.</exception>
    public static IServiceCollection AddSystemTextJsonSerializer(this IServiceCollection services, JsonSerializerOptions jsonSerializerOptions)
    {
        return AddSerializer(services, new SystemTextJsonOutboxSerializer(jsonSerializerOptions));
    }

    /// <summary>Registers a JSON serializer with source-generated contexts.</summary>
    /// <exception cref="InvalidOperationException">Another <see cref="IOutboxSerializer"/> is already registered.</exception>
    public static IServiceCollection AddSystemTextJsonSerializer(this IServiceCollection services, JsonSerializerOptions jsonSerializerOptions,
        params JsonSerializerContext[] contexts)
    {
        return AddSerializer(services, SystemTextJsonOutboxSerializer.CreateSourceGenerated(jsonSerializerOptions, contexts));
    }

    // The outbox resolves one unkeyed serializer, so a second one would be ignored and the writers would store the first
    // one's format. A keyed serializer is the application's own.
    private static IServiceCollection AddSerializer(IServiceCollection services, IOutboxSerializer serializer)
    {
        if (services.Any(static d => d.ServiceType == typeof(IOutboxSerializer) && !d.IsKeyedService))
        {
            ThrowHelper.ThrowInvalidOperationException($"An {nameof(IOutboxSerializer)} is already registered. Register one serializer, " +
                $"or call {nameof(AddOutboxSerializers)} instead of the serializer registrations to give a type a serializer of its own.");
        }
        services.AddSingleton(serializer);
        return services;
    }

    /// <summary>
    /// Registers an <see cref="OutboxSerializers"/> as the <see cref="IOutboxSerializer"/>: <paramref name="defaultSerializer"/>
    /// writes every type that <paramref name="configure"/> gives no serializer of its own.
    /// </summary>
    /// <exception cref="InvalidOperationException">An <see cref="IOutboxSerializer"/> is already registered. The outbox
    /// resolves one, so this one would be ignored and the writers would store the other's format.</exception>
    public static IServiceCollection AddOutboxSerializers(this IServiceCollection services, IOutboxSerializer defaultSerializer,
        Action<OutboxSerializersBuilder> configure)
    {
        // A keyed serializer is the application's own; the outbox resolves only the unkeyed one.
        if (services.Any(static d => d.ServiceType == typeof(IOutboxSerializer) && !d.IsKeyedService))
        {
            ThrowHelper.ThrowInvalidOperationException($"An {nameof(IOutboxSerializer)} is already registered. Call {nameof(AddOutboxSerializers)} " +
                "instead of the other serializer registration, and pass that serializer as the default or as a type's serializer.");
        }
        services.AddSingleton<IOutboxSerializer>(new OutboxSerializers(defaultSerializer, configure));
        return services;
    }

    /// <summary>
    /// Registers the background cleanup service that purges old outbox and inbox records through whatever
    /// <see cref="IOutboxRetention"/> is registered. <c>AddOutboxServices</c> and <c>AddNpgsqlOutboxServices</c> register
    /// their built-in store as the retention; with a custom <see cref="IOutboxStore"/>, register an <see cref="IOutboxRetention"/> too.
    /// </summary>
    public static IServiceCollection AddOutboxCleanupService(this IServiceCollection services)
    {
        // Fallback so consumers aren't forced to register a TimeProvider; an explicit
        // registration (e.g. a fake clock in tests) wins because of TryAdd semantics.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new OutboxCleanupMarker());
        // A process that only cleans up registers no dispatcher, so the validator is added here too: an unchecked zero
        // retention would delete rows the moment they finish.
        services.AddOptions<OutboxOptions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>, OutboxOptionsValidator>());
        services.AddHostedService<OutboxCleanupService>();
        return services;
    }
}
