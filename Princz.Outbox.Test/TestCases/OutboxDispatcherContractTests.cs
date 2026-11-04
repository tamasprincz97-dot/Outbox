using System.Collections.Concurrent;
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

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, TimeSpan? lease = null, TimeSpan? timeout = null, int parallelism = 2) =>
        new(store, publisher, Options.Create(new OutboxOptions
        {
            OutboxProcessorBatchSize = 10, OutboxProcessorMaxParalleism = parallelism,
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
    public async Task PublishDeadline_WithNoSuccessInTheBatch_IsAnOutageThatSpendsNoRetries()
    {
        await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var result = await Dispatcher(store, new BlockingPublisher(), timeout: TimeSpan.FromMilliseconds(100)).DispatchAsync("worker");
        Assert.Equal(0, result.Published);
        Assert.Equal(0, result.Retried);
        Assert.Equal(1, result.Released);
        Assert.True(result.PublisherUnavailable);
        await using var db = TestDbContextFactory.CreateDbContext();
        var row = await db.OutboxMessages.SingleAsync();
        Assert.Null(row.LockedBy);
        Assert.Equal(0, row.RetryCount);
    }

    [Fact]
    public async Task PublishDeadline_AfterASuccess_SpendsARetryForTheHungMessage()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var result = await Dispatcher(store, new BlockingAfterFirstPublisher(), timeout: TimeSpan.FromMilliseconds(300), parallelism: 1).DispatchAsync("worker");
        Assert.Equal(1, result.Acknowledged);
        Assert.Equal(1, result.Retried);
        Assert.Equal(1, result.Released);
        Assert.False(result.PublisherUnavailable);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.OccurredOnUtc).ToListAsync();
        Assert.Equal([0, 1, 0], rows.Select(m => m.RetryCount));
    }

    [Fact]
    public async Task UnavailableException_WithNoSuccess_SpendsNoRetryButBadMessagesStillDo()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var publisher = new DelegatePublisher(static m => m.Content.Span[0] == 0
            ? new InvalidOperationException("poison")
            : new OutboxPublisherUnavailableException("broker down"));
        var result = await Dispatcher(store, publisher).DispatchAsync("worker");
        Assert.Equal(1, result.Retried);
        Assert.Equal(2, result.Released);
        Assert.True(result.PublisherUnavailable);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.OccurredOnUtc).ToListAsync();
        Assert.Equal([1, 0, 0], rows.Select(m => m.RetryCount));
    }

    [Fact]
    public async Task UnavailableException_AfterASuccess_SpendsARetry()
    {
        await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var publisher = new DelegatePublisher(static m => m.Content.Span[0] == 0 ? null : new OutboxPublisherUnavailableException("flapping"));
        var result = await Dispatcher(store, publisher).DispatchAsync("worker");
        Assert.Equal(1, result.Acknowledged);
        Assert.Equal(1, result.Retried);
        Assert.False(result.PublisherUnavailable);
    }

    [Fact]
    public async Task OutageIndependentOfMessage_AfterASuccess_SpendsNoRetryAndReportsTheOutage()
    {
        await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var publisher = new DelegatePublisher(static m => m.Content.Span[0] == 0
            ? null
            : new OutboxPublisherUnavailableException("exchange missing") { IndependentOfMessage = true });
        var result = await Dispatcher(store, publisher).DispatchAsync("worker");
        Assert.Equal(1, result.Acknowledged);
        Assert.Equal(0, result.Retried);
        Assert.Equal(1, result.Released);
        Assert.True(result.PublisherUnavailable);
    }

    [Fact]
    public async Task RepeatedOutageCycles_NeverDeadLetter()
    {
        await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var dispatcher = Dispatcher(store, new DelegatePublisher(static _ => new OutboxPublisherUnavailableException("broker down")));
        for (var i = 0; i < 10; i++)
            Assert.True((await dispatcher.DispatchAsync("worker")).PublisherUnavailable);
        Assert.Empty(await store.GetDeadLettersAsync(10));
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.All(await db.OutboxMessages.ToListAsync(), m => Assert.Equal(0, m.RetryCount));
    }

    [Fact]
    public async Task InterruptedMessages_AreRepublishedAloneAndOnlyTheOneThatFailsAloneSpendsARetry()
    {
        await SeedAsync(4);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var publisher = new SharedChannelFaultPublisher(poison: 1);
        var result = await Dispatcher(store, publisher, parallelism: 4).DispatchAsync("worker");
        Assert.Equal(3, result.Acknowledged);
        Assert.Equal(1, result.Retried);
        Assert.False(result.PublisherUnavailable);
        Assert.Equal(1, publisher.MaxInFlightDuringSerialPass);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.OccurredOnUtc).ToListAsync();
        Assert.Equal([0, 1, 0, 0], rows.Select(m => m.RetryCount));
        Assert.Equal([true, false, true, true], rows.Select(m => m.ProcessedOnUtc is not null));
    }

    [Fact]
    public async Task RepeatedInterruptions_DeadLetterOnlyThePoisonRow()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var dispatcher = new OutboxDispatcher(store, new SharedChannelFaultPublisher(poison: 1), Options.Create(new OutboxOptions
        {
            OutboxProcessorBatchSize = 10, OutboxProcessorMaxParalleism = 3, RetryIntervals = [TimeSpan.Zero, TimeSpan.Zero]
        }), NullLogger<OutboxDispatcher>.Instance);
        for (var i = 0; i < 5; i++) await dispatcher.DispatchAsync("worker");
        var dead = Assert.Single(await store.GetDeadLettersAsync(10));
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.OccurredOnUtc).ToListAsync();
        Assert.Equal(rows[1].Id, dead.Id);
        Assert.Equal([true, false, true], rows.Select(m => m.ProcessedOnUtc is not null));
        Assert.Equal(0, rows[0].RetryCount);
        Assert.Equal(0, rows[2].RetryCount);
    }

    [Fact]
    public async Task OutageDuringSerialPass_ReleasesRemainingRowsWithoutSpendingRetries()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var calls = 0;
        var publisher = new DelegatePublisher(_ => Interlocked.Increment(ref calls) <= 3
            ? new OutboxPublishInterruptedException("channel closed")
            : new OutboxPublisherUnavailableException("broker down"));
        var result = await Dispatcher(store, publisher, parallelism: 3).DispatchAsync("worker");
        Assert.Equal(4, calls);
        Assert.Equal(0, result.Retried);
        Assert.Equal(3, result.Released);
        Assert.True(result.PublisherUnavailable);
    }

    [Fact]
    public void DefaultOptions_KeepInFlightLow_BecauseAStallChargesAllOfIt()
        => Assert.Equal(4, new OutboxOptions().OutboxProcessorMaxParalleism);

    [Fact]
    public async Task SixtyFourAtOnce_PublishOnASingleConnection()
    {
        var options = new OutboxOptions { OutboxProcessorMaxParalleism = 64 };
        await SeedAsync(100);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1;Timeout=5");
        using var store = new NpgsqlOutboxStore(source);
        var publisher = new GatheringPublisher(64);
        var dispatch = new OutboxDispatcher(store, publisher, Options.Create(options), NullLogger<OutboxDispatcher>.Instance).DispatchAsync("worker").AsTask();
        try
        {
            await publisher.Gathered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            // Publishes beyond the limit would need a moment to arrive.
            await Task.Delay(200);
            Assert.Equal(64, publisher.InFlight);
        }
        finally { publisher.Release.TrySetResult(); }
        var result = await dispatch.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(100, result.Published);
        Assert.Equal(100, result.Acknowledged);
    }

    private sealed class GatheringPublisher(int target) : IOutboxPublisher
    {
        private int _inFlight;
        internal int InFlight => Volatile.Read(ref _inFlight);
        internal TaskCompletionSource Gathered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _inFlight) >= target) Gathered.TrySetResult();
            try { await Release.Task.WaitAsync(ct); }
            finally { Interlocked.Decrement(ref _inFlight); }
        }
    }

    /// <summary>Behaves like a shared channel: every first attempt is interrupted, and alone only the poison row fails.</summary>
    private sealed class SharedChannelFaultPublisher(byte poison) : IOutboxPublisher
    {
        private readonly ConcurrentDictionary<Guid, int> _attempts = new();
        private int _inFlight;
        public int MaxInFlightDuringSerialPass;
        public async ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            var inFlight = Interlocked.Increment(ref _inFlight);
            try
            {
                var alone = _attempts.AddOrUpdate(message.Id, 1, static (_, attempts) => attempts + 1) % 2 == 0;
                await Task.Yield();
                if (alone) MaxInFlightDuringSerialPass = Math.Max(MaxInFlightDuringSerialPass, inFlight);
                if (!alone || message.Content.Span[0] == poison) throw new OutboxPublishInterruptedException("channel closed");
            }
            finally { Interlocked.Decrement(ref _inFlight); }
        }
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

    [Fact]
    public async Task PublishDeadline_DoesNotSpendRetryBudgetOfMessagesNeverAttempted()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var result = await Dispatcher(store, new BlockingPublisher(), timeout: TimeSpan.FromMilliseconds(100), parallelism: 1).DispatchAsync("worker");
        Assert.Equal(0, result.Retried);
        Assert.Equal(3, result.Released);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.OccurredOnUtc).ToListAsync();
        Assert.All(rows, m =>
        {
            Assert.Equal(0, m.RetryCount);
            Assert.Null(m.LockedBy);
            Assert.Null(m.NextRetryAt);
            Assert.Null(m.LeasedUntil);
        });
    }

    [Fact]
    public async Task HostCancellation_AcknowledgesPublishedWorkAndReleasesTheRest()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var publisher = new BlockingAfterFirstPublisher();
        using var cancellation = new CancellationTokenSource();
        var dispatch = Dispatcher(store, publisher, parallelism: 1).DispatchAsync("worker", cancellation.Token).AsTask();
        await publisher.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.OccurredOnUtc).ToListAsync();
        Assert.NotNull(rows[0].ProcessedOnUtc);
        Assert.All(rows.Skip(1), m =>
        {
            Assert.Null(m.ProcessedOnUtc);
            Assert.Equal(0, m.RetryCount);
            Assert.Null(m.LockedBy);
            Assert.Null(m.LeasedUntil);
        });
    }

    [Fact]
    public async Task TransientRenewalFailure_DoesNotAbortPublishing()
    {
        await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var inner = new NpgsqlOutboxStore(source);
        var publisher = new BlockingPublisher();
        var store = new ScriptedRenewalStore(inner, publisher.Entered.Task, static (call, _) => call == 1 ? throw new TimeoutException("blip") : null);
        var dispatch = Dispatcher(store, publisher, TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(10)).DispatchAsync("worker").AsTask();
        await store.RenewedSuccessfully.Task.WaitAsync(TimeSpan.FromSeconds(10));
        publisher.Release.TrySetResult();
        var result = await dispatch;
        Assert.Equal(1, result.Acknowledged);
        Assert.Equal(0, result.Retried);
    }

    [Fact]
    public async Task RepeatedRenewalFailure_AbandonsPublishingWithoutSpendingRetries()
    {
        await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var inner = new NpgsqlOutboxStore(source);
        var publisher = new BlockingPublisher();
        var store = new ScriptedRenewalStore(inner, publisher.Entered.Task, static (_, _) => throw new TimeoutException("down"));
        var result = await Dispatcher(store, publisher, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(10))
            .DispatchAsync("worker").AsTask().WaitAsync(TimeSpan.FromSeconds(9));
        Assert.Equal(0, result.Retried);
        Assert.Equal(1, result.Released);
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.Equal(0, (await db.OutboxMessages.SingleAsync()).RetryCount);
    }

    [Fact]
    public async Task LostOwnership_AcknowledgesFinishedPublishesWithoutSpendingRetries()
    {
        await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var inner = new NpgsqlOutboxStore(source);
        var publisher = new BlockingAfterFirstPublisher();
        var store = new ScriptedRenewalStore(inner, publisher.Blocked.Task, static (_, owned) => owned - 1);
        var result = await Dispatcher(store, publisher, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(10), parallelism: 1)
            .DispatchAsync("worker").AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, result.Published);
        Assert.Equal(1, result.Acknowledged);
        Assert.Equal(0, result.Retried);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.OccurredOnUtc).ToListAsync();
        Assert.NotNull(rows[0].ProcessedOnUtc);
        Assert.Equal(0, rows[1].RetryCount);
    }

    /// <summary>Scripts only renewals made during publication, not the dispatcher's aged-claim check.</summary>
    private sealed class ScriptedRenewalStore(IOutboxStore inner, Task publishing, Func<int, int, int?> script) : IOutboxStore
    {
        private int _calls;
        internal TaskCompletionSource RenewedSuccessfully { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<int> RenewAsync(string token, TimeSpan duration, CancellationToken ct = default)
        {
            var owned = await inner.RenewAsync(token, duration, ct);
            if (!publishing.IsCompleted) return owned;
            var scripted = script(Interlocked.Increment(ref _calls), owned);
            RenewedSuccessfully.TrySetResult();
            return scripted ?? owned;
        }
        public ValueTask<OutboxMessageBatch> ClaimAsync(int size, string token, TimeSpan duration, CancellationToken ct = default) => inner.ClaimAsync(size, token, duration, ct);
        public ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> ids, string token, CancellationToken ct = default) => inner.CompleteAsync(ids, token, ct);
        public ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string token, TimeSpan[] delays, CancellationToken ct = default) => inner.RetryAsync(failures, token, delays, ct);
        public ValueTask<int> ReleaseAsync(ReadOnlyMemory<Guid> ids, string token, CancellationToken ct = default) => inner.ReleaseAsync(ids, token, ct);
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => inner.GetDeadLettersAsync(limit, ct);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => inner.ReplayAsync(id, ct);
    }

    private sealed class DelegatePublisher(Func<OutboxLeasedMessage, Exception?> outcome) : IOutboxPublisher
    {
        public ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default) =>
            outcome(message) is { } failure ? ValueTask.FromException(failure) : ValueTask.CompletedTask;
    }

    private sealed class BlockingAfterFirstPublisher : IOutboxPublisher
    {
        private int _calls;
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) == 1) return;
            Blocked.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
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
