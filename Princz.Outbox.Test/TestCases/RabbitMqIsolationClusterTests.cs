using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// A quorum queue without a majority on three real RabbitMQ nodes, with the registered publisher, the workers and PostgreSQL: tests 9
/// to 11 of section 11 in docs/design/2026-12-29-step-6-isolation.md.
/// </summary>
public sealed class RabbitMqIsolationClusterTests(TestDbInDockerFixture database, RabbitMqClusterFixture cluster)
    : TestDbTestBase(database), IClassFixture<RabbitMqClusterFixture>, IAsyncLifetime
{
    private const int Sick = 7001, SickToo = 7002, SickAsWell = 7003, Well = 7010, AlsoWell = 7011;
    private readonly string _sick = "sick-" + Guid.NewGuid().ToString("N"), _well = "well-" + Guid.NewGuid().ToString("N"),
        _exchange = "routes-" + Guid.NewGuid().ToString("N");
    private readonly Lock _gate = new();
    private readonly List<IConnection> _opened = [];

    public async Task InitializeAsync()
    {
        await cluster.ReturnTheLastNodeAsync();
        await cluster.DeclareOnTheLastNodeAsync(_sick);
        await using var connection = await cluster.ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        await channel.QueueDeclareAsync(_well, durable: true, exclusive: false, autoDelete: false);
        await channel.ExchangeDeclareAsync(_exchange, ExchangeType.Direct, durable: true);
        foreach (var type in new[] { Sick, SickToo, SickAsWell }) await channel.QueueBindAsync(_sick, _exchange, $"{type}");
        foreach (var type in new[] { Well, AlsoWell }) await channel.QueueBindAsync(_well, _exchange, $"{type}");
        await ExecuteAsync(TestLayout.Tables.Truncate);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task T9_QueueWithoutAMajority_HoldsBackNothingElse_AlsoAfterARestart()
    {
        await cluster.LoseTheLastNodeAsync();
        await SeedAsync((Sick, 60), (Well, 200), (AlsoWell, 200));
        await using (var first = await StartAsync())
        {
            await UntilOpenAsync(0, Well, AlsoWell);
            await UntilOpenAsync(60, Sick);
            await Polling.WaitUntil(() => first.Isolation.Of(Sick).IsPaused, "the pause starts");
            Assert.False(first.Isolation.Of(Well).IsPaused || first.Isolation.Of(AlsoWell).IsPaused);
        }
        // A new process knows of no pause, and its channels have never sent to the queue.
        await SeedAsync((Sick, 20), (Well, 200), (AlsoWell, 200));
        await using var second = await StartAsync();
        await UntilOpenAsync(0, Well, AlsoWell);
        Assert.Equal(0, await CountAsync("retry_count > 0 OR failed_permanently_on_utc IS NOT NULL"));
        Assert.False(second.Isolation.Of(Well).IsPaused || second.Isolation.Of(AlsoWell).IsPaused);

        await cluster.ReturnTheLastNodeAsync();
        await UntilOpenAsync(0, Sick);
        Assert.Equal(0, await CountAsync("retry_count > 0"));
        await Polling.WaitUntil(() => !second.Isolation.Of(Sick).IsPaused, "the pause ends");
    }

    // The design asks for ten minutes with the real times; the probes here come ten times as often.
    [Fact]
    public async Task T10_QueueLostOnUsedChannels_ForALongTime_NeverStopsTheOthers()
    {
        await using var host = await StartAsync();
        await SeedAsync((Sick, 100), (Well, 100));
        await UntilOpenAsync(0, Sick, Well);
        await cluster.LoseTheLastNodeAsync();
        var publisher = host.Publisher;
        var slowest = TimeSpan.Zero;
        var end = DateTime.UtcNow.AddSeconds(40);
        while (DateTime.UtcNow < end)
        {
            await SeedAsync((Sick, 20), (Well, 20), (AlsoWell, 20));
            var started = DateTime.UtcNow;
            await UntilOpenAsync(0, Well, AlsoWell);
            if (DateTime.UtcNow - started > slowest) slowest = DateTime.UtcNow - started;
            Assert.InRange(publisher.Isolating!.MostUnanswered, 0, 31);
            await Task.Delay(200);
        }
        Assert.True(host.Isolation.Of(Sick).IsPaused);
        Assert.False(host.Isolation.Of(Well).IsPaused || host.Isolation.Of(AlsoWell).IsPaused);
        Assert.Equal(0, await CountAsync("retry_count > 0 OR failed_permanently_on_utc IS NOT NULL"));
        // The limit, both questions and a new connection, with room for a busy machine.
        Assert.True(slowest < TimeSpan.FromSeconds(8), $"The healthy rows once took {slowest}.");

        await cluster.ReturnTheLastNodeAsync();
        await UntilOpenAsync(0, Sick);
        Assert.Equal(0, await CountAsync("retry_count > 0"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T11_ThreeRoutesToOneQueue_NeverStopTheConnection(bool oneName)
    {
        await using var host = await StartAsync(o =>
        {
            if (oneName) o.DestinationForType = type => type is Sick or SickToo or SickAsWell ? "the sick queue" : null;
        });
        await SeedAsync((Sick, 30), (SickToo, 30), (SickAsWell, 30), (Well, 30));
        await UntilOpenAsync(0, Sick, SickToo, SickAsWell, Well);
        await cluster.LoseTheLastNodeAsync();
        for (var i = 0; i < 5; i++)
        {
            await SeedAsync((Sick, 60), (SickToo, 60), (SickAsWell, 60), (Well, 60));
            await UntilOpenAsync(0, Well);
            Assert.InRange(host.Publisher.Isolating!.MostUnanswered, 0, 31);
        }
        Assert.Equal(0, await CountAsync("retry_count > 0"));
        Assert.Equal(oneName, ReferenceEquals(host.Isolation.Of(Sick), host.Isolation.Of(SickToo)));
        await cluster.ReturnTheLastNodeAsync();
        await UntilOpenAsync(0, Sick, SickToo, SickAsWell);
    }

    // The rows that name their queue are sent to it, not to the exchange. Here they all have one type, so only the queue differs.
    [Fact]
    public async Task RowsForAQueueWithoutAMajority_HoldBackNoRowsForAnotherQueue_OfTheSameType()
    {
        OutboxQueues.Add(_sick, _well);
        await using var host = await StartAsync();
        var (firstSick, firstWell) = (await SeedForQueueAsync(_sick, 20), await SeedForQueueAsync(_well, 20));
        await UntilOpenAsync(0, [.. firstSick, .. firstWell]);
        await cluster.LoseTheLastNodeAsync();
        var sick = new List<Guid>();
        var well = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            sick.AddRange(await SeedForQueueAsync(_sick, 20));
            well.AddRange(await SeedForQueueAsync(_well, 20));
            await UntilOpenAsync(0, well);
        }
        Assert.Equal(sick.Count, await CountAsync($"processed_on_utc IS NULL AND {In(sick)}"));
        Assert.Equal(0, await CountAsync("retry_count > 0 OR failed_permanently_on_utc IS NOT NULL"));

        await cluster.ReturnTheLastNodeAsync();
        await UntilOpenAsync(0, sick);
        Assert.Equal(0, await CountAsync("retry_count > 0 OR failed_permanently_on_utc IS NOT NULL"));
        await using var connection = await cluster.ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        Assert.Equal([.. firstSick, .. sick], await IdsInAsync(_sick));
        Assert.Equal([.. firstWell, .. well], await IdsInAsync(_well));

        // At least once: a send that was not answered when the node went may arrive twice.
        async Task<HashSet<Guid>> IdsInAsync(string queue)
        {
            var ids = new HashSet<Guid>();
            while (await channel.BasicGetAsync(queue, autoAck: true) is { } message) ids.Add(Guid.Parse(message.BasicProperties.MessageId!));
            return ids;
        }
    }

    private async Task<List<Guid>> SeedForQueueAsync(string queue, int count)
    {
        var ids = new List<Guid>(count);
        await using var db = TestDbContextFactory.CreateDbContext();
        for (var i = 0; i < count; i++)
        {
            ids.Add(OutboxMessageIds.New());
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = ids[^1], TypeId = Sick, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = [1],
                Metadata = OutboxMetadata.Format(null, null, null, null, queue),
            });
        }
        await db.SaveChangesAsync();
        return ids;
    }

    private static string In(List<Guid> ids) => $"id IN ({string.Join(',', ids.Select(id => $"'{id}'"))})";

    private Task UntilOpenAsync(long count, List<Guid> ids) => UntilAsync($"processed_on_utc IS NULL AND {In(ids)}", count);

    [Fact]
    public async Task ConnectionsAreOpenedForTheSideAndForReplacements_AndAllAreClosedAtTheEnd()
    {
        await cluster.LoseTheLastNodeAsync();
        await SeedAsync((Sick, 20), (Well, 20));
        await using (await StartAsync())
        {
            await UntilOpenAsync(0, Well);
            await UntilAsync("error LIKE 'Paused:%'", 20);
        }
        IConnection[] opened;
        lock (_gate) opened = [.. _opened];
        Assert.InRange(opened.Length, 2, 4);
        Assert.All(opened, static connection => Assert.False(connection.IsOpen));
    }

    private async Task<Host> StartAsync(Action<OutboxOptions>? configure = null)
    {
        var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var services = new ServiceCollection().AddLogging();
        services.AddRabbitMqOutboxPublisher(async (_, ct) =>
        {
            var connection = await cluster.ConnectAsync(ct);
            lock (_gate) _opened.Add(connection);
            return connection;
        }, o => (o.Exchange, o.RoutingKeyForType) = (_exchange, static type => $"{type}"));
        services.AddOutboxStorageLayout(TestLayout.Current).AddTestSchema().AddNpgsqlOutboxServices(source).AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o =>
        {
            o.BatchSize = 100;
            o.PublishParallelism = 32;
            o.PublishBatchTimeout = TimeSpan.FromSeconds(10);
            o.PollInterval = o.RetryPollInterval = TimeSpan.FromMilliseconds(100);
            o.DestinationTimeout = TimeSpan.FromMilliseconds(500);
            o.IsolationTimes = new OutboxIsolationTimes
            {
                Probes = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)], ProbeLimit = TimeSpan.FromMilliseconds(500), Sweep = TimeSpan.FromSeconds(1),
            };
            configure?.Invoke(o);
        });
        var host = new Host(services.BuildServiceProvider(), source);
        foreach (var service in host.Services) await service.StartAsync(default);
        return host;
    }

    private sealed class Host(ServiceProvider provider, NpgsqlDataSource source) : IAsyncDisposable
    {
        internal IHostedService[] Services { get; } = provider.GetServices<IHostedService>().ToArray();
        internal OutboxIsolation Isolation => provider.GetRequiredService<OutboxDispatcher>().Isolation!;
        internal RabbitMqConnectingPublisher Publisher => (RabbitMqConnectingPublisher)provider.GetRequiredService<IOutboxPublisher>();

        public async ValueTask DisposeAsync()
        {
            foreach (var service in Services.Reverse()) await service.StopAsync(default);
            await provider.DisposeAsync();
            await source.DisposeAsync();
        }
    }

    private async Task SeedAsync(params (int TypeId, int Count)[] rows)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        foreach (var (typeId, count) in rows)
        {
            for (var i = 0; i < count; i++)
            {
                db.OutboxMessages.Add(new OutboxMessageEntity
                {
                    Id = OutboxMessageIds.New(), TypeId = typeId, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = [1],
                });
            }
        }
        await db.SaveChangesAsync();
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    private async Task<long> CountAsync(string where)
    {
        await using var connection = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {TestLayout.Tables.State} WHERE {where}", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private Task UntilOpenAsync(long count, params int[] types) => UntilAsync("processed_on_utc IS NULL AND " +
        $"id IN (SELECT id FROM {TestLayout.Tables.FirstInsert} WHERE type_id IN ({string.Join(',', types)}))", count);

    private async Task UntilAsync(string where, long count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(45);
        long now;
        while ((now = await CountAsync(where)) != count)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Not in time: {now} rows instead of {count} with {where}");
            await Task.Delay(20);
        }
    }
}
