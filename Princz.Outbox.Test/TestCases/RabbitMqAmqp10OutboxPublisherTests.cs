using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.RabbitMqAmqp10;
using RabbitMQ.Client;
using Xunit;
using static Princz.Outbox.Test.TestUtils.Polling;
using Amqp10 = RabbitMQ.AMQP.Client;

namespace Princz.Outbox.Test.TestCases;

public sealed class RabbitMqAmqp10OutboxPublisherTests(RabbitMqPublisherFixture fixture) : IClassFixture<RabbitMqPublisherFixture>
{
    // The ids RabbitMqAmqp10WireFormatTests registers for the same types.
    private const int NativeType = 9762, PlainType = 9763;

    private static OutboxStoredMessage Message(int typeId = 1, byte[]? content = null) =>
        new(OutboxMessageIds.New(), typeId, content ?? [1, 2, 3], 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

    private Task<Amqp10TestBroker> OpenAsync() => Amqp10TestBroker.OpenAsync(fixture.ConnectionString);

    /// <summary>A broker with one queue, and the options that publish straight to it.</summary>
    private async Task<(Amqp10TestBroker Broker, string Queue, RabbitMqAmqp10OutboxPublisherOptions Options)> OpenWithQueueAsync()
    {
        var broker = await OpenAsync();
        var queue = await broker.DeclareQueueAsync();
        return (broker, queue, new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = queue });
    }

    [Fact]
    public async Task Publish_ToABoundQueue_IsPublished_AndArrives()
    {
        await using var broker = await OpenAsync();
        var exchange = await broker.DeclareExchangeAsync();
        var queue = await broker.DeclareQueueAsync(exchange, "orders");
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { Exchange = exchange, RoutingKey = "orders" });
        var message = Message(content: [7, 8, 9]);

        var result = await publisher.PublishAsync(message);

        Assert.Equal(OutboxPublishResult.Published, result);
        var got = await broker.GetAsync(queue);
        Assert.Equal(message.Id.ToString("D"), got.BasicProperties.MessageId);
        Assert.Equal(new byte[] { 7, 8, 9 }, got.Body.ToArray());
    }

    [Fact]
    public async Task Publish_ToTheDefaultExchange_GoesStraightToTheQueue()
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _ = broker;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);

        var result = await publisher.PublishAsync(Message(content: [4, 2]));

        AssertStatus(OutboxPublishStatus.Published, result);
        Assert.Equal(new byte[] { 4, 2 }, (await broker.GetAsync(queue)).Body.ToArray());
    }

    [Fact]
    public async Task Publish_WithNoBinding_IsFailed_AndSaysItWasReleased()
    {
        await using var broker = await OpenAsync();
        var exchange = await broker.DeclareExchangeAsync();
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { Exchange = exchange, RoutingKey = "bound-to-nothing" });

        var result = await publisher.PublishAsync(Message());

        AssertStatus(OutboxPublishStatus.Failed, result);
        Assert.Contains("released", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Publish_ToAFullQueue_IsFailed_AndNamesTheQueue()
    {
        await using var broker = await OpenAsync();
        var queue = await broker.DeclareQueueAsync(arguments: FullAtOne());
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = queue });

        var refused = await PublishUntilRefusedAsync(publisher);

        AssertStatus(OutboxPublishStatus.Failed, refused);
        Assert.Equal($"Queue '{queue}' is full (maxlen).", refused.Error);
        Assert.Null(refused.RetryAfter);
    }

    /// <summary>The arguments of a queue that holds one message and refuses the next.</summary>
    private static Dictionary<string, object?> FullAtOne() => new() { ["x-max-length"] = 1, ["x-overflow"] = "reject-publish" };

    private static async Task<OutboxPublishResult> PublishUntilRefusedAsync(RabbitMqAmqp10OutboxPublisher publisher)
    {
        for (var i = 0; i < 10; i++)
        {
            var result = await publisher.PublishAsync(Message());
            if (result.Status != OutboxPublishStatus.Published) return result;
        }
        Assert.Fail("The queue refused none of ten messages.");
        return default;
    }

    /// <summary>Publishes what <paramref name="next"/> makes until one is published; returns the results that came before it.</summary>
    private static async Task<List<OutboxPublishResult>> PublishUntilPublishedAsync(RabbitMqAmqp10OutboxPublisher publisher,
        Func<OutboxStoredMessage> next, int seconds, int delayMilliseconds)
    {
        var earlier = new List<OutboxPublishResult>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (true)
        {
            var result = await publisher.PublishAsync(next());
            if (result.Status == OutboxPublishStatus.Published) return earlier;
            earlier.Add(result);
            Assert.True(DateTime.UtcNow < deadline, $"No publish worked within {seconds} seconds of the queue being declared again: " + result);
            await Task.Delay(delayMilliseconds);
        }
    }

    [Fact]
    public async Task Create_ForAMissingExchange_Throws()
    {
        await using var broker = await OpenAsync();

        Amqp10.IConnection? opened = null;

        await Assert.ThrowsAsync<Amqp10.PublisherException>(async () => await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            async ct => opened = await broker.ConnectAsync(ct),
            new RabbitMqAmqp10OutboxPublisherOptions { Exchange = Amqp10TestBroker.NewName(), RoutingKey = "orders" }));

        // The publisher's own connection is closed with the link that could not be opened.
        Assert.Equal(Amqp10.State.Closed, opened?.State);
    }

    // RabbitMQ refuses the link with an attach that has no target and then a detach. RabbitMQ.AMQP.Client 1.6.0 reports the
    // open as done on the attach and checks the link once; when the detach has not been read by then, the open succeeds.
    // Through this proxy every open meets that (20 of 20 before the fix, on Linux); on a direct loopback connection none does.
    // Without the field the check above is skipped silently: a client upgrade that renames it must fail here.
    [Fact]
    public void TheClientStillKeepsItsNativeSenderLinkWhereTheCreateCheckReadsIt() =>
        Assert.Equal(typeof(Amqp.SenderLink), RabbitMqAmqp10OutboxPublisher.NativeSenderLink?.FieldType);

    [Fact]
    public async Task Create_ForAMissingExchange_Throws_WhenTheBrokersDetachArrivesAfterItsAttach()
    {
        await using var broker = await OpenAsync();
        var uri = new Uri(fixture.ConnectionString);
        await using var proxy = SlowTcpProxy.To(uri);
        var settings = RabbitMqPublisherFixture.Amqp10Settings(proxy.Through(uri));
        Amqp10.IConnection? opened = null;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var exchange = Amqp10TestBroker.NewName();
            var error = await Assert.ThrowsAsync<Amqp10.PublisherException>(async () => await RabbitMqAmqp10OutboxPublisher.CreateAsync(
                async ct => opened = await RabbitMQ.AMQP.Client.Impl.AmqpConnection.CreateAsync(settings, null, ct),
                new RabbitMqAmqp10OutboxPublisherOptions { Exchange = exchange, RoutingKey = "orders" }));

            Assert.Contains("amqp:not-found", error.Message, StringComparison.Ordinal);
            Assert.Contains(exchange, error.Message, StringComparison.Ordinal);
            Assert.Equal(Amqp10.State.Closed, opened?.State);
        }

        // The check does not refuse a link the broker kept.
        var existing = await broker.DeclareExchangeAsync();
        var queue = await broker.DeclareQueueAsync(existing, "orders");
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(settings,
            new RabbitMqAmqp10OutboxPublisherOptions { Exchange = existing, RoutingKey = "orders" });
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message())).Status);
        Assert.NotNull(await broker.GetAsync(queue));
    }

    [Fact]
    public async Task Create_FromSettings_OwnsItsConnection_AndDisposeClosesIt()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);
        var connection = publisher.Connection;

        Assert.Equal(Amqp10.State.Open, connection.State);
        Assert.NotSame(broker.Connection, connection);

        await publisher.DisposeAsync();

        Assert.Equal(Amqp10.State.Closed, connection.State);
        Assert.Equal(Amqp10.State.Open, broker.Connection.State);
    }

    [Fact]
    public async Task Create_WithNoExchangeAndNoRoutingKey_Throws()
    {
        await using var broker = await OpenAsync();

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, new RabbitMqAmqp10OutboxPublisherOptions()));
    }

    [Fact]
    public async Task RoutingKeyForType_OpensOneLinkPerKey_AndRoutesByType()
    {
        await using var broker = await OpenAsync();
        var exchange = await broker.DeclareExchangeAsync();
        var a = await broker.DeclareQueueAsync(exchange, "a");
        var b = await broker.DeclareQueueAsync(exchange, "b");
        var fallback = await broker.DeclareQueueAsync(exchange, "default");
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, new RabbitMqAmqp10OutboxPublisherOptions
        {
            Exchange = exchange, RoutingKey = "default",
            RoutingKeyForType = typeId => typeId switch { 1 => "a", 2 => "b", _ => null },
        });
        Assert.Equal(1, publisher.LinkCount);

        for (var round = 0; round < 2; round++)
        {
            foreach (var (typeId, queue) in new[] { (1, a), (2, b), (3, fallback) })
            {
                var message = Message(typeId);
                AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(message));
                var got = await broker.GetAsync(queue);
                Assert.Equal(message.Id.ToString("D"), got.BasicProperties.MessageId);
            }
            // The second round opens nothing.
            Assert.Equal(3, publisher.LinkCount);
        }
    }

    [Fact]
    public async Task Publish_Sixteen_AtOnce_AllArrive()
    {
        const int Count = 200, Parallelism = 16;
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _ = broker;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);
        var messages = Enumerable.Range(0, Count).Select(_ => Message()).ToArray();
        var next = -1;

        var results = await Task.WhenAll(Enumerable.Range(0, Parallelism).Select(async _ =>
        {
            var mine = new List<OutboxPublishResult>();
            while (Interlocked.Increment(ref next) is var i && i < Count) mine.Add(await publisher.PublishAsync(messages[i]));
            return mine;
        }));

        Assert.All(results.SelectMany(result => result), result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.Equal(1, publisher.LinkCount);
        var arrived = new HashSet<string>();
        for (var i = 0; i < Count; i++) arrived.Add((await broker.GetAsync(queue)).BasicProperties.MessageId!);
        Assert.Equal(messages.Select(message => message.Id.ToString("D")).Order(), arrived.Order());
    }

    [Fact]
    public async Task Publish_AfterDispose_IsAnOutage()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);
        await publisher.DisposeAsync();
        await publisher.DisposeAsync();

        var result = await publisher.PublishAsync(Message());
        var alone = await publisher.PublishAloneAsync(Message());

        Assert.Equal(OutboxPublishResult.Outage("The publisher is disposed."), result);
        Assert.Equal(OutboxPublishResult.Outage("The publisher is disposed."), alone);
    }

    [Fact]
    public async Task Dispose_ClosesTheLinks_AndItsConnection()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);
        var connection = publisher.Connection;
        Assert.Single(connection.Publishers);

        await publisher.DisposeAsync();

        Assert.Equal(Amqp10.State.Closed, connection.State);
        Assert.Empty(connection.Publishers);
        Assert.Equal(0, publisher.LinkCount);
    }

    [Fact]
    public async Task Publish_WithACanceledToken_SendsNothing()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var sends = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (link, message) =>
        {
            Interlocked.Increment(ref sends);
            return link.PublishAsync(message);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(Message(), new CancellationToken(canceled: true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAloneAsync(Message(), new CancellationToken(canceled: true)));

        Assert.Equal(0, sends);
    }

    [Fact]
    public async Task Publish_WhoseOutcomeNeverArrives_EndsAtTheDeadline_AndALateFaultIsObserved()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var unobserved = 0;
        // Only this test's fault counts: another test's forgotten task may be finalized by the collections below.
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            if (args.Exception.InnerExceptions.Any(error => error.Message == "late")) Interlocked.Increment(ref unobserved);
        };
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            await PublishPastTheDeadline_ThenFaultTheSendAsync(broker.ConnectAsync, options);

            await Task.Delay(100);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.Equal(0, unobserved);
        }
        finally { TaskScheduler.UnobservedTaskException -= handler; }
    }

    /// <summary>
    /// A method of its own, so that nothing of the test holds the abandoned send once it returns: the collector then
    /// finalizes its faulted task, which raises <see cref="TaskScheduler.UnobservedTaskException"/> if nobody read the fault.
    /// </summary>
    private static async Task PublishPastTheDeadline_ThenFaultTheSendAsync(Func<CancellationToken, Task<Amqp10.IConnection>> connect, RabbitMqAmqp10OutboxPublisherOptions options)
    {
        var held = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(connect, options, (_, _) => held.Task);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(Message(), deadline.Token));

        held.SetException(new InvalidOperationException("late"));
        // Whether the collector finalizes the task in time is not certain, so whether somebody read the fault is also
        // read from the task itself.
        await WaitUntil(() => IsFaultObserved(held.Task), "the late fault of the abandoned send is read", seconds: 5);
    }

    /// <summary>Whether a faulted task's exception was read, which is what keeps it from being reported as unobserved.</summary>
    private static bool IsFaultObserved(Task task)
    {
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var properties = typeof(Task).GetField("m_contingentProperties", Fields)?.GetValue(task);
        var holder = properties?.GetType().GetField("m_exceptionsHolder", Fields)?.GetValue(properties);
        var handled = holder?.GetType().GetField("m_isHandled", Fields)?.GetValue(holder);
        Assert.True(handled is bool, "The runtime's Task no longer has the fields this test reads.");
        return (bool)handled!;
    }

    [Fact]
    public async Task PublishAlone_WaitsForSendsInFlight_AndHoldsNewOnesBackUntilItIsDone()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var first = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var alone = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new ConcurrentQueue<string>();
        var calls = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (_, message) =>
        {
            switch (Interlocked.Increment(ref calls))
            {
                case 1:
                    order.Enqueue("first");
                    return first.Task;
                case 2:
                    order.Enqueue("alone");
                    return alone.Task;
                default:
                    order.Enqueue("later");
                    return Task.FromResult(Accepted(message));
            }
        });
        try
        {
            var firstPublish = publisher.PublishAsync(Message()).AsTask();
            await WaitUntil(() => order.Count == 1, "the first send reaches the client");
            var alonePublish = publisher.PublishAloneAsync(Message()).AsTask();
            var laterPublish = publisher.PublishAsync(Message()).AsTask();
            await Task.Delay(200);
            // The alone one waits for the first, the later one for the alone one.
            Assert.Equal(["first"], order);

            first.SetResult(Accepted(null!));
            AssertStatus(OutboxPublishStatus.Published, await firstPublish);
            await WaitUntil(() => order.Count == 2, "the message alone is sent once the first send has ended");
            await Task.Delay(200);
            Assert.Equal(["first", "alone"], order);
            Assert.False(laterPublish.IsCompleted);

            alone.SetResult(Accepted(null!));
            AssertStatus(OutboxPublishStatus.Published, await alonePublish);
            AssertStatus(OutboxPublishStatus.Published, await laterPublish);
            Assert.Equal(["first", "alone", "later"], order);
        }
        finally
        {
            first.TrySetResult(Accepted(null!));
            alone.TrySetResult(Accepted(null!));
        }
    }

    [Fact]
    public async Task PublishAlone_HeldBackUntilTheDeadline_IsNotSent()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var first = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (_, _) =>
        {
            Interlocked.Increment(ref sends);
            return first.Task;
        });
        try
        {
            var firstPublish = publisher.PublishAsync(Message()).AsTask();
            await WaitUntil(() => Volatile.Read(ref sends) == 1, "the first send reaches the client");
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

            var result = await publisher.PublishAloneAsync(Message(), deadline.Token);

            Assert.Equal(OutboxPublishResult.NotSent, result);
            Assert.Equal(1, Volatile.Read(ref sends));
            Assert.False(firstPublish.IsCompleted);
        }
        finally { first.TrySetResult(Accepted(null!)); }
    }

    /// <summary>
    /// The gate and the send are one method: each way out of it after the send counted itself in (an open that failed, a
    /// delay that throws, a send that throws, the deadline, an outcome) leaves the gate, so a publish alone still gets in.
    /// </summary>
    [Fact]
    public async Task EveryExitAfterTheLock_ReleasesIt_SoAPublishAloneStillGetsIn()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        options.RoutingKeyForType = typeId => typeId == 2 ? Amqp10TestBroker.NewName() : null;
        options.DeliveryDelayForType = typeId => typeId == 3 ? TimeSpan.FromSeconds(-1) : null;
        var held = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mode = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (link, message) =>
            Volatile.Read(ref mode) switch
            {
                1 => throw new InvalidOperationException("simulated"),
                2 => held.Task,
                _ => link.PublishAsync(message),
            });
        try
        {
            AssertStatus(OutboxPublishStatus.Unavailable, await publisher.PublishAsync(Message(typeId: 2)));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await publisher.PublishAsync(Message(typeId: 3)));
            AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
            Volatile.Write(ref mode, 1);
            Assert.NotEqual(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message())).Status);
            Volatile.Write(ref mode, 2);
            using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(Message(), deadline.Token));
            Volatile.Write(ref mode, 0);

            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAloneAsync(Message(), patience.Token));
        }
        finally { held.TrySetResult(Accepted(null!)); }
    }

    private static Amqp10.PublishResult RejectedWith(string code) =>
        new(null!, new Amqp10.PublishOutcome(Amqp10.OutcomeState.Rejected, new Amqp10.Error(code, "simulated"),
            new Amqp10.AmqpMessageRejectedException("simulated", null, null)));

    /// <summary>
    /// A send that has read the link just before another message's error drops it: the client throws, with one exception when
    /// its publisher is closed already and another when it closes during the send. The message has no part in the error, so it
    /// is neither charged nor an outage, but published alone.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASend_ThatFindsItsLinkClosedByAnotherMessage_IsInterrupted(bool closesDuringTheSend)
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var first = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        // The first send waits for the test. The second has read the link, and goes to the client only once the link is closed.
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, async (link, message) =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1) return await first.Task;
            if (call == 2) await WaitUntil(() => link.State == Amqp10.State.Closed, "the link is closed");
            if (call == 2 && closesDuringTheSend) throw new Amqp10.PublisherException("Failed to publish message");
            return await link.PublishAsync(message);
        });
        var failing = publisher.PublishAsync(Message()).AsTask();
        var healthy = Message(content: [5]);
        var late = publisher.PublishAsync(healthy).AsTask();
        await WaitUntil(() => Volatile.Read(ref calls) == 2, "both messages have read the link");

        first.SetResult(RejectedWith("amqp:link:detach-forced"));

        AssertStatus(OutboxPublishStatus.Interrupted, await failing);
        AssertStatus(OutboxPublishStatus.Interrupted, await late);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAloneAsync(healthy));
        Assert.Equal(healthy.Id.ToString("D"), (await broker.GetAsync(queue)).BasicProperties.MessageId);
    }

    /// <summary>
    /// A message still in flight when another message's error drops the link: the close makes the client report it as
    /// released, the same outcome as for a message no queue is bound for. It has no part in the error, so it is published
    /// alone and not charged.
    /// </summary>
    [Fact]
    public async Task AMessageReleasedByTheCloseOfALinkAnotherMessageDropped_IsInterrupted()
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var first = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (link, message) =>
            Interlocked.Increment(ref calls) switch { 1 => first.Task, 2 => second.Task, _ => link.PublishAsync(message) });
        var failing = publisher.PublishAsync(Message()).AsTask();
        var healthy = Message(content: [5]);
        var beside = publisher.PublishAsync(healthy).AsTask();
        await WaitUntil(() => Volatile.Read(ref calls) == 2, "both messages are in flight");

        first.SetResult(RejectedWith("amqp:link:message-size-exceeded"));
        AssertStatus(OutboxPublishStatus.Interrupted, await failing);
        second.SetResult(new Amqp10.PublishResult(null!, new Amqp10.PublishOutcome(Amqp10.OutcomeState.Released, null)));

        AssertStatus(OutboxPublishStatus.Interrupted, await beside);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAloneAsync(healthy));
        Assert.Equal(healthy.Id.ToString("D"), (await broker.GetAsync(queue)).BasicProperties.MessageId);
    }

    [Fact]
    public async Task ALinkError_InterruptsEveryMessageInFlight_AndTheNextSendOpensANewLink()
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var held = new[]
        {
            new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var calls = -1;
        // The first two sends wait for the test; later ones go to the broker.
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (link, message) =>
            Interlocked.Increment(ref calls) is var call && call < held.Length ? held[call].Task : link.PublishAsync(message));
        try
        {
            var first = publisher.PublishAsync(Message()).AsTask();
            var second = publisher.PublishAsync(Message()).AsTask();
            await WaitUntil(() => Volatile.Read(ref calls) == 1, "both sends reach the client");

            held[0].SetResult(RejectedWith("amqp:link:detach-forced"));
            AssertStatus(OutboxPublishStatus.Interrupted, await first);
            // The publisher has dropped and closed the dead link; the message still in flight on it met the link error too.
            Assert.Equal(0, publisher.LinkCount);
            held[1].SetResult(RejectedWith("amqp:link:detach-forced"));
            AssertStatus(OutboxPublishStatus.Interrupted, await second);

            var next = Message(content: [5]);
            AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(next));
            Assert.Equal(1, publisher.LinkCount);
            Assert.Equal(next.Id.ToString("D"), (await broker.GetAsync(queue)).BasicProperties.MessageId);
        }
        finally
        {
            foreach (var send in held) send.TrySetResult(Accepted(null!));
        }
    }

    [Theory]
    [InlineData("amqp:link:message-size-exceeded", OutboxPublishStatus.Rejected)]
    [InlineData("amqp:link:detach-forced", OutboxPublishStatus.Failed)]
    public async Task PublishAlone_OnALinkError_IsChargedToTheMessage_AndTheLinkIsReplaced(string code, OutboxPublishStatus expected)
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var calls = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (link, message) =>
            Interlocked.Increment(ref calls) == 1 ? Task.FromResult(RejectedWith(code)) : link.PublishAsync(message));

        var alone = await publisher.PublishAloneAsync(Message());

        AssertStatus(expected, alone);
        Assert.Equal(code + ": simulated", alone.Error);
        Assert.Equal(0, publisher.LinkCount);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
        Assert.Equal(1, publisher.LinkCount);
    }

    [Fact]
    public async Task AnOversizedMessage_AtTheDefaultLimit_IsRejectedUnsent_AndTheOthersArePublished()
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);
        var big = Message(content: new byte[RabbitMqPublisherFixture.OversizedBytes]);
        var smalls = Enumerable.Range(0, 5).Select(i => Message(content: [(byte)i])).ToArray();

        var bigPublish = publisher.PublishAsync(big).AsTask();
        var together = await Task.WhenAll(smalls.Select(small => publisher.PublishAsync(small).AsTask()));

        // Dead-lettered here, so the broker never sees a message it would answer by ending the session.
        Assert.Equal(OutboxPublishResult.Rejected(
            $"The message has {RabbitMqPublisherFixture.OversizedBytes} bytes; MaxMessageBytes is {RabbitMqAmqp10OutboxPublisherOptions.DefaultMaxMessageBytes}."), await bigPublish);
        Assert.All(together, result => AssertStatus(OutboxPublishStatus.Published, result));
        Assert.Equal(1, publisher.LinkCount);
        var arrived = new List<string>();
        for (var i = 0; i < smalls.Length; i++) arrived.Add((await broker.GetAsync(queue)).BasicProperties.MessageId!);
        Assert.Equal(smalls.Select(message => message.Id.ToString("D")).Order(), arrived.Order());
        Assert.Null(await broker.Channel.BasicGetAsync(queue, autoAck: true));
    }

    /// <summary>
    /// RabbitMQ 4.4 answers a message over its size limit by ending the session, which RabbitMQ.AMQP.Client 1.6.0 shares
    /// between all links of a connection and never replaces. The publisher then replaces the whole connection, once.
    /// </summary>
    [Fact]
    public async Task ASessionTheBrokerEnded_IsReplaced_AndPublishingWorksAgain()
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        options.MaxMessageBytes = null;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);
        var before = publisher.Connection;

        var interrupted = await publisher.PublishAsync(Message(content: new byte[RabbitMqPublisherFixture.OversizedBytes]));
        AssertStatus(OutboxPublishStatus.Interrupted, interrupted);
        Assert.Contains("message-size-exceeded", interrupted.Error, StringComparison.Ordinal);
        var earlier = await PublishUntilPublishedAsync(publisher, () => Message(content: [1]),
            seconds: (int)RabbitMqAmqp10OutboxPublisher.RetryOpenAfter.TotalSeconds + 10, delayMilliseconds: 100);

        // Nothing is charged while the connection is replaced.
        Assert.All(earlier, result => Assert.True(result.Status is OutboxPublishStatus.Outage or OutboxPublishStatus.Interrupted, result.ToString()));
        Assert.Equal(new byte[] { 1 }, (await broker.GetAsync(queue)).Body.ToArray());
        Assert.NotSame(before, publisher.Connection);
        Assert.Equal(Amqp10.State.Closed, before.State);
    }

    /// <summary>
    /// The dispatcher's round after a session ended: the shared send of the large message is interrupted, the connection was
    /// replaced moments ago, and the new session has ended too. Each message alone must replace the ended session at once: an
    /// outage would end the round, and the next round would be the same, so the large row would never be dead-lettered and
    /// every row behind it would wait.
    /// </summary>
    /// <remarks>
    /// The replacement hands over a connection whose session the test ended beforehand, so the message alone meets the ended
    /// session milliseconds after the replacement, and the once-per-second limit refuses it however slow the machine is.
    /// </remarks>
    [Fact]
    public async Task MessagesAlone_RightAfterAReplacement_ReplaceTheEndedSessionAtOnce_AndTheOversizedOneIsRejected()
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        options.MaxMessageBytes = null;
        var bytes = new byte[RabbitMqPublisherFixture.OversizedBytes];
        Amqp10.IConnection? ended = null;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            ct => Interlocked.Exchange(ref ended, null) is { } connection ? Task.FromResult(connection) : broker.ConnectAsync(ct), options);
        var big = Message(content: bytes);
        var small = Message(content: [4]);

        var interrupted = await publisher.PublishAsync(big);
        var next = await broker.ConnectAsync(default);
        await EndSessionAsync(next, queue, bytes);
        ended = next;
        await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, default);
        Assert.Same(next, publisher.Connection);
        var bigAlone = await publisher.PublishAloneAsync(big);
        // The large one ended this session too; the next row of the round is sent alone as well.
        var smallAlone = await publisher.PublishAloneAsync(small);

        AssertStatus(OutboxPublishStatus.Interrupted, interrupted);
        AssertStatus(OutboxPublishStatus.Rejected, bigAlone);
        Assert.Contains("message-size-exceeded", bigAlone.Error, StringComparison.Ordinal);
        AssertStatus(OutboxPublishStatus.Published, smallAlone);
        Assert.Equal(small.Id.ToString("D"), (await broker.GetAsync(queue)).BasicProperties.MessageId);
    }

    /// <summary>
    /// A shared send that finds the session ended within <see cref="RabbitMqAmqp10OutboxPublisher.RetryOpenAfter"/> of the last
    /// replacement sent nothing. As an outage it would end the dispatcher's round, and the next round after each large row
    /// could end the same way, with a longer pause each time. Interrupted, it is sent alone, which replaces the session at once.
    /// </summary>
    [Fact]
    public async Task ASharedSend_ThatFindsTheSessionEnded_RightAfterAReplacement_IsInterrupted_AndPublishedAlone()
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        Amqp10.IConnection? ended = null;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            ct => Interlocked.Exchange(ref ended, null) is { } connection ? Task.FromResult(connection) : broker.ConnectAsync(ct), options);
        var next = await broker.ConnectAsync(default);
        await EndSessionAsync(next, queue, new byte[RabbitMqPublisherFixture.OversizedBytes]);
        ended = next;
        await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, default);
        Assert.Same(next, publisher.Connection);
        var small = Message(content: [8]);

        var shared = await publisher.PublishAsync(small);
        var alone = await publisher.PublishAloneAsync(small);

        AssertStatus(OutboxPublishStatus.Interrupted, shared);
        AssertStatus(OutboxPublishStatus.Published, alone);
        Assert.Equal(small.Id.ToString("D"), (await broker.GetAsync(queue)).BasicProperties.MessageId);
    }

    /// <summary>Ends the session of <paramref name="connection"/> the way the broker does it: with a message over its size limit.</summary>
    private static async Task EndSessionAsync(Amqp10.IConnection connection, string queue, byte[] oversized)
    {
        var sender = await connection.PublisherBuilder().Queue(queue).BuildAsync();
        // The send ends with the session, by an exception or an outcome; either will do.
        try { await sender.PublishAsync(new Amqp10.Impl.AmqpMessage(oversized)); }
        catch (Exception) { }
        var deadline = DateTime.UtcNow + Amqp10TestBroker.Patience;
        while (true)
        {
            // Once the client has the broker's end, no link opens on the connection.
            try { await (await connection.PublisherBuilder().Queue(queue).BuildAsync()).CloseAsync(); }
            catch (Exception) { return; }
            Assert.True(DateTime.UtcNow < deadline, "The session did not end.");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// The broker's answer that a message is over its size limit is about the message, also when another send has closed the
    /// connection meanwhile to replace it. As an outage it would end the dispatcher's round before the message is sent alone,
    /// and the next round could end the same way.
    /// </summary>
    [Theory]
    [InlineData(false, OutboxPublishStatus.Interrupted)]
    [InlineData(true, OutboxPublishStatus.Rejected)]
    public async Task AnOversizedAnswer_ThatArrivesAfterTheConnectionWasReplaced_IsStillTheMessages(bool alone, OutboxPublishStatus expected)
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var held = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (link, message) =>
            Interlocked.Increment(ref calls) == 1 ? held.Task : link.PublishAsync(message));
        var publish = (alone ? publisher.PublishAloneAsync(Message()) : publisher.PublishAsync(Message())).AsTask();
        await WaitUntil(() => Volatile.Read(ref calls) == 1, "the send reaches the client");

        await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, default);
        held.SetResult(RejectedWith("amqp:link:message-size-exceeded"));

        AssertStatus(expected, await publish);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
    }

    /// <summary>
    /// A message over the size limit on one link ends the session of every link of the connection, and the client goes on
    /// reporting the other links open. A message alone on such a link is refused by the client without being sent; it must
    /// be sent on a new link, not reported Unavailable, which the dispatcher charges when another row was published.
    /// </summary>
    [Fact]
    public async Task AMessageAlone_OnALinkWhoseSessionAnotherLinkEnded_IsSentOnANewLink()
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var other = await broker.DeclareQueueAsync();
        options.MaxMessageBytes = null;
        options.RoutingKeyForType = typeId => typeId == 2 ? other : null;
        var connects = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(ct =>
        {
            Interlocked.Increment(ref connects);
            return broker.ConnectAsync(ct);
        }, options);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message(typeId: 2)));
        AssertStatus(OutboxPublishStatus.Interrupted, await publisher.PublishAsync(Message(content: new byte[RabbitMqPublisherFixture.OversizedBytes])));
        var small = Message(typeId: 2, content: [6]);

        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAloneAsync(small));

        // The first connect is the one CreateAsync made; the message alone replaced the ended session once.
        Assert.Equal(2, Volatile.Read(ref connects));
        await broker.GetAsync(other);
        Assert.Equal(small.Id.ToString("D"), (await broker.GetAsync(other)).BasicProperties.MessageId);
        Assert.Null(await broker.Channel.BasicGetAsync(queue, autoAck: true));
    }

    /// <summary>
    /// A send that passed its deadline stays with the client. When it is over the size limit, the broker ends the session
    /// under a message sent alone after it, so a link error that message gets may be the abandoned send's: the message must
    /// be neither dead-lettered nor charged. The session is shared by every link of the connection, so this holds also when
    /// the abandoned send went on another routing key's link or on a wire format's link.
    /// </summary>
    [Theory]
    [InlineData("same link")]
    [InlineData("routing key")]
    [InlineData("wire format")]
    public async Task AMessageAlone_BesideAnAbandonedSend_IsNotChargedWithALinkError(string abandonedOn)
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var other = await broker.DeclareQueueAsync();
        var large = Message();
        var small = Message(content: [7]);
        if (abandonedOn == "routing key")
        {
            options.RoutingKeyForType = typeId => typeId == 2 ? other : null;
            large = Message(typeId: 2);
        }
        else if (abandonedOn == "wire format")
        {
            MessageTypeHelper.Add(NativeType, typeof(AmqpNativeOrder));
            MessageTypeHelper.Add(PlainType, typeof(AmqpPlainOrder));
            options.WireFormats = new OutboxWireFormats().Wolverine<AmqpNativeOrder>(w => w.SendToQueue(other));
            large = new(OutboxMessageIds.New(), NativeType, """{"Number":1}"""u8.ToArray(), 0, OutboxContentFormat.Json, OutboxContentEncoding.None);
            small = Message(typeId: PlainType, content: [7]);
        }
        var held = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (link, message) =>
            Interlocked.Increment(ref calls) switch
            {
                // The large send, which the broker has not answered yet.
                1 => held.Task,
                // The broker ends the session over the large one while the message alone is in flight.
                2 => Task.FromResult(RejectedWith("amqp:link:message-size-exceeded")),
                _ => link.PublishAsync(message),
            });
        using var deadline = new CancellationTokenSource();
        var abandoned = publisher.PublishAsync(large, deadline.Token).AsTask();
        await WaitUntil(() => Volatile.Read(ref calls) == 1, "the large send reaches the client");
        await deadline.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);

        var alone = await publisher.PublishAloneAsync(small);
        held.SetResult(RejectedWith("amqp:link:message-size-exceeded"));

        // Released without a retry; the next round sends it again.
        AssertStatus(OutboxPublishStatus.Outage, alone);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAloneAsync(small));
        Assert.Equal(small.Id.ToString("D"), (await broker.GetAsync(queue)).BasicProperties.MessageId);
    }

    /// <summary>Shared sends that each end the session replace the connection at most once per <see cref="RabbitMqAmqp10OutboxPublisher.RetryOpenAfter"/>.</summary>
    [Fact]
    public async Task SharedSendsThatEndTheSession_ReplaceTheConnectionAtMostOncePerRetryOpenAfter()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        options.MaxMessageBytes = null;
        var connects = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(ct =>
        {
            Interlocked.Increment(ref connects);
            return broker.ConnectAsync(ct);
        }, options);
        var big = Message(content: new byte[RabbitMqPublisherFixture.OversizedBytes]);
        var results = new List<OutboxPublishResult>();
        var clock = System.Diagnostics.Stopwatch.StartNew();

        while (clock.Elapsed < TimeSpan.FromSeconds(3)) results.Add(await publisher.PublishAsync(big));

        Assert.All(results, result => Assert.True(result.Status is OutboxPublishStatus.Interrupted or OutboxPublishStatus.Outage, result.ToString()));
        // The first connect is the one CreateAsync made.
        var limit = (int)Math.Ceiling(clock.Elapsed / RabbitMqAmqp10OutboxPublisher.RetryOpenAfter) + 1;
        Assert.InRange(Volatile.Read(ref connects) - 1, 1, limit);
    }

    /// <summary>A send can end in an exception or, for a delivery still queued on the closed link, with Released.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendsInFlightWhenTheConnectionIsReplaced_AreNeverCharged(bool released)
    {
        const int InFlight = 8;
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var held = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (_, _) =>
        {
            Interlocked.Increment(ref sent);
            return held.Task;
        });
        var publishes = Enumerable.Range(0, InFlight).Select(_ => publisher.PublishAsync(Message()).AsTask()).ToArray();
        await WaitUntil(() => Volatile.Read(ref sent) == InFlight, "every send is in flight");

        await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, default);
        if (released) held.SetResult(new Amqp10.PublishResult(null!, new Amqp10.PublishOutcome(Amqp10.OutcomeState.Released, null)));
        else held.SetException(new InvalidOperationException("The link is closed."));

        // Each send failed on the connection it was sent on, which is closed: that is not the message's own failure.
        Assert.All(await Task.WhenAll(publishes), result =>
            Assert.True(result.Status is OutboxPublishStatus.Outage or OutboxPublishStatus.Interrupted, result.ToString()));
    }

    /// <summary>A message alone gets past the limit only for a session that ended, not for a broker that cannot be reached.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplacementThatCannotConnect_IsAnOutage_AndIsTriedAgainAfterRetryOpenAfter(bool alone)
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var connects = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(ct =>
            Interlocked.Increment(ref connects) == 1 ? broker.ConnectAsync(ct) : Task.FromException<Amqp10.IConnection>(new TimeoutException("No broker.")),
            options);
        await publisher.Connection.CloseAsync();
        var results = new List<OutboxPublishResult>();
        var clock = System.Diagnostics.Stopwatch.StartNew();

        while (clock.Elapsed < TimeSpan.FromSeconds(3))
        {
            results.Add(await (alone ? publisher.PublishAloneAsync(Message()) : publisher.PublishAsync(Message())));
            await Task.Delay(50);
        }

        Assert.All(results, result => AssertStatus(OutboxPublishStatus.Outage, result));
        // The first connect is the one CreateAsync made.
        var limit = (int)Math.Ceiling(clock.Elapsed / RabbitMqAmqp10OutboxPublisher.RetryOpenAfter) + 1;
        Assert.InRange(Volatile.Read(ref connects) - 1, 1, limit);
    }

    [Fact]
    public async Task Dispose_ClosesItsConnection_AlsoDuringAReplacement()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var connections = new ConcurrentQueue<Amqp10.IConnection>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(async ct =>
        {
            // Every connect after the first waits for the test.
            if (!connections.IsEmpty) await release.Task;
            var connection = await broker.ConnectAsync(ct);
            connections.Enqueue(connection);
            return connection;
        }, options);

        var replacing = publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, default).AsTask();
        var disposing = publisher.DisposeAsync().AsTask();
        release.SetResult();
        await replacing;
        await disposing;

        Assert.Equal(2, connections.Count);
        Assert.All(connections, connection => Assert.Equal(Amqp10.State.Closed, connection.State));
    }

    [Fact]
    public async Task Publish_WhileTheConnectionIsDown_IsAnOutage_AndWorksAgainAfterRecovery()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
        var results = new List<OutboxPublishResult>();
        using var stop = new CancellationTokenSource();
        var publishing = Task.Run(async () =>
        {
            // Stops at the first publish that works again after an outage, or when the test gives up.
            while (!stop.IsCancellationRequested)
            {
                var result = await publisher.PublishAsync(Message());
                results.Add(result);
                if (result.Status == OutboxPublishStatus.Published && results.Exists(earlier => earlier.Status == OutboxPublishStatus.Outage)) return;
                await Task.Delay(20);
            }
        });

        var closed = await fixture.ExecAsync("rabbitmqctl", "close_all_connections", "test");
        Assert.Equal(0, closed.ExitCode);
        var recovered = await Task.WhenAny(publishing, Task.Delay(TimeSpan.FromSeconds(30))) == publishing;
        await stop.CancelAsync();
        await publishing;

        // Nothing is charged: every publish either worked or met the outage. A send in flight can meet the forced close as
        // a link error before the client reports the connection down; that is Interrupted, which is not charged either.
        Assert.All(results, result => Assert.True(result.Status is OutboxPublishStatus.Published or OutboxPublishStatus.Outage
            or OutboxPublishStatus.Interrupted, result.ToString()));
        Assert.Contains(results, result => result.Status == OutboxPublishStatus.Outage);
        Assert.True(recovered, "No publish worked again within 30 seconds of the connection being closed.");
        // The opens that failed during the outage left no sender behind in the connection: only the one that works.
        Assert.True(publisher.Connection.Publishers.Count() <= 1, $"{publisher.Connection.Publishers.Count()} senders in the connection.");
    }

    /// <summary>
    /// A broker that stops answering for 25 seconds, after which the network is cut and new connections work at once. A
    /// replacement during the silence cannot connect, and the client may recover the old connection by itself afterwards;
    /// the publisher must still publish again soon after the cut, not stay in outage until a restart.
    /// </summary>
    [Fact]
    public async Task ABrokerThatStopsAnswering_ThenIsCut_IsPublishedToAgainSoonAfterTheCut()
    {
        var (broker, first, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        // Three routing keys: the links of the other two open during the silence, and their opens time out.
        string[] queues = [first, await broker.DeclareQueueAsync(), await broker.DeclareQueueAsync()];
        options.RoutingKeyForType = typeId => queues[typeId - 1];
        var target = new Uri(fixture.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(target.Host, target.Port);
        var settings = RabbitMqPublisherFixture.Amqp10Settings(
            new UriBuilder(target) { Host = "127.0.0.1", Port = proxy.Port }.Uri.ToString());
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            ct => Amqp10.Impl.AmqpConnection.CreateAsync(settings, null, ct), options);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var log = new ConcurrentQueue<string>();
        var cutAt = TimeSpan.MaxValue;
        var publishedAfterCut = TimeSpan.Zero;
        var typesAfterCut = new HashSet<int>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var publishing = Task.Run(async () =>
        {
            for (var round = 0; !stop.IsCancellationRequested; round++)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var typeId = round % queues.Length + 1;
                OutboxPublishResult? result = null;
                try { result = await publisher.PublishAsync(Message(typeId), deadline.Token); }
                catch (OperationCanceledException) { }
                log.Enqueue($"{clock.Elapsed.TotalSeconds:F1}s type {typeId}: {result?.ToString() ?? "deadline"}");
                if (clock.Elapsed > cutAt && result?.Status == OutboxPublishStatus.Published && typesAfterCut.Add(typeId)
                    && typesAfterCut.Count == queues.Length)
                {
                    publishedAfterCut = clock.Elapsed;
                    return;
                }
                await Task.Delay(200);
            }
        });

        proxy.Pause();
        await Task.Delay(TimeSpan.FromSeconds(25));
        cutAt = clock.Elapsed;
        proxy.Cut();
        proxy.Resume();
        await publishing;

        Assert.True(publishedAfterCut > TimeSpan.Zero && publishedAfterCut - cutAt < TimeSpan.FromSeconds(20),
            $"Not every routing key was published to within 20 s of the cut at {cutAt.TotalSeconds:F1}s:{Environment.NewLine}"
            + string.Join(Environment.NewLine, log));
    }

    /// <summary>
    /// A characterization, as RabbitMQ 4.4 answered through RabbitMQ.AMQP.Client 1.4.1 on 2026-11-15 and through 1.6.0 on
    /// 2026-12-24: the first message after the deletion is released as unroutable (outcome Released, no error), and every
    /// later one is rejected with
    /// <c>amqp:not-found</c> ("no exchange '...' in vhost '/'"), which is an outage. The link never works again, also when
    /// the exchange is declared again, so the publisher drops it; while the exchange is missing, opening a new one fails.
    /// </summary>
    [Fact]
    public async Task Publish_AfterItsExchangeWasDeleted_IsReleasedOnce_ThenAnOutage()
    {
        await using var broker = await OpenAsync();
        var exchange = await broker.DeclareExchangeAsync();
        var queue = await broker.DeclareQueueAsync(exchange, "orders");
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { Exchange = exchange, RoutingKey = "orders" });
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));

        await broker.Channel.ExchangeDeleteAsync(exchange);
        var beforeTheOutage = new List<OutboxPublishResult>();
        var result = await publisher.PublishAsync(Message());
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (result.Status != OutboxPublishStatus.Outage && DateTime.UtcNow < deadline)
        {
            beforeTheOutage.Add(result);
            await Task.Delay(50);
            result = await publisher.PublishAsync(Message());
        }

        AssertStatus(OutboxPublishStatus.Outage, result);
        Assert.StartsWith("amqp:not-found: ", result.Error, StringComparison.Ordinal);
        // Observed: exactly one.
        Assert.True(beforeTheOutage.Count <= 1, $"{beforeTheOutage.Count} results came before the outage.");
        Assert.All(beforeTheOutage, released => Assert.Equal(OutboxPublishResult.Failed("The message was released: no queue is bound for it, or its link was closed before the broker answered."), released));
        // The dead link was dropped, and no new one can be opened while the exchange is missing.
        Assert.Equal(0, publisher.LinkCount);
        var reopening = await publisher.PublishAsync(Message());
        AssertStatus(OutboxPublishStatus.Outage, reopening);
        Assert.Contains("Failed to create sender link", reopening.Error, StringComparison.Ordinal);

        // With the exchange back, a publish opens a new link and works, once the failed open is no longer remembered.
        await broker.Channel.ExchangeDeclareAsync(exchange, ExchangeType.Direct, durable: true, autoDelete: false);
        await broker.Channel.QueueBindAsync(queue, exchange, "orders");
        await Task.Delay(RabbitMqAmqp10OutboxPublisher.RetryOpenAfter + TimeSpan.FromMilliseconds(100));
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
    }

    [Fact]
    public async Task IdFormatUuid_OfThePublisher_ReadOverAmqp091_IsUrnUuidText()
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        options.IdFormat = RabbitMqAmqp10IdFormat.Uuid;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);
        var correlation = Guid.NewGuid();
        var message = Message() with { CorrelationId = correlation };

        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(message));

        var got = await broker.GetAsync(queue);
        Assert.Equal("urn:uuid:" + message.Id.ToString("D"), got.BasicProperties.MessageId);
        Assert.Equal("urn:uuid:" + correlation.ToString("D"), got.BasicProperties.CorrelationId);
    }

    [Fact]
    public async Task DeliveryDelayForType_OnAQuorumQueue_HoldsTheMessageBack()
    {
        await using var broker = await OpenAsync();
        var queue = await broker.DeclareQueueAsync(arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" });
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, new RabbitMqAmqp10OutboxPublisherOptions
        {
            RoutingKey = queue, DeliveryDelayForType = typeId => typeId == 7 ? DeliveryDelay : null,
        });
        var delayed = Message(typeId: 7);
        var immediate = Message(typeId: 8);

        var published = DateTime.UtcNow;
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(delayed));
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(immediate));

        Assert.Equal(immediate.Id.ToString("D"), (await broker.GetAsync(queue)).BasicProperties.MessageId);
        var early = await broker.Channel.BasicGetAsync(queue, autoAck: true);
        // A machine that stood still past the delay before this read proves nothing about the queue.
        if (DateTime.UtcNow - published < DeliveryDelay - TimeSpan.FromMilliseconds(100)) Assert.Null(early);
        Assert.Equal(delayed.Id.ToString("D"), (early ?? await broker.GetAsync(queue)).BasicProperties.MessageId);
        // Counted from the publish; the broker's clock is this machine's.
        Assert.True(DateTime.UtcNow - published >= DeliveryDelay - TimeSpan.FromMilliseconds(100), $"It arrived after {DateTime.UtcNow - published}.");
    }

    private static readonly TimeSpan DeliveryDelay = TimeSpan.FromSeconds(4);

    /// <summary>
    /// A characterization, as RabbitMQ 4.4 answered on 2026-11-15: a classic queue ignores the delivery time and delivers
    /// the message at once.
    /// </summary>
    [Fact]
    public async Task DeliveryDelayForType_OnAClassicQueue_IsRecorded()
    {
        await using var broker = await OpenAsync();
        var queue = await broker.DeclareQueueAsync(arguments: new Dictionary<string, object?> { ["x-queue-type"] = "classic" });
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, new RabbitMqAmqp10OutboxPublisherOptions
        {
            RoutingKey = queue, DeliveryDelayForType = _ => TimeSpan.FromMinutes(10),
        });
        var delayed = Message(typeId: 7);

        var result = await publisher.PublishAsync(delayed);
        var published = DateTime.UtcNow;

        AssertStatus(OutboxPublishStatus.Published, result);
        var got = await broker.GetAsync(queue);
        Assert.Equal(delayed.Id.ToString("D"), got.BasicProperties.MessageId);
        Assert.True(DateTime.UtcNow - published < TimeSpan.FromSeconds(30), "The classic queue held the message back.");
        // The one thing an AMQP 0.9.1 reader sees that the AMQP 0.9.1 publisher does not send.
        Assert.True(got.BasicProperties.Headers?.ContainsKey("x-opt-delivery-time"), "The delivery time is not among the headers.");
    }

    [Fact]
    public async Task DeliveryDelayForType_IsAskedOncePerTypeId()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var asked = new ConcurrentQueue<int>();
        options.DeliveryDelayForType = typeId =>
        {
            asked.Enqueue(typeId);
            return null;
        };
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);

        for (var i = 0; i < 3; i++) AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message(typeId: 7)));
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message(typeId: 8)));

        Assert.Equal([7, 8], asked);
    }

    [Fact]
    public async Task DeliveryDelayForType_Negative_ThrowsWhenTheTypeIsFirstPublished_AndSendsNothing()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        options.DeliveryDelayForType = _ => TimeSpan.FromSeconds(-1);
        var sends = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (link, message) =>
        {
            Interlocked.Increment(ref sends);
            return link.PublishAsync(message);
        });

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await publisher.PublishAsync(Message()));

        Assert.Equal(0, sends);
    }

    [Fact]
    public async Task QueueFullRetryDelay_IsTheRetryAfterOfARefusalByAFullQueue()
    {
        await using var broker = await OpenAsync();
        var queue = await broker.DeclareQueueAsync(arguments: FullAtOne());
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = queue, QueueFullRetryDelay = TimeSpan.FromSeconds(30) });

        var refused = await PublishUntilRefusedAsync(publisher);

        Assert.Equal(OutboxPublishResult.Failed($"Queue '{queue}' is full (maxlen).", TimeSpan.FromSeconds(30)), refused);
    }

    [Fact]
    public async Task MaxMessageBytes_RefusesALargerMessageWithoutSendingIt()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        options.MaxMessageBytes = 1024;
        var sends = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (link, message) =>
        {
            Interlocked.Increment(ref sends);
            return link.PublishAsync(message);
        });

        var result = await publisher.PublishAsync(Message(content: new byte[2000]));
        var alone = await publisher.PublishAloneAsync(Message(content: new byte[2000]));

        Assert.Equal(OutboxPublishResult.Rejected("The message has 2000 bytes; MaxMessageBytes is 1024."), result);
        Assert.Equal(result, alone);
        Assert.Equal(0, sends);
        // A message of exactly the limit is sent.
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message(content: new byte[1024])));
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task MaxMessageBytes_AtItsDefault_IsBelowTheBrokersDefaultLimit_AndSendsWhatFits()
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        Assert.Equal(16 * 1024 * 1024 - 64 * 1024, options.MaxMessageBytes);
        await using var _1 = broker;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);

        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message(content: new byte[2000])));

        Assert.Equal(2000, (await broker.GetAsync(queue)).Body.Length);
    }

    [Fact]
    public async Task Create_WithANegativeLimitOrRetryDelay_Throws()
    {
        var (broker, queue, _) = await OpenWithQueueAsync();
        await using var _1 = broker;

        // The options are checked before anything connects: a connect would fail with another exception.
        static Task<Amqp10.IConnection> NeverConnect(CancellationToken _) => Task.FromException<Amqp10.IConnection>(new TimeoutException());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await RabbitMqAmqp10OutboxPublisher.CreateAsync(NeverConnect,
            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = queue, MaxMessageBytes = -1 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await RabbitMqAmqp10OutboxPublisher.CreateAsync(NeverConnect,
            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = queue, QueueFullRetryDelay = TimeSpan.FromSeconds(-1) }));
    }

    /// <summary>
    /// RabbitMQ 4.4 detaches the link of a deleted queue with <c>amqp:resource-deleted</c>, and RabbitMQ.AMQP.Client 1.6.0
    /// goes on reporting the sender open: it refuses each later send itself, with the link's old error. That refusal says
    /// nothing about the message, so nothing may be charged, and the link has to be replaced.
    /// </summary>
    [Fact]
    public async Task Publish_AfterItsQueueWasDeletedAndDeclaredAgain_ChargesNothing_AndWorksAgain()
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));

        await broker.Channel.QueueDeleteAsync(queue);
        var results = new List<OutboxPublishResult>();
        for (var i = 0; i < 6; i++)
        {
            results.Add(await publisher.PublishAsync(Message()));
            await Task.Delay(50);
        }
        await broker.Channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false);
        var last = Message(content: [7]);
        results.AddRange(await PublishUntilPublishedAsync(publisher, () => last, seconds: 10, delayMilliseconds: 50));

        // The publisher has this one target, so while it is missing no message can be sent.
        Assert.All(results, result => AssertStatus(OutboxPublishStatus.Outage, result));
        Assert.Equal(new byte[] { 7 }, (await broker.GetAsync(queue)).Body.ToArray());
    }

    [Fact]
    public async Task RoutingKeyForType_ToAMissingQueue_IsUnavailableForThatType_AndTheOthersArePublished()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var missing = Amqp10TestBroker.NewName();
        options.RoutingKeyForType = typeId => typeId == 2 ? missing : null;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);

        var toTheMissingQueue = await publisher.PublishAsync(Message(typeId: 2));

        // Unavailable is charged when another message of the batch was published, so these rows do not stay at the head
        // of the lane for ever.
        AssertStatus(OutboxPublishStatus.Unavailable, toTheMissingQueue);
        Assert.True(toTheMissingQueue.DestinationMissing);
        Assert.Contains("amqp:not-found", toTheMissingQueue.Error, StringComparison.Ordinal);
        Assert.Contains(missing, toTheMissingQueue.Error, StringComparison.Ordinal);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message(typeId: 1)));
    }

    [Fact]
    public async Task ALinkThatCannotBeOpened_LeavesNoPublisherBehindInTheConnection()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var missing = Amqp10TestBroker.NewName();
        options.RoutingKeyForType = typeId => typeId == 2 ? missing : null;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);
        var before = publisher.Connection.Publishers.Count();

        var atOnce = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => publisher.PublishAsync(Message(typeId: 2)).AsTask()));
        // Past the time a failed open is remembered, so each of these tries again.
        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(RabbitMqAmqp10OutboxPublisher.RetryOpenAfter + TimeSpan.FromMilliseconds(100));
            AssertStatus(OutboxPublishStatus.Unavailable, await publisher.PublishAsync(Message(typeId: 2)));
        }

        Assert.All(atOnce, result => AssertStatus(OutboxPublishStatus.Unavailable, result));
        // The client registers a publisher before it attaches its link, and keeps it when the attach fails.
        Assert.Equal(before, publisher.Connection.Publishers.Count());
    }

    [Fact]
    public async Task AMessageAlone_ToAMissingTarget_ReplacesNoConnection()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var missing = Amqp10TestBroker.NewName();
        options.RoutingKeyForType = typeId => typeId == 2 ? missing : null;
        var connects = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(ct =>
        {
            Interlocked.Increment(ref connects);
            return broker.ConnectAsync(ct);
        }, options);
        var results = new List<OutboxPublishResult>();

        // At once and past the time a failed open is remembered.
        for (var i = 0; i < 3; i++)
        {
            results.Add(await publisher.PublishAloneAsync(Message(typeId: 2)));
            results.Add(await publisher.PublishAloneAsync(Message(typeId: 2)));
            await Task.Delay(RabbitMqAmqp10OutboxPublisher.RetryOpenAfter + TimeSpan.FromMilliseconds(100));
        }

        Assert.All(results, result => AssertStatus(OutboxPublishStatus.Unavailable, result));
        // The one CreateAsync made.
        Assert.Equal(1, Volatile.Read(ref connects));
    }

    [Fact]
    public async Task ALinkThatCannotBeOpened_IsNotTriedAgainAtOnce_AndOpensOnceItsQueueExists()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var late = Amqp10TestBroker.NewName();
        options.RoutingKeyForType = typeId => typeId == 2 ? late : null;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);
        var failed = await publisher.PublishAsync(Message(typeId: 2));
        AssertStatus(OutboxPublishStatus.Unavailable, failed);

        await broker.Channel.QueueDeclareAsync(late, durable: true, exclusive: false, autoDelete: false);
        var atOnce = await publisher.PublishAsync(Message(typeId: 2));
        await Task.Delay(RabbitMqAmqp10OutboxPublisher.RetryOpenAfter + TimeSpan.FromMilliseconds(100));
        var later = await publisher.PublishAsync(Message(typeId: 2));

        // The failure is remembered for a moment, so a batch of such rows costs one attempt and not one per row.
        Assert.Equal(failed, atOnce);
        AssertStatus(OutboxPublishStatus.Published, later);
    }

    /// <summary>
    /// The limit is where the publisher stops handing sends over, not a cap: sends that are already with the client when it
    /// is reached stay there. This pins what the README says a broker alarm can hold.
    /// </summary>
    [Fact]
    public async Task SendsThatPassTheDeadlineTogether_AllStayWithTheClient_AndFurtherPublishesAreAnOutage()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var held = new ConcurrentQueue<TaskCompletionSource<Amqp10.PublishResult>>();
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (_, _) =>
        {
            var send = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            held.Enqueue(send);
            return send.Task;
        });
        try
        {
            using var deadline = new CancellationTokenSource();
            var wave = Enumerable.Range(0, RabbitMqAmqp10OutboxPublisher.MaxAbandonedSends + 16)
                .Select(_ => publisher.PublishAsync(Message(), deadline.Token).AsTask()).ToArray();
            await WaitUntil(() => held.Count == wave.Length, "every send of the wave reaches the client");
            await deadline.CancelAsync();
            foreach (var publish in wave) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish);

            AssertStatus(OutboxPublishStatus.Outage, await publisher.PublishAsync(Message()));
            Assert.Equal(wave.Length, held.Count);
        }
        finally
        {
            foreach (var send in held) send.TrySetResult(Accepted(null!));
        }
    }

    /// <summary>
    /// The client ignores the token and queues a send it has no credit for, without a bound. Under a broker alarm every
    /// attempt of every row would add a copy, all delivered when the alarm ends.
    /// </summary>
    [Fact]
    public async Task SendsAbandonedAtTheDeadline_AreBounded_AndFurtherPublishesAreAnOutageUntilTheirOutcomesArrive()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var held = new ConcurrentQueue<TaskCompletionSource<Amqp10.PublishResult>>();
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (_, _) =>
        {
            var send = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            held.Enqueue(send);
            return send.Task;
        });
        try
        {
            using var deadline = new CancellationTokenSource();
            var abandoned = Enumerable.Range(0, RabbitMqAmqp10OutboxPublisher.MaxAbandonedSends)
                .Select(_ => publisher.PublishAsync(Message(), deadline.Token).AsTask()).ToArray();
            await WaitUntil(() => held.Count == abandoned.Length, "every send reaches the client");
            await deadline.CancelAsync();
            foreach (var publish in abandoned) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish);

            var stalled = await publisher.PublishAsync(Message());
            var stalledAlone = await publisher.PublishAloneAsync(Message());

            AssertStatus(OutboxPublishStatus.Outage, stalled);
            AssertStatus(OutboxPublishStatus.Outage, stalledAlone);
            // Neither was handed to the client.
            Assert.Equal(abandoned.Length, held.Count);

            // One outcome arrives: there is room for one send again.
            Assert.True(held.TryDequeue(out var first));
            first.SetResult(Accepted(null!));
            // The room is counted when the outcome's continuation has run; until then a publish is still refused.
            var next = publisher.PublishAsync(Message()).AsTask();
            var patience = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (next.IsCompleted)
            {
                AssertStatus(OutboxPublishStatus.Outage, await next);
                Assert.True(DateTime.UtcNow < patience, "No send was let through after an outcome arrived.");
                await Task.Delay(10);
                next = publisher.PublishAsync(Message()).AsTask();
            }
            await WaitUntil(() => held.Count == abandoned.Length, "the next send reaches the client");
            held.Last().SetResult(Accepted(null!));
            AssertStatus(OutboxPublishStatus.Published, await next);
        }
        finally
        {
            foreach (var send in held) send.TrySetResult(Accepted(null!));
        }
    }

    /// <summary>
    /// A send whose connection dropped can end after the client has already recovered the connection. Its sender was
    /// closed for the connection loss, not as a dead link, so the send is an outage and is never charged.
    /// </summary>
    [Fact]
    public async Task ASendInFlightWhenTheConnectionDrops_IsAnOutage_AlsoWhenItEndsAfterTheRecovery()
    {
        var (broker, _, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        var held = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.ConnectAsync, options, (_, _) => held.Task);
        var connection = publisher.Connection;
        var publish = publisher.PublishAsync(Message()).AsTask();

        Assert.Equal(0, (await fixture.ExecAsync("rabbitmqctl", "close_all_connections", "test")).ExitCode);
        await WaitUntil(() => connection.State == Amqp10.State.Reconnecting, "the connection is seen closed");
        await WaitUntil(() => connection.State == Amqp10.State.Open, "the connection is recovered");
        held.SetException(new InvalidOperationException("The link is closed."));

        AssertStatus(OutboxPublishStatus.Outage, await publish);
    }

    /// <summary>
    /// A sender that is not open under an open connection is dead: one the client was left reattaching, for one, when it was
    /// opened just as the connection dropped. The next send opens a new link instead of meeting an outage for good.
    /// </summary>
    [Fact]
    public async Task ASenderNotOpenUnderAnOpenConnection_IsReplacedByTheNextSend()
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);
        await publisher.Connection.Publishers.Single().CloseAsync();

        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message(content: [7])));

        Assert.Equal(Amqp10.State.Open, publisher.Connection.State);
        Assert.Equal(new byte[] { 7 }, (await broker.GetAsync(queue)).Body.ToArray());
    }

    /// <summary>
    /// The publisher closes its senders when the connection goes down, so the client has none of them to reattach when it
    /// recovers the connection (and none to leave reconnecting for good when a reattach fails). The next send opens a link.
    /// </summary>
    [Fact]
    public async Task AfterAConnectionRecovery_TheClientReattachesNoSender_AndTheNextSendOpensOne()
    {
        var (broker, queue, options) = await OpenWithQueueAsync();
        await using var _1 = broker;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, options);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
        await broker.GetAsync(queue);
        var connection = publisher.Connection;
        Assert.Single(connection.Publishers);

        Assert.Equal(0, (await fixture.ExecAsync("rabbitmqctl", "close_all_connections", "test")).ExitCode);
        await WaitUntil(() => connection.State == Amqp10.State.Reconnecting, "the connection is seen closed");
        await WaitUntil(() => connection.State == Amqp10.State.Open, "the connection is recovered");
        await WaitUntil(() => !connection.Publishers.Any(), "no sender is left in the connection");

        Assert.Equal(0, publisher.LinkCount);
        // The 0.9.1 connection of the test was closed too.
        await using var amqp091 = await fixture.ConnectAmqp091Async();
        await using var channel = await amqp091.CreateChannelAsync();
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message(content: [9])));
        Assert.Equal(1, publisher.LinkCount);
        Assert.Same(connection, publisher.Connection);
        Assert.Equal(new byte[] { 9 }, (await RabbitMqPublisherFixture.GetAsync(channel, queue, Amqp10TestBroker.Patience)).Body.ToArray());
    }

    /// <summary>Asserts the status, and shows the whole result (the error text too) when it differs.</summary>
    private static void AssertStatus(OutboxPublishStatus expected, OutboxPublishResult actual) =>
        Assert.True(expected == actual.Status, $"Expected {expected}, got {actual}");

    internal static Amqp10.PublishResult Accepted(Amqp10.IMessage message) =>
        new(message, new Amqp10.PublishOutcome(Amqp10.OutcomeState.Accepted, null));
}

/// <summary>The AMQP 1.0 publisher under a real dispatcher and a real store.</summary>
public sealed class RabbitMqAmqp10DispatchTests(TestDbInDockerFixture database, RabbitMqPublisherFixture broker)
    : TestDbTestBase(database), IClassFixture<RabbitMqPublisherFixture>
{
    // What this suite passes to the shared seeding and dispatcher: ids a millisecond apart, a minute to publish a batch.
    private static readonly TimeSpan IdSpacing = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Dispatches until a round acquires nothing, at most <paramref name="rounds"/> times.</summary>
    private static async Task<List<OutboxDispatchResult>> DispatchAllAsync(OutboxDispatcher dispatcher, int rounds)
    {
        var results = new List<OutboxDispatchResult>();
        for (var i = 0; i < rounds; i++)
        {
            var result = await dispatcher.DispatchAsync();
            if (result.Acquired == 0) break;
            results.Add(result);
        }
        return results;
    }

    [Fact]
    public async Task Dispatch_ThroughTheAmqp10Publisher_CompletesEveryRow_WithItsOwnBytes()
    {
        const int Rows = 300;
        await using var session = await Amqp10TestBroker.OpenAsync(broker.ConnectionString);
        var queue = await session.DeclareQueueAsync();
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(session.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = queue });
        var contents = Enumerable.Range(0, Rows).Select(_ =>
        {
            var content = new byte[Random.Shared.Next(1024, 64 * 1024 + 1)];
            Random.Shared.NextBytes(content);
            return content;
        }).ToArray();
        var ids = await SeedAsync(IdSpacing, contents);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };

        var results = await DispatchAllAsync(Dispatcher(store, publisher, PublishTimeout), rounds: 10);

        Assert.Equal(Rows, results.Sum(result => result.Acknowledged));
        Assert.Equal(0, results.Sum(result => result.Retried + result.Released));
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.Equal(Rows, await db.OutboxMessages.CountAsync(message => message.ProcessedOnUtc != null && message.RetryCount == 0));
        var expected = ids.Zip(contents).ToDictionary(row => row.First.ToString("D"), row => row.Second);
        for (var i = 0; i < Rows; i++)
        {
            var got = await session.GetAsync(queue);
            Assert.True(expected.Remove(got.BasicProperties.MessageId!, out var content), "A message arrived twice, or is not a row.");
            Assert.True(got.Body.Span.SequenceEqual(content), $"The body of {got.BasicProperties.MessageId} is not its row's content.");
        }
        Assert.Empty(expected);
        Assert.Null(await session.Channel.BasicGetAsync(queue, autoAck: true));
    }

    /// <summary>Twenty rows, the eighth above the broker's size limit: nineteen are completed and that one is a dead letter after its first attempt.</summary>
    [Fact]
    public async Task Dispatch_WithOneOversizedRow_DeadLettersItAtOnce_AndCompletesTheRest()
    {
        const int Rows = 20, Oversized = 7;
        await using var session = await Amqp10TestBroker.OpenAsync(broker.ConnectionString);
        var queue = await session.DeclareQueueAsync();
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(session.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = queue });
        var ids = await SeedAsync(IdSpacing, Enumerable.Range(0, Rows)
            .Select(i => i == Oversized ? new byte[RabbitMqPublisherFixture.OversizedBytes] : new[] { (byte)i }).ToArray());
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };

        var results = await DispatchAllAsync(Dispatcher(store, publisher, PublishTimeout), rounds: 5);

        Assert.True(results.Sum(result => result.Acknowledged) == Rows - 1, "Dispatched: " + string.Join("; ", results));
        var dead = Assert.Single(await store.GetDeadLettersAsync(10));
        Assert.Equal(ids[Oversized], dead.Id);
        // Dead-lettered by its first attempt: the row's count as it was read, and nothing waits for a retry.
        Assert.Equal(1, dead.RetryCount);
        // The default MaxMessageBytes refuses the row before it is sent.
        Assert.Contains($"MaxMessageBytes is {RabbitMqAmqp10OutboxPublisherOptions.DefaultMaxMessageBytes}.", dead.Error, StringComparison.Ordinal);
        await using (var db = TestDbContextFactory.CreateDbContext())
            Assert.Equal(Rows - 1, await db.OutboxMessages.CountAsync(message => message.ProcessedOnUtc != null && message.RetryCount == 0));
        for (var i = 0; i < Rows - 1; i++) await session.GetAsync(queue);
        Assert.Null(await session.Channel.BasicGetAsync(queue, autoAck: true));
        // Nothing reached the broker that could close a link.
        Assert.Equal(1, publisher.LinkCount);
    }

    /// <summary>
    /// The same rows with no local limit: the row reaches the broker, which ends the session over it each time. The
    /// publisher replaces the connection, the row is dead-lettered when it is sent alone, and the others are completed.
    /// </summary>
    [Fact]
    public Task Dispatch_WithOneOversizedRowAndNoLocalLimit_DeadLettersIt_AndCompletesTheRest() => DispatchWithNoLocalLimitAsync(7);

    /// <summary>
    /// Two such rows: a round can then begin with a session the other one ended. Before the change the publisher could not
    /// replace it in time for the rows sent alone, and every round ended in an outage.
    /// </summary>
    [Fact]
    public Task Dispatch_WithTwoOversizedRowsAndNoLocalLimit_DeadLettersBoth_AndCompletesTheRest() => DispatchWithNoLocalLimitAsync(7, 13);

    /// <summary>Twenty rows, those at <paramref name="oversized"/> above the broker's size limit, and no <c>MaxMessageBytes</c>.</summary>
    private async Task DispatchWithNoLocalLimitAsync(params int[] oversized)
    {
        const int Rows = 20;
        await using var session = await Amqp10TestBroker.OpenAsync(broker.ConnectionString);
        var queue = await session.DeclareQueueAsync();
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(session.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = queue, MaxMessageBytes = null });
        var ids = await SeedAsync(IdSpacing, Enumerable.Range(0, Rows)
            .Select(i => oversized.Contains(i) ? new byte[RabbitMqPublisherFixture.OversizedBytes] : new[] { (byte)i }).ToArray());
        var small = Rows - oversized.Length;
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
        var dispatcher = Dispatcher(store, publisher, PublishTimeout);

        // An outage leaves rows for a later round, which comes once a replacement is allowed again.
        var results = new List<OutboxDispatchResult>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (results.Sum(result => result.Acknowledged) < small && DateTime.UtcNow < deadline)
        {
            results.AddRange(await DispatchAllAsync(dispatcher, rounds: 5));
            await Task.Delay(RabbitMqAmqp10OutboxPublisher.RetryOpenAfter);
        }

        Assert.True(results.Sum(result => result.Acknowledged) == small, "Dispatched: " + string.Join("; ", results));
        var dead = await store.GetDeadLettersAsync(10);
        Assert.Equal(oversized.Select(i => ids[i]).Order(), dead.Select(letter => letter.Id).Order());
        Assert.All(dead, letter => Assert.Contains("message-size-exceeded", letter.Error, StringComparison.Ordinal));
        // No retry is spent on a row that was only caught in the interruption.
        await using (var db = TestDbContextFactory.CreateDbContext())
            Assert.Equal(small, await db.OutboxMessages.CountAsync(message => message.ProcessedOnUtc != null && message.RetryCount == 0));
        await AssertEachRowArrivedAsync(session, queue, ids.Where((_, i) => !oversized.Contains(i)));
    }

    /// <summary>
    /// Every row of <paramref name="rows"/> arrived at least once and nothing else did. A row the broker had queued but not
    /// yet confirmed when it ended the session is sent again, so it may arrive twice: delivery is at least once.
    /// </summary>
    private static async Task AssertEachRowArrivedAsync(Amqp10TestBroker session, string queue, IEnumerable<Guid> rows)
    {
        var expected = rows.Select(id => id.ToString("D")).ToHashSet();
        var missing = expected.ToHashSet();
        while (missing.Count > 0)
        {
            var id = (await session.GetAsync(queue)).BasicProperties.MessageId!;
            Assert.True(expected.Contains(id), $"{id} is not one of the rows.");
            missing.Remove(id);
        }
        while (await session.Channel.BasicGetAsync(queue, autoAck: true) is { } again)
            Assert.True(expected.Contains(again.BasicProperties.MessageId!), $"{again.BasicProperties.MessageId} is not one of the rows.");
    }

    [Fact]
    public async Task Dispatch_WithNoBindingAtAll_ChargesEveryRow_AndDoesNotPause()
    {
        const int Rows = 20;
        await using var session = await Amqp10TestBroker.OpenAsync(broker.ConnectionString);
        var exchange = await session.DeclareExchangeAsync();
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(session.Settings,
            new RabbitMqAmqp10OutboxPublisherOptions { Exchange = exchange, RoutingKey = "bound-to-nothing" });
        await SeedAsync(IdSpacing, Enumerable.Range(0, Rows).Select(i => new[] { (byte)i }).ToArray());
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };

        var result = await Dispatcher(store, publisher, PublishTimeout).DispatchAsync();

        // The broker released each message, so each is the message's own failure and is charged (W7). With the one retry
        // interval of this dispatcher that charge is the last one, so each row is a dead letter.
        Assert.False(result.PublisherUnavailable, result.ToString());
        Assert.Equal(0, result.Acknowledged);
        Assert.Equal(Rows, result.Retried);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.ToListAsync();
        Assert.Equal(Rows, rows.Count);
        Assert.All(rows, m => Assert.True(m.RetryCount == 1 && m.ProcessedOnUtc == null && m.FailedPermanentlyOnUtc != null
            && m.Error!.Contains("released", StringComparison.Ordinal),
            $"retries={m.RetryCount} processed={m.ProcessedOnUtc} failed={m.FailedPermanentlyOnUtc} error={m.Error}"));
    }
}
