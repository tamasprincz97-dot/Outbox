using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Princz.Outbox;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;

namespace Princz.Messaging.RabbitMq;

/// <summary>RabbitMQ 4.3 or later as the broker of the messaging library.</summary>
public static class RabbitMqMessagingBuilderExtensions
{
    /// <inheritdoc cref="UseRabbitMq(MessagingBuilder, Uri, Action{RabbitMqMessagingOptions})"/>
    public static MessagingBuilder UseRabbitMq(this MessagingBuilder messaging, string uri) => messaging.UseRabbitMq(new Uri(uri));

    /// <inheritdoc cref="UseRabbitMq(MessagingBuilder, Uri, Action{RabbitMqMessagingOptions})"/>
    public static MessagingBuilder UseRabbitMq(this MessagingBuilder messaging, Uri uri) => messaging.UseRabbitMq(uri, static _ => { });

    /// <summary>
    /// Sends and receives through RabbitMQ. The host creates what is missing: a durable fanout exchange for each message name, and for each
    /// handler its queue, its dead-letter queue and the bindings. It removes nothing.
    /// </summary>
    /// <remarks>A broker that cannot be reached does not stop the host: it connects when it can. A wrong password, an older broker and a
    /// queue with other arguments do, before any handler of the host receives a message. When the broker refuses the host only after it was
    /// away, that is an error in the log and in the health check, and the host does not receive until it is started again.</remarks>
    /// <param name="messaging">The builder of <c>AddMessaging</c>.</param>
    /// <param name="uri">For example <c>amqp://user:password@rabbit/vhost</c>. Each handler has a connection of its own, and the dispatcher has one.</param>
    /// <param name="configure">Changes the settings.</param>
    public static MessagingBuilder UseRabbitMq(this MessagingBuilder messaging, Uri uri, Action<RabbitMqMessagingOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(messaging);
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new RabbitMqMessagingOptions();
        configure(options);
        options.Validate();
        return messaging.UseTransport(() =>
        {
            string[] names = [.. messaging.Messages.Select(type => type.GetCustomAttribute<MessageAttribute>(inherit: false)!.Name)];
            messaging.Services.AddRabbitMqOutboxPublisher((_, ct) => ConnectPublisherAsync(uri, options, names, ct), publisher => publisher.WireFormats = messaging.Formats);
            messaging.Services.AddSingleton(sp => new RabbitMqReceivers(sp.GetRequiredService<MessagingStorage>(), sp.GetRequiredService<HandlerEndpoints>(), queue => Factory(uri, options, queue), options,
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILoggerFactory>()));
            messaging.Services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<RabbitMqReceivers>());
        });
    }

    private static ConnectionFactory Factory(Uri uri, RabbitMqMessagingOptions options, string name)
    {
        // A new one for each connection: a receiver turns the recovery off, and the publisher needs it.
        var factory = new ConnectionFactory { Uri = uri, ClientProvidedName = name };
        options.ConfigureConnection?.Invoke(factory);
        return factory;
    }

    // The exchanges first, so that an event is not refused because its first subscriber has not started yet.
    private static async Task<IConnection> ConnectPublisherAsync(Uri uri, RabbitMqMessagingOptions options, string[] names, CancellationToken ct)
    {
        var factory = Factory(uri, options, "outbox");
        factory.AutomaticRecoveryEnabled = true;
        var connection = await factory.CreateConnectionAsync(ct);
        try
        {
            await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
            foreach (var name in names) await RabbitMqQueue.DeclareExchangeAsync(channel, name, ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
