using System.Reflection;
using Princz.Outbox.Transport.RabbitMqAmqp10;
using Xunit;
using static Princz.Outbox.Test.TestUtils.Polling;
using Amqp10 = RabbitMQ.AMQP.Client;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// How the AMQP 1.0 publisher keeps a message published alone apart from every other send, over a fake connection whose
/// links are always open and a send the test settles. <see cref="RabbitMqAmqp10OutboxPublisherTests"/> covers the same
/// paths against a real broker.
/// </summary>
public sealed class RabbitMqAmqp10SendGateTests
{
    // The content's first byte marks a message published alone, for the fake send.
    private const byte AloneMark = 0xA1;

    private static OutboxStoredMessage Message(bool alone = false) =>
        new(Guid.NewGuid(), 1, new[] { alone ? AloneMark : (byte)0 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

    private static bool IsAlone(Amqp10.IMessage message) => message.Body() is byte[] { Length: > 0 } body && body[0] == AloneMark;

    private static Amqp10.PublishResult Accepted(Amqp10.IMessage message) => RabbitMqAmqp10OutboxPublisherTests.Accepted(message);

    private static void AssertStatus(OutboxPublishStatus expected, OutboxPublishResult actual) =>
        Assert.True(expected == actual.Status, $"Expected {expected}, got {actual}");

    private static ValueTask<RabbitMqAmqp10OutboxPublisher> CreateAsync(FakeConnection connection,
        Func<Amqp10.IPublisher, Amqp10.IMessage, Task<Amqp10.PublishResult>> send,
        RabbitMqAmqp10OutboxPublisherOptions? options = null) =>
        RabbitMqAmqp10OutboxPublisher.CreateAsync(_ => Task.FromResult(connection.Proxy),
            options ?? new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = "queue" }, send);

    /// <summary>A send of each kind, settled by the test, in the order the publisher handed them to the client.</summary>
    private sealed class HeldSends
    {
        private readonly List<(bool Alone, TaskCompletionSource<Amqp10.PublishResult> Outcome)> _sends = [];

        internal Task<Amqp10.PublishResult> Send(Amqp10.IPublisher _, Amqp10.IMessage message)
        {
            var outcome = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sends) _sends.Add((IsAlone(message), outcome));
            return outcome.Task;
        }

        internal int Count
        {
            get { lock (_sends) return _sends.Count; }
        }

        internal bool[] Kinds
        {
            get { lock (_sends) return _sends.Select(send => send.Alone).ToArray(); }
        }

        internal void Accept(int index)
        {
            TaskCompletionSource<Amqp10.PublishResult> outcome;
            lock (_sends) outcome = _sends[index].Outcome;
            outcome.SetResult(Accepted(null!));
        }

        internal void AcceptAll()
        {
            lock (_sends)
            {
                foreach (var (_, outcome) in _sends) outcome.TrySetResult(Accepted(null!));
            }
        }
    }

    [Fact]
    public async Task APublishAlone_WaitsForAnotherPublishAlone()
    {
        var connection = new FakeConnection();
        var sends = new HeldSends();
        await using var publisher = await CreateAsync(connection, sends.Send);
        try
        {
            var first = publisher.PublishAloneAsync(Message(alone: true)).AsTask();
            await WaitUntil(() => sends.Count == 1, "the first message alone reaches the client");
            var second = publisher.PublishAloneAsync(Message(alone: true)).AsTask();
            var held = publisher.PublishAsync(Message()).AsTask();
            await Task.Delay(100);
            Assert.Equal(1, sends.Count);

            sends.Accept(0);
            AssertStatus(OutboxPublishStatus.Published, await first);
            // The second one alone and the held-back send may go in either order, but never together.
            await WaitUntil(() => sends.Count == 2, "the next send goes out once the first message alone is done");
            await Task.Delay(100);
            Assert.Equal(2, sends.Count);
            sends.Accept(1);
            await WaitUntil(() => sends.Count == 3, "the last send goes out");
            Assert.Equal(2, sends.Kinds.Count(alone => alone));
            sends.Accept(2);
            AssertStatus(OutboxPublishStatus.Published, await second);
            AssertStatus(OutboxPublishStatus.Published, await held);
        }
        finally { sends.AcceptAll(); }
    }

    [Fact]
    public async Task ASendHeldBackByAPublishAlone_UntilTheDeadline_IsNotSent_AndLaterSendsStillGoOut()
    {
        var connection = new FakeConnection();
        var sends = new HeldSends();
        await using var publisher = await CreateAsync(connection, sends.Send);
        try
        {
            var alone = publisher.PublishAloneAsync(Message(alone: true)).AsTask();
            await WaitUntil(() => sends.Count == 1, "the message alone reaches the client");
            using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
                Assert.Equal(OutboxPublishResult.NotSent, await publisher.PublishAsync(Message(), deadline.Token));
            Assert.Equal(1, sends.Count);

            sends.Accept(0);
            AssertStatus(OutboxPublishStatus.Published, await alone);
            // The send that gave up left nothing counted: the next one alone does not wait for it.
            var next = publisher.PublishAloneAsync(Message(alone: true)).AsTask();
            await WaitUntil(() => sends.Count == 2, "the next message alone goes out");
            sends.Accept(1);
            AssertStatus(OutboxPublishStatus.Published, await next);
        }
        finally { sends.AcceptAll(); }
    }

    [Fact]
    public async Task APublishAloneThatWaitsForAnother_UntilTheDeadline_IsNotSent_AndTheOtherIsNotDisturbed()
    {
        var connection = new FakeConnection();
        var sends = new HeldSends();
        await using var publisher = await CreateAsync(connection, sends.Send);
        try
        {
            var first = publisher.PublishAloneAsync(Message(alone: true)).AsTask();
            await WaitUntil(() => sends.Count == 1, "the first message alone reaches the client");
            using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
                Assert.Equal(OutboxPublishResult.NotSent, await publisher.PublishAloneAsync(Message(alone: true), deadline.Token));
            // Still held: the one that gave up did not end the first one's isolation.
            var held = publisher.PublishAsync(Message()).AsTask();
            await Task.Delay(100);
            Assert.Equal(1, sends.Count);

            sends.Accept(0);
            AssertStatus(OutboxPublishStatus.Published, await first);
            await WaitUntil(() => sends.Count == 2, "the held-back send goes out");
            sends.Accept(1);
            AssertStatus(OutboxPublishStatus.Published, await held);
        }
        finally { sends.AcceptAll(); }
    }

    [Fact]
    public async Task APublishAloneThatWaitsForTheSendsInFlight_UntilTheDeadline_HoldsNothingBackAfterwards()
    {
        var connection = new FakeConnection();
        var sends = new HeldSends();
        await using var publisher = await CreateAsync(connection, sends.Send);
        try
        {
            var inFlight = publisher.PublishAsync(Message()).AsTask();
            await WaitUntil(() => sends.Count == 1, "the send reaches the client");
            using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
                Assert.Equal(OutboxPublishResult.NotSent, await publisher.PublishAloneAsync(Message(alone: true), deadline.Token));

            // Not held back by the message alone that gave up, nor by the send still in flight.
            var next = publisher.PublishAsync(Message()).AsTask();
            await WaitUntil(() => sends.Count == 2, "the next send goes out at once");
            sends.AcceptAll();
            AssertStatus(OutboxPublishStatus.Published, await inFlight);
            AssertStatus(OutboxPublishStatus.Published, await next);
        }
        finally { sends.AcceptAll(); }
    }

    /// <summary>
    /// Each way out of a publish alone once it was sent or failed (an outcome, a send that throws, a delay that throws, the
    /// deadline after the send) ends its isolation, so the next send goes out at once.
    /// </summary>
    [Fact]
    public async Task EveryExitOfAPublishAlone_EndsTheIsolation()
    {
        var connection = new FakeConnection();
        var mode = 0;
        var held = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var publisher = await CreateAsync(connection, (_, message) => Volatile.Read(ref mode) switch
        {
            1 => throw new InvalidOperationException("simulated"),
            2 => held.Task,
            _ => Task.FromResult(Accepted(message)),
        }, new RabbitMqAmqp10OutboxPublisherOptions
        {
            RoutingKey = "queue",
            DeliveryDelayForType = typeId => typeId == 3 ? TimeSpan.FromSeconds(-1) : null,
        });
        try
        {
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAloneAsync(Message(alone: true)));
            AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message(), patience.Token));
            Volatile.Write(ref mode, 1);
            Assert.NotEqual(OutboxPublishStatus.Published, (await publisher.PublishAloneAsync(Message(alone: true))).Status);
            Volatile.Write(ref mode, 0);
            AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message(), patience.Token));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await publisher.PublishAloneAsync(
                new OutboxStoredMessage(Guid.NewGuid(), 3, new[] { AloneMark }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)));
            AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message(), patience.Token));
            Volatile.Write(ref mode, 2);
            using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAloneAsync(Message(alone: true), deadline.Token));
            Volatile.Write(ref mode, 0);
            AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message(), patience.Token));
            AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAloneAsync(Message(alone: true), patience.Token));
        }
        finally { held.TrySetResult(Accepted(null!)); }
    }

    /// <summary>
    /// Disposal waits for the message alone in flight and closes nothing before it has its outcome; the send held back
    /// behind it and a second message alone are disposed and never sent.
    /// </summary>
    [Fact]
    public async Task Dispose_DuringAPublishAlone_WaitsForIt_AndWhatItHeldBackIsDisposed()
    {
        var connection = new FakeConnection();
        var sends = new HeldSends();
        var publisher = await CreateAsync(connection, sends.Send);
        try
        {
            var alone = publisher.PublishAloneAsync(Message(alone: true)).AsTask();
            await WaitUntil(() => sends.Count == 1, "the message alone reaches the client");
            var held = publisher.PublishAsync(Message()).AsTask();
            var nextAlone = publisher.PublishAloneAsync(Message(alone: true)).AsTask();

            var disposing = publisher.DisposeAsync().AsTask();
            await Task.Delay(100);
            Assert.False(disposing.IsCompleted);
            Assert.Equal(0, connection.LinksClosed);

            sends.Accept(0);
            AssertStatus(OutboxPublishStatus.Published, await alone);
            await disposing.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(OutboxPublishResult.Outage("The publisher is disposed."), await held.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(OutboxPublishResult.Outage("The publisher is disposed."), await nextAlone.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(1, sends.Count);
            Assert.Equal(1, connection.LinksClosed);
        }
        finally
        {
            sends.AcceptAll();
            await publisher.DisposeAsync();
        }
    }

    [Fact]
    public async Task Dispose_WhileAPublishAloneWaitsForTheSendsInFlight_WaitsForThem_AndTheMessageAloneIsNotSent()
    {
        var connection = new FakeConnection();
        var sends = new HeldSends();
        var publisher = await CreateAsync(connection, sends.Send);
        try
        {
            var inFlight = publisher.PublishAsync(Message()).AsTask();
            await WaitUntil(() => sends.Count == 1, "the send reaches the client");
            var alone = publisher.PublishAloneAsync(Message(alone: true)).AsTask();

            var disposing = publisher.DisposeAsync().AsTask();
            await Task.Delay(100);
            Assert.False(disposing.IsCompleted);
            Assert.False(alone.IsCompleted);
            Assert.Equal(0, connection.LinksClosed);

            sends.Accept(0);
            AssertStatus(OutboxPublishStatus.Published, await inFlight);
            await disposing.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(OutboxPublishResult.Outage("The publisher is disposed."), await alone.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(1, sends.Count);
        }
        finally
        {
            sends.AcceptAll();
            await publisher.DisposeAsync();
        }
    }

    /// <summary>
    /// Sends from several threads against messages alone and then disposal: no other send is in flight while a message
    /// alone is, disposal waits for every send it did not refuse, and nothing is sent after it.
    /// </summary>
    [Fact]
    public async Task ConcurrentSends_AgainstPublishAloneAndDisposal_NeverOverlapAMessageAlone()
    {
        var connection = new FakeConnection();
        var inFlight = 0;
        var sent = 0;
        var overlaps = 0;
        var publisher = await CreateAsync(connection, async (_, message) =>
        {
            var alone = IsAlone(message);
            var others = Interlocked.Increment(ref inFlight) - 1;
            Interlocked.Increment(ref sent);
            if (alone && others != 0) Interlocked.Increment(ref overlaps);
            await Task.Yield();
            if (alone && Volatile.Read(ref inFlight) != 1) Interlocked.Increment(ref overlaps);
            Interlocked.Decrement(ref inFlight);
            return Accepted(message);
        });
        using var stop = new CancellationTokenSource();
        var outcomes = new System.Collections.Concurrent.ConcurrentBag<OutboxPublishResult>();
        var senders = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var result = await publisher.PublishAsync(Message());
                outcomes.Add(result);
                if (result.Status != OutboxPublishStatus.Published) return;
            }
        })).ToArray();
        var alones = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 50; i++)
                AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAloneAsync(Message(alone: true)).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        })).ToArray();

        await Task.WhenAll(alones).WaitAsync(TimeSpan.FromSeconds(60));
        await publisher.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        var afterDispose = Volatile.Read(ref sent);
        Assert.Equal(0, Volatile.Read(ref inFlight));
        await stop.CancelAsync();
        await Task.WhenAll(senders).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, Volatile.Read(ref overlaps));
        Assert.Equal(afterDispose, Volatile.Read(ref sent));
        Assert.All(outcomes, result => Assert.True(result.Status == OutboxPublishStatus.Published
            || result == OutboxPublishResult.Outage("The publisher is disposed."), result.ToString()));
        Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAsync(Message())).Status);
    }

    /// <summary>
    /// A queue that never answers stops its own link at <see cref="RabbitMqAmqp10OutboxPublisher.MaxAbandonedSends"/>. With
    /// several destinations that is not an outage: an outage would stop the dispatcher for every destination, while the
    /// other links still work.
    /// </summary>
    [Fact]
    public async Task ALinkWithTheMostAbandonedSends_WhenThereAreSeveralDestinations_IsUnavailable_AndTheOthersStillPublish()
    {
        const int SickType = 1;
        const int HealthyType = 2;
        const byte SickMark = 0x51;
        var connection = new FakeConnection();
        var held = new System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource<Amqp10.PublishResult>>();
        await using var publisher = await CreateAsync(connection, (_, message) =>
        {
            if (message.Body() is not (byte[] and [SickMark])) return Task.FromResult(Accepted(message));
            var send = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            held.Enqueue(send);
            return send.Task;
        }, new RabbitMqAmqp10OutboxPublisherOptions
        {
            RoutingKey = "queue",
            RoutingKeyForType = typeId => typeId == SickType ? "sick" : "healthy",
        });
        OutboxStoredMessage Sick() => new(Guid.NewGuid(), SickType, new[] { SickMark }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);
        OutboxStoredMessage Healthy() => new(Guid.NewGuid(), HealthyType, new byte[] { 0 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);
        try
        {
            using var deadline = new CancellationTokenSource();
            var abandoned = Enumerable.Range(0, RabbitMqAmqp10OutboxPublisher.MaxAbandonedSends)
                .Select(_ => publisher.PublishAsync(Sick(), deadline.Token).AsTask()).ToArray();
            await WaitUntil(() => held.Count == abandoned.Length, "every send to the queue that hangs reaches the client");
            await deadline.CancelAsync();
            foreach (var publish in abandoned) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish);

            var stalled = await publisher.PublishAsync(Sick());
            var stalledAlone = await publisher.PublishAloneAsync(Sick());
            var healthy = await publisher.PublishAsync(Healthy());

            AssertStatus(OutboxPublishStatus.Unavailable, stalled);
            Assert.Contains($"has not answered {RabbitMqAmqp10OutboxPublisher.MaxAbandonedSends} sends", stalled.Error, StringComparison.Ordinal);
            AssertStatus(OutboxPublishStatus.Unavailable, stalledAlone);
            AssertStatus(OutboxPublishStatus.Published, healthy);
            // Neither stalled publish was handed to the client.
            Assert.Equal(abandoned.Length, held.Count);
        }
        finally
        {
            foreach (var send in held) send.TrySetResult(Accepted(null!));
        }
    }

    /// <summary>
    /// A replacement closes the old connection, and the client releases what its links still hold before the connection
    /// reports closed. Those sends met the replacement, not a missing destination, so they are an outage.
    /// </summary>
    [Fact]
    public async Task ASendInFlight_ThatIsReleasedWhileAReplacementClosesTheConnection_IsAnOutage()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        var connections = new Queue<FakeConnection>([first, second]);
        var held = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            _ => Task.FromResult(connections.Dequeue().Proxy), new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = "queue" },
            (_, message) => Interlocked.Increment(ref calls) == 1 ? held.Task : Task.FromResult(Accepted(message)));
        var publish = publisher.PublishAsync(Message()).AsTask();
        await WaitUntil(() => Volatile.Read(ref calls) == 1, "the send reaches the client");
        // The release reaches the send while the old connection still reports open, as in the client.
        var classifiedWhileOpen = false;
        ((LifeCycleProxy)(object)first.Proxy).Closed = () =>
        {
            held.SetResult(new Amqp10.PublishResult(null!, new Amqp10.PublishOutcome(Amqp10.OutcomeState.Released, null)));
            classifiedWhileOpen = SpinWait.SpinUntil(() => publish.IsCompleted, TimeSpan.FromSeconds(10));
        };

        await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, default);

        Assert.True(classifiedWhileOpen, "The send did not end while the connection was closing.");
        Assert.Same(second.Proxy, publisher.Connection);
        AssertStatus(OutboxPublishStatus.Outage, await publish);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
    }

    /// <summary>
    /// An open that finishes on a connection a replacement is closing gives a sender of that connection, which the
    /// replacement never saw. Nothing is sent on it: the publish is an outage, and the stale link leaves the link slot
    /// without a close of its own, as the connection's close ends it.
    /// </summary>
    [Fact]
    public async Task ALinkOpenThatFinishesWhileAReplacementClosesTheConnection_SendsNothingAndIsAnOutage()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        var connections = new Queue<FakeConnection>([first, second]);
        var sends = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            _ => Task.FromResult(connections.Dequeue().Proxy),
            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = "queue", RoutingKeyForType = _ => "other" },
            (_, message) =>
            {
                Interlocked.Increment(ref sends);
                return Task.FromResult(Accepted(message));
            });
        var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.BeforeBuild = async () =>
        {
            building.TrySetResult();
            await proceed.Task;
        };
        var publish = publisher.PublishAsync(Message()).AsTask();
        await building.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var endedWhileClosing = false;
        ((LifeCycleProxy)(object)first.Proxy).Closed = () =>
        {
            // The replacement has listed the links; the open finishes while the old connection still reports open.
            proceed.TrySetResult();
            endedWhileClosing = SpinWait.SpinUntil(() => publish.IsCompleted, TimeSpan.FromSeconds(10));
        };

        await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, default);

        Assert.True(endedWhileClosing, "The publish did not end while the connection was closing.");
        AssertStatus(OutboxPublishStatus.Outage, await publish);
        Assert.Equal(0, Volatile.Read(ref sends));
        // Out of the link, and left to the connection's close: a close of ours could overlap it.
        Assert.Equal(0, publisher.LinkCount);
        Assert.Equal(0, first.LinksClosed);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
        Assert.Equal(1, Volatile.Read(ref sends));
    }

    /// <summary>An open that finishes on a connection already replaced is made again on the new connection.</summary>
    [Fact]
    public async Task ALinkOpenThatFinishesAfterAReplacement_IsMadeAgainOnTheNewConnection()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        var connections = new Queue<FakeConnection>([first, second]);
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            _ => Task.FromResult(connections.Dequeue().Proxy),
            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = "queue", RoutingKeyForType = _ => "other" },
            (_, message) => Task.FromResult(Accepted(message)));
        var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.BeforeBuild = async () =>
        {
            building.TrySetResult();
            await proceed.Task;
        };
        var publish = publisher.PublishAsync(Message()).AsTask();
        await building.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, default);
        proceed.SetResult();

        AssertStatus(OutboxPublishStatus.Published, await publish.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, first.LinksClosed);
        // Only the reopened link: the replacement cleared the default one.
        Assert.Equal(1, publisher.LinkCount);
    }

    /// <summary>
    /// A replacement that could not connect leaves the old connection current and retired. The client may recover it by
    /// itself, its close cut short, and it reports open again. Nothing is opened on it: until
    /// <see cref="RabbitMqAmqp10OutboxPublisher.RetryOpenAfter"/> has passed a publish is an outage, and then the next
    /// open replaces it and publishing works again.
    /// </summary>
    [Fact]
    public async Task ARetiredConnectionThatReportsOpenAgain_IsReplacedByTheNextOpen()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        var connects = 0;
        var sends = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            _ => Interlocked.Increment(ref connects) switch
            {
                1 => Task.FromResult(first.Proxy),
                2 => Task.FromException<Amqp10.IConnection>(new TimeoutException("No broker.")),
                _ => Task.FromResult(second.Proxy),
            },
            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = "queue" },
            (_, message) =>
            {
                Interlocked.Increment(ref sends);
                return Task.FromResult(Accepted(message));
            });
        var builds = 0;
        first.BeforeBuild = () =>
        {
            Interlocked.Increment(ref builds);
            return Task.CompletedTask;
        };

        await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, default);
        Assert.Same(first.Proxy, publisher.Connection);
        ((LifeCycleProxy)(object)first.Proxy).Recover(announce: false);

        AssertStatus(OutboxPublishStatus.Outage, await publisher.PublishAsync(Message()));
        Assert.Equal(0, Volatile.Read(ref builds));
        await Task.Delay(RabbitMqAmqp10OutboxPublisher.RetryOpenAfter + TimeSpan.FromMilliseconds(100));
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));

        Assert.Same(second.Proxy, publisher.Connection);
        Assert.Equal(0, Volatile.Read(ref builds));
        Assert.Equal(1, Volatile.Read(ref sends));
    }

    /// <summary>
    /// A connection the publisher replaced that the client then recovers by itself is held by nothing else, so it is closed
    /// once more as soon as it reports open.
    /// </summary>
    [Fact]
    public async Task AReplacedConnectionThatTheClientRecovers_IsClosedAgain()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        var connections = new Queue<FakeConnection>([first, second]);
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            _ => Task.FromResult(connections.Dequeue().Proxy), new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = "queue" },
            (_, message) => Task.FromResult(Accepted(message)));
        await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, default);
        var old = (LifeCycleProxy)(object)first.Proxy;
        Assert.Equal(1, old.Closes);

        old.Recover(announce: true);

        await WaitUntil(() => old.Closes == 2, "the recovered connection is closed again");
        Assert.Equal(Amqp10.State.Closed, first.Proxy.State);
        Assert.Same(second.Proxy, publisher.Connection);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
    }

    /// <summary>
    /// The client holds its close for as long as it recovers a connection, which a silent broker can make endless. A
    /// replacement does not wait for that: it connects at once, and the old connection is closed when it reports open.
    /// </summary>
    [Fact]
    public async Task AReplacementOfAConnectionTheClientIsRecovering_DoesNotWaitForItsClose()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        var connections = new Queue<FakeConnection>([first, second]);
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            _ => Task.FromResult(connections.Dequeue().Proxy), new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = "queue" },
            (_, message) => Task.FromResult(Accepted(message)));
        var old = (LifeCycleProxy)(object)first.Proxy;
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.Closing = closing.Task;
        old.Recovering = true;

        try
        {
            await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, default).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { closing.SetResult(); }

        Assert.Same(second.Proxy, publisher.Connection);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
        Assert.Equal(0, old.Closes);
        old.Recover(announce: true);
        await WaitUntil(() => old.Closes == 1, "the recovered connection is closed");
    }

    /// <summary>
    /// A close that does not end keeps the publish that asked for the replacement no longer than its deadline, and a later
    /// open replaces the connection.
    /// </summary>
    [Fact]
    public async Task AReplacementWhoseCloseDoesNotEnd_StopsAtTheDeadline_AndALaterOneConnects()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        var connections = new Queue<FakeConnection>([first, second]);
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            _ => Task.FromResult(connections.Dequeue().Proxy), new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = "queue" },
            (_, message) => Task.FromResult(Accepted(message)));
        var old = (LifeCycleProxy)(object)first.Proxy;
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.Closing = closing.Task;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        try
        {
            await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, deadline.Token).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(first.Proxy, publisher.Connection);
        }
        finally { closing.SetResult(); }
        await Task.Delay(RabbitMqAmqp10OutboxPublisher.RetryOpenAfter + TimeSpan.FromMilliseconds(100));
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
        Assert.Same(second.Proxy, publisher.Connection);
    }

    /// <summary>
    /// One close per connection: while the first one still runs, a later replacement connects at once. It does not start
    /// another close and wait for that one until its own deadline.
    /// </summary>
    [Fact]
    public async Task AReplacementBesideACloseThatStillRuns_ConnectsWithoutWaitingForIt()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        var connections = new Queue<FakeConnection>([first, second]);
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            _ => Task.FromResult(connections.Dequeue().Proxy), new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = "queue" },
            (_, message) => Task.FromResult(Accepted(message)));
        var old = (LifeCycleProxy)(object)first.Proxy;
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.Closing = closing.Task;
        try
        {
            using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
                await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, deadline.Token);
            Assert.Same(first.Proxy, publisher.Connection);
            await Task.Delay(RabbitMqAmqp10OutboxPublisher.RetryOpenAfter + TimeSpan.FromMilliseconds(100));

            using var later = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message(), later.Token));

            Assert.Same(second.Proxy, publisher.Connection);
            Assert.Equal(1, old.Closes);
        }
        finally { closing.SetResult(); }
    }

    /// <summary>
    /// An open that fails because a replacement closed its connection says nothing about the new connection: it is made
    /// again there, and its failure does not hold the link back.
    /// </summary>
    [Fact]
    public async Task ALinkOpenThatFailsAfterAReplacement_IsMadeAgainOnTheNewConnection()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        var connections = new Queue<FakeConnection>([first, second]);
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            _ => Task.FromResult(connections.Dequeue().Proxy),
            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = "queue", RoutingKeyForType = _ => "other" },
            (_, message) => Task.FromResult(Accepted(message)));
        var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.BeforeBuild = async () =>
        {
            building.TrySetResult();
            await proceed.Task;
            throw new InvalidOperationException("The connection is closed.");
        };
        var publish = publisher.PublishAsync(Message()).AsTask();
        await building.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, default);
        proceed.SetResult();

        AssertStatus(OutboxPublishStatus.Published, await publish.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>The broker accepted a message while a replacement was closing its connection: it is published.</summary>
    [Fact]
    public async Task ASendInFlight_ThatIsAcceptedWhileAReplacementClosesTheConnection_IsPublished()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        var connections = new Queue<FakeConnection>([first, second]);
        var held = new TaskCompletionSource<Amqp10.PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
            _ => Task.FromResult(connections.Dequeue().Proxy), new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = "queue" },
            (_, message) => Interlocked.Increment(ref calls) == 1 ? held.Task : Task.FromResult(Accepted(message)));
        var publish = publisher.PublishAsync(Message()).AsTask();
        await WaitUntil(() => Volatile.Read(ref calls) == 1, "the send reaches the client");
        ((LifeCycleProxy)(object)first.Proxy).Closed = () =>
        {
            held.SetResult(Accepted(null!));
            SpinWait.SpinUntil(() => publish.IsCompleted, TimeSpan.FromSeconds(10));
        };

        await publisher.ReplaceConnectionAsync(publisher.Connection, alone: false, default);

        AssertStatus(OutboxPublishStatus.Published, await publish);
    }

    /// <summary>A connection that is always open and opens a link that is always open for every publisher asked for.</summary>
    private sealed class FakeConnection
    {
        private int _linksClosed;

        internal FakeConnection()
        {
            Proxy = DispatchProxy.Create<Amqp10.IConnection, LifeCycleProxy>();
            ((LifeCycleProxy)(object)Proxy).Handle = (name, _) => name switch
            {
                nameof(Amqp10.IConnection.PublisherBuilder) => NewBuilder(),
                "get_" + nameof(Amqp10.IConnection.Publishers) => Array.Empty<Amqp10.IPublisher>(),
                _ => throw new NotSupportedException(name),
            };
        }

        internal Amqp10.IConnection Proxy { get; }

        internal int LinksClosed => Volatile.Read(ref _linksClosed);

        // Awaited by every open before it gives its link, when set.
        internal Func<Task>? BeforeBuild;

        private Amqp10.IPublisherBuilder NewBuilder()
        {
            var builder = DispatchProxy.Create<Amqp10.IPublisherBuilder, LifeCycleProxy>();
            ((LifeCycleProxy)(object)builder).Handle = (name, _) => name switch
            {
                nameof(Amqp10.IPublisherBuilder.BuildAsync) => BuildAsync(),
                // Queue, Exchange, Key: the address is not looked at.
                _ => builder,
            };
            return builder;
        }

        private async Task<Amqp10.IPublisher> BuildAsync()
        {
            if (BeforeBuild is { } before) await before();
            return NewLink();
        }

        private Amqp10.IPublisher NewLink()
        {
            var link = DispatchProxy.Create<Amqp10.IPublisher, LifeCycleProxy>();
            ((LifeCycleProxy)(object)link).Closed = () => Interlocked.Increment(ref _linksClosed);
            return link;
        }
    }

    /// <summary>Open until closed; state changes are kept to raise; anything else goes to <see cref="Handle"/>.</summary>
    public class LifeCycleProxy : DispatchProxy
    {
        internal Func<string, object?[]?, object?> Handle = (name, _) => throw new NotSupportedException(name);
        internal Action? Closed;
        // What a close returns, for one that does not end.
        internal Task Closing = Task.CompletedTask;
        // The client is recovering the connection, until Recover.
        internal volatile bool Recovering;
        private volatile bool _closed;
        private readonly System.Threading.Lock _events = new();
        private Delegate? _stateChanged;
        private int _closes;

        internal int Closes => Volatile.Read(ref _closes);

        /// <summary>Open again, as the client recovers a connection whose close was cut short; announced or not.</summary>
        internal void Recover(bool announce)
        {
            _closed = false;
            Recovering = false;
            if (announce) Volatile.Read(ref _stateChanged)?.DynamicInvoke(this, Amqp10.State.Reconnecting, Amqp10.State.Open, null);
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var name = method!.Name;
            if (name == "get_" + nameof(Amqp10.ILifeCycle.State)) return Recovering ? Amqp10.State.Reconnecting : _closed ? Amqp10.State.Closed : Amqp10.State.Open;
            if (name == nameof(Amqp10.ILifeCycle.CloseAsync))
            {
                Interlocked.Increment(ref _closes);
                if (!_closed) Closed?.Invoke();
                _closed = true;
                return Closing;
            }
            if (name == "add_" + nameof(Amqp10.ILifeCycle.ChangeState))
            {
                lock (_events) _stateChanged = Delegate.Combine(_stateChanged, (Delegate)args![0]!);
                return null;
            }
            if (name == "remove_" + nameof(Amqp10.ILifeCycle.ChangeState))
            {
                lock (_events) _stateChanged = Delegate.Remove(_stateChanged, (Delegate)args![0]!);
                return null;
            }
            if (name.StartsWith("add_", StringComparison.Ordinal) || name.StartsWith("remove_", StringComparison.Ordinal)) return null;
            return Handle(name, args);
        }
    }
}
