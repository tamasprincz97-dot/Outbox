using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Diagnostics.HealthChecks;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.RabbitWireContracts;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;
using Xunit;
using FakeConnection = Princz.Outbox.Test.TestCases.RabbitMqPublisherFastPathTests.FakeConnection;
using ReusableStore = Princz.Outbox.Test.TestCases.RabbitMqPublisherFastPathTests.ReusableStore;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="RabbitMqOutboxServiceCollectionExtensions.AddRabbitMqOutboxPublisher"/> over a fake connection: the publisher
/// connects on its first publish, and until it is connected every message is an outage.
/// </summary>
[Collection("RabbitMQ publisher allocation")]
public sealed class RabbitMqConnectOnFirstUseTests
{
    private const string NotConnected = "RabbitMQ is not connected: ";

    private static OutboxStoredMessage Message(byte index = 0) =>
        new(Guid.NewGuid(), 1, new byte[] { index }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

    /// <summary>A provider with only the publisher, connected through <paramref name="connect"/>.</summary>
    private static ServiceProvider Provider(Func<IServiceProvider, CancellationToken, Task<IConnection>> connect, int channels = 1,
        ILoggerProvider? logs = null) =>
        new ServiceCollection().AddLogging(builder => { if (logs is not null) builder.AddProvider(logs); })
            .AddRabbitMqOutboxPublisher(connect, o => { o.RoutingKey = "queue"; o.ChannelCount = channels; })
            .BuildServiceProvider();

    /// <summary>A connect function that counts its calls and returns <paramref name="connection"/> once <paramref name="gate"/> opens.</summary>
    private sealed class Connector(FakeConnection connection, Task? gate = null)
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public CancellationToken Token { get; private set; }

        public async Task<IConnection> ConnectAsync(IServiceProvider services, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            Token = ct;
            if (gate is not null) await gate;
            return connection.Proxy;
        }
    }

    [Fact]
    public async Task SixteenConcurrentPublishes_MakeOneAttempt_AndAllArePublished()
    {
        using var connection = new FakeConnection(capacity: 100);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connector = new Connector(connection, gate.Task);
        await using var provider = Provider(connector.ConnectAsync);
        var publisher = provider.GetRequiredService<IOutboxPublisher>();

        var publishes = Enumerable.Range(0, 16).Select(i => publisher.PublishAsync(Message((byte)i)).AsTask()).ToArray();
        // Opened in finally: disposal waits for the attempt, so a failed assertion must not leave it waiting for the gate.
        try { Assert.All(publishes, publish => Assert.False(publish.IsCompleted)); }
        finally { gate.TrySetResult(); }

        Assert.All(await Task.WhenAll(publishes).WaitAsync(TimeSpan.FromSeconds(10)),
            result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.Equal(1, connector.Calls);
        Assert.Equal(16, connection.Channels.Sum(channel => channel.Published));
    }

    [Fact]
    public async Task FailedAttempt_IsAnOutageForEveryMessage_AndIsNotRepeatedWithinASecond()
    {
        using var connection = new FakeConnection(capacity: 100);
        var calls = 0;
        await using var provider = Provider(async (_, _) =>
        {
            await Task.Yield();
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("broker down");
            return connection.Proxy;
        });
        var publisher = provider.GetRequiredService<IOutboxPublisher>();

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => publisher.PublishAsync(Message((byte)i)).AsTask()));
        Assert.All(results, result =>
        {
            Assert.Equal(OutboxPublishStatus.Outage, result.Status);
            Assert.Equal(NotConnected + "System.InvalidOperationException: broker down", result.Error);
        });
        var held = await publisher.PublishAsync(Message());
        Assert.Equal(OutboxPublishStatus.Outage, held.Status);
        Assert.Equal(1, Volatile.Read(ref calls));

        await Task.Delay(TimeSpan.FromSeconds(1.2));
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message())).Status);
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task CallersTokenEndsFirst_IsAnOutage_LaterPublishesAreAnsweredAtOnce_AndTheAttemptGoesOn()
    {
        using var connection = new FakeConnection(capacity: 100);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connector = new Connector(connection, gate.Task);
        var logs = new CapturingLogs();
        await using var provider = Provider(connector.ConnectAsync, logs: logs);
        var publisher = provider.GetRequiredService<IOutboxPublisher>();

        try
        {
            using var deadline = new CancellationTokenSource();
            var first = publisher.PublishAsync(Message(), deadline.Token).AsTask();
            await deadline.CancelAsync();
            var result = await first.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(OutboxPublishStatus.Outage, result.Status);
            Assert.StartsWith(NotConnected, result.Error);
            Assert.False(connector.Token.IsCancellationRequested);

            // The attempt has outlived a deadline, so a batch does not hold its rows while it waits for that attempt too.
            for (var i = 0; i < 2; i++)
            {
                var later = publisher.PublishAsync(Message());
                Assert.True(later.IsCompleted);
                Assert.Equal(result, later.Result);
            }
            Assert.Equal(1, connector.Calls);
            Assert.Equal([result.Error + "; messages are released as an outage until a connection is made."], logs.Warnings);
        }
        finally { gate.TrySetResult(); }

        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while ((await publisher.PublishAsync(Message())).Status != OutboxPublishStatus.Published) await Task.Delay(10, patience.Token);
        Assert.Equal(1, connector.Calls);
    }

    [Fact]
    public async Task FailedAttempts_LogOneWarningPerReason()
    {
        var reasons = new[] { "down", "down", "refused" };
        var calls = 0;
        var logs = new CapturingLogs();
        await using var provider = Provider((_, _) => throw new InvalidOperationException(reasons[calls++]), logs: logs);
        var publisher = provider.GetRequiredService<IOutboxPublisher>();

        foreach (var reason in reasons)
        {
            var result = await publisher.PublishAsync(Message());
            Assert.Equal(NotConnected + "System.InvalidOperationException: " + reason, result.Error);
            await Task.Delay(TimeSpan.FromSeconds(1.1));
        }

        Assert.Equal(3, calls);
        Assert.Equal(
        [
            NotConnected + "System.InvalidOperationException: down; messages are released as an outage until a connection is made.",
            NotConnected + "System.InvalidOperationException: refused; messages are released as an outage until a connection is made.",
        ], logs.Warnings);
    }

    [Fact]
    public async Task FailedAttempts_WithTheSameTextButAnotherInnerType_LogAgain()
    {
        // A refused connection and a refused login can read the same from outside; only the innermost exception differs.
        var inner = new Exception[] { new IOException("refused"), new IOException("refused again"), new TimeoutException("login") };
        var calls = 0;
        var logs = new CapturingLogs();
        await using var provider = Provider((_, _) => throw new InvalidOperationException("unreachable", inner[calls++]), logs: logs);
        var publisher = provider.GetRequiredService<IOutboxPublisher>();

        for (var i = 0; i < inner.Length; i++)
        {
            var result = await publisher.PublishAsync(Message());
            Assert.Equal(NotConnected + "System.InvalidOperationException: unreachable", result.Error);
            await Task.Delay(TimeSpan.FromSeconds(1.1));
        }

        Assert.Equal(3, calls);
        Assert.Equal(2, logs.Warnings.Length);
        Assert.All(logs.Warnings, warning => Assert.Equal(
            NotConnected + "System.InvalidOperationException: unreachable; messages are released as an outage until a connection is made.", warning));
    }

    [Fact]
    public async Task ALoggerThatThrows_DoesNotChangeTheOutage()
    {
        await using var provider = Provider((_, _) => throw new InvalidOperationException("down"), logs: new CapturingLogs(fail: true));
        var result = await provider.GetRequiredService<IOutboxPublisher>().PublishAsync(Message());
        Assert.Equal(OutboxPublishStatus.Outage, result.Status);
        Assert.Equal(NotConnected + "System.InvalidOperationException: down", result.Error);
    }

    private static readonly AsyncLocal<string?> Ambient = new();

    [Fact]
    public async Task Connect_DoesNotRunInTheExecutionContextOfTheFirstPublish()
    {
        using var connection = new FakeConnection(capacity: 100);
        var seen = "not called";
        await using var provider = Provider((_, _) =>
        {
            seen = Ambient.Value;
            return Task.FromResult(connection.Proxy);
        });
        var publisher = provider.GetRequiredService<IOutboxPublisher>();

        Ambient.Value = "the first batch";
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message())).Status);
        Assert.Null(seen);
    }

    [Fact]
    public void ARegistryThisTransportCannotSend_ThrowsWhenThePublisherIsResolved()
    {
        using var connection = new FakeConnection(capacity: 1);
        var formats = new OutboxWireFormats().MassTransit<WireKafkaOnly>(m => m.ToTopic("stock"));
        using var provider = new ServiceCollection()
            .AddRabbitMqOutboxPublisher(new Connector(connection).ConnectAsync, o => { o.RoutingKey = "queue"; o.WireFormats = formats; })
            .BuildServiceProvider();
        var error = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IOutboxPublisher>());
        Assert.Contains(nameof(WireKafkaOnly), error.Message);
    }

    [Fact]
    public async Task NullConnection_IsAnOutageWithAClearText()
    {
        await using var provider = Provider((_, _) => Task.FromResult<IConnection>(null!));
        var result = await provider.GetRequiredService<IOutboxPublisher>().PublishAsync(Message());
        Assert.Equal(OutboxPublishStatus.Outage, result.Status);
        Assert.StartsWith(NotConnected, result.Error);
        Assert.Contains("returned no connection", result.Error);
    }

    [Fact]
    public async Task ConnectThatThrowsSynchronously_IsAnOutage()
    {
        await using var provider = Provider((_, _) => throw new InvalidOperationException("thrown at once"));
        var result = await provider.GetRequiredService<IOutboxPublisher>().PublishAsync(Message());
        Assert.Equal(OutboxPublishStatus.Outage, result.Status);
        Assert.Equal(NotConnected + "System.InvalidOperationException: thrown at once", result.Error);
    }

    [Fact]
    public async Task ConnectionWhoseChannelsCannotBeOpened_IsAnOutage_AndIsDisposed()
    {
        using var connection = new FakeConnection(capacity: 100, failChannels: true);
        await using var provider = Provider(new Connector(connection).ConnectAsync);
        var result = await provider.GetRequiredService<IOutboxPublisher>().PublishAsync(Message());
        Assert.Equal(OutboxPublishStatus.Outage, result.Status);
        Assert.StartsWith(NotConnected, result.Error);
        Assert.Equal(1, connection.Disposed);
    }

    [Fact]
    public async Task UnconnectedBatch_IsAnOutageForEveryMessage_AndAConnectedOneIsPublished()
    {
        using var connection = new FakeConnection(capacity: 100);
        var calls = 0;
        await using var provider = Provider((_, _) =>
            Interlocked.Increment(ref calls) == 1 ? throw new InvalidOperationException("down") : Task.FromResult(connection.Proxy));
        var publisher = Assert.IsType<IOutboxBatchPublisher>(provider.GetRequiredService<IOutboxPublisher>(), exactMatch: false);
        var messages = Enumerable.Range(0, 8).Select(i => Message((byte)i)).ToArray();

        var results = new OutboxPublishResult[8];
        results.AsSpan().Fill(OutboxPublishResult.NotSent);
        await publisher.PublishBatchAsync(messages, results, 4);
        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Outage, result.Status));

        await Task.Delay(TimeSpan.FromSeconds(1.2));
        results.AsSpan().Fill(OutboxPublishResult.NotSent);
        await publisher.PublishBatchAsync(messages, results, 4);
        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAloneAsync(Message())).Status);
    }

    [Fact]
    public async Task DisposedBeforeTheAttempt_NeverConnects_AndPublishesAreOutages()
    {
        using var connection = new FakeConnection(capacity: 100);
        var connector = new Connector(connection);
        var provider = Provider(connector.ConnectAsync);
        var publisher = provider.GetRequiredService<IOutboxPublisher>();
        await provider.DisposeAsync();

        var result = await publisher.PublishAsync(Message());
        Assert.Equal(OutboxPublishStatus.Outage, result.Status);
        Assert.Equal(0, connector.Calls);
        Assert.Equal(0, connection.Disposed);
    }

    [Fact]
    public async Task DisposedDuringTheAttempt_CancelsIt_WaitsForIt_AndDisposesTheLateConnectionOnce()
    {
        using var connection = new FakeConnection(capacity: 100);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Ignores the cancellation, so the connection arrives after disposal has begun.
        var connector = new Connector(connection, gate.Task);
        var provider = Provider(connector.ConnectAsync);
        var publisher = provider.GetRequiredService<IOutboxPublisher>();
        var publish = publisher.PublishAsync(Message()).AsTask();
        while (connector.Calls == 0) await Task.Delay(5);

        var disposal = provider.DisposeAsync().AsTask();
        try
        {
            Assert.True(connector.Token.IsCancellationRequested);
            await Task.Delay(100);
            Assert.False(disposal.IsCompleted);
        }
        finally { gate.TrySetResult(); }
        await disposal.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(OutboxPublishStatus.Outage, (await publish.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.Equal(1, connection.Disposed);
        Assert.Empty(connection.Channels);
        Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAsync(Message())).Status);
    }

    [Fact]
    public async Task DisposedDuringAnAttemptThatHonorsTheToken_EndsWithoutAConnection()
    {
        var provider = Provider(static async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null!;
        });
        var publisher = provider.GetRequiredService<IOutboxPublisher>();
        var publish = publisher.PublishAsync(Message()).AsTask();
        await provider.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(OutboxPublishStatus.Outage, (await publish.WaitAsync(TimeSpan.FromSeconds(10))).Status);
    }

    [Fact]
    public async Task DisposedAfterConnecting_DisposesThePublishersChannelsAndThenTheConnection()
    {
        using var connection = new FakeConnection(capacity: 100);
        var provider = Provider(new Connector(connection).ConnectAsync, channels: 2);
        var openAtDisposal = -1;
        ((RabbitMqPublisherFastPathTests.ConnectionProxy)(object)connection.Proxy).Disposing =
            () => openAtDisposal = connection.Channels.Count(channel => channel.IsOpen);
        var publisher = provider.GetRequiredService<IOutboxPublisher>();
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message())).Status);

        await provider.DisposeAsync();
        await ((IAsyncDisposable)publisher).DisposeAsync();

        Assert.Equal(1, connection.Disposed);
        Assert.Equal(2, connection.Channels.Count);
        Assert.Equal(0, openAtDisposal);
        var late = await publisher.PublishAsync(Message());
        Assert.Equal(OutboxPublishStatus.Outage, late.Status);
        Assert.Equal("The publisher is disposed.", late.Error);
    }

    [Fact]
    public async Task AChannelWhoseDisposalThrows_StillLetsTheConnectionBeDisposed()
    {
        using var connection = new FakeConnection(capacity: 100);
        // Not disposed: it would dispose the publisher again and throw the same error.
        var provider = Provider(new Connector(connection).ConnectAsync);
        var publisher = provider.GetRequiredService<IOutboxPublisher>();
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message())).Status);
        connection.Channels[0].FailDisposal = true;

        var error = await Assert.ThrowsAsync<AggregateException>(() => ((IAsyncDisposable)publisher).DisposeAsync().AsTask());
        Assert.IsType<TimeoutException>(Assert.Single(error.InnerExceptions));
        Assert.Equal(1, connection.Disposed);
    }

    [Fact]
    public void InvalidOptions_AreRefusedAtRegistration()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddRabbitMqOutboxPublisher((_, _) => Task.FromResult<IConnection>(null!), o => o.ChannelCount = 0));
        Assert.Throws<ArgumentNullException>(() =>
            services.AddRabbitMqOutboxPublisher((_, _) => Task.FromResult<IConnection>(null!), o => o.Exchange = null!));
        Assert.Empty(services);
    }

    [Fact]
    public void AnAlreadyRegisteredPublisher_Wins()
    {
        using var connection = new FakeConnection(capacity: 1);
        var existing = new ScriptedPublisher();
        var services = new ServiceCollection().AddSingleton<IOutboxPublisher>(existing);
        services.AddRabbitMqOutboxPublisher(new Connector(connection).ConnectAsync, o => o.RoutingKey = "queue");
        using var provider = services.BuildServiceProvider();
        Assert.Same(existing, provider.GetRequiredService<IOutboxPublisher>());
    }

    [Fact]
    public async Task AddOutboxWireFormats_FindsTheRegistryOfTheOptions()
    {
        using var connection = new FakeConnection(capacity: 1);
        var formats = new OutboxWireFormats();
        var services = new ServiceCollection().AddLogging()
            .AddRabbitMqOutboxPublisher(new Connector(connection).ConnectAsync, o => { o.RoutingKey = "queue"; o.WireFormats = formats; })
            .AddOutboxWireFormats(formats);
        await using var provider = services.BuildServiceProvider();
        foreach (var hosted in provider.GetServices<IHostedService>()) await hosted.StartAsync(CancellationToken.None);

        var other = new ServiceCollection().AddLogging()
            .AddRabbitMqOutboxPublisher(new Connector(connection).ConnectAsync, o => o.RoutingKey = "queue")
            .AddOutboxWireFormats(new OutboxWireFormats());
        await using var otherProvider = other.BuildServiceProvider();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            foreach (var hosted in otherProvider.GetServices<IHostedService>()) await hosted.StartAsync(CancellationToken.None);
        });
        Assert.Contains("without them", error.Message);
    }

    /// <summary>
    /// Once connected, the wrapper adds one null check to each publish, so a warm dispatch through it keeps the bound of a
    /// dispatch through the publisher itself: only each message's id string.
    /// </summary>
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public async Task WarmWindowDispatch_ThroughTheWrapper_AllocatesOnlyTheMessageIdPerMessage()
    {
        using var connection = new FakeConnection(capacity: 40_000);
        await using var provider = Provider(new Connector(connection).ConnectAsync);
        var publisher = provider.GetRequiredService<IOutboxPublisher>();
        var dispatcher = new OutboxDispatcher(new ReusableStore(100), publisher, Options.Create(new OutboxOptions { PublishParallelism = 16 }),
            NullLogger<OutboxDispatcher>.Instance);

        var (perBatch, acknowledged) = await Task.Run(async () =>
        {
            for (var i = 0; i < 50; i++) await dispatcher.DispatchAsync();
            var sum = 0;
            var before = GC.GetTotalAllocatedBytes(precise: true);
            for (var i = 0; i < 200; i++) sum += (await dispatcher.DispatchAsync()).Acknowledged;
            return ((GC.GetTotalAllocatedBytes(precise: true) - before) / 200.0, sum);
        });

        Assert.Equal(200 * 100, acknowledged);
        // The bound of RabbitMqPublisherFastPathTests.WarmWindowDispatch_AllocatesOnlyTheMessageIdPerMessage.
        Assert.True(perBatch < 100 * 96 + 1024, $"A warm dispatch of 100 messages through the wrapper allocated {perBatch:F1} bytes.");
    }

    /// <summary>Keeps the text of every Warning, or throws from every log call where <c>fail</c> says so.</summary>
    private sealed class CapturingLogs(bool fail = false) : ILoggerProvider, ILogger
    {
        private readonly List<string> _warnings = [];

        public string[] Warnings
        {
            get { lock (_warnings) return _warnings.ToArray(); }
        }

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (fail) throw new IOException("disk full");
            if (logLevel == LogLevel.Warning) lock (_warnings) _warnings.Add(formatter(state, exception));
        }

        public void Dispose() { }
    }

    private sealed class ScriptedPublisher : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
            new(OutboxPublishResult.Published);
    }
}

/// <summary>
/// A host that starts while its broker is down: the publisher connects once the broker is up, and the messages written in
/// between arrive without spending a retry.
/// </summary>
public sealed class RabbitMqConnectOnFirstUseHostTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostStartedWhileTheBrokerIsDown_DeliversEverythingOnceItIsUp_WithoutRetries(bool batchPublish)
    {
        const int count = 100;
        // A fixed host port, so the address survives the restart.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").WithPortBinding(port, 5672).Build();
        await broker.StartAsync();
        var uri = new Uri(broker.GetConnectionString());
        var queue = $"outbox-connect-{Guid.NewGuid():N}";
        await broker.StopAsync();
        try
        {
            await using (var db = TestDbContextFactory.CreateDbContext())
                await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IOutboxStore>(store);
            services.AddRabbitMqOutboxPublisher(async (_, ct) =>
            {
                var connection = await new ConnectionFactory { Uri = uri }.CreateConnectionAsync(ct);
                try
                {
                    await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
                    await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
                    return connection;
                }
                catch
                {
                    // The publisher never receives a connection that connect does not return.
                    await connection.DisposeAsync();
                    throw;
                }
            }, o => o.RoutingKey = queue);
            services.AddTestSchema().AddNpgsqlOutboxServices(source);
            services.AddOutboxStorageLayout(TestLayout.Current);
            services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
            services.AddOutboxProcessorBackgroundService();
            services.Configure<OutboxOptions>(o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(200);
                o.BatchPublish = batchPublish;
            });
            services.AddHealthChecks().AddOutboxChecks(o => o.UnhealthyOutage = TimeSpan.FromMilliseconds(1));
            await using var provider = services.BuildServiceProvider();
            var hosted = provider.GetServices<IHostedService>().ToArray();
            foreach (var service in hosted) await service.StartAsync(CancellationToken.None);
            try
            {
                // Written while the worker runs, so without the truncate of SeedAsync, which would race the worker's reads.
                await using (var db = TestDbContextFactory.CreateDbContext())
                {
                    for (var i = 0; i < count; i++)
                    {
                        db.OutboxMessages.Add(new OutboxMessageEntity
                        {
                            Id = OutboxMessageIds.New(), TypeId = 1, ContentFormat = OutboxContentFormat.Raw,
                            ContentEncoding = OutboxContentEncoding.None, Content = [(byte)i]
                        });
                    }
                    await db.SaveChangesAsync();
                }
                var down = await provider.GetRequiredService<IOutboxPublisher>().PublishAsync(
                    new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None));
                Assert.Equal(OutboxPublishStatus.Outage, down.Status);
                Assert.StartsWith("RabbitMQ is not connected: RabbitMQ.Client.Exceptions.BrokerUnreachableException", down.Error);
                Assert.DoesNotContain(uri.UserInfo, down.Error);
                var health = provider.GetRequiredService<HealthCheckService>();
                using (var patience = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                {
                    while ((await health.CheckHealthAsync(r => r.Name == "outbox-broker", patience.Token)).Status != HealthStatus.Unhealthy)
                    {
                        await AssertNoRetriesAsync();
                        await Task.Delay(100, patience.Token);
                    }
                }
                await AssertNoRetriesAsync();

                await broker.StartAsync();
                using (var patience = new CancellationTokenSource(TimeSpan.FromSeconds(120)))
                {
                    while (true)
                    {
                        await using var db = TestDbContextFactory.CreateDbContext();
                        if (await db.OutboxMessages.CountAsync(m => m.ProcessedOnUtc != null, patience.Token) == count) break;
                        await AssertNoRetriesAsync();
                        await Task.Delay(200, patience.Token);
                    }
                }
                await AssertNoRetriesAsync();
                await using var reader = await new ConnectionFactory { Uri = uri }.CreateConnectionAsync();
                await using var channel = await reader.CreateChannelAsync();
                Assert.Equal((uint)count, (await channel.QueueDeclarePassiveAsync(queue)).MessageCount);
            }
            finally
            {
                foreach (var service in hosted.Reverse()) await service.StopAsync(CancellationToken.None);
            }
        }
        finally { await broker.DisposeAsync(); }
    }

    /// <summary>A wrong password is an outage whose text names neither the password nor the address.</summary>
    [Fact]
    public async Task WrongPassword_IsAnOutage_AndItsTextHoldsNoSecret()
    {
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        try
        {
            var wrong = new UriBuilder(broker.GetConnectionString()) { Password = "not-the-password-4711" }.Uri;
            await using var provider = new ServiceCollection().AddLogging()
                .AddRabbitMqOutboxPublisher((_, ct) => new ConnectionFactory { Uri = wrong }.CreateConnectionAsync(ct), o => o.RoutingKey = "queue")
                .BuildServiceProvider();
            var result = await provider.GetRequiredService<IOutboxPublisher>().PublishAsync(
                new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None));
            Assert.Equal(OutboxPublishStatus.Outage, result.Status);
            Assert.Equal("RabbitMQ is not connected: RabbitMQ.Client.Exceptions.BrokerUnreachableException: None of the specified endpoints were reachable",
                result.Error);
        }
        finally { await broker.DisposeAsync(); }
    }

    private async Task AssertNoRetriesAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.Equal(0, await db.OutboxMessages.CountAsync(m => m.RetryCount > 0));
    }
}
