using System.Globalization;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The RabbitMQ publisher's batch path, called directly: one result per message, whatever happens to the others.</summary>
public sealed class RabbitMqBatchPublishTests(RabbitMqPublisherFixture fixture) : IClassFixture<RabbitMqPublisherFixture>
{
    // Above the broker's default 16 MiB max_message_size, which closes the channel.
    private const int OversizedBytes = 17 * 1024 * 1024;

    private static OutboxStoredMessage Message(byte[]? content = null, int typeId = 1) =>
        new(Guid.NewGuid(), typeId, content ?? [1], 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

    /// <summary>What the dispatcher presets: a message the publisher never sends keeps it.</summary>
    private static OutboxPublishResult[] Unset(int count) => Enumerable.Repeat(OutboxPublishResult.NotSent, count).ToArray();

    private Task<IConnection> ConnectAsync() => new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();

    [Fact]
    public async Task Batch_IsConfirmedPerMessage_AndArrivesInOrderWithItsBodies()
    {
        await using var connection = await ConnectAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName });
        var messages = Enumerable.Range(0, 100).Select(i => Message(BitConverter.GetBytes(i))).ToArray();
        var results = Unset(messages.Length);

        await publisher.PublishBatchAsync(messages, results, maxInFlight: 16);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        // One channel carries the whole batch, so the queue holds it in sending order.
        foreach (var message in messages)
        {
            var delivered = await reader.BasicGetAsync(queue.QueueName, autoAck: true);
            Assert.NotNull(delivered);
            Assert.Equal(message.Id.ToString("D"), delivered.BasicProperties.MessageId);
            Assert.Equal(message.Content.ToArray(), delivered.Body.ToArray());
            Assert.True(delivered.BasicProperties.Persistent);
        }
        Assert.Null(await reader.BasicGetAsync(queue.QueueName, autoAck: true));
    }

    [Fact]
    public async Task TheTypeId_IsSentAsTheAmqpType_OnTheSingleAndTheBatchPath()
    {
        await using var connection = await ConnectAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName });
        var batch = new[] { Message(typeId: 1234), Message(typeId: -7) };
        var results = Unset(batch.Length);

        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message(typeId: 1234))).Status);
        await publisher.PublishBatchAsync(batch, results, maxInFlight: 2);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        var types = new List<string?>();
        for (var i = 0; i < 3; i++) types.Add((await reader.BasicGetAsync(queue.QueueName, autoAck: true))!.BasicProperties.Type);
        Assert.Equal(["1234", "1234", "-7"], types);
    }

    /// <summary>The type string is made once per type id, so a publish allocates none, and it does not follow the thread's culture.</summary>
    [Fact]
    public void TypeName_IsOneInvariantStringPerTypeId()
    {
        var previous = CultureInfo.CurrentCulture;
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "~";
        CultureInfo.CurrentCulture = culture;
        try
        {
            Assert.Equal("4321", RabbitMqOutboxPublisher.TypeName(4321));
            Assert.Same(RabbitMqOutboxPublisher.TypeName(4321), RabbitMqOutboxPublisher.TypeName(4321));
            Assert.Equal("-8", RabbitMqOutboxPublisher.TypeName(-8));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public async Task Batch_NeverHasMoreThanTheLimitUnsettled()
    {
        await using var connection = await ConnectAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var counting = CountingConnection.Wrap(connection);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(counting,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 1 });
        var messages = Enumerable.Range(0, 400).Select(_ => Message()).ToArray();
        var results = Unset(messages.Length);

        var batch = Task.Run(() => publisher.PublishBatchAsync(messages, results, maxInFlight: 8).AsTask());
        var most = 0;
        while (!batch.IsCompleted)
        {
            // Sends first, then results: the difference can only undercount what is in flight, never overcount it.
            var written = CountingConnection.Written(counting);
            var settled = 0;
            foreach (var result in results)
                if (result.Status != OutboxPublishStatus.NotSent) settled++;
            most = Math.Max(most, written - settled);
        }
        await batch;

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.InRange(most, 2, 8);
        Assert.Equal(400u, (await reader.QueueDeclarePassiveAsync(queue.QueueName)).MessageCount);
    }

    [Fact]
    public async Task MandatoryReturn_IsReportedForItsOwnMessageOnly()
    {
        await using var connection = await ConnectAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var unbound = $"missing-{Guid.NewGuid():N}";
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, RoutingKeyForType = type => type == 2 ? unbound : null });
        var messages = new[] { Message(), Message(typeId: 2), Message(), Message(typeId: 2), Message() };
        var results = Unset(messages.Length);

        await publisher.PublishBatchAsync(messages, results, maxInFlight: 5);

        for (var i = 0; i < messages.Length; i++)
        {
            if (messages[i].TypeId == 1)
            {
                Assert.Equal(OutboxPublishStatus.Published, results[i].Status);
                continue;
            }
            Assert.Equal(OutboxPublishStatus.Unavailable, results[i].Status);
            Assert.Contains(typeof(PublishReturnException).FullName!, results[i].Error);
        }
        Assert.Equal(3u, (await reader.QueueDeclarePassiveAsync(queue.QueueName)).MessageCount);
    }

    [Fact]
    public async Task BrokerNack_FailsOnlyTheRejectedMessages()
    {
        await using var connection = await ConnectAsync();
        await using var reader = await connection.CreateChannelAsync();
        // A full queue that rejects publishes makes the broker nack instead of dropping.
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true,
            arguments: new Dictionary<string, object?> { ["x-max-length"] = 1, ["x-overflow"] = "reject-publish" });
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 1 });
        var messages = new[] { Message(), Message(), Message() };
        var results = Unset(messages.Length);

        await publisher.PublishBatchAsync(messages, results, maxInFlight: 3);

        Assert.Equal(OutboxPublishStatus.Published, results[0].Status);
        for (var i = 1; i < results.Length; i++)
        {
            Assert.Equal(OutboxPublishStatus.Failed, results[i].Status);
            Assert.Contains(typeof(PublishException).FullName!, results[i].Error);
        }

        // The channel keeps confirming after a nack.
        Assert.NotNull(await reader.BasicGetAsync(queue.QueueName, autoAck: true));
        var again = Unset(1);
        await publisher.PublishBatchAsync(new[] { Message() }, again, maxInFlight: 1);
        Assert.Equal(OutboxPublishStatus.Published, again[0].Status);
    }

    [Fact]
    public async Task MessageThatClosesTheChannel_InterruptsWhatWasInFlight_AndTheRestGoesOutOnANewChannel()
    {
        await using var connection = await ConnectAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var counting = CountingConnection.Wrap(connection);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(counting,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 1 });
        var messages = Enumerable.Range(0, 40).Select(i => Message(i == 3 ? new byte[OversizedBytes] : null)).ToArray();
        var results = Unset(messages.Length);

        await publisher.PublishBatchAsync(messages, results, maxInFlight: 4);

        Assert.Equal(OutboxPublishStatus.Interrupted, results[3].Status);
        // Whatever shared the channel when it closed is interrupted, for the dispatcher to republish alone; nothing is charged or left out.
        Assert.All(results, result => Assert.True(result.Status is OutboxPublishStatus.Published or OutboxPublishStatus.Interrupted, result.ToString()));
        // At most the window was in flight with it, so the rest went out on the replacement channel.
        Assert.InRange(results.Count(result => result.Status == OutboxPublishStatus.Interrupted), 1, 4 + 1);
        Assert.Equal(OutboxPublishStatus.Published, results[^1].Status);
        Assert.Equal(2, CountingConnection.Created(counting));
        var delivered = results.Count(result => result.Status == OutboxPublishStatus.Published);
        // A message sent before the one that closed the channel may have reached the queue although its confirmation was
        // never read. It is then interrupted and delivered, and the dispatcher republishes it alone: the duplicate that
        // at-least-once allows. Only the oversized message is certain not to arrive.
        var interrupted = results.Length - delivered;
        Assert.InRange((await reader.QueueDeclarePassiveAsync(queue.QueueName)).MessageCount, (uint)delivered, (uint)(delivered + interrupted - 1));
    }

    /// <summary>A batch held back behind an isolated retry until its deadline sent nothing, so every result stays as it was set.</summary>
    [Fact]
    public async Task BatchHeldBackUntilTheDeadline_SendsNothing()
    {
        await using var connection = await ConnectAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var gate = new OversizedGate();
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(GatedConnection.Wrap(connection, gate),
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 1 });
        gate.Close();
        var oversized = publisher.PublishAsync(Message(new byte[OversizedBytes])).AsTask();
        await gate.Held.WaitAsync(TimeSpan.FromSeconds(10));
        var alone = publisher.PublishAloneAsync(Message([7])).AsTask();

        var messages = new[] { Message(), Message(), Message() };
        var results = Unset(messages.Length);
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
            await publisher.PublishBatchAsync(messages, results, maxInFlight: 3, deadline.Token);
        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.NotSent, result.Status));

        gate.Open();
        Assert.Equal(OutboxPublishStatus.Interrupted, (await oversized).Status);
        Assert.Equal(OutboxPublishStatus.Published, (await alone).Status);
        var delivered = await reader.BasicGetAsync(queue.QueueName, autoAck: true);
        Assert.Equal(new byte[] { 7 }, delivered!.Body.ToArray());
        Assert.Null(await reader.BasicGetAsync(queue.QueueName, autoAck: true));
    }

    [Fact]
    public async Task DisposedPublisher_ReportsAnOutageForEveryMessage_AndACanceledCallThrows()
    {
        await using var connection = await ConnectAsync();
        var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = "unused" });
        var messages = new[] { Message(), Message() };
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publisher.PublishBatchAsync(messages, Unset(2), 2, canceled.Token).AsTask());

        await publisher.DisposeAsync();
        var results = Unset(messages.Length);
        await publisher.PublishBatchAsync(messages, results, maxInFlight: 2);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Outage, result.Status));
    }
}
