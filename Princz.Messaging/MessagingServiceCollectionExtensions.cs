using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Princz.Messaging;

/// <summary>Registers the messaging library.</summary>
public static class MessagingServiceCollectionExtensions
{
    /// <summary>
    /// Registers handlers with their queues, the outbox that sends what they publish, its dispatcher and the cleanup:
    /// <c>services.AddMessaging(m => m.UseNpgsql(connectionString).UseRabbitMq("amqp://rabbit").AddHandlers(typeof(Program).Assembly))</c>.
    /// The tables of the outbox must exist.
    /// </summary>
    /// <remarks>
    /// <para>Each handler class gets a queue <c>service.handler-class</c>, bound to one exchange for each message name, and a dead-letter
    /// queue <c>service.handler-class.dead-letters</c>. <see cref="HandlerAttribute"/> changes that.</para>
    /// <para>Messages are JSON as <see cref="System.Text.Json.JsonSerializerOptions.Web"/> writes and reads it. For other settings call
    /// <c>AddSystemTextJsonSerializer</c> or <c>AddOutboxSerializers</c> before this method.</para>
    /// <para>An event whose exchange has no queue is not dropped: the outbox tries it again and makes it a dead letter after its last retry.
    /// <see cref="Princz.Outbox.MessageTypeHelper.AllowNoSubscribers{T}"/> allows it for an event that nobody reads yet.</para>
    /// </remarks>
    /// <param name="services">The services of the host.</param>
    /// <param name="configure">Needs a database and a broker.</param>
    /// <exception cref="InvalidOperationException">Something is missing or contradicts something else; the text says what to do. Two handlers with
    /// one queue are found at the start of the host.</exception>
    public static IServiceCollection AddMessaging(this IServiceCollection services, Action<MessagingBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(static service => service.ServiceType == typeof(MessagingBuilder)))
            ThrowHelper.ThrowInvalidOperationException("The messaging library is registered already. Call AddMessaging once, with everything in it.");
        var builder = new MessagingBuilder(services);
        configure(builder);
        builder.Register();
        return services;
    }
}
