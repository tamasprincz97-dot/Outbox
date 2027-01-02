using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Messaging;
using Princz.Messaging.Testing;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>Messages for one queue, without a database or a broker: which names may be used, and what a dispatcher does with a row that names one.</summary>
public sealed class OutboxQueueTests
{
    private const int Type = 9986;
    private const string Pay = "queue-tests.pay", Ship = "queue-tests.ship", Unknown = "queue-tests.unknown";

    static OutboxQueueTests() => OutboxQueues.Add(Pay, Ship);

    [Theory]
    [InlineData("", "empty")]
    [InlineData("amq.gen-1", "amq.")]
    [InlineData("a\nb", "control character")]
    [InlineData("a\u0085b", "control character")]
    public void ANameThatTheBrokerRefuses_IsRefused_AndNoneOfTheCallIsAdded(string queue, string reason)
    {
        Assert.Contains(reason, Assert.Throws<ArgumentException>(() => OutboxQueues.Add("queue-tests.beside", queue)).Message, StringComparison.Ordinal);
        Assert.False(OutboxQueues.TryGet("queue-tests.beside"u8, out _));
    }

    [Fact]
    public void AName_HasAtMost255BytesOfUtf8()
    {
        var longest = new string('\u00e9', 127) + "x";
        OutboxQueues.Add(longest);
        Assert.True(OutboxQueues.TryGet(System.Text.Encoding.UTF8.GetBytes(longest), out var known));
        Assert.Equal(longest, known);
        Assert.Contains("255", Assert.Throws<ArgumentException>(() => OutboxQueues.Add(longest + "x")).Message, StringComparison.Ordinal);
        Assert.Contains("surrogate", Assert.Throws<ArgumentException>(() => OutboxQueues.Add("a" + (char)0xD800)).Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => OutboxQueues.Add([null!]));
        Assert.Throws<ArgumentNullException>(() => OutboxQueues.Add(null!));
    }

    [Fact]
    public void LookupOfAName_GivesOneStringAndAllocatesNothing()
    {
        ReadOnlySpan<byte> pay = "queue-tests.pay"u8, unknown = "queue-tests.unknown"u8;
        OutboxQueues.TryGet(pay, out var first);
        OutboxQueues.TryGet(unknown, out _);
        var same = true;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) same &= OutboxQueues.TryGet(pay, out var again) && ReferenceEquals(first, again) && !OutboxQueues.TryGet(unknown, out _);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(same);
    }

    // A new option must be copied too. The reflection finds it here.
    [Fact]
    public void Send_KeepsEveryOtherOption()
    {
        var given = new OutboxPublishOptions
        {
            EventId = Guid.NewGuid(), MessageId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), Headers = new Dictionary<string, object> { ["a"] = 1L },
        };
        var options = OutboxPublishOptions.To(Pay, given);

        Assert.Equal(Pay, options.Queue);
        Assert.All(typeof(OutboxPublishOptions).GetProperties().Where(property => property.Name != nameof(OutboxPublishOptions.Queue)), property =>
        {
            Assert.NotNull(property.GetValue(given));
            Assert.Same(property.PropertyType.IsValueType ? null : property.GetValue(given), property.PropertyType.IsValueType ? null : property.GetValue(options));
            Assert.Equal(property.GetValue(given), property.GetValue(options));
        });
    }

    // A Send that gives only its queue: 192 B without the options and the text that the thread keeps.
    [Fact]
    public void SendsToOneQueue_MakeTheirOptionsAndTheirTextOnce()
    {
        static string? Text(string queue) => OutboxMetadata.Format(null, null, null, null, OutboxPublishOptions.To(queue, null).Queue);
        var id = Guid.NewGuid();
        for (var i = 0; i < 2; i++)
        {
            foreach (var queue in new[] { Pay, Ship })
            {
                Assert.Equal($$"""{"v":3,"queue":"{{queue}}"}""", Text(queue));
                // What has more than the queue is never the kept one.
                Assert.Contains(id.ToString(), OutboxMetadata.Format(id, null, null, null, queue), StringComparison.Ordinal);
                Assert.Contains(id.ToString(), OutboxMetadata.Format(null, id, null, null, queue), StringComparison.Ordinal);
                Assert.Contains(id.ToString(), OutboxMetadata.Format(null, null, id, null, queue), StringComparison.Ordinal);
                Assert.Contains("north", OutboxMetadata.Format(null, null, null, new() { ["tenant"] = "north" }, queue), StringComparison.Ordinal);
            }
        }
        // An equal name in another string, as a caller may build it.
        var again = new string(Ship);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) Text(again);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Message("queue-tests.order.v1")]
    public sealed record Order(int Number);

    private sealed class Sends(Action<MessageContext> handle) : IHandle<Order>
    {
        public ValueTask HandleAsync(Order message, MessageContext context, CancellationToken ct)
        {
            handle(context);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task TestOfAHandler_ShowsTheQueue()
    {
        Guid sent = default, outside = Guid.NewGuid();
        var result = await new HandlerTest().RunAsync(new Sends(context =>
        {
            context.Publish(new Order(1));
            sent = context.Send(new Order(2), "any.queue", new() { MessageId = outside });
            context.Publish(new Order(3), new() { Queue = Pay });
            context.Send(new Order(4), Pay, new() { Queue = Pay });
            context.Schedule(new Order(5), DateTimeOffset.UtcNow.AddHours(1), new() { Queue = "any.queue" });
        }), new Order(0));

        Assert.Equal([null, "any.queue", Pay, Pay], result.Events.Select(e => e.Queue));
        Assert.Equal((sent, outside, new Order(2)), (result.Events[1].Id, result.Events[1].MessageId, result.Events[1].Read<Order>()));
        Assert.Equal("any.queue", Assert.Single(result.Scheduled).Event.Queue);
    }

    [Fact]
    public async Task TestOfAHandler_RefusesAWrongName_AndTwoQueues()
    {
        static Task RunAsync(Action<MessageContext> handle) => new HandlerTest().RunAsync(new Sends(handle), new Order(0));
        Assert.Contains("amq.", (await Assert.ThrowsAsync<ArgumentException>(() => RunAsync(c => c.Send(new Order(1), "amq.x")))).Message, StringComparison.Ordinal);
        Assert.Contains("empty", (await Assert.ThrowsAsync<ArgumentException>(() => RunAsync(c => c.Send(new Order(1), "")))).Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentNullException>(() => RunAsync(c => c.Send(new Order(1), null!)));
        var two = (await Assert.ThrowsAsync<ArgumentException>(() => RunAsync(c => c.Send(new Order(1), Pay, new() { Queue = Ship })))).Message;
        Assert.Contains(Pay, two, StringComparison.Ordinal);
        Assert.Contains(Ship, two, StringComparison.Ordinal);
    }

    // ---- The dispatcher ----

    private static string To(string queue) => OutboxMetadata.Format(null, null, null, null, queue)!;

    /// <summary>A publisher as every one before queues: it takes what it gets and sends it to the subscribers of the type.</summary>
    private sealed class OlderPublisher : IOutboxBatchPublisher
    {
        internal ConcurrentQueue<Guid> Seen { get; } = new();

        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            Seen.Enqueue(message.Id);
            return new(OutboxPublishResult.Published);
        }

        public ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results, int maxInFlight, CancellationToken ct = default)
        {
            foreach (var message in messages) Seen.Enqueue(message.Id);
            results.Span.Fill(OutboxPublishResult.Published);
            return default;
        }
    }

    private sealed class NewerPublisher(OlderPublisher inner) : IOutboxBatchPublisher
    {
        public bool SendsToQueues => true;

        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => inner.PublishAsync(message, ct);

        public ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results, int maxInFlight, CancellationToken ct = default) =>
            inner.PublishBatchAsync(messages, results, maxInFlight, ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_WithRegisteredQueues_WarnsOnlyForAnUnsupportedPublisher(bool capable)
    {
        var logger = new WarningLog<OutboxIsolationService>();
        var publisher = new OlderPublisher();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IOutboxPublisher>(capable ? new NewerPublisher(publisher) : publisher);
        services.AddSingleton<ILogger<OutboxIsolationService>>(logger);
        services.AddOutboxDispatcher();
        await using var provider = services.BuildServiceProvider();
        var service = provider.GetServices<IHostedService>().OfType<OutboxIsolationService>().Single();

        await service.StartAsync(default);
        await service.StopAsync(default);

        Assert.Equal(!capable, logger.Warnings.Any(message => message.Contains("cannot send to a named queue", StringComparison.Ordinal)));
        Assert.Empty(publisher.Seen);
    }

    [Fact]
    public async Task UnsupportedQueue_WarnsOnceForEachName()
    {
        var first = "queue-tests.missing-" + Guid.NewGuid().ToString("N");
        var second = "queue-tests.missing-" + Guid.NewGuid().ToString("N");
        var store = new MemoryOutboxStore(3, Type);
        store.Messages[0] = store.Messages[0].WithMetadata(To(first));
        store.Messages[1] = store.Messages[1].WithMetadata(To(first));
        store.Messages[2] = store.Messages[2].WithMetadata(To(second));
        var logger = new WarningLog<OutboxDispatcher>();
        var dispatcher = new OutboxDispatcher(store, new NewerPublisher(new OlderPublisher()), Options.Create(new OutboxOptions()), logger);

        await dispatcher.DispatchAsync();
        Assert.Single(logger.Warnings, warning => warning.Contains(first, StringComparison.Ordinal));
        Assert.Single(logger.Warnings, warning => warning.Contains(second, StringComparison.Ordinal));
    }

    private sealed class WarningLog<T> : ILogger<T>
    {
        internal ConcurrentQueue<string> Warnings { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Enqueue(formatter(state, exception));
        }
    }

    /// <summary>
    /// A row for a queue goes only to a publisher that says it can send there, and only when this process knows the name. Any other waits
    /// in both lanes and costs no retry, and its neighbours go out.
    /// </summary>
    [Theory]
    [InlineData(false, 1, false)]
    [InlineData(false, 4, false)]
    [InlineData(false, 4, true)]
    [InlineData(true, 1, false)]
    [InlineData(true, 4, false)]
    [InlineData(true, 4, true)]
    public async Task RowThatCannotReachItsQueue_Waits_AndIsPublishedNowhere(bool sendsToQueues, int parallelism, bool batchPublish)
    {
        var store = new MemoryOutboxStore(4, Type);
        store.Messages[1] = store.Messages[1].WithMetadata(To(Pay));
        store.Messages[2] = store.Messages[2].WithMetadata(To(Unknown));
        var publisher = new OlderPublisher();
        var dispatcher = new OutboxDispatcher(store, sendsToQueues ? new NewerPublisher(publisher) : publisher, Options.Create(new OutboxOptions
        {
            PublishParallelism = parallelism, BatchPublish = batchPublish, PublishBatchTimeout = TimeSpan.FromSeconds(30),
        }), NullLogger<OutboxDispatcher>.Instance);

        var fresh = await dispatcher.DispatchAsync();
        Guid[] sent = [.. store.Messages.Where((_, i) => i != 2 && (i != 1 || sendsToQueues)).Select(m => m.Id)];
        Assert.Equal(sent.Order(), publisher.Seen.Order());
        Assert.Equal((sent.Length, 0, false), (fresh.Acknowledged, fresh.Retried, fresh.PublisherUnavailable));

        await dispatcher.DispatchAsync(OutboxReadLane.Due);

        Assert.DoesNotContain(store.Messages[2].Id, publisher.Seen);
        var failures = store.Batches[1].Failures!.ToDictionary(failure => failure.Id);
        Assert.Equal(4 - sent.Length, failures.Count);
        Assert.All(failures.Values, failure => Assert.Equal(-1, failure.RetryCount));
        Assert.Contains(Unknown, failures[store.Messages[2].Id].Error, StringComparison.Ordinal);
        Assert.Contains(sendsToQueues ? "not registered" : "does not send to a queue", failures[store.Messages[2].Id].Error, StringComparison.Ordinal);
    }
}
