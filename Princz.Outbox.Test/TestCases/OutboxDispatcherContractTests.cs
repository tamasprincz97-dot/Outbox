using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxDispatcherContractTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private sealed class DelayedClaimStore(IOutboxStore inner) : IOutboxStore
    {
        internal TaskCompletionSource Claimed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<OutboxMessageBatch> ClaimAsync(int size, string token, TimeSpan duration, CancellationToken ct = default)
        {
            var batch = await inner.ClaimAsync(size, token, duration, ct);
            Claimed.TrySetResult();
            try { await Release.Task.WaitAsync(ct); return batch; }
            catch { batch.Dispose(); throw; }
        }
        public ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> ids, string token, CancellationToken ct = default) => inner.CompleteAsync(ids, token, ct);
        public ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string token, TimeSpan[] delays, CancellationToken ct = default) => inner.RetryAsync(failures, token, delays, ct);
        public ValueTask<int> RenewAsync(string token, TimeSpan duration, CancellationToken ct = default) => inner.RenewAsync(token, duration, ct);
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => inner.GetDeadLettersAsync(limit, ct);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => inner.ReplayAsync(id, ct);
    }

    private async Task SeedAsync(int count)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
        for (var i = 0; i < count; i++)
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = Guid.NewGuid(), TypeId = 1, Content = [(byte)i], OccurredOnUtc = DateTime.UtcNow.AddSeconds(i)
            });
        await db.SaveChangesAsync();
    }

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, TimeSpan? lease = null, TimeSpan? timeout = null) =>
        new(store, publisher, Options.Create(new OutboxOptions
        {
            OutboxProcessorBatchSize = 10, OutboxProcessorMaxParalleism = 2,
            LeaseDuration = lease ?? TimeSpan.FromMinutes(1),
            PublishBatchTimeout = timeout ?? TimeSpan.FromSeconds(5),
            RetryIntervals = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)]
        }), NullLogger<OutboxDispatcher>.Instance);

    [Fact]
    public async Task ClaimReadOutlivesLease_DoesNotPublishRowsReclaimedByAnotherWorker()
    {
        await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var delayed = new DelayedClaimStore(store);
        var publisher = new CountingPublisher();
        var task = Dispatcher(delayed, publisher, TimeSpan.FromMilliseconds(100)).DispatchAsync("delayed").AsTask();
        await delayed.Claimed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(200);
        using var competing = await store.ClaimAsync(1, "competitor", TimeSpan.FromMinutes(1));
        Assert.Single(competing);
        delayed.Release.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => task);
        Assert.Equal(0, publisher.Calls);
    }

    private sealed class CountingPublisher : IOutboxPublisher
    {
        public int Calls;
        public ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task EfRegistration_UsesTheSameLeaseRenewingDispatcher()
    {
        await SeedAsync(1);
        var publisher = new BlockingPublisher();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(TestDbContextFactory);
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddOutboxServices<FirstMicroserviceDbContext>();
        services.Configure<OutboxOptions>(o => { o.LeaseDuration = TimeSpan.FromSeconds(1); o.PublishBatchTimeout = TimeSpan.FromSeconds(5); });
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var dispatch = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync("ef-worker").AsTask();
        await publisher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Task.Delay(1500);
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var competitor = new NpgsqlOutboxStore(source);
            using var batch = await competitor.ClaimAsync(1, "competitor", TimeSpan.FromMinutes(1));
            Assert.Empty(batch);
        }
        finally { publisher.Release.TrySetResult(); }
        Assert.Equal(1, (await dispatch).Acknowledged);
    }

    [Fact]
    public async Task MixedBatch_PublishesHealthyMessagesAndBatchesFailedOutcomes()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var result = await Dispatcher(store, new SelectivelyFailingPublisher()).DispatchAsync("worker");
        Assert.Equal(3, result.Acquired);
        Assert.Equal(2, result.Published);
        Assert.Equal(2, result.Acknowledged);
        Assert.Equal(1, result.Retried);
        Assert.Equal(0, result.LostClaims);
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.Equal(2, await db.OutboxMessages.CountAsync(m => m.ProcessedOnUtc != null));
        var retry = await db.OutboxMessages.SingleAsync(m => m.ProcessedOnUtc == null);
        Assert.Equal(1, retry.RetryCount);
        Assert.NotNull(retry.NextRetryAt);
    }

    [Fact]
    public async Task SlowPublisher_RenewsClaimWithoutHoldingAConnectionAcrossBrokerWait()
    {
        await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1;Timeout=2");
        using var store = new NpgsqlOutboxStore(source);
        var publisher = new BlockingPublisher();
        var task = Dispatcher(store, publisher, TimeSpan.FromSeconds(1)).DispatchAsync("worker").AsTask();
        await publisher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1500));
            using var competing = await store.ClaimAsync(1, "competitor", TimeSpan.FromMinutes(1));
            Assert.Empty(competing);
        }
        finally { publisher.Release.TrySetResult(); }
        Assert.Equal(1, (await task).Acknowledged);
    }

    [Fact]
    public async Task PublishDeadline_SchedulesRetryInsteadOfLeavingHungWork()
    {
        await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var result = await Dispatcher(store, new BlockingPublisher(), timeout: TimeSpan.FromMilliseconds(100)).DispatchAsync("worker");
        Assert.Equal(0, result.Published);
        Assert.Equal(1, result.Retried);
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.Null((await db.OutboxMessages.SingleAsync()).LockedBy);
    }

    [Fact]
    public async Task HostCancellation_DoesNotSpendTheMessageRetryBudget()
    {
        await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var publisher = new BlockingPublisher();
        using var cancellation = new CancellationTokenSource();
        var dispatch = Dispatcher(store, publisher).DispatchAsync("worker", cancellation.Token).AsTask();
        await publisher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch);
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.Equal(0, (await db.OutboxMessages.SingleAsync()).RetryCount);
    }

    private sealed class SelectivelyFailingPublisher : IOutboxPublisher
    {
        public ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default) =>
            message.Content.Span[0] == 1 ? ValueTask.FromException(new InvalidOperationException("poison")) : ValueTask.CompletedTask;
    }

    private sealed class BlockingPublisher : IOutboxPublisher
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
        }
    }
}
