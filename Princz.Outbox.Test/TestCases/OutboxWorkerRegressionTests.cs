using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.UnitOfWork;
using Npgsql;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxWorkerRegressionTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private sealed class ObservedStore(IOutboxStore inner) : IOutboxStore
    {
        internal TaskCompletionSource Idle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<OutboxMessageBatch> ClaimAsync(int size, string token, TimeSpan duration, CancellationToken ct = default)
        {
            var batch = await inner.ClaimAsync(size, token, duration, ct);
            if (batch.Count == 0) Idle.TrySetResult();
            return batch;
        }
        public ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> ids, string token, CancellationToken ct = default) => inner.CompleteAsync(ids, token, ct);
        public ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string token, TimeSpan[] intervals, CancellationToken ct = default) => inner.RetryAsync(failures, token, intervals, ct);
        public ValueTask<int> RenewAsync(string token, TimeSpan duration, CancellationToken ct = default) => inner.RenewAsync(token, duration, ct);
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => inner.GetDeadLettersAsync(limit, ct);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => inner.ReplayAsync(id, ct);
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
        services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
        services.Configure<OutboxOptions>(o =>
        {
            o.OutboxProcessorFrequencySeconds = 3600;
            o.OutboxProcessorBatchSize = batchSize;
        });
        services.AddMassTransitTestHarness(c => c.SetTestTimeouts(TimeSpan.FromSeconds(10)));
        return services.BuildServiceProvider();
    }

    private async Task AddMessagesAsync(int count)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        for (var i = 0; i < count; i++)
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = Guid.NewGuid(), TypeId = 1, OccurredOnUtc = DateTime.UtcNow,
                Content = JsonSerializer.SerializeToUtf8Bytes(new ProductAddedEvent
                {
                    Id = i, Name = "worker", CreationDate = DateTime.UtcNow, OutboxMessageId = Guid.NewGuid()
                }, TestDataFactory.OutboxJsonSerializerOptions)
            });
        await db.SaveChangesAsync();
    }

    private async Task WaitForProcessedAsync(int count, OutboxBackgroundService worker)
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
            await db.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var observed = new ObservedStore(store);
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxStore>(observed);
        services.AddNpgsqlOutboxServices(source);
        services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o => o.OutboxProcessorFrequencySeconds = 3600);
        services.AddMassTransitTestHarness(c => c.SetTestTimeouts(TimeSpan.FromSeconds(10)));
        await using var provider = services.BuildServiceProvider();
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await observed.Idle.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using (var uow = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWork())
            {
                uow.AddOutboxMessage(new ProductAddedEvent
                {
                    Id = 99, Name = "post-commit", CreationDate = DateTime.UtcNow, OutboxMessageId = Guid.NewGuid()
                });
                await uow.CommitAsync();
            }
            await WaitForProcessedAsync(1, worker);
            Assert.True(await harness.Published.Any<ProductAddedEvent>());
        }
        finally { await worker.StopAsync(CancellationToken.None); await harness.Stop(); }
    }

    private sealed class OutagePublisher(int failures) : IOutboxPublisher
    {
        private int _calls;
        private long _firstCall;
        internal int Calls => Volatile.Read(ref _calls);
        internal TimeSpan FirstToLastCall { get; private set; }
        public ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 1) _firstCall = System.Diagnostics.Stopwatch.GetTimestamp();
            FirstToLastCall = System.Diagnostics.Stopwatch.GetElapsedTime(_firstCall);
            return call <= failures
                ? ValueTask.FromException(new OutboxPublisherUnavailableException("broker down"))
                : ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task BrokerOutage_PausesWithoutSpinningAndDeliversWithFullRetryBudgetOnRecovery()
    {
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
        await AddMessagesAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var publisher = new OutagePublisher(failures: 2);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddNpgsqlOutboxServices(source);
        services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
        services.Configure<OutboxOptions>(o => o.OutboxProcessorFrequencySeconds = 3600);
        await using var provider = services.BuildServiceProvider();
        using var worker = new OutboxBackgroundService(provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<OutboxOptions>>(), provider.GetRequiredService<ILogger<OutboxBackgroundService>>());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitForProcessedAsync(1, worker);
            Assert.Equal(3, publisher.Calls);
            // Pauses of one and two seconds separate the three attempts; spinning would not.
            Assert.True(publisher.FirstToLastCall >= TimeSpan.FromSeconds(2.9), publisher.FirstToLastCall.ToString());
        }
        finally { await worker.StopAsync(CancellationToken.None); }
        await using var verify = TestDbContextFactory.CreateDbContext();
        Assert.Equal(0, (await verify.OutboxMessages.SingleAsync()).RetryCount);
    }

    [Fact]
    public async Task RepeatedEarlySignals_KeepProcessingLaterCommittedMessages()
    {
        await using var services = CreateServices(1);
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
        var harness = services.GetRequiredService<ITestHarness>();
        await harness.Start();
        using var worker = new OutboxBackgroundService(services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<IOptions<OutboxOptions>>(), services.GetRequiredService<ILogger<OutboxBackgroundService>>());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await AddMessagesAsync(1);
            worker.SignalNewMessages();
            await WaitForProcessedAsync(1, worker);
            await AddMessagesAsync(1);
            worker.SignalNewMessages();
            await WaitForProcessedAsync(2, worker);
        }
        finally { await worker.StopAsync(CancellationToken.None); await harness.Stop(); }
    }

    [Fact]
    public async Task OneSignal_DrainsBacklogLargerThanOneBatch()
    {
        await using var services = CreateServices(1);
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
        await AddMessagesAsync(3);
        var harness = services.GetRequiredService<ITestHarness>();
        await harness.Start();
        using var worker = new OutboxBackgroundService(services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<IOptions<OutboxOptions>>(), services.GetRequiredService<ILogger<OutboxBackgroundService>>());
        await worker.StartAsync(CancellationToken.None);
        try { worker.SignalNewMessages(); await WaitForProcessedAsync(3, worker); }
        finally { await worker.StopAsync(CancellationToken.None); await harness.Stop(); }
    }
}
