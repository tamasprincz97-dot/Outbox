using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.MassTransit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxWorkerRegressionTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private sealed class ObservedStore(IOutboxStore inner, Func<int, bool>? failRead = null) : IOutboxStore
    {
        private int _readCount;
        internal TaskCompletionSource Idle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<IOutboxReadBatch> ReadBatchAsync(int size, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            // Only the fresh drain is observed; the retry lane's polls would shift the read count.
            if (lane != OutboxReadLane.Fresh) return await inner.ReadBatchAsync(size, lane, ct);
            if (failRead?.Invoke(Interlocked.Increment(ref _readCount)) == true)
                throw new InvalidOperationException("simulated read failure");

            var batch = await inner.ReadBatchAsync(size, lane, ct);
            if (batch.Messages.Count == 0) Idle.TrySetResult();
            return batch;
        }
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => inner.GetDeadLettersAsync(limit, ct);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => inner.ReplayAsync(id, ct);
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => inner.GetBacklogAsync(ct);
    }

    private sealed class DiagnosticLoggerProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new DiagnosticLogger();
        public void Dispose() { }
        private sealed class DiagnosticLogger : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(level)) Console.WriteLine(formatter(state, exception) + " " + exception);
            }
        }
    }

    private ServiceProvider CreateServices(int batchSize)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(new DiagnosticLoggerProvider()));
        services.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(TestDbContextFactory);
        services.AddOutboxServices<FirstMicroserviceDbContext>();
        services.AddOutboxCompletion(OutboxCompletion.MarkProcessed); // the waits below count processed rows
        services.AddMassTransitOutboxPublisher();
        services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
        services.Configure<OutboxOptions>(o =>
        {
            o.PollInterval = TimeSpan.FromSeconds(3600);
            o.BatchSize = batchSize;
        });
        services.AddMassTransitTestHarness(c => c.SetTestTimeouts(TimeSpan.FromSeconds(10)));
        return services.BuildServiceProvider();
    }

    private async Task AddMessagesAsync(int count)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        for (var i = 0; i < count; i++)
        {
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = OutboxMessageIds.New(), TypeId = 1, ContentFormat = OutboxContentFormat.Json, ContentEncoding = OutboxContentEncoding.None,
                Content = JsonSerializer.SerializeToUtf8Bytes(new ProductAddedEvent
                {
                    Id = i, Name = "worker", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New()
                }, TestDataFactory.OutboxJsonSerializerOptions)
            });
        }

        await db.SaveChangesAsync();
    }

    private async Task WaitForProcessedAsync(int count, Microsoft.Extensions.Hosting.BackgroundService worker)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!timeout.IsCancellationRequested)
        {
            await using var db = TestDbContextFactory.CreateDbContext();
            if (await db.OutboxMessages.CountAsync(m => m.ProcessedOnUtc != null) == count) return;
            Assert.False(worker.ExecuteTask?.IsCompleted, "Dispatcher stopped while committed messages remained.");
            await Task.Delay(20, timeout.Token);
        }
        Assert.Fail($"Expected {count} processed messages without waiting for the one-hour poll interval.");
    }

    [Fact]
    public async Task RegisteredNpgsqlWriter_CommitWakesTheIdleHostedDispatcher()
    {
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
        var observed = new ObservedStore(store);
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxStore>(observed);
        services.AddTestSchema().AddNpgsqlOutboxServices(source);
        services.AddMassTransitOutboxPublisher();
        services.AddOutboxStorageLayout(TestLayout.Current);
        services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o => o.PollInterval = TimeSpan.FromSeconds(3600));
        services.AddMassTransitTestHarness(c => c.SetTestTimeouts(TimeSpan.FromSeconds(10)));
        await using var provider = services.BuildServiceProvider();
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await observed.Idle.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using (var uow = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWorkAsync())
            {
                uow.AddOutboxMessage(new ProductAddedEvent
                {
                    Id = 99, Name = "post-commit", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New()
                });
                await uow.CommitAsync();
            }
            await WaitForProcessedAsync(1, worker);
            Assert.True(await harness.Published.Any<ProductAddedEvent>());
        }
        finally { await worker.StopAsync(CancellationToken.None); await harness.Stop(); }
    }

    // A due batch has no fresh success to prove the broker down, so only a broker-wide failure is an outage there.
    private sealed class OutagePublisher(int failures, bool independentOfMessage = false) : IOutboxPublisher
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var call = Interlocked.Increment(ref _calls);
            return new(call > failures ? OutboxPublishResult.Published
                : independentOfMessage ? OutboxPublishResult.Outage("broker down") : OutboxPublishResult.Unavailable("broker down"));
        }
    }

    private sealed class WorkerClock : TimeProvider
    {
        private readonly Channel<ScheduledTimer> _timers = Channel.CreateUnbounded<ScheduledTimer>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ScheduledTimer(dueTime, period, callback, state);
            _timers.Writer.TryWrite(timer);
            return timer;
        }

        internal async Task<ScheduledTimer> NextTimerAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await _timers.Reader.ReadAsync(timeout.Token);
        }

        internal sealed class ScheduledTimer(TimeSpan dueTime, TimeSpan period, TimerCallback callback, object? state) : ITimer
        {
            internal TimeSpan DueTime { get; } = dueTime;
            internal TimeSpan Period { get; } = period;
            internal void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingAfterFirstPublisher : IOutboxPublisher
    {
        private int _calls;
        internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) == 1) return OutboxPublishResult.Published;
            Blocked.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return OutboxPublishResult.Published;
        }
    }

    [Fact]
    public async Task HostStop_DuringPublish_SavesTheConfirmedOutcomeWithinTheGracePeriod()
    {
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
        await AddMessagesAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
        var publisher = new BlockingAfterFirstPublisher();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxStore>(store);
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddTestSchema().AddNpgsqlOutboxServices(source);
        services.AddOutboxStorageLayout(TestLayout.Current);
        services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o =>
        {
            o.PollInterval = TimeSpan.FromSeconds(3600);
            o.BatchSize = 10;
            o.PublishParallelism = 1;
        });
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(CancellationToken.None);
        try { await publisher.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)); }

        await using var verify = TestDbContextFactory.CreateDbContext();
        var rows = await verify.OutboxMessages.AsNoTracking().OrderBy(m => m.Id).ToListAsync();
        Assert.NotNull(rows[0].ProcessedOnUtc);
        Assert.Null(rows[1].ProcessedOnUtc);
        Assert.Equal(0, rows[1].RetryCount);
        Assert.Null(rows[1].NextRetryAt);
    }

    [Fact]
    public void Backoff_ErrorsAndOutagesCapAt5Seconds()
    {
        Assert.Equal([2, 4, 5, 5], Enumerable.Range(1, 4).Select(n => OutboxBackgroundService.GetErrorDelay(n).TotalSeconds));
        Assert.Equal(TimeSpan.FromSeconds(5), OutboxBackgroundService.GetErrorDelay(100));
        Assert.Equal([1, 2, 4, 5, 5], Enumerable.Range(1, 5).Select(n => OutboxBackgroundService.GetPublisherOutageDelay(n).TotalSeconds));
        Assert.Equal(TimeSpan.FromSeconds(5), OutboxBackgroundService.GetPublisherOutageDelay(100));
    }

    // retryLane runs OutboxRetryService over one due row; the worker-error interruption applies to the fresh lane only.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task HostedWorker_UsesRegisteredClockForRecoveryPollAndBrokerBackoff(bool interruptOutageWithWorkerErrors, bool retryLane)
    {
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
        var observed = new ObservedStore(store, read => interruptOutageWithWorkerErrors && read is 3 or 4);
        var publisher = new OutagePublisher(failures: 2, independentOfMessage: retryLane);
        var clock = new WorkerClock();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IOutboxStore>(observed);
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddTestSchema().AddNpgsqlOutboxServices(source);
        services.AddOutboxStorageLayout(TestLayout.Current);
        services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o =>
        {
            o.PollInterval = TimeSpan.FromSeconds(3600);
            o.RetryPollInterval = TimeSpan.FromHours(1);
        });
        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>();
        Microsoft.Extensions.Hosting.BackgroundService worker = retryLane
            ? hosted.OfType<OutboxRetryService>().Single()
            : hosted.OfType<OutboxBackgroundService>().Single();
        var retryCount = retryLane ? 1 : 0;
        await worker.StartAsync(CancellationToken.None);
        try
        {
            var poll = await clock.NextTimerAsync();
            Assert.Equal(TimeSpan.FromHours(1), poll.Period);
            if (!retryLane) await observed.Idle.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await AddMessagesAsync(1);
            if (retryLane)
            {
                await using var db = TestDbContextFactory.CreateDbContext();
                await db.Database.ExecuteSqlRawAsync(
                    $"UPDATE {TestLayout.Tables.State} SET retry_count = 1, next_retry_at = now() - interval '1 second'");
            }
            Assert.Equal(0, publisher.Calls);
            poll.Fire();

            var firstOutage = await clock.NextTimerAsync();
            Assert.Equal(TimeSpan.FromSeconds(1), firstOutage.DueTime);
            Assert.Equal(1, publisher.Calls);
            firstOutage.Fire();

            if (interruptOutageWithWorkerErrors)
            {
                foreach (var delaySeconds in new[] { 2, 4 })
                {
                    var workerBackoff = await clock.NextTimerAsync();
                    Assert.Equal(TimeSpan.FromSeconds(delaySeconds), workerBackoff.DueTime);
                    Assert.Equal(1, publisher.Calls);
                    workerBackoff.Fire();
                }
            }

            var secondOutage = await clock.NextTimerAsync();
            Assert.Equal(TimeSpan.FromSeconds(2), secondOutage.DueTime);
            Assert.Equal(2, publisher.Calls);
            secondOutage.Fire();

            await WaitForProcessedAsync(1, worker);
            Assert.Equal(3, publisher.Calls);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
        await using var verify = TestDbContextFactory.CreateDbContext();
        Assert.Equal(retryCount, (await verify.OutboxMessages.SingleAsync()).RetryCount);
    }

    [Fact]
    public async Task RepeatedEarlySignals_KeepProcessingLaterCommittedMessages()
    {
        await using var services = CreateServices(1);
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
        var harness = services.GetRequiredService<ITestHarness>();
        await harness.Start();
        var notifier = services.GetRequiredService<IOutboxNotifier>();
        using var worker = new OutboxBackgroundService(services.GetRequiredService<IOptions<OutboxOptions>>(),
            services.GetRequiredService<ILogger<OutboxBackgroundService>>(), notifier, services.GetRequiredService<OutboxPipeline>());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await AddMessagesAsync(1);
            notifier.SignalNewMessages();
            await WaitForProcessedAsync(1, worker);
            await AddMessagesAsync(1);
            notifier.SignalNewMessages();
            await WaitForProcessedAsync(2, worker);
        }
        finally { await worker.StopAsync(CancellationToken.None); await harness.Stop(); }
    }

    [Fact]
    public async Task OneSignal_DrainsBacklogLargerThanOneBatch()
    {
        await using var services = CreateServices(1);
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
        await AddMessagesAsync(3);
        var harness = services.GetRequiredService<ITestHarness>();
        await harness.Start();
        var notifier = services.GetRequiredService<IOutboxNotifier>();
        using var worker = new OutboxBackgroundService(services.GetRequiredService<IOptions<OutboxOptions>>(),
            services.GetRequiredService<ILogger<OutboxBackgroundService>>(), notifier, services.GetRequiredService<OutboxPipeline>());
        await worker.StartAsync(CancellationToken.None);
        try { notifier.SignalNewMessages(); await WaitForProcessedAsync(3, worker); }
        finally { await worker.StopAsync(CancellationToken.None); await harness.Stop(); }
    }
}
