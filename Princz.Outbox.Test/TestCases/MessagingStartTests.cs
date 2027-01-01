using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>A host with two handlers whose start does not go well: nothing is received before every queue is ready, a start that fails ends,
/// and what is refused later is told once.</summary>
public sealed class MessagingStartTests(TestDbInDockerFixture fixture, RabbitMqPublisherFixture broker)
    : TestDbTestBase(fixture), IClassFixture<RabbitMqPublisherFixture>, IAsyncLifetime
{
    // The numbers of the methods in AMQP 0.9.1.
    private static readonly byte[] ProtocolHeader = "AMQP"u8.ToArray(), QueueDeclare = [0, 50, 0, 10], BasicConsume = [0, 60, 0, 20];

    // What a failed start may take: 5 s for a handler that ignores its token, and as much for each answer that does not come.
    private static readonly TimeSpan CleanupLimit = TimeSpan.FromSeconds(20);

    [Message("start.first.v1")]
    public sealed record First(int Number);

    [Message("start.second.v1")]
    public sealed record Second(int Number);

    [Message("start.third.v1")]
    public sealed record Third(int Number);

    public enum Behaviour { Commit, WaitForToken, IgnoreToken }

    public sealed class Seen
    {
        private int _entered, _canceled;

        public Behaviour Behaviour { get; set; }

        public int Entered => Volatile.Read(ref _entered);

        public int Canceled => Volatile.Read(ref _canceled);

        /// <summary>Also at the end of a test that failed, or its host would wait for the handler.</summary>
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(string what, MessageContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref _entered);
            if (Behaviour != Behaviour.Commit)
            {
                // First the count: a wait that is canceled would leave this method before a callback of its own could run.
                var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using var _ = ct.Register(() =>
                {
                    Interlocked.Increment(ref _canceled);
                    canceled.TrySetResult();
                });
                await (Behaviour == Behaviour.WaitForToken ? Task.WhenAny(Release.Task, canceled.Task) : Release.Task);
                ct.ThrowIfCancellationRequested();
            }
            context.Execute($"INSERT INTO start_effects VALUES ({context.MessageId}, {what})");
        }
    }

    [Handler(Concurrency = 1)]
    public sealed class Ready(Seen seen) : IHandle<First>
    {
        public ValueTask HandleAsync(First message, MessageContext context, CancellationToken ct) => seen.HandleAsync("first", context, ct);
    }

    [Handler(Concurrency = 1)]
    public sealed class Refused(Seen seen) : IHandle<Second>
    {
        public ValueTask HandleAsync(Second message, MessageContext context, CancellationToken ct) => seen.HandleAsync("second", context, ct);
    }

    [Handler(GroupSize = 1)]
    public sealed class Hanging(Seen seen) : IHandle<Third>
    {
        public ValueTask HandleAsync(Third message, MessageContext context, CancellationToken ct) => seen.HandleAsync("third", context, ct);
    }

    private readonly struct ReleaseAtTheEnd(Seen seen) : IDisposable
    {
        public void Dispose() => seen.Release.TrySetResult();
    }

    private readonly string _service = "start-" + Guid.NewGuid().ToString("N");
    private readonly Seen _seen = new();
    private readonly LogList _log = new();
    private IConnection _connection = null!;

    private string ReadyQueue => _service + ".ready";

    private string RefusedQueue => _service + ".refused";

    private string HangingQueue => _service + ".hanging";

    public async Task InitializeAsync()
    {
        await ScalarAsync("CREATE TABLE IF NOT EXISTS start_effects (message_id uuid NOT NULL, what text NOT NULL)");
        await ScalarAsync("TRUNCATE start_effects");
        _connection = await broker.ConnectAmqp091Async();
    }

    public async Task DisposeAsync()
    {
        await using (var channel = await _connection.CreateChannelAsync())
        {
            foreach (var queue in new[] { ReadyQueue, RefusedQueue, HangingQueue })
            {
                await channel.QueueDeleteAsync(queue);
                await channel.QueueDeleteAsync(queue + ".dead-letters");
            }
        }
        await _connection.DisposeAsync();
    }

    // Each queue can have its own way to the broker.
    private IHost Host(PausableTcpProxy? forRefused = null, PausableTcpProxy? forReady = null, TimeSpan? timeoutOfHanging = null)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new() { EnvironmentName = Environments.Development });
        builder.Services.AddLogging(logging => logging.AddProvider(_log));
        builder.Services.AddSingleton(_seen);
        builder.Services.AddTestSchema().AddOutboxStorageLayout(TestLayout.Current);
        builder.Services.AddHealthChecks().AddMessagingChecks();
        builder.Services.AddMessaging(m => (timeoutOfHanging is null ? m : m.AddHandler<Hanging>()).AddHandler<Ready>().AddHandler<Refused>().ForService(_service).UseNpgsql(TestDbContextFactory.ConnectionString)
            .UseRabbitMq(new Uri(broker.ConnectionString), options =>
            {
                options.ReconnectMinimum = TimeSpan.FromMilliseconds(50);
                if (timeoutOfHanging is { } timeout) options.HandlerTimeout = timeout;
                options.ConfigureConnection = factory =>
                {
                    var proxy = factory.ClientProvidedName == RefusedQueue ? forRefused : factory.ClientProvidedName == ReadyQueue ? forReady : null;
                    if (proxy is not null) (factory.HostName, factory.Port) = ("127.0.0.1", proxy.Port);
                };
            }));
        return builder.Build();
    }

    private PausableTcpProxy Proxy()
    {
        var uri = new Uri(broker.ConnectionString);
        return PausableTcpProxy.Start(uri.Host, uri.Port);
    }

    [Fact]
    public async Task QueueThatIsRefused_IsFoundBeforeAnyHandlerReceives()
    {
        _seen.Behaviour = Behaviour.WaitForToken;
        await DeclareOtherwiseAsync(RefusedQueue);
        var id = await BacklogAsync();
        await using var proxy = Proxy();
        var declaring = proxy.HoldAt(QueueDeclare);
        using var host = Host(forRefused: proxy);
        using var release = new ReleaseAtTheEnd(_seen);

        var start = host.StartAsync();
        await declaring.WaitAsync(TimeSpan.FromSeconds(30));
        // Long enough for the other queue to be ready, and to hand out its message if it could.
        await Task.Delay(1_000);
        Assert.False(start.IsCompleted);
        Assert.Equal(0u, await ConsumersAsync(ReadyQueue));
        proxy.Resume();

        var error = await Assert.ThrowsAsync<OperationInterruptedException>(() => start.WaitAsync(CleanupLimit));
        Assert.Equal(406, error.ShutdownReason!.ReplyCode);
        Assert.Contains(RefusedQueue, error.Message, StringComparison.Ordinal);
        Assert.Equal(0, _seen.Entered);
        await AssertUntouchedAsync(id, acquired: 0);
    }

    // Between its declaration and its consumer the queue is replaced by one that another consumer has exclusively, so only the last step is refused.
    [Theory]
    [InlineData(Behaviour.WaitForToken)]
    [InlineData(Behaviour.IgnoreToken)]
    public async Task QueueThatIsRefusedAfterAnotherBegan_EndsTheStart_AndGivesItsMessageBackUncounted(Behaviour behaviour)
    {
        _seen.Behaviour = behaviour;
        var id = await BacklogAsync();
        await using (var other = await broker.ConnectAmqp091Async())
        await using (var others = await other.CreateChannelAsync())
        await using (var proxy = Proxy())
        {
            var consuming = proxy.HoldAt(BasicConsume);
            using var host = Host(forRefused: proxy);
            using var release = new ReleaseAtTheEnd(_seen);
            var start = host.StartAsync();
            await consuming.WaitAsync(TimeSpan.FromSeconds(30));
            await Polling.WaitUntil(() => _seen.Entered == 1, "the other handler runs");
            await others.QueueDeleteAsync(RefusedQueue);
            await others.QueueDeclareAsync(RefusedQueue, durable: true, exclusive: false, autoDelete: false);
            await others.BasicConsumeAsync(RefusedQueue, autoAck: false, "", noLocal: false, exclusive: true, arguments: null, new AsyncEventingBasicConsumer(others));
            proxy.Resume();

            var error = await Assert.ThrowsAsync<OperationInterruptedException>(() => start.WaitAsync(CleanupLimit));
            Assert.Equal(403, error.ShutdownReason!.ReplyCode);
            Assert.Contains(RefusedQueue, error.Message, StringComparison.Ordinal);
            Assert.Equal(1, _seen.Canceled);
            // Again, and once more by the host.
            await host.StopAsync().WaitAsync(CleanupLimit);
        }
        await using (var channel = await _connection.CreateChannelAsync()) await channel.QueueDeleteAsync(RefusedQueue);
        await AssertUntouchedAsync(id, acquired: 1);

        _seen.Behaviour = Behaviour.Commit;
        using var corrected = Host();
        await corrected.StartAsync();
        await EffectsAsync(1);
        await corrected.StopAsync();
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM start_effects"));
        Assert.Equal(0u, await ReadyAsync(ReadyQueue));
        Assert.Equal(0u, await ReadyAsync(ReadyQueue + ".dead-letters"));
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("declare")]
    [InlineData("consume")]
    public async Task StartThatIsCanceled_Ends_AndLeavesNoConsumer(string phase)
    {
        _seen.Behaviour = Behaviour.WaitForToken;
        var id = await BacklogAsync();
        await using var proxy = Proxy();
        var reached = proxy.HoldAt(phase switch { "connect" => ProtocolHeader, "declare" => QueueDeclare, _ => BasicConsume });
        using var host = Host(forRefused: proxy);
        using var release = new ReleaseAtTheEnd(_seen);
        using var cancel = new CancellationTokenSource();
        var start = host.StartAsync(cancel.Token);
        await reached.WaitAsync(TimeSpan.FromSeconds(30));
        if (phase == "consume") await Polling.WaitUntil(() => _seen.Entered == 1, "the other handler runs");

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(CleanupLimit));
        Assert.Equal(phase == "consume" ? 1 : 0, _seen.Entered);
        // The broker may still get what was held.
        proxy.Resume();
        await AssertUntouchedAsync(id, acquired: phase == "consume" ? 1 : 0);
        await host.StopAsync().WaitAsync(CleanupLimit);
    }

    [Fact]
    public async Task QueueThatIsRefusedAfterAnOutage_IsAnErrorOnce_AndNoHandlerOfTheHostReceives()
    {
        await DeclareOtherwiseAsync(RefusedQueue);
        var id = await BacklogAsync();
        await using var proxy = Proxy();
        proxy.RefuseNewConnections(TimeSpan.FromHours(1));
        using var host = Host(forRefused: proxy);
        using var release = new ReleaseAtTheEnd(_seen);
        await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));
        // The other queue can be reached, and waits.
        await Task.Delay(500);
        Assert.Equal(0u, await ConsumersAsync(ReadyQueue));
        Assert.Equal(HealthStatus.Unhealthy, (await HealthAsync(host)).Status);
        Assert.Empty(Errors);

        proxy.RefuseNewConnections(TimeSpan.Zero);

        await Polling.WaitUntil(() => Errors.Length > 0, "the refusal is an error");
        await Task.Delay(1_000);
        var lines = _log.Entries.Count;
        await Task.Delay(1_000);
        Assert.Equal(lines, _log.Entries.Count);
        Assert.Single(Errors);
        Assert.Equal(0, _seen.Entered);
        var health = await HealthAsync(host);
        Assert.Equal(HealthStatus.Unhealthy, health.Status);
        Assert.Contains(RefusedQueue, health.Description, StringComparison.Ordinal);
        await AssertUntouchedAsync(id, acquired: 0);
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task QueueThatIsReplacedWhileTheHostRuns_EndsItsReceiver_AndNoOther()
    {
        using var host = Host();
        await host.StartAsync();
        Assert.Equal(HealthStatus.Healthy, (await HealthAsync(host)).Status);
        await using (var channel = await _connection.CreateChannelAsync()) await channel.QueueDeleteAsync(RefusedQueue);
        // The receiver makes it again at once, so this can take a few tries.
        while (true)
        {
            try { await DeclareOtherwiseAsync(RefusedQueue); break; }
            catch (OperationInterruptedException)
            {
                await using var channel = await _connection.CreateChannelAsync();
                await channel.QueueDeleteAsync(RefusedQueue);
            }
        }

        await Polling.WaitUntil(() => Errors.Length > 0, "the refusal is an error");
        var health = await HealthAsync(host);
        Assert.Equal(HealthStatus.Unhealthy, health.Status);
        Assert.Contains(RefusedQueue, health.Description, StringComparison.Ordinal);
        Assert.DoesNotContain(ReadyQueue, health.Description, StringComparison.Ordinal);
        await PublishAsync(ReadyQueue, "start.first.v1");
        await EffectsAsync(1);
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(Errors);
    }

    [Fact]
    public async Task Health_IsDegradedWhileAConnectionIsAway_AndUnhealthyBeforeTheFirstAndAfterTheLast()
    {
        await using var proxy = Proxy();
        using var host = Host(forReady: proxy);
        Assert.Equal(HealthStatus.Unhealthy, (await HealthAsync(host)).Status);
        await host.StartAsync();
        Assert.Equal(HealthStatus.Healthy, (await HealthAsync(host)).Status);

        proxy.Cut(refuseFor: TimeSpan.FromHours(1));
        await HealthBecomesAsync(host, HealthStatus.Degraded);
        Assert.Contains(ReadyQueue, (await HealthAsync(host)).Description, StringComparison.Ordinal);
        proxy.RefuseNewConnections(TimeSpan.Zero);
        await HealthBecomesAsync(host, HealthStatus.Healthy);

        await host.StopAsync();
        Assert.Equal(HealthStatus.Unhealthy, (await HealthAsync(host)).Status);
        Assert.Empty(Errors);
    }

    [Theory]
    [InlineData(403, "ACCESS_REFUSED - read access to queue 'q' in vhost '/' refused for user 'u'", true)]
    [InlineData(406, "PRECONDITION_FAILED - inequivalent arg 'x-delivery-limit' for queue 'q' in vhost '/'", true)]
    [InlineData(530, "NOT_ALLOWED - vhost v not found", true)]
    [InlineData(530, "NOT_ALLOWED - access to vhost '/' refused for user 'u': connection limit (9) is reached", false)]
    [InlineData(530, "NOT_ALLOWED - connection refused for user 'u': user connection limit (9) is reached", false)]
    [InlineData(404, "NOT_FOUND - no queue 'q' in vhost '/'", false)]
    [InlineData(320, "CONNECTION_FORCED - broker forced connection closure with reason 'shutdown'", false)]
    [InlineData(541, "INTERNAL_ERROR", false)]
    public void AnswerOfTheBroker_IsARefusal_WhenItWillNotChange(ushort code, string text, bool refusal)
    {
        var error = new OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, code, text));
        Assert.Equal(refusal, RabbitMqRefusal.Is(error));
        Assert.Equal(refusal, RabbitMqRefusal.Is(new BrokerUnreachableException(new AggregateException(new IOException(), error))));
    }

    [Fact]
    public async Task HandlersThatIgnoreTheirTimeout_MakeTheHostUnhealthy_UntilTheyEnd()
    {
        _seen.Behaviour = Behaviour.IgnoreToken;
        using var host = Host(timeoutOfHanging: TimeSpan.FromMilliseconds(200));
        using var release = new ReleaseAtTheEnd(_seen);
        await host.StartAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < RabbitMqReceiver.MostLeftBehind; i++) ids.Add(await PublishAsync(HangingQueue, "start.third.v1"));

        await HealthBecomesAsync(host, HealthStatus.Unhealthy);
        var description = (await HealthAsync(host)).Description!;
        Assert.Contains(HangingQueue, description, StringComparison.Ordinal);
        Assert.DoesNotContain(ReadyQueue, description, StringComparison.Ordinal);
        Assert.Contains(Errors, error => error.Message.Contains(ids[0].ToString(), StringComparison.Ordinal) && error.Message.Contains(nameof(Hanging), StringComparison.Ordinal));

        _seen.Behaviour = Behaviour.Commit;
        _seen.Release.SetResult();
        await HealthBecomesAsync(host, HealthStatus.Healthy);
        await host.StopAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void HandlerTimeoutThatIsNoTime_IsRefused(int seconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new RabbitMqMessagingOptions { HandlerTimeout = TimeSpan.FromSeconds(seconds) }.Validate());

    [Theory]
    [InlineData(null, 1_000_000L, "MaxMessageBytes")]
    [InlineData(0, null, "MaxMessageBytes")]
    [InlineData(1_048_577, 2_097_151L, "2097152")]
    public void MemoryLimitThatFitsNoMessage_IsRefused(int? message, long? buffered, string named) =>
        Assert.Contains(named, Assert.ThrowsAny<ArgumentException>(() => new RabbitMqMessagingOptions { MaxMessageBytes = message, MaxBufferedBytes = buffered }.Validate()).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData(1, 16L)]
    [InlineData(1_048_577, 2_097_152L)]
    [InlineData(5_000, null)]
    public void MemoryLimitThatFitsAMessage_IsTaken(int message, long? buffered) =>
        new RabbitMqMessagingOptions { MaxMessageBytes = message, MaxBufferedBytes = buffered }.Validate();

    // The calculation of the prefetch rests on it.
    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(1_048_576)]
    [InlineData(1_048_577)]
    public void SharedPool_LendsWhatTheLimitAssumes(int bytes)
    {
        var lent = ArrayPool<byte>.Shared.Rent(bytes);
        ArrayPool<byte>.Shared.Return(lent);
        Assert.Equal(RabbitMqMessagingOptions.ArrayFor(bytes), lent.Length);
    }

    private (LogLevel Level, string Message)[] Errors => [.. _log.Entries.Where(entry => entry.Level >= LogLevel.Error && !IsOfHealthService(entry.Message))];

    // It writes a line of its own for each answer that is not healthy.
    private static bool IsOfHealthService(string message) => message.StartsWith("Health check ", StringComparison.Ordinal);

    private static async Task<HealthReportEntry> HealthAsync(IHost host) =>
        (await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync()).Entries["messaging-receivers"];

    private static async Task HealthBecomesAsync(IHost host, HealthStatus status)
    {
        var watch = Stopwatch.StartNew();
        while ((await HealthAsync(host)).Status != status)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"Not {status} in time.");
            await Task.Delay(20);
        }
    }

    private async Task DeclareOtherwiseAsync(string queue)
    {
        await using var channel = await _connection.CreateChannelAsync();
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            new Dictionary<string, object?> { ["x-queue-type"] = "quorum", ["x-delivery-limit"] = 99 });
    }

    // One message for the handler that is fine, before the host starts.
    private async Task<Guid> BacklogAsync()
    {
        var defaults = new RabbitMqMessagingOptions();
        await using (var channel = await _connection.CreateChannelAsync())
            await new RabbitMqQueue(ReadyQueue) { DeliveryLimit = defaults.DeliveryLimit, RetryMinimum = defaults.RetryMinimum, RetryMaximum = defaults.RetryMaximum }
                .DeclareAsync(channel, ["start.first.v1"], default);
        return await PublishAsync(ReadyQueue, "start.first.v1");
    }

    // To the queue itself: the exchanges are shared by the tests.
    private async Task<Guid> PublishAsync(string queue, string name)
    {
        var id = OutboxMessageIds.New();
        await using var channel = await _connection.CreateChannelAsync(new CreateChannelOptions(true, true));
        await channel.BasicPublishAsync("", queue, mandatory: true, new BasicProperties { DeliveryMode = DeliveryModes.Persistent, MessageId = id.ToString("D"), Type = name },
            JsonSerializer.SerializeToUtf8Bytes(new { number = 1 }));
        return id;
    }

    private async Task<uint> ConsumersAsync(string queue)
    {
        await using var channel = await _connection.CreateChannelAsync();
        return await channel.ConsumerCountAsync(queue);
    }

    private async Task<uint> ReadyAsync(string queue)
    {
        await using var channel = await _connection.CreateChannelAsync();
        return await channel.MessageCountAsync(queue);
    }

    // No consumer is left, and the message is in its queue without a counted attempt. acquired: how often a consumer had it.
    private async Task AssertUntouchedAsync(Guid id, int acquired)
    {
        // First, because a message that is got counts as one while it has no answer.
        Assert.Equal(0u, await ConsumersAsync(ReadyQueue));
        await using var channel = await _connection.CreateChannelAsync();
        var watch = Stopwatch.StartNew();
        BasicGetResult? got;
        // A returned message is delayed for a second.
        while ((got = await channel.BasicGetAsync(ReadyQueue, autoAck: false)) is null)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "The message did not come back.");
            await Task.Delay(50);
        }
        Assert.Equal(id.ToString("D"), got.BasicProperties.MessageId);
        Assert.Equal(0, Header(got, "x-delivery-count"));
        Assert.Equal(acquired, Header(got, "x-acquired-count"));
        await channel.BasicNackAsync(got.DeliveryTag, multiple: false, requeue: true);
        // A connection whose bytes were held can end a little later than the start.
        while (await ConsumersOrNoneAsync(RefusedQueue) != 0)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "The other queue still has a consumer.");
            await Task.Delay(50);
        }
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM start_effects"));
    }

    private async Task<uint> ConsumersOrNoneAsync(string queue)
    {
        try { return await ConsumersAsync(queue); }
        catch (OperationInterruptedException e) when (e.ShutdownReason?.ReplyCode == 404) { return 0; }
    }

    private static long Header(BasicGetResult got, string name) => got.BasicProperties.Headers?.TryGetValue(name, out var value) == true ? Convert.ToInt64(value) : 0;

    private async Task EffectsAsync(long count)
    {
        var watch = Stopwatch.StartNew();
        while ((long)(await ScalarAsync("SELECT count(*) FROM start_effects"))! < count)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"Not {count} effects in time.");
            await Task.Delay(20);
        }
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(sql);
        return await command.ExecuteScalarAsync();
    }

    private sealed class LogList : ILogger, ILoggerProvider
    {
        internal ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception)));

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose() { }
    }
}
