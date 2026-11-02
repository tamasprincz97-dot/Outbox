using System.Text.Json;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Testcontainers.RabbitMq;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class RabbitMqPublisherFixture : IAsyncLifetime
{
    private readonly RabbitMqContainer _container = new RabbitMqBuilder().WithImage("rabbitmq:4-alpine").Build();
    public string ConnectionString => _container.GetConnectionString();
    public Task InitializeAsync() => _container.StartAsync();
    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

public sealed class RabbitMqOutboxPublisherTests(RabbitMqPublisherFixture fixture) : IClassFixture<RabbitMqPublisherFixture>
{
    [Fact]
    public async Task ConfirmedConcurrentPublishes_PreserveBodyAndPersistentIdentity()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 4, ContentType = "application/octet-stream" });
        var ids = Enumerable.Range(0, 24).Select(_ => Guid.NewGuid()).ToArray();
        await Task.WhenAll(ids.Select(async id =>
        {
            var payload = new byte[51200];
            id.TryWriteBytes(payload);
            payload[^1] = 77;
            using var batch = OutboxMessageBatch.CopyFrom(new[] { new OutboxLeasedMessage(id, 1, payload, 0) });
            await publisher.PublishAsync(batch[0]);
        }));
        var received = new HashSet<Guid>();
        for (var i = 0; i < ids.Length; i++)
        {
            var message = await reader.BasicGetAsync(queue.QueueName, autoAck: false);
            Assert.NotNull(message);
            Assert.True(message.BasicProperties.Persistent);
            Assert.Equal("application/octet-stream", message.BasicProperties.ContentType);
            var id = Guid.Parse(message.BasicProperties.MessageId!);
            Assert.Equal(id, new Guid(message.Body.Span[..16]));
            Assert.Equal(77, message.Body.Span[^1]);
            Assert.True(received.Add(id));
            await reader.BasicAckAsync(message.DeliveryTag, multiple: false);
        }
        Assert.Equal(ids.Order(), received.Order());
    }

    [Fact]
    public async Task MandatoryUnroutableMessage_FaultsInsteadOfReportingSuccess()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = $"missing-{Guid.NewGuid():N}" });
        await Assert.ThrowsAsync<PublishReturnException>(async () =>
            await publisher.PublishAsync(new OutboxLeasedMessage(Guid.NewGuid(), 1, new byte[] { 1, 2 }, 0)));
    }

    [Fact]
    public async Task BrokerClosedChannel_IsRecreatedAfterExchangeIsDeclared()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var exchange = $"outbox-recovery-{Guid.NewGuid():N}";
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { Exchange = exchange, RoutingKey = "message", ChannelCount = 1 });
        var message = new OutboxLeasedMessage(Guid.NewGuid(), 1, new byte[] { 7, 9 }, 0);
        var failure = await Record.ExceptionAsync(async () => await publisher.PublishAsync(message));
        Assert.NotNull(failure);
        Assert.Contains("404", failure.ToString());

        await reader.ExchangeDeclareAsync(exchange, ExchangeType.Direct, durable: false, autoDelete: false);
        try
        {
            await reader.QueueBindAsync(queue.QueueName, exchange, "message");
            await publisher.PublishAsync(message);
            var delivered = await reader.BasicGetAsync(queue.QueueName, autoAck: true);
            Assert.NotNull(delivered);
            Assert.Equal(message.Id.ToString("D"), delivered.BasicProperties.MessageId);
            Assert.Equal(new byte[] { 7, 9 }, delivered.Body.ToArray());
            Assert.Null(await reader.BasicGetAsync(queue.QueueName, autoAck: true));
        }
        finally { await reader.ExchangeDeleteAsync(exchange); }
    }

    [Fact]
    public async Task PreCanceledPublish_SendsNothingAndDisposalPreservesCallerConnection()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName });
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await publisher.PublishAsync(new OutboxLeasedMessage(Guid.NewGuid(), 1, new byte[] { 9 }, 0), canceled.Token));
        await publisher.DisposeAsync();
        await publisher.DisposeAsync();
        Assert.True(connection.IsOpen);
        Assert.Null(await reader.BasicGetAsync(queue.QueueName, autoAck: true));
    }
}

public sealed class BrokerOutageTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    [Fact]
    public async Task StoppedBroker_BothPublishersReportAnOutageAndSpendNoRetries()
    {
        var broker = new RabbitMqBuilder().WithImage("rabbitmq:4-alpine").Build();
        await broker.StartAsync();
        var uri = new Uri(broker.GetConnectionString());
        var bus = Bus.Factory.CreateUsingRabbitMq(cfg => cfg.Host(uri));
        await bus.StartAsync();
        await using var connection = await new ConnectionFactory { Uri = uri }.CreateConnectionAsync();
        await using var direct = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = "unused" });
        try
        {
            await broker.StopAsync();
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var store = new NpgsqlOutboxStore(source);
            var serializer = new SystemTextJsonOutboxSerializer(TestDataFactory.OutboxJsonSerializerOptions);
            foreach (IOutboxPublisher publisher in new IOutboxPublisher[] { direct, new MassTransitOutboxPublisher(bus, serializer) })
            {
                await SeedAsync();
                var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions
                {
                    PublishBatchTimeout = TimeSpan.FromSeconds(2), RetryIntervals = [TimeSpan.Zero]
                }), NullLogger<OutboxDispatcher>.Instance);
                var result = await dispatcher.DispatchAsync("worker");
                Assert.True(result.PublisherUnavailable, publisher.GetType().Name);
                Assert.Equal(0, result.Retried);
                await using var db = TestDbContextFactory.CreateDbContext();
                var row = await db.OutboxMessages.SingleAsync();
                Assert.Equal(0, row.RetryCount);
                Assert.Null(row.FailedPermanentlyOnUtc);
            }
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await bus.StopAsync(stop.Token); } catch (OperationCanceledException) { }
            await broker.DisposeAsync();
        }
    }

    private async Task SeedAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
        db.OutboxMessages.Add(new OutboxMessageEntity
        {
            Id = Guid.NewGuid(), TypeId = 1, OccurredOnUtc = DateTime.UtcNow,
            Content = JsonSerializer.SerializeToUtf8Bytes(new ProductAddedEvent
            {
                Id = 1, Name = "outage", CreationDate = DateTime.UtcNow, OutboxMessageId = Guid.NewGuid()
            }, TestDataFactory.OutboxJsonSerializerOptions)
        });
        await db.SaveChangesAsync();
    }
}
