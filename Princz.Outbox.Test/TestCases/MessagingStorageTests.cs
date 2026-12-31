using System.Collections.Concurrent;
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

/// <summary>
/// A handler commits its marker, its rows and its events to one database, and the dispatcher of the host reads one. When they are not the
/// same, the events are never sent, so a host must not receive before it knows.
/// </summary>
public sealed class MessagingStorageTests(TestDbInDockerFixture fixture, RabbitMqPublisherFixture broker)
    : TestDbTestBase(fixture), IClassFixture<RabbitMqPublisherFixture>, IAsyncLifetime
{
    [Message("storage.placed.v1")]
    public sealed record Placed(Guid Order);

    [Message("storage.shipped.v1")]
    public sealed record Shipped(Guid Order);

    public sealed class Ship : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct)
        {
            context.Execute($"INSERT INTO storage_effects VALUES ({message.Order})");
            context.Publish(new Shipped(message.Order));
            return ValueTask.CompletedTask;
        }
    }

    private readonly string _service = "storage-" + Guid.NewGuid().ToString("N");
    private readonly ConcurrentQueue<string> _connections = new();
    private readonly LogList _log = new();
    private readonly List<NpgsqlDataSource> _sources = [];

    private string Queue => $"{_service}.ship";

    private string Intended => TestDbContextFactory.ConnectionString;

    public async Task InitializeAsync()
    {
        await ScalarAsync(Intended, "CREATE TABLE IF NOT EXISTS storage_effects (order_id uuid NOT NULL)");
        await ScalarAsync(Intended, $"TRUNCATE storage_effects, {TestSchema.In("outbox.inbox_messages")}, {TestLayout.Tables.FirstInsert} CASCADE");
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeleteAsync("storage.placed.v1");
        await channel.ExchangeDeleteAsync("storage.shipped.v1");
    }

    public async Task DisposeAsync()
    {
        foreach (var source in _sources) await source.DisposeAsync();
    }

    /// <summary>A database with the same tables on the same server.</summary>
    private async Task<string> OtherDatabaseAsync()
    {
        var name = "other_" + Guid.NewGuid().ToString("N")[..12];
        await ScalarAsync(Intended, $"CREATE DATABASE {name}");
        var other = With(Intended, settings => settings.Database = name);
        await ScalarAsync(other, OutboxSchema.CreateSql(TestLayout.Current, TestSchema.Current));
        await ScalarAsync(other, "CREATE TABLE storage_effects (order_id uuid NOT NULL)");
        return other;
    }

    private static string With(string connectionString, Action<NpgsqlConnectionStringBuilder> change)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        change(settings);
        return settings.ConnectionString;
    }

    private NpgsqlDataSource Source(string connectionString)
    {
        var source = NpgsqlDataSource.Create(connectionString);
        _sources.Add(source);
        return source;
    }

    // As an application that used the outbox before it took the messaging library.
    private void AddOutbox(IServiceCollection services, string connectionString)
    {
        if (services.All(service => service.ServiceType != typeof(IOutboxSerializer))) services.AddSystemTextJsonSerializer(System.Text.Json.JsonSerializerOptions.Web);
        services.AddNpgsqlOutboxServices(Source(connectionString));
    }

    private IHost Host(string connectionString, Action<IServiceCollection>? before = null, Action<IServiceCollection>? after = null)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new() { EnvironmentName = Environments.Development });
        builder.Services.AddLogging(logging => logging.AddProvider(_log));
        builder.Services.AddTestSchema().AddOutboxStorageLayout(TestLayout.Current);
        before?.Invoke(builder.Services);
        builder.Services.AddMessaging(m => m.AddHandler<Ship>().AddMessage<Shipped>().UseNpgsql(connectionString).ForService(_service)
            .UseRabbitMq(new Uri(broker.ConnectionString), options =>
            {
                options.ReconnectMinimum = TimeSpan.FromMilliseconds(50);
                // Called when it connects.
                options.ConfigureConnection = factory => factory.EndpointResolverFactory = endpoints =>
                {
                    _connections.Enqueue(factory.ClientProvidedName!);
                    return new DefaultEndpointResolver(endpoints);
                };
            }));
        after?.Invoke(builder.Services);
        return builder.Build();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OutboxOfAnotherDatabase_FailsTheStart_InEitherOrder(bool before)
    {
        var other = await OtherDatabaseAsync();
        await PublishPlacedAsync();
        using var host = Host(Intended, before ? s => AddOutbox(s, other) : null, before ? null : s => AddOutbox(s, other));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Contains(Database(Intended), error.Message, StringComparison.Ordinal);
        Assert.Contains(Database(other), error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", error.Message, StringComparison.OrdinalIgnoreCase);
        await AssertNotReceivedAsync();
        await AssertEmptyAsync(other);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WriterOfAnotherLayoutOrSchema_FailsTheStart(bool layout)
    {
        var otherLayout = TestLayout.Current == OutboxStorageLayout.Split ? OutboxStorageLayout.SingleTable : OutboxStorageLayout.Split;
        await PublishPlacedAsync();
        using var host = Host(Intended, after: s => s.AddSingleton(sp => new NpgsqlOutboxWriter(sp.GetRequiredService<IOutboxSerializer>(), TimeProvider.System,
            layout: layout ? otherLayout : TestLayout.Current, schema: layout ? TestSchema.Current : "elsewhere")));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Contains(layout ? otherLayout.ToString() : "elsewhere", error.Message, StringComparison.Ordinal);
        await AssertNotReceivedAsync();
    }

    // Nothing can tell where it reads.
    [Fact]
    public async Task StoreOfTheApplication_FailsTheStart()
    {
        using var host = Host(Intended, after: s => s.AddSingleton<IOutboxStore>(new MemoryOutboxStore(0)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        // The cleanup refuses this store too, so the check is asked for its own reason.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Services.GetRequiredService<MessagingStorage>().CheckAsync(default));
        Assert.Contains(nameof(MemoryOutboxStore), error.Message, StringComparison.Ordinal);
        await AssertNotReceivedAsync(published: false);
    }

    // The addresses are equal, and only a connection shows that the handlers cannot use theirs.
    [Fact]
    public async Task HandlersWithARefusedLogin_FailTheStart()
    {
        using var host = Host(With(Intended, settings => settings.Password = "wrong"), s => AddOutbox(s, Intended));
        Assert.Equal(PostgresErrorCodes.InvalidPassword, (await Assert.ThrowsAsync<PostgresException>(() => host.StartAsync())).SqlState);
        await AssertNotReceivedAsync(published: false);
    }

    [Fact]
    public async Task TwoPoolsAndAnotherAddressOfOneDatabase_AreTheSame()
    {
        var uri = new NpgsqlConnectionStringBuilder(Intended);
        await using var proxy = PausableTcpProxy.Start(uri.Host!, uri.Port);
        var alias = With(Intended, settings => (settings.Host, settings.Port) = ("127.0.0.1", proxy.Port));
        await using var shipped = await ShippedAsync();
        var order = await PublishPlacedAsync();
        using var host = Host(Intended, s => AddOutbox(s, alias));

        await host.StartAsync();

        await AssertHandledOnceAsync(host, order, shipped);
        await host.StopAsync();
    }

    [Fact]
    public async Task DatabaseThatIsAwayAtTheStart_HoldsTheReceiversUntilItIsChecked()
    {
        var uri = new NpgsqlConnectionStringBuilder(Intended);
        await using var proxy = PausableTcpProxy.Start(uri.Host!, uri.Port);
        proxy.Cut(refuseFor: TimeSpan.FromMinutes(5));
        await using var shipped = await ShippedAsync();
        var order = await PublishPlacedAsync();
        using var host = Host(With(Intended, settings => (settings.Host, settings.Port) = ("127.0.0.1", proxy.Port)));

        await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));

        await Task.Delay(TimeSpan.FromSeconds(1));
        await AssertNotReceivedAsync();
        proxy.Cut();
        await AssertHandledOnceAsync(host, order, shipped);
        await host.StopAsync();
    }

    // The host runs already, so it can only refuse to receive.
    [Fact]
    public async Task OtherDatabaseThatShowsOnlyAfterTheStart_IsNeverReceivedInto()
    {
        var other = await OtherDatabaseAsync();
        var uri = new NpgsqlConnectionStringBuilder(other);
        await using var proxy = PausableTcpProxy.Start(uri.Host!, uri.Port);
        proxy.Cut(refuseFor: TimeSpan.FromMinutes(5));
        await PublishPlacedAsync();
        using var host = Host(Intended, s => AddOutbox(s, With(other, settings => (settings.Host, settings.Port) = ("127.0.0.1", proxy.Port))));
        await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));
        proxy.Cut();

        await Polling.WaitUntil(() => _log.Entries.Any(entry => entry.Level == LogLevel.Error && entry.Message.Contains("does not receive", StringComparison.Ordinal)), "the refusal", 30);

        await AssertNotReceivedAsync();
        await AssertEmptyAsync(other);
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task HostThatNeverReachedItsDatabase_StopsAtOnce()
    {
        using var host = Host("Host=127.0.0.1;Port=1;Database=none;Username=none");
        await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await AssertNotReceivedAsync(published: false);
    }

    [Theory]
    [InlineData("a", "a", "a", OutboxTarget.Verified)]
    [InlineData("a", "b", "a", OutboxTarget.Mismatch)]
    // The server changed between the questions, so its answer says nothing about the other.
    [InlineData("a", "b", "b", OutboxTarget.Unavailable)]
    [InlineData("a", "a", "b", OutboxTarget.Unavailable)]
    internal void ServerThatChangesDuringTheCheck_IsAskedAgain(string before, string written, string after, OutboxTarget expected) =>
        Assert.Equal(expected, OutboxRegistration.Compare(before, written, after));

    private static string Database(string connectionString) => new NpgsqlConnectionStringBuilder(connectionString).Database!;

    // Into the queue of the handler, which a host of before has left with its backlog.
    private async Task<Guid> PublishPlacedAsync()
    {
        var options = new RabbitMqMessagingOptions();
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true));
        await new RabbitMqQueue(Queue) { DeliveryLimit = options.DeliveryLimit, RetryMinimum = options.RetryMinimum, RetryMaximum = options.RetryMaximum }
            .DeclareAsync(channel, ["storage.placed.v1"], default);
        var order = Guid.NewGuid();
        await channel.BasicPublishAsync("storage.placed.v1", "", mandatory: true,
            new BasicProperties { MessageId = OutboxMessageIds.New().ToString(), Type = "storage.placed.v1", Persistent = true },
            System.Text.Encoding.UTF8.GetBytes($$"""{"order":"{{order}}"}"""));
        return order;
    }

    private async Task AssertNotReceivedAsync(bool published = true)
    {
        Assert.DoesNotContain(Queue, _connections);
        Assert.Equal(0L, await ScalarAsync(Intended, "SELECT count(*) FROM storage_effects"));
        Assert.Equal(0L, await ScalarAsync(Intended, TestSchema.In("SELECT count(*) FROM outbox.inbox_messages")));
        if (!published) return;
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        Assert.Equal(1u, await channel.MessageCountAsync(Queue));
    }

    private static async Task AssertEmptyAsync(string connectionString)
    {
        Assert.Equal(0L, await ScalarAsync(connectionString, "SELECT count(*) FROM storage_effects"));
        Assert.Equal(0L, await ScalarAsync(connectionString, TestSchema.In("SELECT count(*) FROM outbox.inbox_messages")));
        Assert.Equal(0L, await ScalarAsync(connectionString, $"SELECT count(*) FROM {TestLayout.Tables.FirstInsert}"));
    }

    private async Task<ShippedQueue> ShippedAsync()
    {
        var connection = await broker.ConnectAmqp091Async();
        var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeclareAsync("storage.shipped.v1", ExchangeType.Fanout, durable: true, autoDelete: false);
        var queue = await channel.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        await channel.QueueBindAsync(queue.QueueName, "storage.shipped.v1", "");
        return new(connection, channel, queue.QueueName);
    }

    private sealed record ShippedQueue(IConnection Connection, IChannel Channel, string Name) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Channel.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private async Task AssertHandledOnceAsync(IHost host, Guid order, ShippedQueue shipped)
    {
        BasicGetResult? sent = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while ((sent = await shipped.Channel.BasicGetAsync(shipped.Name, autoAck: true)) is null)
        {
            Assert.True(DateTime.UtcNow < deadline, "No event in time. The log: " + string.Join(Environment.NewLine, _log.Entries.TakeLast(15)));
            await Task.Delay(50);
        }
        Assert.Contains(order.ToString(), System.Text.Encoding.UTF8.GetString(sent.Body.Span), StringComparison.Ordinal);
        await Task.Delay(300);
        Assert.Null(await shipped.Channel.BasicGetAsync(shipped.Name, autoAck: true));
        Assert.Contains(Queue, _connections);
        Assert.Equal(order, await ScalarAsync(Intended, "SELECT order_id FROM storage_effects"));
        Assert.Equal(1L, await ScalarAsync(Intended, "SELECT count(*) FROM storage_effects"));
        Assert.Equal(1L, await ScalarAsync(Intended, TestSchema.In("SELECT count(*) FROM outbox.inbox_messages")));
        // The dispatcher of this host has nothing left, so the row was in the database that it reads.
        while ((await host.Services.GetRequiredService<IOutboxStore>().GetBacklogAsync(default)).OldestPending is not null)
        {
            Assert.True(DateTime.UtcNow < deadline, "The event is still pending.");
            await Task.Delay(50);
        }
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(With(connectionString, settings => settings.Pooling = false));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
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
