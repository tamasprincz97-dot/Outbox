using DotNet.Testcontainers.Containers;
using RabbitMQ.AMQP.Client.Impl;
using Testcontainers.RabbitMq;
using Xunit;
using Amqp091 = RabbitMQ.Client;
using Amqp10 = RabbitMQ.AMQP.Client;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// One RabbitMQ broker for a test class. It speaks both protocols on the same port: AMQP 0.9.1 for the direct
/// publisher, for topology and for reading back, and AMQP 1.0 for the AMQP 1.0 publisher.
/// </summary>
public sealed class RabbitMqPublisherFixture : IAsyncLifetime
{
    /// <summary>Above the broker's default 16 MiB max_message_size.</summary>
    public const int OversizedBytes = 17 * 1024 * 1024;

    /// <summary>The RabbitMQ image; OUTBOX_TEST_RABBITMQ_IMAGE chooses another one, for example rabbitmq:4.3-alpine, the oldest that <c>Princz.Messaging</c> accepts.</summary>
    private static string Image { get; } = Environment.GetEnvironmentVariable("OUTBOX_TEST_RABBITMQ_IMAGE") is { Length: > 0 } image
        ? image : "rabbitmq:4.4-alpine";

    private readonly RabbitMqContainer _container = new RabbitMqBuilder(Image).Build();

    /// <summary><c>amqp://user:password@host:port/</c>; both protocols use the same port.</summary>
    public string ConnectionString => _container.GetConnectionString();

    public Task InitializeAsync() => _container.StartAsync();
    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>AMQP 1.0 settings for any broker, with the user and password of its URI.</summary>
    public static Amqp10.ConnectionSettings Amqp10Settings(string connectionString) =>
        Amqp10.ConnectionSettingsBuilder.Create().Uri(new Uri(connectionString))
            // The builder's default is ANONYMOUS, which the broker maps to a guest user this container does not have.
            .SaslMechanism(Amqp10.SaslMechanism.Plain)
            .ContainerId("outbox-test-" + Guid.NewGuid().ToString("N")).Build();

    /// <summary>A new AMQP 1.0 connection to any broker, with the user and password of its URI; the test closes it.</summary>
    public static Task<Amqp10.IConnection> ConnectAmqp10Async(string connectionString) =>
        AmqpConnection.CreateAsync(Amqp10Settings(connectionString));

    /// <summary>A new AMQP 0.9.1 connection each call, for the direct publisher, for topology and for reading back.</summary>
    public Task<Amqp091.IConnection> ConnectAmqp091Async() =>
        new Amqp091.ConnectionFactory { Uri = new Uri(ConnectionString) }.CreateConnectionAsync();

    /// <summary>Runs a command inside the broker's container, e.g. <c>rabbitmqctl</c>.</summary>
    public Task<ExecResult> ExecAsync(params string[] command) => _container.ExecAsync(command);

    /// <summary>The next message of the queue, waited for: a publish that has completed can still race its delivery to a reader.</summary>
    public static async Task<Amqp091.BasicGetResult> GetAsync(Amqp091.IChannel channel, string queue, TimeSpan patience)
    {
        var deadline = DateTime.UtcNow + patience;
        while (true)
        {
            if (await channel.BasicGetAsync(queue, autoAck: true) is { } got) return got;
            Assert.True(DateTime.UtcNow < deadline, $"No message arrived in {queue} within {patience}.");
            await Task.Delay(20);
        }
    }
}
