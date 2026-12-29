using System.Collections.Concurrent;
using System.Text;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.MassTransit;
using Xunit;
using Amqp091 = RabbitMQ.Client;

namespace Princz.Outbox.Test.TestCases;

/// <summary>An ordinary message: no <see cref="IOutboxEvent"/>, so the inbox keys it on MassTransit's original message id.</summary>
public sealed record OrdinaryOrderPlaced(string Name);

/// <summary>
/// <see cref="InboxFilter{T}"/>, <see cref="InboxConsumer{T}"/> and <see cref="InboxBatchConsumer{T}"/> with ordinary messages on
/// a real RabbitMQ and both table layouts. The effect runs once after a scheduled redelivery (a new message id each time), a
/// delayed redelivery and a move back from the error queue; a message without an id fails and is never skipped in silence.
/// </summary>
/// <remarks>
/// The broker has no delayed-message plug-in, so the redeliveries have no delay. Everything else, the new message id and the
/// <c>MT-OriginalMessageId</c> header among it, is MassTransit's own. The redeliveries are caused by a
/// second consumer of the same endpoint that fails after the inbox consumer committed: the case in which a key on the current
/// message id would run the effect twice.
/// </remarks>
public sealed class InboxOrdinaryMessageTests(RabbitMqPublisherFixture broker, LayoutDatabases databases)
    : IClassFixture<RabbitMqPublisherFixture>, IClassFixture<LayoutDatabases>
{
    public enum Inbox { Filter, Consumer }

    public enum Redelivery { Scheduled, Delayed, DelayedNewId }

    private static readonly int FilterId = InboxConsumerId.Of(typeof(FilteredConsumer));
    private static readonly int ConsumerId = InboxConsumerId.Of(typeof(OrderConsumer));
    private static readonly int BatchId = InboxConsumerId.Of(typeof(OrderBatchConsumer));

    private sealed class Script
    {
        public int FailuresLeft;
        /// <summary>The message id and the original message id of each delivery the second consumer saw.</summary>
        public readonly ConcurrentQueue<(Guid? MessageId, Guid? Original)> Deliveries = new();
        public readonly ConcurrentQueue<string[]> Batches = new();
        public int Finished;
        /// <summary>The consumer type of each consumer that completed, the inbox's duplicate report included.</summary>
        public readonly ConcurrentQueue<string> Completed = new();
    }

    private static async Task WriteAsync(DbContext db, string name, CancellationToken ct)
    {
        db.Set<Product>().Add(new Product { Name = name });
        await db.SaveChangesAsync(ct);
    }

    private sealed class FilteredConsumer(FirstMicroserviceDbContext db) : IConsumer<OrdinaryOrderPlaced>
    {
        public Task Consume(ConsumeContext<OrdinaryOrderPlaced> context) => WriteAsync(db, "effect-" + context.Message.Name, context.CancellationToken);
    }

    private sealed class OrderConsumer(IInboxRepository repository, ILogger<InboxConsumer<OrdinaryOrderPlaced>> logger)
        : InboxConsumer<OrdinaryOrderPlaced>(repository, logger)
    {
        protected override Task ConsumeMessage(OrdinaryOrderPlaced message, IInboxProcessingSession session, CancellationToken ct) =>
            WriteAsync(session.GetDbContext<FirstMicroserviceDbContext>(), "effect-" + message.Name, ct);
    }

    private sealed class OrderBatchConsumer(IInboxRepository repository, Script script) : InboxBatchConsumer<OrdinaryOrderPlaced>(repository)
    {
        protected override async Task ConsumeMessages(IReadOnlyList<OrdinaryOrderPlaced> messages, IInboxBatchProcessingSession session,
            CancellationToken ct)
        {
            script.Batches.Enqueue(messages.Select(m => m.Name).ToArray());
            var db = session.GetDbContext<FirstMicroserviceDbContext>();
            foreach (var message in messages)
                db.Products.Add(new Product { Name = "effect-" + message.Name });
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>The second consumer of the endpoint, without an inbox: fails while the script says so.</summary>
    private sealed class FlakyConsumer(Script script) : IConsumer<OrdinaryOrderPlaced>
    {
        public Task Consume(ConsumeContext<OrdinaryOrderPlaced> context)
        {
            script.Deliveries.Enqueue((context.MessageId, context.GetOriginalMessageId()));
            return Interlocked.Decrement(ref script.FailuresLeft) >= 0
                ? throw new InvalidOperationException("the second consumer failed")
                : Task.CompletedTask;
        }
    }

    [Theory]
    [MemberData(nameof(RedeliveryCases))]
    public async Task Redelivery_AfterTheInboxConsumerCommitted_RunsTheEffectOnce(OutboxStorageLayout layout, Inbox inbox, Redelivery redelivery)
    {
        var script = new Script { FailuresLeft = 1 };
        await using var bus = await StartAsync(layout, inbox, script, e =>
        {
            // A zero interval: the test broker has no delayed-message plug-in. The new message id and the header are the same.
            Redeliver(e, redelivery);
        });
        var name = Name();

        await bus.PublishAsync(new OrdinaryOrderPlaced(name));
        await Polling.WaitUntil(() => Volatile.Read(ref script.Finished) >= 2, "the delivery and its redelivery finished");

        var deliveries = script.Deliveries.ToArray();
        Assert.Equal(2, deliveries.Length);
        // The case this guards: a scheduled redelivery has a new message id, so only the original id finds the marker.
        if (redelivery != Redelivery.Delayed) Assert.NotEqual(deliveries[0].MessageId, deliveries[1].MessageId);
        Assert.Equal(deliveries[0].MessageId, deliveries[1].Original);
        Assert.True(InboxCompletions(script) == 2, string.Join(", ", script.Completed));
        Assert.Equal(1, await EffectsAsync(layout, name));
        Assert.Equal([InboxIdOf(inbox)], await MarkersAsync(layout, deliveries[0].MessageId!.Value));
    }

    [Theory]
    [MemberData(nameof(InboxCases))]
    public async Task MovedBackFromTheErrorQueue_AfterTheInboxConsumerCommitted_RunsTheEffectOnce(OutboxStorageLayout layout, Inbox inbox)
    {
        var script = new Script { FailuresLeft = 1 };
        await using var bus = await StartAsync(layout, inbox, script);
        var name = Name();

        await bus.PublishAsync(new OrdinaryOrderPlaced(name));
        await Polling.WaitUntil(() => Volatile.Read(ref script.Finished) >= 1, "the first delivery finished");
        Assert.Equal(1, await EffectsAsync(layout, name));
        await using (var connection = await broker.ConnectAmqp091Async())
        await using (var channel = await connection.CreateChannelAsync())
        {
            var failed = await GetFailedAsync(connection, bus.Queue);
            await channel.BasicPublishAsync(bus.Queue, "", false, new Amqp091.BasicProperties(failed.BasicProperties), failed.Body);
        }
        await Polling.WaitUntil(() => Volatile.Read(ref script.Finished) >= 2, "the moved message finished");

        var deliveries = script.Deliveries.ToArray();
        Assert.Equal(2, deliveries.Length);
        Assert.Equal(deliveries[0].MessageId, deliveries[1].MessageId);
        Assert.True(InboxCompletions(script) == 2, string.Join(", ", script.Completed));
        Assert.Equal(1, await EffectsAsync(layout, name));
        Assert.Equal([InboxIdOf(inbox)], await MarkersAsync(layout, deliveries[0].MessageId!.Value));
    }

    [Theory]
    [MemberData(nameof(InboxCases))]
    public async Task MessageWithoutAnId_FailsTheDelivery_AndGoesToTheErrorQueue(OutboxStorageLayout layout, Inbox inbox)
    {
        var script = new Script();
        await using var bus = await StartAsync(layout, inbox, script);
        var name = Name();

        await PublishWithoutIdAsync(bus.Queue, name);
        await Polling.WaitUntil(() => Volatile.Read(ref script.Finished) >= 1, "the delivery finished");

        Assert.Equal((null, null), Assert.Single(script.Deliveries));
        Assert.Equal(0, await EffectsAsync(layout, name));
        await using var connection = await broker.ConnectAmqp091Async();
        var failed = await GetFailedAsync(connection, bus.Queue);
        Assert.Equal(typeof(InboxMessageIdMissingException).FullName,
            Encoding.UTF8.GetString((byte[])failed.BasicProperties.Headers!["MT-Fault-ExceptionType"]!));
    }

    [Theory]
    [MemberData(nameof(NoIdRedeliveryCases))]
    public async Task MessageWithoutAnId_UnderARedeliveryThatIgnoresIt_GoesToTheErrorQueueEachTime(OutboxStorageLayout layout,
        Redelivery redelivery, bool rawJson)
    {
        var script = new Script();
        await using var bus = await StartAsync(layout, Inbox.Consumer, script, e =>
        {
            if (rawJson) e.UseRawJsonDeserializer(isDefault: true);
            Redeliver(e, redelivery, r => r.Ignore<InboxMessageIdMissingException>());
        });
        var name = Name();

        // The same bytes twice: a made-up key would let each of them run the effect.
        await PublishWithoutIdAsync(bus.Queue, name, rawJson);
        await PublishWithoutIdAsync(bus.Queue, name, rawJson);
        await Polling.WaitUntil(() => Volatile.Read(ref script.Finished) >= 2, "both deliveries finished");

        await using var connection = await broker.ConnectAmqp091Async();
        for (var i = 0; i < 2; i++)
        {
            var failed = await GetFailedAsync(connection, bus.Queue);
            Assert.Equal(typeof(InboxMessageIdMissingException).FullName,
                Encoding.UTF8.GetString((byte[])failed.BasicProperties.Headers!["MT-Fault-ExceptionType"]!));
        }
        Assert.Equal(0, await EffectsAsync(layout, name));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task MessageWithoutAnId_UnderAScheduledRedeliveryThatDoesNotIgnoreIt_IsRefusedAgain(OutboxStorageLayout layout)
    {
        var script = new Script();
        await using var bus = await StartAsync(layout, Inbox.Consumer, script, e => Redeliver(e, Redelivery.Scheduled));
        var name = Name();

        await PublishWithoutIdAsync(bus.Queue, name);
        await Polling.WaitUntil(() => Volatile.Read(ref script.Finished) >= 2, "the delivery and its redelivery finished");

        await using var connection = await broker.ConnectAmqp091Async();
        var failed = await GetFailedAsync(connection, bus.Queue);
        Assert.Equal(typeof(InboxMessageIdMissingException).FullName,
            Encoding.UTF8.GetString((byte[])failed.BasicProperties.Headers!["MT-Fault-ExceptionType"]!));
        Assert.Equal(0, await EffectsAsync(layout, name));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Batch_WithADuplicateANewMessageAndARepeat_HandsOverEachNewMessageOnce(OutboxStorageLayout layout)
    {
        var script = new Script();
        await using var bus = await StartBatchAsync(layout, script);
        var (old, fresh, repeated) = (Name(), Name(), Name());
        var oldId = Guid.NewGuid();
        var repeatedId = Guid.NewGuid();
        await bus.PublishAsync(new OrdinaryOrderPlaced(old), oldId);
        await Polling.WaitUntil(() => Volatile.Read(ref script.Finished) >= 1, "the first message finished");

        // One batch: the old message again under its id, a new one, and a new one twice under one id.
        await bus.PublishAsync(new OrdinaryOrderPlaced(old), oldId);
        await bus.PublishAsync(new OrdinaryOrderPlaced(fresh));
        await bus.PublishAsync(new OrdinaryOrderPlaced(repeated), repeatedId);
        await bus.PublishAsync(new OrdinaryOrderPlaced(repeated), repeatedId);
        await Polling.WaitUntil(() => Volatile.Read(ref script.Finished) >= 5, "the batch finished");

        Assert.Equal([[old], [fresh, repeated]], script.Batches.ToArray());
        Assert.Equal(1, await EffectsAsync(layout, old));
        Assert.Equal(1, await EffectsAsync(layout, fresh));
        Assert.Equal(1, await EffectsAsync(layout, repeated));
        Assert.Equal([BatchId], await MarkersAsync(layout, oldId));
        Assert.Equal([BatchId], await MarkersAsync(layout, repeatedId));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Batch_WithAMessageWithoutAnId_FailsWhole_AndCommitsNothing(OutboxStorageLayout layout)
    {
        var script = new Script();
        await using var bus = await StartBatchAsync(layout, script);
        var (old, fresh, withoutId) = (Name(), Name(), Name());
        var oldId = Guid.NewGuid();
        var freshId = Guid.NewGuid();
        await bus.PublishAsync(new OrdinaryOrderPlaced(old), oldId);
        await Polling.WaitUntil(() => Volatile.Read(ref script.Finished) >= 1, "the first message finished");

        await bus.PublishAsync(new OrdinaryOrderPlaced(old), oldId);
        await bus.PublishAsync(new OrdinaryOrderPlaced(fresh), freshId);
        await PublishWithoutIdAsync(bus.Queue, withoutId);
        await bus.PublishAsync(new OrdinaryOrderPlaced(fresh), freshId);
        await Polling.WaitUntil(() => Volatile.Read(ref script.Finished) >= 5, "the batch finished");

        Assert.Equal([[old]], script.Batches.ToArray());
        Assert.Equal(0, await EffectsAsync(layout, fresh));
        Assert.Empty(await MarkersAsync(layout, freshId));
        await using var connection = await broker.ConnectAmqp091Async();
        var failed = await GetFailedAsync(connection, bus.Queue);
        Assert.Equal(typeof(InboxMessageIdMissingException).FullName,
            Encoding.UTF8.GetString((byte[])failed.BasicProperties.Headers!["MT-Fault-ExceptionType"]!));
    }

    public static TheoryData<OutboxStorageLayout> Layouts => new(OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split);

    public static TheoryData<OutboxStorageLayout, Inbox> InboxCases
    {
        get
        {
            var data = new TheoryData<OutboxStorageLayout, Inbox>();
            foreach (var layout in new[] { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split })
            {
                data.Add(layout, Inbox.Filter);
                data.Add(layout, Inbox.Consumer);
            }
            return data;
        }
    }

    public static TheoryData<OutboxStorageLayout, Inbox, Redelivery> RedeliveryCases
    {
        get
        {
            var data = new TheoryData<OutboxStorageLayout, Inbox, Redelivery>();
            foreach (var row in InboxCases)
            {
                data.Add((OutboxStorageLayout)row[0], (Inbox)row[1], Redelivery.Scheduled);
                data.Add((OutboxStorageLayout)row[0], (Inbox)row[1], Redelivery.Delayed);
                data.Add((OutboxStorageLayout)row[0], (Inbox)row[1], Redelivery.DelayedNewId);
            }
            return data;
        }
    }

    public static TheoryData<OutboxStorageLayout, Redelivery, bool> NoIdRedeliveryCases
    {
        get
        {
            var data = new TheoryData<OutboxStorageLayout, Redelivery, bool>();
            foreach (var layout in new[] { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split })
            foreach (var redelivery in new[] { Redelivery.Scheduled, Redelivery.DelayedNewId })
            foreach (var rawJson in new[] { false, true })
                data.Add(layout, redelivery, rawJson);
            return data;
        }
    }

    // A zero interval: the test broker has no delayed-message plug-in. The new message id and the header are the same.
    private static void Redeliver(IReceiveEndpointConfigurator e, Redelivery redelivery, Action<IRetryConfigurator>? more = null)
    {
        if (redelivery == Redelivery.Scheduled)
            e.UseScheduledRedelivery(r =>
            {
                r.Immediate(1);
                more?.Invoke(r);
            });
        else
            e.UseDelayedRedelivery(r =>
            {
                r.Immediate(1);
                r.ReplaceMessageId = redelivery == Redelivery.DelayedNewId;
                more?.Invoke(r);
            });
    }

    // The redelivery filter reports the failed delivery consumed too, so count the inbox consumer's own reports only.
    private static int InboxCompletions(Script script) => script.Completed.Count(t =>
        t.Contains(nameof(FilteredConsumer), StringComparison.Ordinal) || t.Contains(nameof(OrderConsumer), StringComparison.Ordinal) ||
        t.Contains(nameof(InboxFilter<>), StringComparison.Ordinal));

    private static int InboxIdOf(Inbox inbox) => inbox == Inbox.Filter ? FilterId : ConsumerId;

    private static string Name() => Guid.NewGuid().ToString("N");

    /// <summary>The next message in the error queue of <paramref name="queue"/>. MassTransit declares that queue only when it moves
    /// the first message there, after the consumer is done. Until then the broker answers 404 and closes the channel.</summary>
    private static async Task<Amqp091.BasicGetResult> GetFailedAsync(Amqp091.IConnection connection, string queue)
    {
        var patience = TimeSpan.FromSeconds(30);
        var deadline = DateTime.UtcNow + patience;
        while (true)
        {
            await using var channel = await connection.CreateChannelAsync();
            try { return await RabbitMqPublisherFixture.GetAsync(channel, queue + "_error", patience); }
            catch (Amqp091.Exceptions.OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 404 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }
        }
    }

    /// <summary>A MassTransit envelope, or raw JSON, with no message id, in the body or in the AMQP properties.</summary>
    private async Task PublishWithoutIdAsync(string queue, string name, bool rawJson = false)
    {
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        var message = "{\"name\":\"" + name + "\"}";
        var body = Encoding.UTF8.GetBytes(rawJson ? message
            : "{\"messageType\":[\"urn:message:" + typeof(OrdinaryOrderPlaced).Namespace + ":" + nameof(OrdinaryOrderPlaced) +
              "\"],\"message\":" + message + "}");
        var contentType = rawJson ? "application/json" : "application/vnd.masstransit+json";
        await channel.BasicPublishAsync(queue, "", false, new Amqp091.BasicProperties { ContentType = contentType }, body);
    }

    private async Task<int> EffectsAsync(OutboxStorageLayout layout, string name)
    {
        await using var db = databases.Factory(layout).CreateDbContext();
        return await db.Products.CountAsync(x => x.Name == "effect-" + name);
    }

    private async Task<int[]> MarkersAsync(OutboxStorageLayout layout, Guid id)
    {
        await using var db = databases.Factory(layout).CreateDbContext();
        return await db.InboxMessages.Where(x => x.MessageId == id).Select(x => x.ConsumerId).ToArrayAsync();
    }

    private Task<Bus> StartAsync(OutboxStorageLayout layout, Inbox inbox, Script script, Action<IReceiveEndpointConfigurator>? endpoint = null) =>
        StartBusAsync(layout, script, (cfg, queue) =>
        {
            if (inbox == Inbox.Filter)
            {
                cfg.AddConsumer<FilteredConsumer>((context, c) =>
                        c.Message<OrdinaryOrderPlaced>(m => m.UseFilter(new InboxFilter<OrdinaryOrderPlaced>(context, FilterId))))
                    .Endpoint(e => e.Name = queue);
            }
            else
            {
                cfg.AddConsumer<OrderConsumer>().Endpoint(e => e.Name = queue);
            }
            cfg.AddConsumer<FlakyConsumer>().Endpoint(e => e.Name = queue);
            cfg.AddConfigureEndpointsCallback((_, _, e) => endpoint?.Invoke(e));
        });

    private Task<Bus> StartBatchAsync(OutboxStorageLayout layout, Script script) =>
        StartBusAsync(layout, script, (cfg, queue) =>
            cfg.AddConsumer<OrderBatchConsumer>(c => c.Options<BatchOptions>(o => o.SetMessageLimit(4).SetTimeLimit(TimeSpan.FromSeconds(3))))
                .Endpoint(e =>
                {
                    e.Name = queue;
                    e.PrefetchCount = 16;
                }));

    private async Task<Bus> StartBusAsync(OutboxStorageLayout layout, Script script, Action<IBusRegistrationConfigurator, string> consumers)
    {
        var factory = databases.Factory(layout);
        var queue = "inbox-ordinary-" + Guid.NewGuid().ToString("N")[..8];
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(script);
        services.AddScoped(_ => factory.CreateDbContext());
        services.AddScoped<OutboxDbContext>(sp => sp.GetRequiredService<FirstMicroserviceDbContext>());
        services.AddInboxServices();
        services.AddMassTransit(cfg =>
        {
            consumers(cfg, queue);
            cfg.UsingRabbitMq((context, b) =>
            {
                b.Host(new Uri(broker.ConnectionString));
                b.UseDelayedMessageScheduler();
                b.ConfigureEndpoints(context);
            });
        });
        var provider = services.BuildServiceProvider(validateScopes: true);
        var bus = provider.GetRequiredService<IBusControl>();
        bus.ConnectReceiveObserver(new FinishedDeliveries(script));
        await bus.StartAsync(new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token);
        return new Bus(provider, bus, queue);
    }

    /// <summary>Counts deliveries that left the receive pipe, consumed, faulted or moved.</summary>
    private sealed class FinishedDeliveries(Script script) : IReceiveObserver
    {
        public Task PostReceive(ReceiveContext context)
        {
            Interlocked.Increment(ref script.Finished);
            return Task.CompletedTask;
        }

        public Task ReceiveFault(ReceiveContext context, Exception exception)
        {
            Interlocked.Increment(ref script.Finished);
            return Task.CompletedTask;
        }

        public Task PreReceive(ReceiveContext context) => Task.CompletedTask;
        public Task PostConsume<T>(ConsumeContext<T> context, TimeSpan duration, string consumerType) where T : class
        {
            script.Completed.Enqueue(consumerType);
            return Task.CompletedTask;
        }

        public Task ConsumeFault<T>(ConsumeContext<T> context, TimeSpan duration, string consumerType, Exception exception)
            where T : class => Task.CompletedTask;
    }

    private sealed class Bus(ServiceProvider provider, IBusControl bus, string queue) : IAsyncDisposable
    {
        public string Queue => queue;

        public async Task PublishAsync(OrdinaryOrderPlaced message, Guid? messageId = null)
        {
            var endpoint = await bus.GetSendEndpoint(new Uri("queue:" + queue));
            await endpoint.Send(message, context => { if (messageId is { } id) context.MessageId = id; });
        }

        public async ValueTask DisposeAsync()
        {
            await bus.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);
            await provider.DisposeAsync();
        }
    }
}
