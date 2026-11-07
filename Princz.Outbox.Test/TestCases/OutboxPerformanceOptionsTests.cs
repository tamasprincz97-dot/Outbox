using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.UnitOfWork;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql;
using Princz.Outbox.Serialization;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public class OutboxPerformanceOptionsTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private static readonly IOutboxSerializer Serializer = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static ProductAddedEvent Message() => new() { Id = 1, Name = "performance", CreationDate = DateTime.UtcNow, OutboxMessageId = Guid.NewGuid() };

    private ServiceProvider Build(NpgsqlDataSource source, IOutboxPublisher publisher, OutboxWriterMode mode = OutboxWriterMode.Array,
        Action<OutboxOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Serializer);
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddNpgsqlOutboxServices(source, writerMode: mode);
        services.Configure<OutboxOptions>(o => { o.OutboxProcessorBatchSize = 2; o.OutboxProcessorMaxParalleism = 2; configure?.Invoke(o); });
        return services.BuildServiceProvider();
    }

    private async Task<Guid> SaveAsync(ServiceProvider provider)
    {
        await using var unit = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWork();
        unit.AddOutboxMessage(Message());
        await unit.CommitAsync();
        await using var db = TestDbContextFactory.CreateDbContext();
        return await db.OutboxMessages.OrderByDescending(x => x.OccurredOnUtc).Select(x => x.Id).FirstAsync();
    }

    private async Task ResetAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
    }

    [Theory]
    [InlineData(OutboxWriterMode.Compatibility)]
    [InlineData(OutboxWriterMode.Prepared)]
    [InlineData(OutboxWriterMode.Array)]
    [InlineData(OutboxWriterMode.Copy)]
    public async Task RegisteredWriter_CommitsAndRollsBack(OutboxWriterMode mode)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher(), mode);
        await using (var unit = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWork())
        {
            unit.AddOutboxMessage(Message());
        }
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.Equal(0, await db.OutboxMessages.CountAsync());
        await SaveAsync(provider);
        Assert.Equal(1, await db.OutboxMessages.CountAsync());
    }

    [Fact]
    public async Task CommitWithInsertOption_ReachesTheRegisteredWriter()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher(), OutboxWriterMode.Array, o => o.CommitWithInsert = true);
        await using var unit = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWork();
        Assert.True(Assert.IsType<NpgsqlArrayOutboxUnitOfWork>(unit).CommitWithInsert);
    }

    [Fact]
    public async Task SavedBatches_DrainWithoutWaitingForThePoll()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher(), configure: o =>
        {
            o.OutboxProcessorBatchSize = 1;
            o.OutboxProcessorFrequencySeconds = 3600;
        });
        for (var i = 0; i < 3; i++) await SaveAsync(provider);

        // One startup signal covers all three batches: each full batch keeps the worker reading.
        using var worker = new OutboxBackgroundService(provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<OutboxOptions>>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxBackgroundService>.Instance);
        await worker.StartAsync(default);
        await using var db = TestDbContextFactory.CreateDbContext();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && await db.OutboxMessages.CountAsync(m => m.ProcessedOnUtc != null) < 3)
            await Task.Delay(20);
        var processed = await db.OutboxMessages.CountAsync(m => m.ProcessedOnUtc != null);
        await worker.StopAsync(default);

        Assert.Equal(3, processed);
    }

    [Fact]
    public async Task CommittedPayload_IsReadableAtOnceByAnyWorker_AndPublishesIntact()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var publisher = new Publisher();
        await using var provider = Build(source, publisher);
        var id = await SaveAsync(provider);
        // The writer takes no ownership: another worker can read the row as soon as it commits, and its abandoned read costs nothing.
        using (var other = new NpgsqlOutboxStore(source))
        await using (var competing = await other.ReadBatchAsync(10))
            Assert.Equal(id, Assert.Single(competing.Messages).Id);
        await using var scope = provider.CreateAsyncScope();
        Assert.Equal(1, (await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync()).Acknowledged);
        Assert.Equal(id, Assert.Single(publisher.Ids));
        var decoded = Assert.IsType<ProductAddedEvent>(Serializer.DeserializeMemory(publisher.Payload!, typeof(ProductAddedEvent)));
        Assert.Equal("performance", decoded.Name);
        await using var db = TestDbContextFactory.CreateDbContext();
        var row = await db.OutboxMessages.SingleAsync();
        Assert.Equal(0, row.RetryCount);
        Assert.NotNull(row.ProcessedOnUtc);
    }

    [Fact]
    public async Task PayloadRead_PreservesLargeRandomPayload()
    {
        await ResetAsync();
        var bytes = new byte[128 * 1024];
        new Random(19).NextBytes(bytes);
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            db.OutboxMessages.Add(new OutboxMessageEntity { Id = Guid.NewGuid(), TypeId = 1, Content = bytes, OccurredOnUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        await using var batch = await store.ReadBatchAsync(10);
        Assert.Equal(bytes, Assert.Single(batch.Messages).Content.ToArray());
    }

    /// <summary>
    /// One store reuses its batch buffers. Growing payloads force the slab to grow mid-read, and the second batch reuses the
    /// first one's buffers: every payload must still match its row, and a disposed batch must stop exposing the buffers.
    /// </summary>
    [Fact]
    public async Task ReusedBatchBuffers_KeepEveryPayloadIntactAcrossSlabGrowthAndBatches()
    {
        await ResetAsync();
        var random = new Random(23);
        var rows = Enumerable.Range(0, 6).Select(i =>
        {
            var content = new byte[1 << (8 + 2 * i)]; // 256 B .. 256 KB, so the slab grows several times
            random.NextBytes(content);
            return new OutboxMessageEntity { Id = Guid.NewGuid(), TypeId = 1, Content = content, OccurredOnUtc = DateTime.UtcNow.AddSeconds(i) };
        }).ToArray();
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            db.OutboxMessages.AddRange(rows);
            await db.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);

        var first = await store.ReadBatchAsync(3);
        var stale = first.Messages;
        Assert.Equal(rows.Take(3).Select(r => r.Content), first.Messages.Select(m => m.Content.ToArray()));
        await first.SaveAsync(first.Messages.Select(m => m.Id).ToArray(), default, [TimeSpan.FromSeconds(1)]);
        await first.DisposeAsync();
        Assert.Empty(first.Messages);
        await using (var second = await store.ReadBatchAsync(3))
        {
            Assert.Equal(rows.Skip(3).Select(r => r.Content), second.Messages.Select(m => m.Content.ToArray()));
            Assert.Equal(rows.Skip(3).Select(r => r.Id), second.Messages.Select(m => m.Id));
        }
        // The first batch's descriptor list now belongs to the pool, so it refuses reads instead of showing the second batch.
        Assert.Throws<ObjectDisposedException>(() => stale[0]);
    }

    [Fact]
    public async Task Pipeline_OverlapsBatches_RespectsPerBatchConcurrencyAndOwnership()
    {
        await ResetAsync();
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            for (var i = 0; i < 8; i++)
                db.OutboxMessages.Add(new OutboxMessageEntity { Id = Guid.NewGuid(), TypeId = 1, Content = new byte[] { (byte)i }, OccurredOnUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var publisher = new Publisher(delay: 20);
        await using var provider = Build(source, publisher, OutboxWriterMode.Prepared, o => o.ConcurrentBatches = 2);
        var result = await provider.GetRequiredService<OutboxPipeline>().DispatchAsync();
        Assert.Equal(4, result.Acknowledged);
        Assert.Equal(4, publisher.Ids.Distinct().Count());
        // Two batches of two, each limited to two publishes: nothing caps them together any more.
        Assert.InRange(publisher.MaxActive, 1, 4);
        Assert.Equal(4, (await provider.GetRequiredService<OutboxPipeline>().DispatchAsync()).Acknowledged);
        Assert.Equal(8, publisher.Ids.Distinct().Count());
    }

    [Fact]
    public void PublishAfterCommitRegistration_IsRejected()
    {
        using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var services = new ServiceCollection();
#pragma warning disable CS0618 // The retired mode is what this rejects.
        var error = Assert.Throws<ArgumentException>(() => services.AddNpgsqlOutboxServices(source, OutboxWriterMode.PublishAfterCommit));
#pragma warning restore CS0618
        Assert.Equal("writerMode", error.ParamName);
        Assert.Empty(services);
    }

    [Fact]
    public async Task FailedCommit_RollsBackEveryRow_AndTheNextCommitIsReadableAtOnce()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher());
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION outbox.reject_insert() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'injected insert failure'; END $$;
            CREATE TRIGGER reject_insert BEFORE INSERT ON outbox.outbox_messages FOR EACH ROW EXECUTE FUNCTION outbox.reject_insert();
            """);
        try { await Assert.ThrowsAsync<PostgresException>(() => SaveAsync(provider)); }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_insert ON outbox.outbox_messages; DROP FUNCTION outbox.reject_insert()");
        }
        Assert.Equal(0, await db.OutboxMessages.CountAsync());
        var id = await SaveAsync(provider);
        Assert.Null((await db.OutboxMessages.SingleAsync(x => x.Id == id)).LockedBy);
        using var store = new NpgsqlOutboxStore(source);
        await using var batch = await store.ReadBatchAsync(10);
        Assert.Equal(id, Assert.Single(batch.Messages).Id);
    }

    [Fact]
    public async Task MultiMessageUnit_IsReadableInOneBatch()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher());
        await using (var unit = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWork())
        {
            for (var i = 0; i < 3; i++) unit.AddOutboxMessage(Message());
            await unit.CommitAsync();
        }
        using var store = new NpgsqlOutboxStore(source);
        await using var batch = await store.ReadBatchAsync(10);
        Assert.Equal(3, batch.Messages.Count);
    }

    [Fact]
    public async Task OverlappingBatches_RetryInterruptedRowsInIsolation()
    {
        await ResetAsync();
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            for (var i = 0; i < 4; i++)
                db.OutboxMessages.Add(new OutboxMessageEntity { Id = Guid.NewGuid(), TypeId = 1, Content = new byte[] { (byte)i }, OccurredOnUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var publisher = new InterruptedPublisher();
        await using var provider = Build(source, publisher, OutboxWriterMode.Prepared, o => o.ConcurrentBatches = 2);
        var result = await provider.GetRequiredService<OutboxPipeline>().DispatchAsync();
        Assert.Equal(3, result.Acknowledged);
        Assert.Equal(1, result.Retried);
        Assert.Equal(4, publisher.IsolatedCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HotPath_BusinessWriteAndOutboxCommitTogether(bool commit)
    {
        await ResetAsync();
        var name = "atomic-" + Guid.NewGuid().ToString("N");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher());
        await using (var unit = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWork())
        {
            var postgres = Assert.IsAssignableFrom<INpgsqlOutboxUnitOfWork>(unit);
            await using var business = new NpgsqlCommand("INSERT INTO data.products (name) VALUES ($1)", postgres.Connection, postgres.Transaction);
            business.Parameters.AddWithValue(name);
            await business.ExecuteNonQueryAsync();
            unit.AddOutboxMessage(Message());
            if (commit) await unit.CommitAsync();
        }
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.Equal(commit, await db.Products.AnyAsync(p => p.Name == name));
        Assert.Equal(commit ? 1 : 0, await db.OutboxMessages.CountAsync());
    }

    private sealed class InterruptedPublisher : IOutboxPublisher
    {
        private readonly ConcurrentDictionary<Guid, int> _attempts = new();
        public int IsolatedCalls;
        public ValueTask PublishIsolatedAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            Interlocked.Increment(ref IsolatedCalls);
            return PublishAsync(message, ct);
        }
        // Isolation now covers only same-batch siblings, so overlapping batches may retry at the same time.
        public async ValueTask PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var attempt = _attempts.AddOrUpdate(message.Id, 1, (_, previous) => previous + 1);
            await Task.Delay(10, ct);
            if (attempt == 1 || message.Content.Span[0] == 0) throw new OutboxPublishInterruptedException("closed channel");
        }
    }

    private sealed class Publisher(int delay = 0) : IOutboxPublisher
    {
        public ConcurrentBag<Guid> Ids { get; } = new();
        public byte[]? Payload;
        private int _active;
        public int MaxActive;
        public async ValueTask PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var active = Interlocked.Increment(ref _active);
            int previous;
            do { previous = MaxActive; } while (active > previous && Interlocked.CompareExchange(ref MaxActive, active, previous) != previous);
            try
            {
                if (delay > 0) await Task.Delay(delay, ct);
                Payload = message.Content.ToArray();
                Ids.Add(message.Id);
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }
}
