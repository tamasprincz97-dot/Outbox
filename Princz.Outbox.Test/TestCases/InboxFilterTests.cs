using System.Collections.Concurrent;
using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.MassTransit;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="InboxFilter{T}"/> on the MassTransit in-memory test harness, with the EF repository of <c>AddInboxServices()</c>
/// sharing the scope's context with plain <see cref="IConsumer{T}"/> consumers.
/// </summary>
public sealed class InboxFilterTests(TestDbInDockerFixture fixture) : IClassFixture<TestDbInDockerFixture>
{
    private static readonly int FirstId = InboxConsumerId.Of(typeof(FirstConsumer));
    private static readonly int SecondId = InboxConsumerId.Of(typeof(SecondConsumer));

    /// <summary>What the consumers saw and what they do next; one per test.</summary>
    private sealed class Script
    {
        public readonly ConcurrentQueue<(string Consumer, string Name, bool InTransaction)> Calls = new();
        /// <summary>The context instance and the transaction of each call.</summary>
        public readonly ConcurrentQueue<(Guid Context, Guid? Transaction)> Attempts = new();
        public int TransientFailuresLeft;
        public int SqlErrorsLeft;
        public bool Throw;
    }

    private abstract class WritingConsumer(FirstMicroserviceDbContext db, Script script) : IConsumer<ProductAddedEvent>
    {
        public async Task Consume(ConsumeContext<ProductAddedEvent> context)
        {
            var name = $"{GetType().Name}-{context.Message.Name}";
            script.Calls.Enqueue((GetType().Name, context.Message.Name, db.Database.CurrentTransaction is not null));
            script.Attempts.Enqueue((db.ContextId.InstanceId, db.Database.CurrentTransaction?.TransactionId));
            db.Products.Add(new Product { Name = name });
            // The consumer's own save writes into the claim's transaction; the processor's commit makes it durable.
            await db.SaveChangesAsync(context.CancellationToken);
            if (Interlocked.Decrement(ref script.TransientFailuresLeft) >= 0)
                throw new NpgsqlException("transient", new TimeoutException());
            // Outside SaveChanges, so no savepoint of EF Core's protects the transaction: PostgreSQL aborts it.
            if (Interlocked.Decrement(ref script.SqlErrorsLeft) >= 0)
                await db.Database.ExecuteSqlRawAsync("SELECT 1 / 0", context.CancellationToken);
            if (script.Throw)
                throw new InvalidOperationException("consumer failed");
        }
    }

    private sealed class FirstConsumer(FirstMicroserviceDbContext db, Script script) : WritingConsumer(db, script);
    private sealed class SecondConsumer(FirstMicroserviceDbContext db, Script script) : WritingConsumer(db, script);

    [Fact]
    public async Task NewMessage_CommitsTheMarkerAndTheConsumersRowInOneTransaction()
    {
        var script = new Script();
        await using var bus = await StartAsync(script, both: false);
        var message = Message("new");

        await bus.PublishAndWaitAsync(message);

        Assert.Equal([(nameof(FirstConsumer), message.Name, true)], script.Calls);
        Assert.Equal(1, await ProductCountAsync(nameof(FirstConsumer), message.Name));
        Assert.Equal([FirstId], await MarkersAsync(message.OutboxMessageId));
    }

    [Fact]
    public async Task Duplicate_SkipsTheConsumer_AndIsAcknowledged()
    {
        var script = new Script();
        await using var bus = await StartAsync(script, both: false);
        var first = Message("first");
        var duplicate = Message("duplicate", first.OutboxMessageId);

        await bus.PublishAndWaitAsync(first);
        await bus.PublishAndWaitAsync(duplicate);

        Assert.Equal([(nameof(FirstConsumer), first.Name, true)], script.Calls);
        Assert.False(await bus.Harness.Published.Any<Fault<ProductAddedEvent>>());
        // Delivered, or MassTransit's dead-letter filter moves the skipped delivery to inbox-filter_skipped. The harness
        // records it after the message pipe, so the filter has finished by then.
        var delivery = Assert.Single(bus.Harness.Consumed.Select<ProductAddedEvent>(x => x.Context.Message.Name == duplicate.Name));
        Assert.True(delivery.Context.ReceiveContext.IsDelivered, "The duplicate was not reported consumed.");
        Assert.Equal(0, await ProductCountAsync(nameof(FirstConsumer), duplicate.Name));
        Assert.Equal([FirstId], await MarkersAsync(first.OutboxMessageId));
    }

    [Fact]
    public async Task ConsumerThrows_RollsBackTheMarkerAndItsRow_AndTheRedeliveryRuns()
    {
        var script = new Script { Throw = true };
        await using var bus = await StartAsync(script, both: false);
        var message = Message("throws");

        await bus.PublishAndWaitAsync(message);

        Assert.True(await bus.Harness.Published.Any<Fault<ProductAddedEvent>>(x =>
            x.Context.Message.Exceptions.Any(e => e.ExceptionType == typeof(InvalidOperationException).FullName)));
        Assert.Equal(0, await ProductCountAsync(nameof(FirstConsumer), message.Name));
        Assert.Empty(await MarkersAsync(message.OutboxMessageId));

        script.Throw = false;
        var redelivery = Message("throws-redelivered", message.OutboxMessageId);
        await bus.PublishAndWaitAsync(redelivery);
        Assert.Equal(1, await ProductCountAsync(nameof(FirstConsumer), redelivery.Name));
        Assert.Equal([FirstId], await MarkersAsync(message.OutboxMessageId));
    }

    [Fact]
    public async Task EmptyOutboxMessageId_FailsTheDelivery_BeforeAnyDatabaseWork()
    {
        var script = new Script();
        await using var bus = await StartAsync(script, both: false);
        var message = Message("empty", Guid.Empty);

        await bus.PublishAndWaitAsync(message);

        var delivery = Assert.Single(bus.Harness.Consumed.Select<ProductAddedEvent>(x => x.Context.Message.Name == message.Name));
        Assert.Equal("messageId", Assert.IsType<ArgumentException>(delivery.Exception).ParamName);
        Assert.Empty(script.Calls);
        Assert.Empty(await MarkersAsync(Guid.Empty));
    }

    [Fact]
    public async Task TwoConsumerTypesOfOneMessage_EachRunOnce_UnderTheirOwnMarkers()
    {
        var script = new Script();
        await using var bus = await StartAsync(script, both: true);
        var message = Message("two");

        await bus.PublishAndWaitAsync(message);
        await bus.PublishAndWaitAsync(Message("two-again", message.OutboxMessageId));

        Assert.Equal([(nameof(FirstConsumer), message.Name, true), (nameof(SecondConsumer), message.Name, true)],
            script.Calls.OrderBy(x => x.Consumer, StringComparer.Ordinal));
        Assert.Equal(1, await ProductCountAsync(nameof(FirstConsumer), message.Name));
        Assert.Equal(1, await ProductCountAsync(nameof(SecondConsumer), message.Name));
        Assert.NotEqual(FirstId, SecondId);
        Assert.Equal(new[] { FirstId, SecondId }.Order(), (await MarkersAsync(message.OutboxMessageId)).Order());
    }

    [Fact]
    public async Task RetryingRepository_TransientFailures_RunTheConsumerAgain_PublishAFaultEach_AndWriteItsRowOnce()
    {
        var script = new Script { TransientFailuresLeft = 2 };
        await using var bus = await StartAsync(script, both: false, retrying: true);
        var message = Message("retried");

        await bus.PublishAndWaitAsync(message);

        var call = (nameof(FirstConsumer), message.Name, true);
        Assert.Equal([call, call, call], script.Calls);
        // The consumer step notifies a fault per failed attempt, inside the execution strategy, although the delivery
        // succeeds on the third attempt.
        Assert.Equal(2, bus.Harness.Published
            .Select<Fault<ProductAddedEvent>>(x => x.Context.Message.Message.Name == message.Name).Count());
        Assert.Equal(1, await ProductCountAsync(nameof(FirstConsumer), message.Name));
        Assert.Equal([FirstId], await MarkersAsync(message.OutboxMessageId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndpointRetry_RunsEachAttemptInItsOwnClaim_AndWritesTheRowOnce(bool sqlError)
    {
        var script = new Script { TransientFailuresLeft = sqlError ? 0 : 1, SqlErrorsLeft = sqlError ? 1 : 0 };
        await using var bus = await StartAsync(script, both: false, endpoint: e => e.UseMessageRetry(r => r.Immediate(1)));
        var message = Message("endpoint-retry");

        await bus.PublishAndWaitAsync(message);
        await WaitForMarkerAsync(message.OutboxMessageId);

        // The retry is outside the filter: a new scope, context and transaction per attempt.
        Assert.Equal(2, script.Attempts.Count);
        Assert.Equal(2, script.Attempts.Select(x => x.Context).Distinct().Count());
        Assert.Equal(2, script.Attempts.Select(x => x.Transaction).Distinct().Count());
        Assert.Equal(1, await ProductCountAsync(nameof(FirstConsumer), message.Name));
        Assert.Equal([FirstId], await MarkersAsync(message.OutboxMessageId));
        Assert.Empty(bus.Harness.Published.Select<Fault<ProductAddedEvent>>());
    }

    /// <summary>
    /// Pins a limit, not a wanted result: MassTransit puts a retry configured on the consumer inside the filter, whatever the
    /// order of the calls. The failed attempt's row is not rolled back and commits with the second attempt's. When this test
    /// fails because one row is written, the warning in the guide and on <see cref="InboxFilter{T}"/> can go.
    /// </summary>
    [Fact]
    public async Task ConsumerRetry_IsUnsafe_RunsInsideOneClaim_AndCommitsTheFailedAttemptsRowToo()
    {
        var script = new Script { TransientFailuresLeft = 1 };
        await using var bus = await StartAsync(script, both: false, consumer: c => c.UseMessageRetry(r => r.Immediate(1)));
        var message = Message("consumer-retry");

        await bus.PublishAndWaitAsync(message);
        await WaitForMarkerAsync(message.OutboxMessageId);

        Assert.Equal(2, script.Attempts.Count);
        Assert.Single(script.Attempts.Distinct());
        Assert.Equal(2, await ProductCountAsync(nameof(FirstConsumer), message.Name));
        Assert.Equal([FirstId], await MarkersAsync(message.OutboxMessageId));
        Assert.Empty(bus.Harness.Published.Select<Fault<ProductAddedEvent>>());
    }

    /// <summary>As above, after an SQL error: the retry runs in the aborted transaction and fails. Nothing commits.</summary>
    [Fact]
    public async Task ConsumerRetry_AfterAnSqlError_FailsInTheAbortedTransaction()
    {
        var script = new Script { SqlErrorsLeft = 1 };
        await using var bus = await StartAsync(script, both: false, consumer: c => c.UseMessageRetry(r => r.Immediate(1)));
        var message = Message("consumer-retry-sql");

        await bus.PublishAndWaitAsync(message);

        Assert.True(await bus.Harness.Published.Any<Fault<ProductAddedEvent>>(x =>
            x.Context.Message.Exceptions.Any(e => e.Message.Contains(PostgresErrorCodes.InFailedSqlTransaction))));
        Assert.Equal(2, script.Attempts.Count);
        Assert.Single(script.Attempts.Distinct());
        Assert.Equal(0, await ProductCountAsync(nameof(FirstConsumer), message.Name));
        Assert.Empty(await MarkersAsync(message.OutboxMessageId));
    }

    [Fact]
    public async Task EndpointRedelivery_RollsBackTheFailedDelivery_AndTheRedeliveryRuns()
    {
        var script = new Script { TransientFailuresLeft = 1 };
        await using var bus = await StartAsync(script, both: false,
            endpoint: e => e.UseDelayedRedelivery(r => r.Interval(1, TimeSpan.FromMilliseconds(200))));
        var message = Message("endpoint-redelivery");

        await bus.PublishAndWaitAsync(message);
        await WaitForMarkerAsync(message.OutboxMessageId);

        Assert.Equal(2, script.Attempts.Distinct().Count());
        Assert.Equal(1, await ProductCountAsync(nameof(FirstConsumer), message.Name));
        Assert.Equal([FirstId], await MarkersAsync(message.OutboxMessageId));
    }

    /// <summary>
    /// Pins a limit, not a wanted result: a redelivery configured on the consumer handles the exception inside the filter, so
    /// the filter sees a success and commits the marker with the failed attempt's row. The redelivery is then a duplicate.
    /// </summary>
    [Fact]
    public async Task ConsumerRedelivery_IsUnsafe_CommitsTheFailedAttempt_AndSkipsTheRedelivery()
    {
        var script = new Script { TransientFailuresLeft = 1 };
        await using var bus = await StartAsync(script, both: false,
            consumer: c => c.UseDelayedRedelivery(r => r.Interval(1, TimeSpan.FromMilliseconds(200))));
        var reports = new ConsumedReports();
        bus.Harness.Bus.ConnectReceiveObserver(reports);
        var message = Message("consumer-redelivery");

        await bus.PublishAndWaitAsync(message);
        // The harness lists a message once, also when it is delivered twice, so the filter's own report shows the redelivery.
        await Polling.WaitUntil(() => reports.ConsumerTypes.Contains("InboxFilter (duplicate)"), "the redelivery was skipped");

        Assert.Single(script.Calls);
        Assert.Equal(1, await ProductCountAsync(nameof(FirstConsumer), message.Name));
        Assert.Equal([FirstId], await MarkersAsync(message.OutboxMessageId));
        Assert.Empty(bus.Harness.Published.Select<Fault<ProductAddedEvent>>());
    }

    private static ProductAddedEvent Message(string name, Guid? id = null) =>
        new() { Name = $"{name}-{Guid.NewGuid():N}", CreationDate = DateTime.UtcNow, OutboxMessageId = id ?? OutboxMessageIds.New() };

    private async Task<int> ProductCountAsync(string consumer, string name)
    {
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        return await db.Products.CountAsync(x => x.Name == $"{consumer}-{name}");
    }

    private async Task<int[]> MarkersAsync(Guid id)
    {
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        return await db.InboxMessages.Where(x => x.MessageId == id).Select(x => x.ConsumerId).ToArrayAsync();
    }

    /// <summary>The marker commits with the consumer's writes, so both are final once it is visible.</summary>
    private async Task WaitForMarkerAsync(Guid id)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((await MarkersAsync(id)).Length == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "No inbox marker was committed in time.");
            await Task.Delay(20);
        }
    }

    private async Task<Bus> StartAsync(Script script, bool both, bool retrying = false,
        Action<IConsumerConfigurator<FirstConsumer>>? consumer = null, Action<IReceiveEndpointConfigurator>? endpoint = null)
    {
        var connectionString = fixture.TestDbInDocker.TestDbContextFactory.ConnectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(script);
        services.AddDbContext<FirstMicroserviceDbContext>(options => options
            .UseNpgsql(connectionString, npgsql => { if (retrying) npgsql.EnableRetryOnFailure(); })
            .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
        // Both registrations share the scope's context with the consumers. The test with two consumers uses AddInboxServices(),
        // which finds the context as OutboxDbContext.
        services.AddScoped<OutboxDbContext>(sp => sp.GetRequiredService<FirstMicroserviceDbContext>());
        if (both) services.AddInboxServices();
        else services.AddInboxServicesOnSharedContext<FirstMicroserviceDbContext>();
        services.AddMassTransitTestHarness(cfg =>
        {
            // One endpoint for both consumers, so a delivery finishes only when both consumer pipes have.
            cfg.AddConsumer<FirstConsumer>((context, c) =>
            {
                consumer?.Invoke(c);
                c.Message<ProductAddedEvent>(m => m.UseFilter(new InboxFilter<ProductAddedEvent>(context, FirstId)));
            }).Endpoint(e => e.Name = "inbox-filter");
            if (both)
            {
                cfg.AddConsumer<SecondConsumer>((context, c) =>
                    c.Message<ProductAddedEvent>(m => m.UseFilter(new InboxFilter<ProductAddedEvent>(context, SecondId))))
                    .Endpoint(e => e.Name = "inbox-filter");
            }
            cfg.AddConfigureEndpointsCallback((_, _, e) => endpoint?.Invoke(e));
            cfg.AddDelayedMessageScheduler();
            cfg.UsingInMemory((context, b) =>
            {
                b.UseDelayedMessageScheduler();
                b.ConfigureEndpoints(context);
            });
            cfg.SetTestTimeouts(TimeSpan.FromSeconds(30));
        });
        var provider = services.BuildServiceProvider(validateScopes: true);
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        return new Bus(provider, harness);
    }

    private sealed class ConsumedReports : IReceiveObserver
    {
        public readonly ConcurrentQueue<string> ConsumerTypes = new();

        public Task PostConsume<T>(ConsumeContext<T> context, TimeSpan duration, string consumerType) where T : class
        {
            ConsumerTypes.Enqueue(consumerType);
            return Task.CompletedTask;
        }

        public Task PreReceive(ReceiveContext context) => Task.CompletedTask;
        public Task PostReceive(ReceiveContext context) => Task.CompletedTask;
        public Task ConsumeFault<T>(ConsumeContext<T> context, TimeSpan duration, string consumerType, Exception exception)
            where T : class => Task.CompletedTask;
        public Task ReceiveFault(ReceiveContext context, Exception exception) => Task.CompletedTask;
    }

    private sealed class Bus(ServiceProvider provider, ITestHarness harness) : IAsyncDisposable
    {
        public ITestHarness Harness => harness;

        /// <summary>Publishes and waits until the delivery has left the message pipe: filter, consumers and commit.</summary>
        public async Task PublishAndWaitAsync(ProductAddedEvent message)
        {
            await harness.Bus.Publish(message);
            Assert.True(await harness.Consumed.Any<ProductAddedEvent>(x => x.Context.Message.Name == message.Name),
                $"{message.Name} was not consumed in time.");
        }

        public async ValueTask DisposeAsync()
        {
            await harness.Stop();
            await provider.DisposeAsync();
        }
    }
}
