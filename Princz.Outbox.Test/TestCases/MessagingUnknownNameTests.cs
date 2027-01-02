using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using RabbitMQ.Client;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>When a message whose name no handler knows goes back uncounted: its age is that of the event, and never that of an id from outside.</summary>
public sealed class RabbitMqUnknownNameTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private readonly FixedClock _clock = new() { Now = Now };
    private readonly LineLogger _log = new();

    private sealed class FixedClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class LineLogger : ILogger
    {
        internal ConcurrentQueue<(int Event, string Line)> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue((eventId.Id, formatter(state, exception)));
    }

    private RabbitMqReceiver Receiver(TimeSpan? wait = null) => new(new ConnectionFactory(), new() { Queue = new("q"), UnknownNameWait = wait ?? TimeSpan.FromDays(1) },
        new Dictionary<string, HandlerRoute>(), () => throw new InvalidOperationException("Not started."), _clock, _log);

    private static Settlement Read(RabbitMqReceiver receiver, Guid id, long? timestamp, string? name = "new.name")
    {
        var properties = new BasicProperties { MessageId = id.ToString() };
        if (name is not null) properties.Type = name;
        if (timestamp is { } seconds) properties.Timestamp = new AmqpTimestamp(seconds);
        Assert.Null(receiver.Read(properties, redelivered: false, default, null!, out var settlement));
        return settlement;
    }

    // A ULID stored as a GUID has its time where a version 7 id has it.
    private static Guid IdOf(string kind) => kind switch
    {
        "v4" => Guid.Parse("ffffffff-ffff-4fff-bfff-ffffffffffff"),
        "v7 of 40 days ago" => Guid.CreateVersion7(Now.AddDays(-40)),
        "ulid of 40 days ago" => new Guid([.. BitConverter.GetBytes(Now.AddDays(-40).ToUnixTimeMilliseconds()).Reverse().Skip(2), .. "0123456789"u8], bigEndian: true),
        "v7 of now" => Guid.CreateVersion7(Now),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [InlineData("v4")]
    [InlineData("v7 of 40 days ago")]
    [InlineData("ulid of 40 days ago")]
    public void AnIdFromOutside_SaysNothing_WhenTheMessageHasATimestamp(string id) =>
        Assert.Equal(Settlement.Return, Read(Receiver(), IdOf(id), Now.ToUnixTimeSeconds()));

    [Theory]
    [InlineData(-86_399, Settlement.Return)]
    [InlineData(-86_400, Settlement.Reject)]
    [InlineData(86_399, Settlement.Return)]
    [InlineData(86_400, Settlement.Reject)]
    internal void Timestamp_CountsFromExactlyTheWait_InBothDirections(int seconds, Settlement expected) =>
        Assert.Equal(expected, Read(Receiver(), IdOf("v7 of now"), Now.ToUnixTimeSeconds() + seconds));

    // Present and wrong is no reason to believe the id.
    [Theory]
    [InlineData(-1)]
    [InlineData(long.MinValue)]
    [InlineData(long.MaxValue)]
    [InlineData(253_402_300_800)]
    // Milliseconds instead of seconds, the usual mistake.
    [InlineData(1_798_718_400_000)]
    public void TimestampOutOfRange_IsCounted(long seconds) =>
        Assert.Equal(Settlement.Reject, Read(Receiver(TimeSpan.MaxValue), IdOf("v7 of now"), seconds));

    [Theory]
    [InlineData("v7 of now", Settlement.Return)]
    [InlineData("v7 of 40 days ago", Settlement.Reject)]
    [InlineData("ulid of 40 days ago", Settlement.Reject)]
    [InlineData("v4", Settlement.Reject)]
    internal void WithoutATimestamp_TheIdTellsTheAge(string id, Settlement expected) => Assert.Equal(expected, Read(Receiver(), IdOf(id), null));

    [Fact]
    public void WaitOfZero_CountsAtOnce_AndNoWaitHelpsAMessageWithoutAName()
    {
        Assert.Equal(Settlement.Reject, Read(Receiver(TimeSpan.Zero), IdOf("v7 of now"), Now.ToUnixTimeSeconds()));
        Assert.Equal(Settlement.Reject, Read(Receiver(TimeSpan.MaxValue), IdOf("v7 of now"), Now.ToUnixTimeSeconds(), name: null));
    }

    // Counted ones come again up to the delivery limit, and there can be many.
    [Fact]
    public void Log_HasOneLineAMinuteForEachNameAndOutcome()
    {
        var receiver = Receiver();
        long young = Now.ToUnixTimeSeconds(), old = Now.AddDays(-2).ToUnixTimeSeconds();
        for (var i = 0; i < 50; i++)
        {
            Read(receiver, Guid.CreateVersion7(Now), old, "a");
            Read(receiver, Guid.CreateVersion7(Now), old, "b");
            Read(receiver, Guid.CreateVersion7(Now), young, "a");
            Read(receiver, Guid.CreateVersion7(Now), old, null);
        }
        Assert.Equal(4, _log.Lines.Count);

        _clock.Now = Now.AddSeconds(59);
        Read(receiver, Guid.CreateVersion7(Now), old, "a");
        Assert.Equal(4, _log.Lines.Count);
        _clock.Now = Now.AddSeconds(60);
        Read(receiver, Guid.CreateVersion7(Now), old, "a");
        Assert.Equal(5, _log.Lines.Count);
    }

    // Without a name in the log: a message without an id says nothing of itself.
    [Fact]
    public void MessageWithoutAGuid_IsADeadLetterAndCounted_AndLoggedOnceAMinute()
    {
        var measured = Measure("inbox.messages_without_id", out var listener);
        using var _ = listener;
        var receiver = Receiver();

        foreach (var id in new[] { null, "order-1", Guid.Empty.ToString() }) Assert.Equal(Settlement.DeadLetter, ReadId(id));
        Assert.Single(_log.Lines);
        _clock.Now = Now.AddMinutes(1);
        ReadId(null);

        Assert.Equal(2, _log.Lines.Count);
        Assert.Equal(Enumerable.Repeat("inbox.messages_without_id 1 1", 4), measured);

        Settlement ReadId(string? id)
        {
            Assert.Null(receiver.Read(new BasicProperties { MessageId = id, Type = "a" }, redelivered: false, default, null!, out var settlement));
            return settlement;
        }
    }

    // The names come from outside.
    [Fact]
    public void Log_AndItsMemory_AreBounded_WhenEachMessageHasAnotherName()
    {
        var receiver = Receiver();
        for (var i = 0; i < 10_000; i++) Read(receiver, Guid.CreateVersion7(Now), Now.ToUnixTimeSeconds(), "name " + i);
        Assert.InRange(_log.Lines.Count, 1, 200);
        // The next minute has room again.
        _clock.Now = Now.AddMinutes(1);
        Read(receiver, Guid.CreateVersion7(Now), Now.ToUnixTimeSeconds(), "another");
        Assert.Contains("another", _log.Lines.Last().Line, StringComparison.Ordinal);
    }

    [Fact]
    public void Counters_TellReturnedFromCounted_WithoutTheName()
    {
        var measured = Measure("inbox.unknown_names", out var listener);
        using var _ = listener;
        var receiver = Receiver();

        Read(receiver, IdOf("v4"), Now.ToUnixTimeSeconds());
        Read(receiver, IdOf("v4"), Now.ToUnixTimeSeconds());
        Read(receiver, IdOf("v4"), Now.AddDays(-2).ToUnixTimeSeconds());

        Assert.Equal(["inbox.unknown_names_counted 1 0", "inbox.unknown_names_returned 1 0", "inbox.unknown_names_returned 1 0"], measured.Order());
    }

    private static ConcurrentBag<string> Measure(string names, out MeterListener listener)
    {
        var thread = Environment.CurrentManagedThreadId;
        var measured = new ConcurrentBag<string>();
        listener = new()
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == OutboxInstrumentation.MeterName && instrument.Name.StartsWith(names, StringComparison.Ordinal)) l.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            // Other tests measure at the same time.
            if (Environment.CurrentManagedThreadId == thread) measured.Add($"{instrument.Name} {value} {tags.Length}");
        });
        listener.Start();
        return measured;
    }
}

/// <summary>A deployment in which the old instance gets what only the new one knows, through the real publisher.</summary>
public sealed class MessagingRollingDeploymentTests(TestDbInDockerFixture fixture, RabbitMqPublisherFixture broker)
    : TestDbTestBase(fixture), IClassFixture<RabbitMqPublisherFixture>, IAsyncLifetime
{
    [Message("rolling.known.v1")]
    public sealed record Known(Guid Order);

    [Message("rolling.added.v1")]
    public sealed record Added(Guid Order);

    [Message("rolling.done.v1")]
    public sealed record Done(Guid Order);

    // Two versions of one class: one queue and one consumer number.
    [Handler(Queue = "rolling.handler", ConsumerId = 4_711)]
    public sealed class Old : IHandle<Known>
    {
        public ValueTask HandleAsync(Known message, MessageContext context, CancellationToken ct) => ValueTask.CompletedTask;
    }

    [Handler(Queue = "rolling.handler", ConsumerId = 4_711)]
    public sealed class New : IHandle<Known>, IHandle<Added>
    {
        public ValueTask HandleAsync(Known message, MessageContext context, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask HandleAsync(Added message, MessageContext context, CancellationToken ct)
        {
            context.Execute($"INSERT INTO rolling_effects VALUES ({context.MessageId}, {message.Order})");
            context.Publish(new Done(message.Order));
            return ValueTask.CompletedTask;
        }
    }

    private const int DeliveryLimit = 3;

    private IConnection _connection = null!;
    private IChannel _channel = null!;

    public async Task InitializeAsync()
    {
        await ScalarAsync("CREATE TABLE IF NOT EXISTS rolling_effects (message_id uuid NOT NULL, order_id uuid NOT NULL)");
        await ScalarAsync($"TRUNCATE rolling_effects, {TestSchema.In("outbox.inbox_messages")}, {TestLayout.Tables.FirstInsert} CASCADE");
        _connection = await broker.ConnectAmqp091Async();
        _channel = await _connection.CreateChannelAsync();
        await _channel.QueueDeleteAsync("rolling.handler");
        await _channel.QueueDeleteAsync("rolling.handler.dead-letters");
        // The publisher of a host creates it only when it connects.
        await _channel.ExchangeDeclareAsync("rolling.added.v1", ExchangeType.Fanout, durable: true);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    private IHost Host(Action<MessagingBuilder> configure, string? connectionString = null)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new() { EnvironmentName = Environments.Development });
        builder.Services.AddLogging();
        builder.Services.AddTestSchema().AddOutboxStorageLayout(TestLayout.Current);
        builder.Services.AddMessaging(m =>
        {
            configure(m);
            m.UseNpgsql(connectionString ?? TestDbContextFactory.ConnectionString).ForService("rolling").UseRabbitMq(new Uri(broker.ConnectionString), options =>
            {
                options.DeliveryLimit = DeliveryLimit;
                options.RetryMinimum = TimeSpan.FromMilliseconds(100);
                options.RetryMaximum = TimeSpan.FromMilliseconds(300);
            });
        });
        return builder.Build();
    }

    private async Task PublishAsync(IHost host, Guid order, Guid? outsideId, DateTimeOffset? at = null)
    {
        await using var connection = await host.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var outbox = host.Services.GetRequiredService<IOutbox>();
        await outbox.For(connection, transaction).InsertAsync(new Added(order), new OutboxPublishOptions { EventId = OutboxMessageIds.New(at ?? DateTimeOffset.UtcNow), MessageId = outsideId });
        await outbox.CommitAsync(connection, transaction);
    }

    // The id of the request is random, or older than any deployment.
    [Theory]
    [InlineData(4)]
    [InlineData(7)]
    public async Task EventWithAnIdFromOutside_WaitsUncountedForTheNewInstance_AndIsHandledOnce(int version)
    {
        var order = Guid.NewGuid();
        var id = version == 4 ? Guid.NewGuid() : Guid.CreateVersion7(DateTimeOffset.UtcNow.AddDays(-40));
        using var old = Host(m => m.AddHandler<Old>().AddMessage<Added>());
        await old.StartAsync();
        // The new version has declared its binding, and does not receive yet.
        await _channel.QueueBindAsync("rolling.handler", "rolling.added.v1", "");
        var done = await _channel.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        await _channel.ExchangeDeclareAsync("rolling.done.v1", ExchangeType.Fanout, durable: true);
        await _channel.QueueBindAsync(done.QueueName, "rolling.done.v1", "");
        await PublishAsync(old, order, id);
        var receiver = Assert.Single(old.Services.GetServices<IHostedService>().OfType<RabbitMqReceivers>().Single().All);
        await Polling.WaitUntil(() => receiver.ReturnedUnknown > DeliveryLimit + 2, "returned more often than the limit");
        await old.StopAsync();
        var returned = await PeekAsync();
        Assert.True(AcquiredCount(returned) > DeliveryLimit + 2);
        Assert.Equal(0, DeliveryCount(returned));
        Assert.Equal(id.ToString(), returned.BasicProperties.MessageId);

        using var next = Host(m => m.AddHandler<New>().AddMessage<Done>());
        await next.StartAsync();
        BasicGetResult? sent = null;
        await PollAsync(async () => (sent = await _channel.BasicGetAsync(done.QueueName, autoAck: true)) is not null);
        await next.StopAsync();

        Assert.Contains(order.ToString(), System.Text.Encoding.UTF8.GetString(sent!.Body.Span), StringComparison.Ordinal);
        Assert.Null(await _channel.BasicGetAsync(done.QueueName, autoAck: true));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM rolling_effects"));
        Assert.Equal(id, await ScalarAsync("SELECT message_id FROM rolling_effects"));
        Assert.Equal(1L, await ScalarAsync(TestSchema.In("SELECT count(*) FROM outbox.inbox_messages")));
        Assert.Equal(0u, await _channel.MessageCountAsync("rolling.handler"));
        Assert.Equal(0u, await _channel.MessageCountAsync("rolling.handler.dead-letters"));
    }

    // Its age is that of the event and not that of the publish, so a late event is counted. UnknownNameWait can be longer.
    [Fact]
    public async Task EventThatWaitedInTheOutbox_KeepsItsAge_AndIsCounted()
    {
        using var old = Host(m => m.AddHandler<Old>().AddMessage<Added>());
        await old.StartAsync();
        await _channel.QueueBindAsync("rolling.handler", "rolling.added.v1", "");
        var written = DateTimeOffset.UtcNow.AddHours(-25);
        await PublishAsync(old, Guid.NewGuid(), Guid.CreateVersion7(), written);

        BasicGetResult? dead = null;
        await PollAsync(async () => (dead = await _channel.BasicGetAsync("rolling.handler.dead-letters", autoAck: true)) is not null);
        await old.StopAsync();

        Assert.Equal(written.ToUnixTimeSeconds(), dead!.BasicProperties.Timestamp.UnixTime);
    }

    // Given back uncounted.
    private async Task<BasicGetResult> PeekAsync()
    {
        BasicGetResult? found = null;
        await PollAsync(async () => (found = await _channel.BasicGetAsync("rolling.handler", autoAck: false)) is not null);
        await _channel.BasicNackAsync(found!.DeliveryTag, multiple: false, requeue: true);
        return found;
    }

    private static async Task PollAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Not in time.");
            await Task.Delay(5);
        }
    }

    private static long DeliveryCount(BasicGetResult message) =>
        message.BasicProperties.Headers?.TryGetValue("x-delivery-count", out var count) == true ? Convert.ToInt64(count) : 0;

    private static long AcquiredCount(BasicGetResult message) =>
        message.BasicProperties.Headers?.TryGetValue("x-acquired-count", out var count) == true ? Convert.ToInt64(count) : 0;

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
