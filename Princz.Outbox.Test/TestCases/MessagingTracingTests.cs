using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Messaging;
using Princz.Messaging.EntityFrameworkCore;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using RabbitMQ.Client;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.TestCases;

// An ActivityListener is process-wide, and other classes measure the path without one.
[CollectionDefinition("MessagingTracing", DisableParallelization = true)]
public sealed class MessagingTracingCollection : ICollectionFixture<RabbitMqPublisherFixture>;

/// <summary>The trace from the publisher over the handler to its events: the spans as a listener gets them, and the events as they are stored
/// and sent.</summary>
[Collection("MessagingTracing")]
public sealed class MessagingTracingTests(TestDbInDockerFixture fixture, RabbitMqPublisherFixture broker, ITestOutputHelper output)
    : TestDbTestBase(fixture), IAsyncLifetime
{
    [Message("trace.placed.v1")]
    public sealed record Placed(int Number);

    [Message("trace.shipped.v1")]
    public sealed record Shipped(int Number);

    public sealed record Traced(Guid Message, int Number);

    public sealed record TracedWithCorrelation(Guid Message, Guid? CorrelationId) : IOutboxCorrelated;

    public sealed class Ship : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct)
        {
            context.Publish(new Shipped(message.Number));
            return ValueTask.CompletedTask;
        }
    }

    [Handler(Queue = "trace-in-transaction")]
    public sealed class ShipInTransaction : IHandleInTransaction<Placed>
    {
        public ValueTask HandleAsync(Placed message, TransactionContext context, CancellationToken ct)
        {
            context.Publish(new Shipped(message.Number));
            return ValueTask.CompletedTask;
        }
    }

    private const int ConsumerId = 7_913;
    private const int TracedTypeId = 9878, CorrelatedTypeId = 9879;
    private static readonly JsonTypeInfo<Placed> Json = (JsonTypeInfo<Placed>)JsonSerializerOptions.Default.GetTypeInfo(typeof(Placed));
    private readonly ConcurrentQueue<Activity> _spans = new();
    private readonly ConcurrentQueue<int> _calls = new();

    public async Task InitializeAsync()
    {
        MessageTypeHelper.Add(TracedTypeId, typeof(Traced));
        MessageTypeHelper.Add(CorrelatedTypeId, typeof(TracedWithCorrelation));
        await ExecuteAsync($"""
            CREATE TABLE IF NOT EXISTS trace_deferred (number int UNIQUE DEFERRABLE INITIALLY DEFERRED);
            CREATE SEQUENCE IF NOT EXISTS trace_failures;
            CREATE OR REPLACE FUNCTION trace_fail(times int) RETURNS int LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('trace_failures') <= times THEN RAISE EXCEPTION 'failed' USING ERRCODE = '40001'; END IF;
                RETURN 1;
            END $$;
            ALTER SEQUENCE trace_failures RESTART;
            {TestLayout.Tables.Truncate};
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public void Names_AreWhatApplicationsSubscribeTo() =>
        Assert.Equal(("Princz.Messaging", "Princz.Outbox"), (MessagingInstrumentation.ActivitySourceName, MessagingInstrumentation.MeterName));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MessageAlone_HasASpanBelowItsPublisher_WhichItsEventsContinue(bool inTransaction)
    {
        using var listener = Listen();
        await using var source = Source();
        using var processor = Processor(source, inTransaction);
        processor.Tags = [new("messaging.system.name", "test")];
        var parent = NewParent();
        var group = Group(parent.Header);

        await processor.ProcessAsync(group, default);

        var span = Assert.Single(_spans);
        Assert.Equal(("inbox.process", ActivityKind.Consumer), (span.OperationName, span.Kind));
        Assert.Equal((parent.Trace, parent.Span), (span.TraceId.ToString(), span.ParentSpanId.ToString()));
        Assert.True(span.HasRemoteParent);
        Assert.Empty(span.Links);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
        Assert.True(span.Duration > TimeSpan.Zero);
        Assert.Equal(new Dictionary<string, object?>
        {
            ["messaging.system.name"] = "test", ["messaging.operation.name"] = "process", ["messaging.operation.type"] = "process",
            ["messaging.message.id"] = group[0].MessageId.ToString(), ["inbox.handler"] = group[0].Route.HandlerType.FullName,
            ["inbox.outcome"] = "acknowledged",
        }, span.TagObjects.ToDictionary());
        Assert.Equal(span.Id, await TraceParentOfEventAsync(group[0]));
        Assert.Null(Activity.Current);
    }

    [Fact]
    public async Task GroupWithOneOutcome_HasItOnItsSpan()
    {
        using var listener = Listen();
        await using var source = Source();
        using var processor = Processor(source, inTransaction: false);

        await processor.ProcessAsync(Group(NewParent().Header, null), default);

        var span = Assert.Single(_spans);
        Assert.Equal((2, "acknowledged"), (span.GetTagItem("messaging.batch.message_count"), span.GetTagItem("inbox.outcome")));
    }

    // The span of the group has a trace of its own. Its events must not get into it, or two unrelated orders would be one trace.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Group_HasOneSpanWithALinkToEachPublisher_AndEachEventKeepsTheTraceOfItsMessage(bool inTransaction)
    {
        using var listener = Listen();
        await using var source = Source();
        using var processor = Processor(source, inTransaction);
        var (first, second) = (NewParent(), NewParent("00"));
        var group = Group(first.Header, null, second.Header, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-0g", "ff" + first.Header[2..], "", first.Header + "-more");
        group.Add(new() { MessageId = group[0].MessageId, Route = group[0].Route, Body = group[0].Body, TraceParent = group[0].TraceParent });

        await processor.ProcessAsync(group, default);

        Assert.All(group, delivery => Assert.Equal(Settlement.Acknowledge, delivery.Settlement));
        var span = Assert.Single(_spans);
        Assert.Equal(default, span.ParentSpanId);
        Assert.Equal([(first.Trace, first.Span), (second.Trace, second.Span)],
            span.Links.Select(link => (link.Context.TraceId.ToString(), link.Context.SpanId.ToString())));
        Assert.Equal((8, "mixed", 7, 1), (span.GetTagItem("messaging.batch.message_count"), span.GetTagItem("inbox.outcome"),
            span.GetTagItem("inbox.outcome.acknowledged"), span.GetTagItem("inbox.outcome.duplicate")));
        Assert.Null(span.GetTagItem("messaging.message.id"));
        Assert.Equal(new[] { first.Header, span.Id, second.Header, span.Id, span.Id, span.Id, span.Id }, await TraceParentsOfEventsAsync(group[..7]));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task SpanThatIsNotSampled_LeavesTheTraceToTheEvents(bool inTransaction, int size)
    {
        using var listener = Listen(ActivitySamplingResult.None);
        await using var source = Source();
        using var processor = Processor(source, inTransaction);
        var parents = Enumerable.Range(0, size).Select(_ => NewParent()).ToArray();
        var group = Group([.. parents.Select(parent => parent.Header)]);

        await processor.ProcessAsync(group, default);

        Assert.Empty(_spans);
        Assert.Equal(parents.Select(parent => parent.Header), await TraceParentsOfEventsAsync(group));
    }

    // The save stores them without the message at hand, so they have only what is current.
    [Theory]
    [InlineData(ActivitySamplingResult.AllDataAndRecorded)]
    [InlineData(ActivitySamplingResult.None)]
    public async Task EventOfAContextOfEfCore_ContinuesTheSpan_AndHasNoTraceWithoutOne(ActivitySamplingResult sampling)
    {
        var writer = new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, layout: TestLayout.Current, schema: TestSchema.Current);
        await using var services = new ServiceCollection().AddDbContextPool<EntityFrameworkHandlerTests.JobsDb>(options => NpgsqlDbContextOptionsBuilderExtensions
            .UseNpgsql(options, TestDbContextFactory.ConnectionString)
            .AddInterceptors(new OutboxSaveChangesInterceptor(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System))).BuildServiceProvider();
        using var listener = Listen(sampling);
        await using var source = Source();
        using var processor = new GroupProcessor(source, writer, ConsumerId, null, TimeProvider.System, NullLogger.Instance, null,
            new([new DbContextEnlistment<EntityFrameworkHandlerTests.JobsDb>()], services.GetRequiredService<IServiceScopeFactory>()));
        var route = new TransactionRoute<Placed>(new HandlerInTransaction((placed, context, _) =>
        {
            new OutboxService().For(context.Db<EntityFrameworkHandlerTests.JobsDb>()).Stage(new Traced(context.MessageId, placed.Number));
            return ValueTask.CompletedTask;
        }), Json, IsolationLevel.ReadCommitted);
        List<Delivery> group = [new() { MessageId = OutboxMessageIds.New(), Route = route, Body = "{\"Number\":1}"u8.ToArray(), TraceParent = System.Text.Encoding.ASCII.GetBytes(NewParent().Header) }];

        await processor.ProcessAsync(group, default);

        Assert.Equal(Settlement.Acknowledge, group[0].Settlement);
        Assert.Equal(_spans.SingleOrDefault()?.Id, await TraceParentOfEventAsync(group[0]));
        Assert.Equal(sampling == ActivitySamplingResult.None ? 0 : 1, _spans.Count);
    }

    // As a sampler that follows its parent answers. The next service must hear of the decision, or it would begin half a trace.
    [Fact]
    public async Task PublisherThatWasNotSampled_StaysSo_InTheEvent()
    {
        using var listener = Listen(ActivitySamplingResult.PropagationData);
        await using var source = Source();
        using var processor = Processor(source);
        var parent = NewParent("00");
        var group = Group(parent.Header);

        await processor.ProcessAsync(group, default);

        var span = Assert.Single(_spans);
        Assert.False(span.Recorded);
        Assert.Empty(span.TagObjects);
        Assert.Equal($"00-{parent.Trace}-{span.SpanId}-00", await TraceParentOfEventAsync(group[0]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutAListener_NoTraceIsRead_AndNoneIsStored(bool inTransaction)
    {
        await using var source = Source();
        using var processor = Processor(source, inTransaction);
        var group = Group(NewParent().Header);
        await processor.ProcessAsync(group, default);
        Assert.Null(await TraceParentOfEventAsync(group[0]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MessageThatIsTriedAgain_KeepsItsTrace_AndEachDeliveryHasOneSpan(bool inTransaction)
    {
        using var listener = Listen();
        await using var source = Source();
        var fail = true;
        using var processor = inTransaction
            ? Processor(source, async (placed, context, ct) =>
            {
                context.Publish(new Traced(context.MessageId, placed.Number));
                await using var command = new NpgsqlCommand("SELECT trace_fail(2)", context.Connection, context.Transaction);
                await command.ExecuteNonQueryAsync(ct);
                if (fail) throw new InvalidOperationException("Not today.");
            })
            : Processor(source, (placed, context) =>
            {
                context.Publish(new Traced(context.MessageId, placed.Number));
                // Names no message, so each is tried alone.
                if (_calls.Count == 1) context.Execute($"INSERT INTO trace_deferred VALUES ({1}), ({1})");
                if (fail && _calls.Count == 3) throw new InvalidOperationException("Not today.");
            });
        var parents = new[] { NewParent(), NewParent() };
        var group = Group([.. parents.Take(inTransaction ? 1 : 2).Select(parent => parent.Header)]);

        await processor.ProcessAsync(group, default);
        fail = false;
        await processor.ProcessAsync(group[..1], default);

        Assert.Equal(inTransaction ? 4 : 5, _calls.Count);
        Assert.Equal(2, _spans.Count);
        var (first, second) = (_spans.First(), _spans.Last());
        Assert.Equal((ActivityStatusCode.Error, typeof(InvalidOperationException).FullName), (first.Status, first.GetTagItem("error.type")));
        Assert.Equal(inTransaction ? "rejected" : "mixed", first.GetTagItem("inbox.outcome"));
        Assert.Equal((ActivityStatusCode.Unset, "acknowledged", null), (second.Status, second.GetTagItem("inbox.outcome"), second.GetTagItem("error.type")));
        Assert.Equal(parents[0].Span, second.ParentSpanId.ToString());
        Assert.Equal(second.Id, await TraceParentOfEventAsync(group[0]));
        if (!inTransaction) Assert.Equal(parents[1].Header, await TraceParentOfEventAsync(group[1]));
    }

    [Fact]
    public async Task Outcome_SaysWhatTheBrokerIsTold()
    {
        using var listener = Listen();
        await using var source = Source();
        using var processor = Processor(source);
        var group = Group(null, null);
        await processor.ProcessAsync(group[..1], default);
        await processor.ProcessAsync(group[..1], default);
        group[1].Body = "?"u8.ToArray();
        await processor.ProcessAsync(group[1..], default);
        await using var away = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Include Failed Batched Command=true");
        using var other = Processor(away, limits: new() { Outage = TimeSpan.FromMilliseconds(1) });
        await other.ProcessAsync(Group([null]), default);
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        await other.ProcessAsync(Group([null]), canceled.Token);

        Assert.Equal([("acknowledged", ActivityStatusCode.Unset), ("duplicate", ActivityStatusCode.Unset), ("dead_lettered", ActivityStatusCode.Error),
            ("returned", ActivityStatusCode.Error), ("returned", ActivityStatusCode.Unset)], _spans.Select(span => ((string)span.GetTagItem("inbox.outcome")!, span.Status)));
    }

    [Fact]
    public async Task ActivityOfTheHandler_IsTheParentOfAnEvent_OnlyInTheTraceOfItsMessage()
    {
        using var listener = Listen();
        await using var source = Source();
        string? child = null;
        using var processor = Processor(source, (placed, context) =>
        {
            using var own = new Activity("own") { ActivityTraceFlags = ActivityTraceFlags.Recorded };
            if (placed.Number == 1) own.SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
            own.Start();
            if (placed.Number == 0) child = own.Id;
            context.Publish(new Traced(context.MessageId, placed.Number));
        });
        var parent = NewParent();
        var group = Group(parent.Header, parent.Header);

        await processor.ProcessAsync(group[..1], default);
        await processor.ProcessAsync(group[1..], default);

        Assert.Equal(child, await TraceParentOfEventAsync(group[0]));
        Assert.Equal(parent.Header, await TraceParentOfEventAsync(group[1]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Event_TakesTheCorrelationIdOfItsMessage_UnlessItOrTheCallHasOne(bool inTransaction)
    {
        await using var source = Source();
        var (own, given) = (Guid.NewGuid(), Guid.NewGuid());
        using var processor = inTransaction
            ? Processor(source, (placed, context, _) =>
            {
                Publish((message, options) => context.Publish(message, options), context.MessageId, placed.Number);
                return ValueTask.CompletedTask;
            })
            : Processor(source, (placed, context) => Publish((message, options) => context.Publish(message, options), context.MessageId, placed.Number));
        var group = Group(null, null, null, null, null);
        for (var i = 0; i < 4; i++) group[i].CorrelationId = Guid.NewGuid();

        await processor.ProcessAsync(group, default);

        Assert.Equal([group[0].CorrelationId, own, given, group[3].CorrelationId, null],
            await Task.WhenAll(group.Select(delivery => StoredAsync<Guid?>("correlation_id", delivery))));

        void Publish(Func<TracedWithCorrelation, OutboxPublishOptions?, Guid> publish, Guid id, int number) =>
            publish(new(id, number is 1 or 2 ? own : null), number == 2 ? new() { CorrelationId = given } : null);
    }

    [Theory]
    [InlineData("sample")]
    [InlineData("start")]
    [InlineData("stop")]
    public async Task ListenerThatThrows_ChangesNothingForTheMessages(string when)
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MessagingInstrumentation.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => when == "sample" ? throw new InvalidOperationException() : ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = _ => { if (when == "start") throw new InvalidOperationException(); },
            ActivityStopped = _ => { if (when == "stop") throw new InvalidOperationException(); },
        };
        ActivitySource.AddActivityListener(listener);
        await using var source = Source();
        using var processor = Processor(source);
        var parent = NewParent();
        var group = Group(parent.Header);

        Assert.True(await processor.ProcessAsync(group, default));

        Assert.Equal(Settlement.Acknowledge, group[0].Settlement);
        Assert.Equal(parent.Trace, (await TraceParentOfEventAsync(group[0]))![3..35]);
    }

    // On the real broker, with one object for all of them: what one message had must not reach the next.
    [Fact]
    public async Task ReusedDelivery_BringsNothingFromTheMessageBefore()
    {
        using var listener = Listen();
        await using var source = Source();
        var name = "trace.reuse." + Guid.NewGuid().ToString("N");
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true));
        var queue = new RabbitMqQueue(name);
        await queue.DeclareAsync(channel, [name], default);
        await using var receiver = Receiver(source, name, queue);
        await receiver.StartAsync(default);

        var (parent, last, correlation) = (NewParent(), NewParent(), Guid.NewGuid());
        var ids = new List<Guid>();
        await SendAsync(Encoding.UTF8.GetBytes(parent.Header), correlation.ToString());
        await SendAsync(null, null);
        await SendAsync("00-nonsense"u8.ToArray(), "nonsense");
        await SendAsync(42, Guid.Empty.ToString());
        await SendAsync(Encoding.UTF8.GetBytes(last.Header), null);
        await receiver.StopAsync(default);
        await channel.QueueDeleteAsync(queue.Name);
        await channel.QueueDeleteAsync(queue.DeadLetterName);
        await channel.ExchangeDeleteAsync(name);

        var spans = _spans.ToArray();
        Assert.Equal(5, spans.Length);
        Assert.Equal([parent.Span, "0000000000000000", "0000000000000000", "0000000000000000", last.Span], spans.Select(span => span.ParentSpanId.ToString()));
        Assert.Equal(5, spans.Select(span => span.TraceId).Distinct().Count());
        Assert.All(spans, span => Assert.Equal(("rabbitmq", queue.Name), (span.GetTagItem("messaging.system.name"), span.GetTagItem("messaging.destination.name"))));
        var deliveries = ids.Select(id => new Delivery { MessageId = id }).ToArray();
        Assert.Equal(spans.Select(span => span.Id), await TraceParentsOfEventsAsync(deliveries));
        Assert.Equal([correlation, null, null, null, null], await Task.WhenAll(deliveries.Select(delivery => StoredAsync<Guid?>("correlation_id", delivery))));

        async Task SendAsync(object? traceParent, string? correlationId)
        {
            ids.Add(OutboxMessageIds.New());
            var properties = new BasicProperties { MessageId = ids[^1].ToString(), Type = name };
            if (traceParent is not null) properties.Headers = new Dictionary<string, object?> { ["traceparent"] = traceParent };
            if (correlationId is not null) properties.CorrelationId = correlationId;
            await channel.BasicPublishAsync(name, "", true, properties, JsonSerializer.SerializeToUtf8Bytes(new Placed(ids.Count)));
            await Polling.WaitUntil(() => _spans.Count == ids.Count && receiver.Session!.OutstandingCount == 0);
        }
    }

    [Fact]
    public async Task HandlerThatIsLeftBehind_EndsItsSpanWithTheSettlement_AndOnlyOnce()
    {
        using var listener = Listen();
        await using var source = Source();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limits = new GroupLimits { HandlerTimeout = TimeSpan.FromMilliseconds(100), HandlerAbort = TimeSpan.FromMilliseconds(100) };
        using var next = Processor(source);
        using var lost = Processor(source, async (_, _, _) => await release.Task, limits);
        lost.Tags = [new("messaging.system.name", "test")];
        var parent = NewParent();
        var group = Group(parent.Header);

        var running = lost.ProcessAsync(group, default).AsTask();
        await lost.LeftBehind.WaitAsync(TimeSpan.FromSeconds(20));
        await next.SettleLeftBehindAsync(lost, group, default);

        var span = Assert.Single(_spans);
        Assert.Equal(("rejected", typeof(TimeoutException).FullName, "test"),
            (span.GetTagItem("inbox.outcome"), span.GetTagItem("error.type"), span.GetTagItem("messaging.system.name")));
        Assert.Equal(parent.Span, span.ParentSpanId.ToString());
        release.SetResult();
        Assert.False(await running);
        Assert.Single(_spans);
    }

    // The loop of a worker lives as long as the host, and an activity around the start of the host would live as long.
    [Fact]
    public async Task ActivityAroundTheStart_IsNoTraceOfTheMessages()
    {
        await using var source = Source();
        var name = "trace.start." + Guid.NewGuid().ToString("N");
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true));
        var queue = new RabbitMqQueue(name);
        await queue.DeclareAsync(channel, [name], default);
        await using var receiver = Receiver(source, name, queue);
        using (new Activity("start") { ActivityTraceFlags = ActivityTraceFlags.Recorded }.Start()) await receiver.StartAsync(default);
        var id = OutboxMessageIds.New();
        await channel.BasicPublishAsync(name, "", true, new BasicProperties { MessageId = id.ToString(), Type = name }, JsonSerializer.SerializeToUtf8Bytes(new Placed(1)));
        await Polling.WaitUntil(() => !_calls.IsEmpty);
        await receiver.StopAsync(default);
        await channel.QueueDeleteAsync(queue.Name);
        await channel.QueueDeleteAsync(queue.DeadLetterName);
        await channel.ExchangeDeleteAsync(name);
        Assert.Null(await TraceParentOfEventAsync(new() { MessageId = id }));
    }

    // Only what an application writes, and the header as another service gets it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeaderOnTheWire_IsTheSpanOfTheHandler_InTheTraceOfThePublisher(bool inTransaction)
    {
        using var listener = Listen();
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeleteAsync("trace.placed.v1");
        await channel.ExchangeDeleteAsync("trace.shipped.v1");
        var builder = Host.CreateEmptyApplicationBuilder(new());
        builder.Services.AddLogging().AddTestSchema().AddOutboxStorageLayout(TestLayout.Current);
        builder.Services.AddMessaging(m => (inTransaction ? m.AddHandler<ShipInTransaction>() : m.AddHandler<Ship>()).AddMessage<Shipped>()
            .ForService("trace-" + Guid.NewGuid().ToString("N")).UseNpgsql(TestDbContextFactory.ConnectionString).UseRabbitMq(new Uri(broker.ConnectionString)));
        using var host = builder.Build();
        await host.StartAsync();
        await channel.ExchangeDeclareAsync("trace.shipped.v1", ExchangeType.Fanout, durable: true);
        var received = (await channel.QueueDeclareAsync()).QueueName;
        await channel.QueueBindAsync(received, "trace.shipped.v1", "");

        using var publisher = new Activity("publisher") { ActivityTraceFlags = ActivityTraceFlags.Recorded };
        publisher.Start();
        var correlation = Guid.NewGuid();
        await using (var open = await host.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
        await using (var transaction = await open.BeginTransactionAsync())
        {
            var outbox = host.Services.GetRequiredService<IOutbox>();
            await outbox.For(open, transaction).InsertAsync(new Placed(1), options: new() { CorrelationId = correlation });
            await outbox.CommitAsync(open, transaction);
        }
        publisher.Stop();
        var message = await RabbitMqPublisherFixture.GetAsync(channel, received, TimeSpan.FromSeconds(30));
        await host.StopAsync();

        var span = Assert.Single(_spans);
        Assert.Equal((publisher.TraceId, publisher.SpanId), (span.TraceId, span.ParentSpanId));
        Assert.Equal(span.Id, Encoding.UTF8.GetString((byte[])message.BasicProperties.Headers!["traceparent"]!));
        Assert.Equal(correlation.ToString(), message.BasicProperties.CorrelationId);
    }

    // Without a listener a message with a trace must cost what one without costs. The two alternate, so that a noisy round hits both.
    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public async Task WithoutAListener_ATraceCostsAtMost16Bytes(int size)
    {
        await using var source = Source(maxAutoPrepare: 20);
        using var processor = Processor(source, static (placed, context) => context.Publish(new Traced(context.MessageId, placed.Number)), count: false);
        var extra = await WarmAllocation.MeasureAsync(async () =>
        {
            var (without, with) = await MeasureAsync(processor, size);
            output.WriteLine($"{size}: {without:F0} B without a trace, {with:F0} B with one");
            return Math.Abs(with - without);
        }, 16);
        Assert.InRange(extra, 0, 16);
    }

    // No limit: the numbers are for the design document.
    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public async Task WithAListener_TheCostIsReported(int size)
    {
        await using var source = Source(maxAutoPrepare: 20);
        using var processor = Processor(source, static (placed, context) => context.Publish(new Traced(context.MessageId, placed.Number)), count: false);
        for (var i = 0; i < 4; i++)
        {
            await MeasureAsync(processor, size);
            await Task.Delay(200);
        }
        var (without, off) = await MeasureAsync(processor, size);
        double dropped, sampled;
        using (Listen(ActivitySamplingResult.None)) dropped = (await MeasureAsync(processor, size)).With;
        using (Listen(keep: false)) sampled = (await MeasureAsync(processor, size)).With;
        output.WriteLine($"Groups of {size}: {without:F0} B, with a trace {off:F0} B; listener that drops {dropped:F0} B, that samples {sampled:F0} B");
        Assert.Empty(_spans);
    }

    private async Task<(double Without, double With)> MeasureAsync(GroupProcessor processor, int size)
    {
        const int Rounds = 200;
        string?[] none = new string?[size], parents = [.. Enumerable.Range(0, size).Select(_ => NewParent().Header)];
        var groups = Enumerable.Range(0, Rounds * 4).Select(i => Group(i % 2 == 0 ? none : parents)).ToArray();
        for (var i = 0; i < Rounds * 2; i++) await processor.ProcessAsync(groups[i], default);
        var used = new long[2];
        for (var i = Rounds * 2; i < groups.Length; i++)
        {
            var before = GC.GetTotalAllocatedBytes(precise: true);
            await processor.ProcessAsync(groups[i], default);
            used[i % 2] += GC.GetTotalAllocatedBytes(precise: true) - before;
        }
        return (used[0] / (double)(Rounds * size), used[1] / (double)(Rounds * size));
    }

    private sealed record Parent(string Header)
    {
        public string Trace => Header[3..35];

        public string Span => Header[36..52];
    }

    private static Parent NewParent(string flags = "01") => new($"00-{ActivityTraceId.CreateRandom()}-{ActivitySpanId.CreateRandom()}-{flags}");

    private ActivityListener Listen(ActivitySamplingResult result = ActivitySamplingResult.AllDataAndRecorded, bool keep = true)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MessagingInstrumentation.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => result,
            ActivityStopped = keep ? _spans.Enqueue : null,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private sealed class Handler(Func<Placed, MessageContext, CancellationToken, ValueTask> handle) : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct) => handle(message, context, ct);
    }

    private sealed class HandlerInTransaction(Func<Placed, TransactionContext, CancellationToken, ValueTask> handle) : IHandleInTransaction<Placed>
    {
        public ValueTask HandleAsync(Placed message, TransactionContext context, CancellationToken ct) => handle(message, context, ct);
    }

    private HandlerRoute _route = null!;

    /// <summary>With a handler that publishes one event.</summary>
    private GroupProcessor Processor(NpgsqlDataSource source, bool inTransaction = false, GroupLimits? limits = null) => inTransaction
        ? Processor(source, (placed, context, _) =>
        {
            context.Publish(new Traced(context.MessageId, placed.Number));
            return ValueTask.CompletedTask;
        }, limits)
        : Processor(source, (placed, context) => context.Publish(new Traced(context.MessageId, placed.Number)), limits: limits);

    private GroupProcessor Processor(NpgsqlDataSource source, Action<Placed, MessageContext> handle, bool count = true, GroupLimits? limits = null)
    {
        _route = new HandlerRoute<Placed>(new Handler((placed, context, _) =>
        {
            if (count) _calls.Enqueue(placed.Number);
            handle(placed, context);
            return ValueTask.CompletedTask;
        }), Json);
        return New(source, limits);
    }

    private GroupProcessor Processor(NpgsqlDataSource source, Func<Placed, TransactionContext, CancellationToken, ValueTask> handle, GroupLimits? limits = null)
    {
        _route = new TransactionRoute<Placed>(new HandlerInTransaction((placed, context, ct) =>
        {
            _calls.Enqueue(placed.Number);
            return handle(placed, context, ct);
        }), Json, IsolationLevel.ReadCommitted);
        return New(source, limits);
    }

    private static GroupProcessor New(NpgsqlDataSource source, GroupLimits? limits) => new(source, new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer,
        TimeProvider.System, null, TestLayout.Current, schema: TestSchema.Current), ConsumerId, limits, TimeProvider.System, NullLogger.Instance);

    private RabbitMqReceiver Receiver(NpgsqlDataSource source, string name, RabbitMqQueue queue)
    {
        using var _ = Processor(source, (placed, context) => context.Publish(new TracedWithCorrelation(context.MessageId, null)));
        return new(new ConnectionFactory { Uri = new Uri(broker.ConnectionString) }, new RabbitMqReceiverOptions { Queue = queue, Workers = 1, GroupSize = 1 },
            new Dictionary<string, HandlerRoute> { [name] = _route }, () => New(source, null), TimeProvider.System, NullLogger.Instance);
    }

    private List<Delivery> Group(params string?[] traceParents) => [.. traceParents.Select((traceParent, number) => new Delivery
    {
        MessageId = OutboxMessageIds.New(), Route = _route, Body = JsonSerializer.SerializeToUtf8Bytes(new Placed(number)),
        TraceParent = traceParent is null ? null : Encoding.UTF8.GetBytes(traceParent),
    })];

    private Task<string?> TraceParentOfEventAsync(Delivery delivery) => StoredAsync<string?>("traceparent", delivery);

    private Task<string?[]> TraceParentsOfEventsAsync(IEnumerable<Delivery> deliveries) => Task.WhenAll(deliveries.Select(TraceParentOfEventAsync));

    /// <summary>A column of the one event that the handler of the message published.</summary>
    private async Task<T> StoredAsync<T>(string column, Delivery delivery)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(
            $"SELECT {column} FROM {TestLayout.Tables.FirstInsert} WHERE type_id IN ({TracedTypeId}, {CorrelatedTypeId}) AND convert_from(content, 'UTF8') LIKE '%{delivery.MessageId}%'");
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "No event.");
        var value = await reader.IsDBNullAsync(0) ? default! : reader.GetFieldValue<T>(0);
        Assert.False(await reader.ReadAsync(), "A second event.");
        return value;
    }

    private NpgsqlDataSource Source(int maxAutoPrepare = 0) => NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString)
    {
        IncludeFailedBatchedCommand = true, MaxAutoPrepare = maxAutoPrepare, AutoPrepareMinUsages = 1,
    }.ConnectionString);

    private async Task ExecuteAsync(string sql)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
