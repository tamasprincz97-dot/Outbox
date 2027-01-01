using System.Text.Json;
using JasperFx.CodeGeneration;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.MassTransit;
using Princz.Outbox.Transport.RabbitMq;
using Princz.Outbox.Transport.RabbitMqAmqp10;
using Princz.Outbox.Transport.Wolverine;
using RabbitMQ.Client;
using Wolverine;
using Wolverine.RabbitMQ;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.TestCases;

public sealed record NoSubscribersExempt(int Number);
public sealed record NoSubscribersPlain(int Number);
public sealed record NoSubscribersRead(int Number);
public sealed record NoSubscribersWolverine(int Number);

/// <summary>
/// A message that the broker takes but no queue takes (Q16, W7): <see cref="OutboxPublishStatus.Failed"/>, unless its type
/// has <see cref="MessageTypeHelper.AllowNoSubscribers{T}"/>. On real RabbitMQ, with exempt and other types side by side.
/// </summary>
public sealed class NoSubscribersTests : IClassFixture<RabbitMqPublisherFixture>, IDisposable
{
    private const int Exempt = 9850, Plain = 9851, Read = 9852, WolverineType = 9853;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly SystemTextJsonOutboxSerializer Serializer = new(JsonSerializerOptions.Default);
    private readonly RabbitMqPublisherFixture _fixture;
    private readonly ITestOutputHelper _output;

    static NoSubscribersTests()
    {
        MessageTypeHelper.Add(Exempt, typeof(NoSubscribersExempt));
        MessageTypeHelper.Add(Plain, typeof(NoSubscribersPlain));
        MessageTypeHelper.Add(Read, typeof(NoSubscribersRead));
        MessageTypeHelper.Add(WolverineType, typeof(NoSubscribersWolverine));
    }

    public NoSubscribersTests(RabbitMqPublisherFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
        MessageTypeHelper.AllowNoSubscribers<NoSubscribersExempt>();
    }

    // The exemption is process-wide: other classes publish to queues, which an exempt type would make them refuse.
    public void Dispose() => MessageTypeHelper.ForgetNoSubscribers();

    private static OutboxStoredMessage Row(int type, int retryCount = 0) => new(OutboxMessageIds.New(), type, "{\"Number\":1}"u8.ToArray(),
        retryCount, OutboxContentFormat.Json, OutboxContentEncoding.None);

    private static OutboxStoredMessage[] Mix() => [Row(Exempt), Row(Plain), Row(Exempt), Row(Plain), Row(Plain), Row(Exempt)];

    private static void AssertMix(OutboxStoredMessage[] rows, IReadOnlyList<OutboxPublishResult> results)
    {
        for (var i = 0; i < rows.Length; i++)
        {
            Assert.True((rows[i].TypeId == Exempt ? OutboxPublishStatus.Published : OutboxPublishStatus.Failed) == results[i].Status,
                $"Row {i} of type {rows[i].TypeId}: {results[i]}");
        }
    }

    [Fact]
    public void OnlyATypeThatItsApplicationNames_IsExempt()
    {
        Assert.True(MessageTypeHelper.AllowsNoSubscribers(Exempt));
        Assert.False(MessageTypeHelper.AllowsNoSubscribers(Plain));
        Assert.False(MessageTypeHelper.AllowsNoSubscribers(987_654_321));

        MessageTypeHelper.ForgetNoSubscribers();

        Assert.False(MessageTypeHelper.AllowsNoSubscribers(Exempt));
    }

    // ---- AMQP 0.9.1, the direct publisher ----

    private async Task<(IConnection Connection, IChannel Channel, string Exchange)> ExchangeAsync()
    {
        var connection = await _fixture.ConnectAmqp091Async();
        var channel = await connection.CreateChannelAsync();
        var exchange = $"outbox-nosub-{Guid.NewGuid():N}";
        await channel.ExchangeDeclareAsync(exchange, RabbitMQ.Client.ExchangeType.Direct, durable: false, autoDelete: false);
        return (connection, channel, exchange);
    }

    [Fact]
    public async Task Direct091_ExemptAndOtherTypes_InOneBatchAndOnOneChannel_OnlyTheExemptOnesArePublished()
    {
        var (connection, channel, exchange) = await ExchangeAsync();
        await using var _ = connection;
        await using var __ = channel;
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { Exchange = exchange, RoutingKey = "nobody", ChannelCount = 1 });
        var rows = Mix();
        var results = new OutboxPublishResult[rows.Length];
        Array.Fill(results, OutboxPublishResult.NotSent);

        await publisher.PublishBatchAsync(rows, results, maxInFlight: rows.Length);
        AssertMix(rows, results);

        AssertMix(rows, await Task.WhenAll(rows.Select(row => publisher.PublishAsync(row).AsTask())));
        AssertMix(rows, await Task.WhenAll(rows.Select(row => publisher.PublishAloneAsync(row).AsTask())));
    }

    /// <summary>A message for a queue has one receiver, so the exemption of its type does not count. It looks like a published one.</summary>
    [Fact]
    public async Task Direct091_AnExemptTypeForAQueue_IsRefusedWithoutTheQueue_AndArrivesWithIt()
    {
        var (connection, channel, exchange) = await ExchangeAsync();
        await using var _ = connection;
        await using var __ = channel;
        var queue = $"outbox-nosub-{Guid.NewGuid():N}";
        OutboxQueues.Add(queue);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { Exchange = exchange, RoutingKey = "published", ChannelCount = 1 });
        var row = Row(Exempt).WithMetadata(OutboxMetadata.Format(null, null, null, null, queue)!);
        var results = new OutboxPublishResult[1];

        await publisher.PublishBatchAsync([row], results, maxInFlight: 1);
        foreach (var result in new[] { results[0], await publisher.PublishAsync(row), await publisher.PublishAloneAsync(row) })
            Assert.Equal((OutboxPublishStatus.Unavailable, true), (result.Status, result.DestinationMissing));

        await channel.QueueDeclareAsync(queue, durable: false, exclusive: true, autoDelete: true);
        await channel.QueueBindAsync(queue, exchange, "published");
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row)).Status);
        var sent = await RabbitMqPublisherFixture.GetAsync(channel, queue, Patience);
        Assert.Equal(("", queue), (sent.Exchange, sent.RoutingKey));
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row with { Metadata = default })).Status);
        var published = await RabbitMqPublisherFixture.GetAsync(channel, queue, Patience);
        Assert.Equal((exchange, "published"), (published.Exchange, published.RoutingKey));
        Assert.Equal(Described(published), Described(sent));

        static string Described(BasicGetResult message) => JsonSerializer.Serialize(new
        {
            message.BasicProperties.Type, message.BasicProperties.ContentType, message.BasicProperties.ContentEncoding, message.BasicProperties.MessageId,
            message.BasicProperties.CorrelationId, message.BasicProperties.Persistent, Headers = message.BasicProperties.Headers?.Keys.Order(), Body = message.Body.ToArray(),
        });
    }

    [Fact]
    public async Task Direct091_AnExemptTypeWithABoundQueue_StillArrives()
    {
        var (connection, channel, exchange) = await ExchangeAsync();
        await using var _ = connection;
        await using var __ = channel;
        var queue = (await channel.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        await channel.QueueBindAsync(queue, exchange, "read");
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { Exchange = exchange, RoutingKey = "read" });
        var row = Row(Exempt);

        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row)).Status);

        Assert.Equal(row.Id.ToString("D"), (await RabbitMqPublisherFixture.GetAsync(channel, queue, Patience)).BasicProperties.MessageId);
    }

    [Fact]
    public async Task Direct091_AMissingExchange_IsNoSuccess_ForAnExemptTypeEither()
    {
        await using var connection = await _fixture.ConnectAmqp091Async();
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { Exchange = $"outbox-nosub-missing-{Guid.NewGuid():N}", RoutingKey = "x" });

        var result = await publisher.PublishAsync(Row(Exempt));

        _output.WriteLine(result.ToString());
        Assert.NotEqual(OutboxPublishStatus.Published, result.Status);
    }

    [Fact]
    public async Task Direct091_AnExemptTypeSentToAQueue_IsRefusedAtTheStart()
    {
        await using var connection = await _fixture.ConnectAmqp091Async();

        var own = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = "some-queue" }));
        Assert.Contains(typeof(NoSubscribersExempt).FullName!, own.Message);
        Assert.Throws<InvalidOperationException>(() => new RabbitMqConnectingPublisher(new ServiceCollection().BuildServiceProvider(),
            static (_, _) => throw new NotSupportedException(), new RabbitMqOutboxPublisherOptions { RoutingKey = "some-queue" },
            NullLogger.Instance));
        var formats = new OutboxWireFormats().MassTransit<NoSubscribersExempt>(format => format.SendToQueue("some-queue"));
        var wire = await Assert.ThrowsAsync<InvalidOperationException>(async () => await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { Exchange = "amq.direct", WireFormats = formats }));
        Assert.Contains(typeof(NoSubscribersExempt).FullName!, wire.Message);

        // A named exchange is accepted; so is a queue once no type is exempt.
        await (await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { Exchange = "amq.direct" })).DisposeAsync();
        MessageTypeHelper.ForgetNoSubscribers();
        await (await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = "some-queue" })).DisposeAsync();
    }

    // ---- AMQP 1.0, the direct publisher ----

    [Fact]
    public async Task Amqp10_ExemptAndOtherTypes_OnOneLink_OnlyTheExemptOnesArePublished()
    {
        await using var broker = await Amqp10TestBroker.OpenAsync(_fixture.ConnectionString);
        var exchange = await broker.DeclareExchangeAsync();
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { Exchange = exchange, RoutingKey = "nobody" });
        var rows = Mix();

        AssertMix(rows, await Task.WhenAll(rows.Select(row => publisher.PublishAsync(row).AsTask())));
        AssertMix(rows, await Task.WhenAll(rows.Select(row => publisher.PublishAloneAsync(row).AsTask())));
    }

    // RabbitMQ releases the message that finds the exchange deleted, as it does one that no queue takes.
    // The first message then drops the link, and the others must not take the missing link for an exchange that is still there.
    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public async Task Amqp10_AnExemptType_IsNotPublished_OnceTheExchangeIsDeletedUnderTheOpenLink(int inFlight)
    {
        await using var broker = await Amqp10TestBroker.OpenAsync(_fixture.ConnectionString);
        var exchange = await broker.DeclareExchangeAsync();
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { Exchange = exchange, RoutingKey = "nobody" });
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Row(Exempt))).Status);
        await broker.Channel.ExchangeDeleteAsync(exchange);

        // The client leaves some sends on the detached link without an answer; the dispatcher's deadline ends those.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var results = await Task.WhenAll(Enumerable.Range(0, inFlight).Select(async _ =>
        {
            try { return await publisher.PublishAsync(Row(Exempt), deadline.Token); }
            catch (OperationCanceledException) { return OutboxPublishResult.Outage("no answer"); }
        }));

        foreach (var result in results) _output.WriteLine(result.ToString());
        Assert.DoesNotContain(results, static result => result.Status == OutboxPublishStatus.Published);
        await broker.Channel.ExchangeDeclareAsync(exchange, RabbitMQ.Client.ExchangeType.Direct, durable: true, autoDelete: false);
        await Polling.WaitUntil(() => publisher.PublishAsync(Row(Exempt)).AsTask().GetAwaiter().GetResult().Status == OutboxPublishStatus.Published,
            "the same publisher sends to the exchange again");
    }

    [Fact]
    public async Task Amqp10_AnExemptTypeWithABoundQueue_StillArrives()
    {
        await using var broker = await Amqp10TestBroker.OpenAsync(_fixture.ConnectionString);
        var exchange = await broker.DeclareExchangeAsync();
        var queue = await broker.DeclareQueueAsync(exchange, "read");
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { Exchange = exchange, RoutingKey = "read" });
        var row = Row(Exempt);

        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row)).Status);

        Assert.Equal(row.Id.ToString("D"), (await broker.GetAsync(queue)).BasicProperties.MessageId);
    }

    [Fact]
    public async Task Amqp10_AnExemptTypeSentToAQueue_IsRefusedAtTheStart()
    {
        await using var broker = await Amqp10TestBroker.OpenAsync(_fixture.ConnectionString);
        var queue = await broker.DeclareQueueAsync();

        var own = await Assert.ThrowsAsync<InvalidOperationException>(async () => await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = queue }));
        Assert.Contains(typeof(NoSubscribersExempt).FullName!, own.Message);
        var formats = new OutboxWireFormats().MassTransit<NoSubscribersExempt>(format => format.SendToQueue(queue));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { Exchange = "amq.direct", WireFormats = formats }));

        MessageTypeHelper.ForgetNoSubscribers();
        await (await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = queue })).DisposeAsync();
    }

    /// <summary>
    /// "A released message on an open link counts as published" for an exempt type. RabbitMQ also releases a message whose
    /// queue goes away while it is routed to it. A queue that stays must still get every message reported as published.
    /// </summary>
    [Fact]
    public async Task Amqp10_AnExemptType_IsNotLost_WhileAnotherBoundQueueGoesAway()
    {
        await using var broker = await Amqp10TestBroker.OpenAsync(_fixture.ConnectionString);
        var exchange = await broker.DeclareExchangeAsync();
        var stays = await broker.DeclareQueueAsync(exchange, "k");
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { Exchange = exchange, RoutingKey = "k" });
        var published = new HashSet<string>();
        var plainFailed = 0;
        for (var round = 0; round < 20; round++)
        {
            var goes = await broker.DeclareQueueAsync(exchange, "k");
            var rows = Enumerable.Range(0, 100).Select(i => Row(i % 2 == 0 ? Exempt : Plain)).ToArray();
            var sending = Task.WhenAll(rows.Select(row => publisher.PublishAsync(row).AsTask()));
            await broker.Channel.QueueDeleteAsync(goes);
            var results = await sending;
            for (var i = 0; i < rows.Length; i++)
            {
                if (rows[i].TypeId == Exempt && results[i].Status == OutboxPublishStatus.Published) published.Add(rows[i].Id.ToString("D"));
                if (rows[i].TypeId == Plain && results[i].Status != OutboxPublishStatus.Published) plainFailed++;
            }
        }
        var arrived = new HashSet<string>();
        while (await broker.Channel.BasicGetAsync(stays, autoAck: true) is { } got) arrived.Add(got.BasicProperties.MessageId!);

        _output.WriteLine($"Exempt published {published.Count} of 1000, arrived in the queue that stays {arrived.Count} of 2000, " +
                          $"other types not published {plainFailed} of 1000.");
        Assert.Empty(published.Except(arrived));
    }

    /// <summary>The same with no other queue: the only bound queue goes away while messages are routed to it.</summary>
    [Fact]
    public async Task Amqp10_WhatAnExemptTypeGets_WhileItsOnlyQueueGoesAway()
    {
        await using var broker = await Amqp10TestBroker.OpenAsync(_fixture.ConnectionString);
        var exchange = await broker.DeclareExchangeAsync();
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { Exchange = exchange, RoutingKey = "k" });
        long exemptPublished = 0, plainFailed = 0, plainPublished = 0, stored = 0;
        for (var round = 0; round < 20; round++)
        {
            var queue = await broker.DeclareQueueAsync(exchange, "k");
            var rows = Enumerable.Range(0, 100).Select(i => Row(i % 2 == 0 ? Exempt : Plain)).ToArray();
            var sending = Task.WhenAll(rows.Select(row => publisher.PublishAsync(row).AsTask()));
            await Task.Delay(round % 5);
            stored += await broker.Channel.QueueDeleteAsync(queue);
            var results = await sending;
            for (var i = 0; i < rows.Length; i++)
            {
                var ok = results[i].Status == OutboxPublishStatus.Published;
                exemptPublished += rows[i].TypeId == Exempt && ok ? 1 : 0;
                plainPublished += rows[i].TypeId == Plain && ok ? 1 : 0;
                plainFailed += rows[i].TypeId == Plain && !ok ? 1 : 0;
            }
        }
        // The deleted queue's count includes messages that the broker then released, so it is no count of accepted ones.
        _output.WriteLine($"Exempt published {exemptPublished} of 1000; other types published {plainPublished}, not published " +
                          $"{plainFailed}; the deleted queues held {stored} of 2000.");
        Assert.True(plainPublished <= stored);
    }

    // ---- MassTransit bus publisher ----

    private async Task<IBusControl> BusAsync()
    {
        var bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
        {
            cfg.Host(new Uri(_fixture.ConnectionString));
            cfg.ReceiveEndpoint($"outbox-nosub-read-{Guid.NewGuid():N}", e =>
            {
                e.AutoDelete = true;
                e.Handler<NoSubscribersRead>(_ => Task.CompletedTask);
            });
        });
        await bus.StartAsync();
        return bus;
    }

    private static async Task StopAsync(IBusControl bus)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await bus.StopAsync(stop.Token); } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task MassTransit_OnRabbitMq_AMessageThatNoQueueTakes_IsFailed_UnlessItsTypeIsExempt()
    {
        var bus = await BusAsync();
        try
        {
            var publisher = new MassTransitOutboxPublisher(bus, Serializer);
            OutboxStoredMessage[] rows = [Row(Exempt), Row(Plain), Row(Read), Row(Plain), Row(Exempt), Row(Read), Row(Plain)];

            var results = await Task.WhenAll(rows.Select(row => publisher.PublishAsync(row).AsTask()));

            for (var i = 0; i < rows.Length; i++)
            {
                Assert.True((rows[i].TypeId == Plain ? OutboxPublishStatus.Failed : OutboxPublishStatus.Published) == results[i].Status,
                    $"Row {i} of type {rows[i].TypeId}: {results[i]}");
            }
            Assert.Contains("MessageReturnedException", results[1].Error, StringComparison.Ordinal);
        }
        finally { await StopAsync(bus); }
    }

    /// <summary>The publisher recognises the returned message by the name of its exception type, without a reference to
    /// MassTransit.RabbitMQ. This pins the name.</summary>
    [Fact]
    public async Task MassTransit_TheExceptionOfAReturnedMessage_HasTheNameThePublisherLooksFor()
    {
        var bus = await BusAsync();
        try
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => bus.Publish(new NoSubscribersPlain(1),
                Pipe.Execute<PublishContext>(context => context.Mandatory = true)));

            _output.WriteLine(error.GetType().AssemblyQualifiedName);
            Assert.Equal(MassTransitOutboxPublisher.ReturnedExceptionName, error.GetType().Name);
        }
        finally { await StopAsync(bus); }
    }

    [Fact]
    public async Task MassTransit_OnAnotherTransport_NothingChanges()
    {
        bool? mandatory = null;
        var bus = Bus.Factory.CreateUsingInMemory(cfg => { });
        bus.ConnectPublishObserver(new MandatoryObserver(value => mandatory = value));
        await bus.StartAsync();
        try
        {
            var result = await new MassTransitOutboxPublisher(bus, Serializer).PublishAsync(Row(Plain));

            Assert.Equal(OutboxPublishStatus.Published, result.Status);
            Assert.False(mandatory);
        }
        finally { await StopAsync(bus); }
    }

    private sealed class MandatoryObserver(Action<bool> seen) : IPublishObserver
    {
        public Task PrePublish<T>(PublishContext<T> context) where T : class => Task.CompletedTask;

        public Task PostPublish<T>(PublishContext<T> context) where T : class
        {
            seen(context.Mandatory);
            return Task.CompletedTask;
        }

        public Task PublishFault<T>(PublishContext<T> context, Exception exception) where T : class => Task.CompletedTask;
    }

    // ---- The three cases of Q16 and the retry lane, through the dispatcher ----

    private sealed class Target(IOutboxPublisher publisher, Func<ValueTask> dispose) : IAsyncDisposable
    {
        public IOutboxPublisher Publisher => publisher;
        public ValueTask DisposeAsync() => dispose();
    }

    private async Task<Target> TargetAsync(string transport)
    {
        switch (transport)
        {
            case "MassTransit":
            {
                var bus = await BusAsync();
                return new Target(new MassTransitOutboxPublisher(bus, Serializer), async () => await StopAsync(bus));
            }
            case "RabbitMQ":
            {
                var (connection, channel, exchange) = await ExchangeAsync();
                var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
                    new RabbitMqOutboxPublisherOptions { Exchange = exchange, RoutingKey = "nobody" });
                return new Target(publisher, async () =>
                {
                    await publisher.DisposeAsync();
                    await channel.DisposeAsync();
                    await connection.DisposeAsync();
                });
            }
            default:
            {
                var broker = await Amqp10TestBroker.OpenAsync(_fixture.ConnectionString);
                var exchange = await broker.DeclareExchangeAsync();
                var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings,
                    new RabbitMqAmqp10OutboxPublisherOptions { Exchange = exchange, RoutingKey = "nobody" });
                return new Target(publisher, async () =>
                {
                    await publisher.DisposeAsync();
                    await broker.DisposeAsync();
                });
            }
        }
    }

    /// <summary>Dispatches <paramref name="rows"/> once and checks that every row of the plain type is charged (a dead letter
    /// when <paramref name="lastAttempt"/>), every other row is published, and nothing counts as an outage.</summary>
    private static async Task AssertChargedAsync(IOutboxPublisher publisher, OutboxStoredMessage[] rows, int batchSize,
        OutboxReadLane lane = OutboxReadLane.Fresh, bool lastAttempt = false, bool batchPublish = false)
    {
        var store = new MemoryOutboxStore(rows.Length);
        rows.CopyTo(store.Messages, 0);
        var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions
        {
            BatchSize = batchSize, BatchPublish = batchPublish, PublishBatchTimeout = Patience,
            RetryIntervals = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)],
        }), NullLogger<OutboxDispatcher>.Instance);

        var result = await dispatcher.DispatchAsync(lane);

        Assert.False(result.PublisherUnavailable, result.ToString());
        var batch = Assert.Single(store.Batches);
        Assert.Equal(rows.Where(r => r.TypeId == Plain).Select(r => r.Id).Order(), (batch.Failures ?? []).Select(f => f.Id).Order());
        Assert.All(batch.Failures ?? [], failure => Assert.Equal(lastAttempt, failure.RetryAfter is null));
        Assert.Equal(rows.Where(r => r.TypeId != Plain).Select(r => r.Id).Order(), (batch.Confirmed ?? []).Order());
    }

    [Theory]
    [InlineData("MassTransit")]
    [InlineData("RabbitMQ")]
    [InlineData("AMQP 1.0")]
    public async Task TheThreeCasesOfQ16_AndTheRetryLane_AllEndInTheSameWay(string transport)
    {
        await using var target = await TargetAsync(transport);
        var publisher = target.Publisher;

        // Alone; a full batch of such events; beside events that were sent.
        await AssertChargedAsync(publisher, [Row(Plain)], batchSize: 10);
        await AssertChargedAsync(publisher, [Row(Plain), Row(Plain), Row(Plain)], batchSize: 3);
        await AssertChargedAsync(publisher, [Row(Plain), Row(Exempt), Row(Plain), Row(Exempt)], batchSize: 10);
        if (transport == "RabbitMQ")
            await AssertChargedAsync(publisher, [Row(Plain), Row(Exempt), Row(Plain), Row(Exempt)], batchSize: 10, batchPublish: true);
        // The retry lane: charged again, and a dead letter after the last attempt.
        await AssertChargedAsync(publisher, [Row(Plain, retryCount: 1)], batchSize: 10, OutboxReadLane.Due);
        await AssertChargedAsync(publisher, [Row(Plain, retryCount: 2), Row(Exempt, retryCount: 1)], batchSize: 10, OutboxReadLane.Due, lastAttempt: true);
    }

    // ---- Wolverine bus publisher ----

    /// <summary>Wolverine sends without the mandatory flag, so only a missing exchange can be seen (reply code 404). In 3 of 20
    /// runs RabbitMQ closed the whole connection, and the sends failed without the code for about 5 s: so several tries.</summary>
    [Fact]
    public async Task Wolverine_AMissingExchange_IsAMissingDestination()
    {
        var exchange = $"outbox-nosub-missing-{Guid.NewGuid():N}";
        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services => services.AddWolverineOutboxPublisher(options => options.DefaultEndpoint = $"rabbitmq://exchange/{exchange}"))
            .UseWolverine(options =>
            {
                options.Durability.UseSyncRetryBlock = true;
                options.Discovery.DisableConventionalDiscovery();
                options.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
                options.UseRabbitMq(new Uri(_fixture.ConnectionString)).ConfigureChannelCreation(channel =>
                {
                    channel.PublisherConfirmationsEnabled = true;
                    channel.PublisherConfirmationTrackingEnabled = true;
                });
                options.PublishMessage<NoSubscribersWolverine>().ToRabbitExchange(exchange).SendInline();
            })
            .Build();
        await host.StartAsync();
        try
        {
            var publisher = host.Services.GetRequiredService<IOutboxPublisher>();
            var results = new List<OutboxPublishResult>();
            using var deadline = new CancellationTokenSource(Patience);
            do
            {
                results.Add(await publisher.PublishAsync(Row(WolverineType), deadline.Token));
                _output.WriteLine($"{results[^1].Status} missing={results[^1].DestinationMissing}: {results[^1].Error}");
            }
            while (!results[^1].DestinationMissing && results.Count < 10 && await Delay(deadline.Token));

            Assert.DoesNotContain(results, result => result.Status == OutboxPublishStatus.Published);
            Assert.Equal((OutboxPublishStatus.Unavailable, true), (results[^1].Status, results[^1].DestinationMissing));
        }
        finally { await host.StopAsync(); }
    }

    private static async Task<bool> Delay(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(1), ct);
        return true;
    }
}
