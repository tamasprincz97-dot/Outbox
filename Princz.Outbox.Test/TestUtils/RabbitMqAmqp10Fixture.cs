using DotNet.Testcontainers.Containers;
using RabbitMQ.AMQP.Client.Impl;
using Testcontainers.RabbitMq;
using Xunit;
using Amqp091 = RabbitMQ.Client;
using Amqp10 = RabbitMQ.AMQP.Client;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>One RabbitMQ 4.4 broker that the tests reach over AMQP 1.0 (to publish) and over AMQP 0.9.1 (for topology and to read back).</summary>
public sealed class RabbitMqAmqp10Fixture : IAsyncLifetime
{
    private readonly RabbitMqContainer _container = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();

    /// <summary><c>amqp://user:password@host:port/</c>; both protocols use the same port.</summary>
    public string ConnectionString => _container.GetConnectionString();

    public Task InitializeAsync() => _container.StartAsync();
    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>A new AMQP 1.0 connection each call; the test closes it.</summary>
    public Task<Amqp10.IConnection> ConnectAmqp10Async() => ConnectAmqp10Async(ConnectionString);

    /// <summary>A new AMQP 1.0 connection to any broker, with the user and password of its URI.</summary>
    public static Task<Amqp10.IConnection> ConnectAmqp10Async(string connectionString) => AmqpConnection.CreateAsync(
        Amqp10.ConnectionSettingsBuilder.Create().Uri(new Uri(connectionString))
            // The builder's default is ANONYMOUS, which the broker maps to a guest user this container does not have.
            .SaslMechanism(Amqp10.SaslMechanism.Plain)
            .ContainerId("outbox-test-" + Guid.NewGuid().ToString("N")).Build());

    /// <summary>A new AMQP 0.9.1 connection, for topology and for reading back.</summary>
    public Task<Amqp091.IConnection> ConnectAmqp091Async() =>
        new Amqp091.ConnectionFactory { Uri = new Uri(ConnectionString) }.CreateConnectionAsync();

    /// <summary>Runs a command inside the broker's container, e.g. <c>rabbitmqctl</c>.</summary>
    public Task<ExecResult> ExecAsync(params string[] command) => _container.ExecAsync(command);
}
