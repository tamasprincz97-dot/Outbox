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

    private ServiceProvider Build(NpgsqlDataSource source, IOutboxPublisher publisher, OutboxWriterMode mode = OutboxWriterMode.PublishAfterCommit,
        Action<OutboxOptions>? configure = null, IOutboxStore? store = null, bool dispatcherRunning = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Serializer);
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddNpgsqlOutboxServices(source, writerMode: mode);
        if (store is not null) services.AddSingleton(store);
        services.Configure<OutboxOptions>(o => { o.CommittedBatchCapacity = 1; o.OutboxProcessorBatchSize = 2; o.OutboxProcessorMaxParalleism = 2; configure?.Invoke(o); });
        var provider = services.BuildServiceProvider();
        if (dispatcherRunning) provider.GetService<OutboxCommittedBatchQueue>()?.TryRead(out _, afterPolling: true);
        return provider;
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
    public async Task QueuedBatches_DrainWithoutWaitingForThePoll()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher(), configure: o =>
        {
            o.CommittedBatchCapacity = 8;
            o.OutboxProcessorBatchSize = 100;
            o.OutboxProcessorFrequencySeconds = 3600;
        });
        for (var i = 0; i < 3; i++) await SaveAsync(provider);

        // One startup signal covers all three batches, and each comes back as a partial batch.
        using var worker = new OutboxBackgroundService(provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<OutboxOptions>>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxBackgroundService>.Instance,
            committedBatches: provider.GetRequiredService<OutboxCommittedBatchQueue>());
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
    public async Task CommittedPayload_SurvivesWriterDisposal_AndSkipsClaimRead()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var publisher = new Publisher();
        await using var provider = Build(source, publisher);
        var id = await SaveAsync(provider);
        using var competing = await new NpgsqlOutboxStore(source).ClaimAsync(10, "other", TimeSpan.FromMinutes(1));
        Assert.Empty(competing);
        var queue = provider.GetRequiredService<OutboxCommittedBatchQueue>();
        var dispatcher = new OutboxDispatcher(new NoClaimStore(new NpgsqlOutboxStore(source)), publisher,
            provider.GetRequiredService<IOptions<OutboxOptions>>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxDispatcher>.Instance, queue);
        Assert.Equal(1, (await dispatcher.DispatchAsync("memory")).Acknowledged);
        Assert.Equal(id, Assert.Single(publisher.Ids));
        var decoded = Assert.IsType<ProductAddedEvent>(Serializer.DeserializeMemory(publisher.Payload!, typeof(ProductAddedEvent)));
        Assert.Equal("performance", decoded.Name);
    }

    [Fact]
    public async Task SaturatedQueue_FallsBackToUnleasedRows_AndReleasesCapacityAfterDispatch()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher());
        var first = await SaveAsync(provider);
        var second = await SaveAsync(provider);
        using var store = new NpgsqlOutboxStore(source);
        using var polled = await store.ClaimAsync(10, "poller", TimeSpan.FromMinutes(1));
        Assert.Equal(second, Assert.Single(polled).Id);
        await store.ReleaseAsync(new[] { second }, "poller");
        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
        Assert.Equal(1, (await dispatcher.DispatchAsync("memory")).Acknowledged);
        await SaveAsync(provider);
        Assert.Equal(1, (await dispatcher.DispatchAsync("memory")).Acknowledged);
        Assert.Equal(1, (await dispatcher.DispatchAsync("poll")).Acknowledged);
    }

    [Fact]
    public async Task BusyCommittedQueue_DoesNotStarveOrdinaryPolling()
    {
        await ResetAsync();
        var fallback = Guid.NewGuid();
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            db.OutboxMessages.Add(new OutboxMessageEntity { Id = fallback, TypeId = 1, Content = [1], OccurredOnUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var publisher = new Publisher();
        await using var provider = Build(source, publisher, configure: o => o.CommittedBatchCapacity = 32);
        for (var i = 0; i < 17; i++) await SaveAsync(provider);
        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
        for (var i = 0; i < 16; i++) Assert.Equal(1, (await dispatcher.DispatchAsync("busy")).Acknowledged);
        Assert.Contains(fallback, publisher.Ids);
    }

    [Fact]
    public async Task NoDispatcherInThisProcess_LeavesRowsClaimableElsewhere()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher(), dispatcherRunning: false);

        var id = await SaveAsync(provider);

        using var store = new NpgsqlOutboxStore(source);
        using var polled = await store.ClaimAsync(10, "other-host", TimeSpan.FromMinutes(1));
        Assert.Equal(id, Assert.Single(polled).Id);
        Assert.False(provider.GetRequiredService<OutboxCommittedBatchQueue>().TryRead(out _, afterPolling: true));
    }

    [Fact]
    public async Task SingleDispatcherWithOverlappingBatches_FailsAtHostStartup()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Serializer);
        services.AddNpgsqlOutboxServices(source, singleDispatcher: true);
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o => o.ConcurrentBatches = 2);
        await using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().ToList());

        Assert.Contains(nameof(OutboxOptions.ConcurrentBatches), error.Message);
    }

    [Fact]
    public async Task OversizeBatch_UsesPollingWithoutRetainingBytes()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher(), configure: o => o.MaxCommittedBatchBytes = 1);
        var id = await SaveAsync(provider);
        using var store = new NpgsqlOutboxStore(source);
        using var polled = await store.ClaimAsync(10, "poll", TimeSpan.FromMinutes(1));
        Assert.Equal(id, Assert.Single(polled).Id);
    }

    [Fact]
    public async Task LostLocalQueue_IsRecoveredByLeaseExpiry()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = Build(source, new Publisher(), configure: o => o.LeaseDuration = TimeSpan.FromMilliseconds(100));
        var id = await SaveAsync(provider);
        provider.GetRequiredService<OutboxCommittedBatchQueue>().Dispose();
        await Task.Delay(200);
        using var store = new NpgsqlOutboxStore(source);
        using var recovered = await store.ClaimAsync(10, "recovered", TimeSpan.FromMinutes(1));
        Assert.Equal(id, Assert.Single(recovered).Id);
    }

    [Fact]
    public async Task ReclaimedQueuedMessage_IsNeverPublishedByStaleOwner()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var publisher = new Publisher();
        await using var provider = Build(source, publisher, configure: o => o.LeaseDuration = TimeSpan.FromMilliseconds(100));
        await SaveAsync(provider);
        await Task.Delay(200);
        using var store = new NpgsqlOutboxStore(source);
        using var other = await store.ClaimAsync(10, "other", TimeSpan.FromMinutes(1));
        Assert.Single(other);
        await using var scope = provider.CreateAsyncScope();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync("stale"));
        Assert.Empty(publisher.Ids);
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
        using var batch = await store.ClaimAsync(10, "reader", TimeSpan.FromMinutes(1));
        Assert.Equal(bytes, Assert.Single(batch).Content.ToArray());
    }

    [Fact]
    public async Task Pipeline_OverlapsBatches_RespectsGlobalConcurrencyAndFencing()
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
        var result = await provider.GetRequiredService<OutboxPipeline>().DispatchAsync("pipeline");
        Assert.Equal(4, result.Acknowledged);
        Assert.Equal(4, publisher.Ids.Distinct().Count());
        Assert.InRange(publisher.MaxActive, 1, 2);
        Assert.Equal(4, (await provider.GetRequiredService<OutboxPipeline>().DispatchAsync("pipeline")).Acknowledged);
        Assert.Equal(8, publisher.Ids.Distinct().Count());
    }

    [Fact]
    public void IncompatibleHotPathRegistration_IsRejected()
    {
        using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddNpgsqlOutboxServices(source, singleDispatcher: true, writerMode: OutboxWriterMode.PublishAfterCommit));
    }

    [Fact]
    public async Task FailedCommit_ReleasesQueueReservation_AndRollsBackEveryRow()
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
        Assert.NotNull((await db.OutboxMessages.SingleAsync(x => x.Id == id)).LockedBy);
    }

    [Fact]
    public async Task OversizeMessageCount_FallsBackWithoutExceedingQueueBatchLimit()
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
        using var batch = await store.ClaimAsync(10, "poll", TimeSpan.FromMinutes(1));
        Assert.Equal(3, batch.Count);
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
        var result = await provider.GetRequiredService<OutboxPipeline>().DispatchAsync("pipeline");
        Assert.Equal(3, result.Acknowledged);
        Assert.Equal(1, result.Retried);
        Assert.False(publisher.ConcurrentRetry);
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
        private int _active;
        public bool ConcurrentRetry;
        public int IsolatedCalls;
        public ValueTask PublishIsolatedAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            Interlocked.Increment(ref IsolatedCalls);
            return PublishAsync(message, ct);
        }
        public async ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            var active = Interlocked.Increment(ref _active);
            var attempt = _attempts.AddOrUpdate(message.Id, 1, (_, previous) => previous + 1);
            try
            {
                if (attempt > 1 && active != 1) ConcurrentRetry = true;
                await Task.Delay(10, ct);
                if (attempt == 1 || message.Content.Span[0] == 0) throw new OutboxPublishInterruptedException("closed channel");
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

    private sealed class Publisher(int delay = 0) : IOutboxPublisher
    {
        public ConcurrentBag<Guid> Ids { get; } = new();
        public byte[]? Payload;
        private int _active;
        public int MaxActive;
        public async ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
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

    private sealed class NoClaimStore(IOutboxStore inner) : IOutboxStore
    {
        public ValueTask<OutboxMessageBatch> ClaimAsync(int n, string token, TimeSpan lease, CancellationToken ct = default) => throw new InvalidOperationException("The memory path must skip the claim read.");
        public ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> ids, string token, CancellationToken ct = default) => inner.CompleteAsync(ids, token, ct);
        public ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> rows, string token, TimeSpan[] delays, CancellationToken ct = default) => inner.RetryAsync(rows, token, delays, ct);
        public ValueTask<int> RenewAsync(string token, TimeSpan lease, CancellationToken ct = default) => inner.RenewAsync(token, lease, ct);
        public ValueTask<int> ReleaseAsync(ReadOnlyMemory<Guid> ids, string token, CancellationToken ct = default) => inner.ReleaseAsync(ids, token, ct);
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int n, CancellationToken ct = default) => inner.GetDeadLettersAsync(n, ct);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => inner.ReplayAsync(id, ct);
    }
}
