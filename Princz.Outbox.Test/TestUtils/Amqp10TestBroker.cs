using RabbitMQ.Client;
using RabbitMQ.AMQP.Client.Impl;
using Amqp10 = RabbitMQ.AMQP.Client;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// One test's connections to the broker: AMQP 1.0 for the publisher under test, AMQP 0.9.1 for its topology and for
/// reading back what arrived.
/// </summary>
internal sealed class Amqp10TestBroker : IAsyncDisposable
{
    /// <summary>How long a read waits for a message the broker has accepted.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly RabbitMQ.Client.IConnection _amqp091;

    private Amqp10TestBroker(RabbitMQ.Client.IConnection amqp091, IChannel channel, Amqp10.IConnection amqp10, Amqp10.ConnectionSettings settings)
    {
        _amqp091 = amqp091;
        Channel = channel;
        Connection = amqp10;
        Settings = settings;
    }

    internal IChannel Channel { get; }
    /// <summary>The test's own AMQP 1.0 connection; a publisher opens its own from <see cref="Settings"/>.</summary>
    internal Amqp10.IConnection Connection { get; }
    internal Amqp10.ConnectionSettings Settings { get; }

    /// <summary>A new AMQP 1.0 connection, for the internal factory of the publisher, which closes it.</summary>
    internal Task<Amqp10.IConnection> ConnectAsync(CancellationToken ct) => AmqpConnection.CreateAsync(Settings, null, ct);

    internal static async Task<Amqp10TestBroker> OpenAsync(string connectionString)
    {
        var amqp091 = await new ConnectionFactory { Uri = new Uri(connectionString) }.CreateConnectionAsync();
        var settings = RabbitMqPublisherFixture.Amqp10Settings(connectionString);
        return new Amqp10TestBroker(amqp091, await amqp091.CreateChannelAsync(), await AmqpConnection.CreateAsync(settings), settings);
    }

    internal static string NewName() => "outbox-amqp10-" + Guid.NewGuid().ToString("N");

    internal async Task<string> DeclareExchangeAsync()
    {
        var exchange = NewName();
        await Channel.ExchangeDeclareAsync(exchange, ExchangeType.Direct, durable: true, autoDelete: false);
        return exchange;
    }

    /// <summary>A durable queue; with an exchange, bound to it by <paramref name="routingKey"/>.</summary>
    internal async Task<string> DeclareQueueAsync(string? exchange = null, string routingKey = "", IDictionary<string, object?>? arguments = null)
    {
        var queue = NewName();
        await Channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: arguments);
        if (exchange is not null) await Channel.QueueBindAsync(queue, exchange, routingKey);
        return queue;
    }

    /// <summary>The next message of the queue, waited for.</summary>
    internal Task<BasicGetResult> GetAsync(string queue) => RabbitMqPublisherFixture.GetAsync(Channel, queue, Patience);

    /// <summary>Closes the AMQP 1.0 connection first, then the channel, then the AMQP 0.9.1 connection.</summary>
    public async ValueTask DisposeAsync()
    {
        await Connection.CloseAsync();
        await Channel.DisposeAsync();
        await _amqp091.DisposeAsync();
    }
}
