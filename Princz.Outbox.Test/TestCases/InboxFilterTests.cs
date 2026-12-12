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
        public int TransientFailuresLeft;
        public bool Throw;
    }

    private abstract class WritingConsumer(FirstMicroserviceDbContext db, Script script) : IConsumer<ProductAddedEvent>
    {
        public async Task Consume(ConsumeContext<ProductAddedEvent> context)
        {
            var name = $"{GetType().Name}-{context.Message.Name}";
            script.Calls.Enqueue((GetType().Name, context.Message.Name, db.Database.CurrentTransaction is not null));
            db.Products.Add(new Product { Name = name });
            // The consumer's own save writes into the claim's transaction; the processor's commit makes it durable.
            await db.SaveChangesAsync(context.CancellationToken);
            if (Interlocked.Decrement(ref script.TransientFailuresLeft) >= 0)
                throw new NpgsqlException("transient", new TimeoutException());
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

    private async Task<Bus> StartAsync(Script script, bool both, bool retrying = false)
    {
        var connectionString = fixture.TestDbInDocker.TestDbContextFactory.ConnectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(script);
        services.AddDbContext<FirstMicroserviceDbContext>(options => options
            .UseNpgsql(connectionString, npgsql => { if (retrying) npgsql.EnableRetryOnFailure(); })
            .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
        // AddInboxServices() resolves OutboxDbContext from the scope: the consumers' context, so they share it.
        services.AddScoped<OutboxDbContext>(sp => sp.GetRequiredService<FirstMicroserviceDbContext>());
        services.AddInboxServices();
        services.AddMassTransitTestHarness(cfg =>
        {
            // One endpoint for both consumers, so a delivery finishes only when both consumer pipes have.
            cfg.AddConsumer<FirstConsumer>((context, c) =>
                c.Message<ProductAddedEvent>(m => m.UseFilter(new InboxFilter<ProductAddedEvent>(context, FirstId))))
                .Endpoint(e => e.Name = "inbox-filter");
            if (both)
            {
                cfg.AddConsumer<SecondConsumer>((context, c) =>
                    c.Message<ProductAddedEvent>(m => m.UseFilter(new InboxFilter<ProductAddedEvent>(context, SecondId))))
                    .Endpoint(e => e.Name = "inbox-filter");
            }
            cfg.SetTestTimeouts(TimeSpan.FromSeconds(30));
        });
        var provider = services.BuildServiceProvider(validateScopes: true);
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        return new Bus(provider, harness);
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
