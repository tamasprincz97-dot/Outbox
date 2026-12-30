using Princz.Outbox.Test.TestUtils;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

public class OutboxPerformanceOptionsTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private static readonly IOutboxSerializer Serializer = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static ProductAddedEvent Message() => new() { Id = 1, Name = "performance", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New() };

    private ServiceProvider Build(NpgsqlDataSource source, IOutboxPublisher publisher, OutboxWriterMode mode = OutboxWriterMode.Array,
        Action<OutboxOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Serializer);
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddTestSchema().AddNpgsqlOutboxServices(source, writerMode: mode);
        services.AddOutboxCompletion(OutboxCompletion.MarkProcessed); // these tests read each row's outcome back
        services.AddOutboxStorageLayout(TestLayout.Current);
        services.Configure<OutboxOptions>(o => { o.BatchSize = 2; o.PublishParallelism = 2; configure?.Invoke(o); });
        return services.BuildServiceProvider();
    }

    private async Task<Guid> SaveAsync(ServiceProvider provider)
    {
        await using var unit = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWorkAsync();
        unit.AddOutboxMessage(Message());
        await unit.CommitAsync();
        await using var db = TestDbContextFactory.CreateDbContext();
        return await db.OutboxMessages.OrderByDescending(x => x.Id).Select(x => x.Id).FirstAsync();
    }

    private async Task ResetAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
    }

    [Theory]
    [InlineData(OutboxWriterMode.Batch)]
    [InlineData(OutboxWriterMode.Array)]
    [InlineData(OutboxWriterMode.Copy)]
    public async Task RegisteredWriter_CommitsAndRollsBack(OutboxWriterMode mode)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher(), mode);
        await using (var unit = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWorkAsync())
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
        await using var unit = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWorkAsync();
        Assert.True(Assert.IsType<NpgsqlArrayOutboxUnitOfWork>(unit).CommitWithInsert);
    }

    [Fact]
    public async Task SavedBatches_DrainWithoutWaitingForThePoll()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher(), configure: o =>
        {
            o.BatchSize = 1;
            o.PollInterval = TimeSpan.FromSeconds(3600);
        });
        for (var i = 0; i < 3; i++) await SaveAsync(provider);

        // One startup signal covers all three batches: each full batch keeps the worker reading.
        using var worker = new OutboxBackgroundService(provider.GetRequiredService<IOptions<OutboxOptions>>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxBackgroundService>.Instance,
            provider.GetRequiredService<IOutboxNotifier>(), provider.GetRequiredService<OutboxPipeline>());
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
        using (var other = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current })
        await using (var competing = await other.ReadBatchAsync(10))
            Assert.Equal(id, Assert.Single(competing.Messages).Id);
        await using var scope = provider.CreateAsyncScope();
        Assert.Equal(1, (await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync()).Acknowledged);
        Assert.Equal(id, Assert.Single(publisher.Ids));
        var decoded = Assert.IsType<ProductAddedEvent>(Serializer.DeserializeMemory(publisher.Payload!, typeof(ProductAddedEvent), Serializer.Format, OutboxContentEncoding.None));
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
            db.OutboxMessages.Add(new OutboxMessageEntity { Id = OutboxMessageIds.New(), TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = bytes });
            await db.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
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
            return new OutboxMessageEntity { Id = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddSeconds(i)), TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = content };
        }).ToArray();
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            db.OutboxMessages.AddRange(rows);
            await db.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };

        var first = await store.ReadBatchAsync(3);
        var stale = first.Messages;
        Assert.Equal(rows.Take(3).Select(r => r.Content), first.Messages.Select(m => m.Content.ToArray()));
        await first.SaveAsync(first.Messages.Select(m => m.Id).ToArray(), default);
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
                db.OutboxMessages.Add(new OutboxMessageEntity { Id = OutboxMessageIds.New(), TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = new byte[] { (byte)i } });
            await db.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        // Two batches of two, each limited to two publishes. A third call in flight proves nothing caps them together;
        // with a cap of two, every call would time out at the gate and fail.
        var publisher = new Publisher(new Overlap(3));
        await using var provider = Build(source, publisher, OutboxWriterMode.Batch, o => o.ConcurrentBatches = 2);
        var result = await provider.GetRequiredService<OutboxPipeline>().DispatchAsync();
        Assert.Equal(4, result.Acknowledged);
        Assert.Equal(4, publisher.Ids.Distinct().Count());
        Assert.Equal(4, (await provider.GetRequiredService<OutboxPipeline>().DispatchAsync()).Acknowledged);
        Assert.Equal(8, publisher.Ids.Distinct().Count());
    }

    [Fact]
    public async Task FailedCommit_RollsBackEveryRow_AndTheNextCommitIsReadableAtOnce()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher());
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(TestSchema.In($"""
            CREATE FUNCTION outbox.reject_insert() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'injected insert failure'; END $$;
            CREATE TRIGGER reject_insert BEFORE INSERT ON {TestLayout.Tables.FirstInsert} FOR EACH ROW EXECUTE FUNCTION outbox.reject_insert();
            """));
        try { await Assert.ThrowsAsync<PostgresException>(() => SaveAsync(provider)); }
        finally
        {
            await db.Database.ExecuteSqlRawAsync(TestSchema.In($"DROP TRIGGER reject_insert ON {TestLayout.Tables.FirstInsert}; DROP FUNCTION outbox.reject_insert()"));
        }
        Assert.Equal(0, await db.OutboxMessages.CountAsync());
        var id = await SaveAsync(provider);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
        await using var batch = await store.ReadBatchAsync(10);
        Assert.Equal(id, Assert.Single(batch.Messages).Id);
    }

    [Fact]
    public async Task MultiMessageUnit_IsReadableInOneBatch()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher());
        await using (var unit = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWorkAsync())
        {
            for (var i = 0; i < 3; i++) unit.AddOutboxMessage(Message());
            await unit.CommitAsync();
        }
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
        await using var batch = await store.ReadBatchAsync(10);
        Assert.Equal(3, batch.Messages.Count);
    }

    [Fact]
    public async Task OverlappingBatches_RetryInterruptedRowsInIsolation()
    {
        await ResetAsync();
        await using (var seed = TestDbContextFactory.CreateDbContext())
        {
            for (var i = 0; i < 4; i++)
                seed.OutboxMessages.Add(new OutboxMessageEntity { Id = OutboxMessageIds.New(), TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = new byte[] { (byte)i } });
            await seed.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var publisher = new InterruptedPublisher();
        await using var provider = Build(source, publisher, OutboxWriterMode.Batch, o => o.ConcurrentBatches = 2);
        var result = await provider.GetRequiredService<OutboxPipeline>().DispatchAsync();
        Assert.Equal(3, result.Acknowledged);
        Assert.Equal(1, result.Retried);
        // Both batches were in flight together (the gate needs three calls), every row was interrupted once,
        // and each was then republished through the isolating call, not the ordinary one.
        Assert.Equal(4, publisher.Calls);
        Assert.Equal(4, publisher.AloneCalls);
        // Only the row that fails alone too spends a retry; the rows it interrupted complete without one.
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = (await db.OutboxMessages.ToListAsync()).OrderBy(m => m.Content[0]).ToList();
        Assert.Equal(new[] { 1, 0, 0, 0 }, rows.Select(m => m.RetryCount));
        Assert.Null(rows[0].ProcessedOnUtc);
        Assert.All(rows.Skip(1), m => Assert.NotNull(m.ProcessedOnUtc));
        Assert.All(rows, m => Assert.Null(m.FailedPermanentlyOnUtc));
    }

    /// <summary>A message the publisher held back and never sent is released without a retry, and is not an outage.</summary>
    [Fact]
    public async Task HeldBackMessages_AreReleasedWithoutARetryOrAnOutage()
    {
        await ResetAsync();
        await using (var seed = TestDbContextFactory.CreateDbContext())
        {
            for (var i = 0; i < 3; i++)
                seed.OutboxMessages.Add(new OutboxMessageEntity { Id = OutboxMessageIds.New(), TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = new byte[] { (byte)i } });
            await seed.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new HeldBackPublisher(), OutboxWriterMode.Batch, o => o.BatchSize = 3);

        var result = await provider.GetRequiredService<OutboxPipeline>().DispatchAsync();

        Assert.Equal(new OutboxDispatchResult(3, 1, 0, 2, PublisherUnavailable: false), result);
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.All(await db.OutboxMessages.ToListAsync(), m => Assert.Equal(0, m.RetryCount));
    }

    /// <summary>Row 0 is sent; row 1 is held back; row 2 is interrupted and then held back on its isolated retry.</summary>
    private sealed class HeldBackPublisher : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(message.Content.Span[0] switch
        {
            0 => OutboxPublishResult.Published,
            1 => OutboxPublishResult.NotSent,
            _ => OutboxPublishResult.Interrupted("closed channel"),
        });

        public ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
            new(OutboxPublishResult.NotSent);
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
        await using (var unit = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWorkAsync())
        {
            var postgres = Assert.IsType<INpgsqlOutboxUnitOfWork>(unit, exactMatch: false);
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

    /// <summary>Holds every call until <paramref name="required"/> are in flight together; with fewer, the calls time out.</summary>
    private sealed class Overlap(int required)
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;

        public Task WaitAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref _entered) == required) _reached.TrySetResult();
            return _reached.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    private sealed class InterruptedPublisher : IOutboxPublisher
    {
        private readonly Overlap _overlap = new(3);
        public int Calls;
        public int AloneCalls;

        // Both batches' first attempts are in flight together, and each is interrupted as if a shared channel closed.
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            await _overlap.WaitAsync(ct);
            return OutboxPublishResult.Interrupted("closed channel");
        }

        // Republished alone, only the first row fails again.
        public async ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            Interlocked.Increment(ref AloneCalls);
            await Task.Yield();
            return message.Content.Span[0] == 0 ? OutboxPublishResult.Interrupted("closed channel") : OutboxPublishResult.Published;
        }
    }

    private sealed class Publisher(Overlap? overlap = null) : IOutboxPublisher
    {
        public ConcurrentBag<Guid> Ids { get; } = new();
        public byte[]? Payload;
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            if (overlap is not null) await overlap.WaitAsync(ct);
            Payload = message.Content.ToArray();
            Ids.Add(message.Id);
            return OutboxPublishResult.Published;
        }
    }
}
