using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Threading;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="RabbitMqReceiver"/> on a real quorum queue of RabbitMQ 4.4: what the broker counts and keeps, beside the rows that are
/// committed. The rules for a group without a broker are in <see cref="GroupProcessorTests"/>.
/// </summary>
public sealed partial class RabbitMqReceiverTests(TestDbInDockerFixture fixture, RabbitMqPublisherFixture broker, ITestOutputHelper output)
    : TestDbTestBase(fixture), IClassFixture<RabbitMqPublisherFixture>, IAsyncLifetime
{
    public sealed record Job(int Number);

    public sealed record JobDone(Guid Message, int Number);

    private const int ConsumerId = 7_912;
    private const int JobDoneTypeId = 9876;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly JsonTypeInfo<Job> Json = (JsonTypeInfo<Job>)JsonSerializerOptions.Default.GetTypeInfo(typeof(Job));

    private readonly string _name = "receiver.job." + Guid.NewGuid().ToString("N");
    private readonly ConcurrentQueue<int> _calls = new();
    private IConnection _connection = null!;
    private IChannel _channel = null!;

    // Short delays; the numbers of the design are the defaults of the record.
    private RabbitMqQueue Queue => new(_name) { RetryMinimum = TimeSpan.FromMilliseconds(100), RetryMaximum = TimeSpan.FromMilliseconds(300) };

    public async Task InitializeAsync()
    {
        MessageTypeHelper.Add(JobDoneTypeId, typeof(JobDone));
        await ExecuteAsync("CREATE TABLE IF NOT EXISTS receiver_effects (message_id uuid NOT NULL, number int NOT NULL)");
        _connection = await broker.ConnectAmqp091Async();
        _channel = await _connection.CreateChannelAsync();
    }

    public async Task DisposeAsync()
    {
        if (_channel.IsOpen)
        {
            await _channel.QueueDeleteAsync(Queue.Name);
            await _channel.QueueDeleteAsync(Queue.DeadLetterName);
            await _channel.ExchangeDeleteAsync(_name);
            await _channel.ExchangeDeleteAsync(_name + ".v2");
        }
        await _connection.DisposeAsync();
    }

    private static ValueTask Record(Job job, MessageContext context)
    {
        context.Execute($"INSERT INTO receiver_effects VALUES ({context.MessageId}, {job.Number})");
        context.Publish(new JobDone(context.MessageId, job.Number));
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Messages_AreCommittedAndAcknowledged_EachOnce()
    {
        await using var source = Source();
        await using var receiver = Receiver(source, (job, context, _) => Record(job, context));
        await receiver.StartAsync(default);
        var ids = await PublishAsync(Enumerable.Range(0, 500));

        await CommittedAsync(ids);
        await receiver.StopAsync(default);

        await AssertStoredOnceAsync(ids);
        Assert.Equal(500, _calls.Count);
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    // A reject counts and is delayed longer each time; at the limit the library ends the message. The neighbours commit once.
    [Fact]
    public async Task MessageThatAlwaysFails_IsCounted_Delayed_AndADeadLetterAtTheLimit()
    {
        await using var source = Source();
        var attempts = new ConcurrentQueue<long>();
        await using var receiver = Receiver(source, (job, context, _) =>
        {
            if (job.Number != 3) return Record(job, context);
            attempts.Enqueue(Environment.TickCount64);
            throw new InvalidOperationException("It always fails.");
        });
        await receiver.StartAsync(default);
        var ids = await PublishAsync(Enumerable.Range(0, 8));

        var dead = await GetAsync(Queue.DeadLetterName);
        await CommittedAsync([.. ids.Where((_, i) => i != 3)]);
        await receiver.StopAsync(default);

        Assert.Equal(ids[3].ToString(), dead.BasicProperties.MessageId);
        Assert.Equal(_name, dead.BasicProperties.Type);
        Assert.Equal("rejected", ReasonOf(dead));
        Assert.Equal(Queue.DeliveryLimit + 1, attempts.Count);
        var times = attempts.ToArray();
        var gaps = times.Zip(times.Skip(1), (a, b) => b - a).ToArray();
        output.WriteLine("Between the attempts: " + string.Join(", ", gaps) + " ms");
        Assert.All(gaps, gap => Assert.InRange(gap, 90, 5_000));
        await AssertStoredOnceAsync([.. ids.Where((_, i) => i != 3)]);
        Assert.Empty(await RowsAsync("SELECT number::text FROM receiver_effects WHERE message_id = ANY($1)", [ids[3]]));
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    // The database cannot take the group more often than the delivery limit allows. The broker counts none of it.
    [Fact]
    public async Task GroupThatIsReturned_IsNotCounted_AndCommitsWhenItCan()
    {
        await using var source = Source();
        Guid[] ids;
        await using (var receiver = Receiver(source, (job, context, _) => Record(job, context), schema: "nowhere"))
        {
            await receiver.StartAsync(default);
            ids = await PublishAsync([0, 1, 2]);
            await Polling.WaitUntil(() => _calls.Count >= 3 * (Queue.DeliveryLimit + 3));
            await receiver.StopAsync(default);
        }

        await AssertQueuesAsync(waiting: 3, dead: 0);
        // A get without an acknowledgement, given back uncounted: the header is what the broker has counted so far.
        var peek = await GetAsync(Queue.Name, autoAck: false);
        Assert.Equal(0, DeliveryCount(peek));
        Assert.True(Convert.ToInt64(peek.BasicProperties.Headers!["x-acquired-count"]) > Queue.DeliveryLimit);
        await _channel.BasicNackAsync(peek.DeliveryTag, multiple: false, requeue: true);

        await using var healthy = Receiver(source, (job, context, _) => Record(job, context));
        await healthy.StartAsync(default);
        await CommittedAsync(ids);
        await healthy.StopAsync(default);
        await AssertStoredOnceAsync(ids);
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    [Fact]
    public async Task UnreadableMessages_AreDeadLettersAtOnce_AndAnUnknownNameWithoutAnAgeIsCounted()
    {
        await using var source = Source();
        await using var receiver = Receiver(source, (job, context, _) => Record(job, context));
        await receiver.StartAsync(default);
        await PublishRawAsync("no guid", _name, "{\"Number\":1}"u8.ToArray());
        await PublishRawAsync(null, _name, "{\"Number\":2}"u8.ToArray());
        await PublishRawAsync(Guid.Empty.ToString(), _name, "{\"Number\":3}"u8.ToArray());
        await PublishRawAsync(Guid.NewGuid().ToString(), _name, "{\"Number\":"u8.ToArray());
        for (var i = 0; i < 4; i++) Assert.Equal("rejected", ReasonOf(await GetAsync(Queue.DeadLetterName)));

        // The time of a random id says nothing, no instance can know a message without a name, and the third is too old.
        await PublishRawAsync("ffffffff-ffff-4fff-bfff-ffffffffffff", "receiver.unknown", "{}"u8.ToArray());
        await PublishRawAsync(OutboxMessageIds.New().ToString(), null, "{}"u8.ToArray());
        await PublishRawAsync(OutboxMessageIds.New(DateTimeOffset.UtcNow.AddHours(-25)).ToString(), "receiver.unknown", "{}"u8.ToArray());
        for (var i = 0; i < 3; i++) Assert.Equal("delivery_limit", ReasonOf(await GetAsync(Queue.DeadLetterName)));
        var ids = await PublishAsync([4]);
        await CommittedAsync(ids);
        await receiver.StopAsync(default);
        await AssertStoredOnceAsync(ids);
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    // Another instance may know the name. The delay of the broker limits the repeats, and the log must not grow with them.
    [Fact]
    public async Task UnknownName_GoesBackUncounted_UntilItsMessageIsTooOld()
    {
        await using var source = Source();
        var clock = new MovedClock();
        var log = new ListLogger();
        await using var receiver = Receiver(source, (job, context, _) => Record(job, context), logger: log, time: clock);
        await receiver.StartAsync(default);
        await PublishRawAsync(OutboxMessageIds.New().ToString(), "receiver.unknown", "{}"u8.ToArray());
        await Polling.WaitUntil(() => receiver.ReturnedUnknown > 2 * Queue.DeliveryLimit);
        await AssertQueuesAsync(waiting: 1, dead: 0);
        Assert.Single(log.Lines, line => line.Contains("receiver.unknown", StringComparison.Ordinal));

        clock.Ahead = TimeSpan.FromDays(1);
        Assert.Equal("delivery_limit", ReasonOf(await GetAsync(Queue.DeadLetterName)));
        await receiver.StopAsync(default);
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    // Three old instances for each new one: with the attempts counted, about one in six of the new messages became a dead letter.
    [Fact]
    public async Task OldAndNewInstancesOnOneQueue_LoseNoMessageThatOnlyTheNewOneKnows()
    {
        await using var source = Source();
        var added = _name + ".v2";
        await using var first = Receiver(source, (job, context, _) => Record(job, context), workers: 2, group: 1);
        await using var second = Receiver(source, (job, context, _) => Record(job, context), workers: 2, group: 1);
        await using var third = Receiver(source, (job, context, _) => Record(job, context), workers: 2, group: 1);
        RabbitMqReceiver[] old = [first, second, third];
        foreach (var receiver in old) await receiver.StartAsync(default);
        var before = await PublishAsync(Enumerable.Range(0, 50));
        await using var next = Receiver(source, (job, context, _) => Record(job, context), workers: 2, group: 1, names: [_name, added]);
        // Its declaration adds a binding to the queue that the old ones receive from.
        await next.StartAsync(default);
        var sessions = old.Select(receiver => receiver.Session).ToArray();
        var known = await PublishAsync(Enumerable.Range(50, 50));
        var unknown = await PublishAsync(Enumerable.Range(100, 300), added);

        await CommittedAsync([.. before, .. known, .. unknown]);
        Assert.Equal(sessions, old.Select(receiver => receiver.Session));
        Assert.True(old.Sum(receiver => receiver.ReturnedUnknown) > 0);
        foreach (var receiver in old) await receiver.StopAsync(default);
        await next.StopAsync(default);
        await AssertStoredOnceAsync([.. before, .. known, .. unknown]);
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    // The deployment stops at the new instance, and the queue stays as the old one needs it, also when that one has to connect again.
    [Fact]
    public async Task NewInstanceWithOtherQueueArguments_FailsItsStart_AndTheOldOneGoesOn()
    {
        await using var source = Source();
        await using var old = Receiver(source, (job, context, _) => Record(job, context));
        await old.StartAsync(default);
        var session = old.Session!;
        await using var next = Receiver(source, (job, context, _) => Record(job, context), queue: Queue with { DeliveryLimit = 9 });
        await Assert.ThrowsAsync<OperationInterruptedException>(() => next.StartAsync(default));
        var ids = await PublishAsync([0, 1]);
        await CommittedAsync(ids);
        Assert.Same(session, old.Session);
        // Also acknowledged: else the broker delivers again after a delay, maybe when the receiver has stopped.
        await AssertQueuesAsync(waiting: 0, dead: 0);

        await session.Channel.BasicAckAsync(999, multiple: false);
        await Polling.WaitUntil(() => old.Session is { } again && !ReferenceEquals(again, session));
        var later = await PublishAsync([2]);
        await CommittedAsync(later);
        await old.StopAsync(default);
        await AssertStoredOnceAsync([.. ids, .. later]);
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    private sealed class MovedClock : TimeProvider
    {
        private long _ahead;

        public TimeSpan Ahead { set => Volatile.Write(ref _ahead, value.Ticks); }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Volatile.Read(ref _ahead));
    }

    private sealed class ListLogger : ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception));
    }

    // Closing with messages in the buffer would count an attempt for each of them at every stop.
    [Fact]
    public async Task MoreCleanStopsThanTheLimit_CountNothing_AndRepeatNothing()
    {
        await using var source = Source();
        await DeclareAsync();
        var ids = await PublishAsync(Enumerable.Range(0, 400));
        var stops = Queue.DeliveryLimit + 3;
        var returned = 0;
        for (var stop = 0; stop < stops; stop++)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var receiver = Receiver(source, async (job, context, ct) =>
            {
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
                await Record(job, context);
            }, workers: 2, group: 1);
            var before = _calls.Count;
            await receiver.StartAsync(default);
            var session = receiver.Session!;
            // Two run and two wait for a worker.
            await Polling.WaitUntil(() => _calls.Count == before + 2 && session.OutstandingCount == 4);
            var stopping = receiver.StopAsync(default);
            // Time for the cancel. The queue counts the consumer until its last message is settled, so nothing tells this from outside.
            await Task.Delay(200);
            gate.SetResult();
            await stopping;
            Assert.Null(session.LostBecause);
            returned += session.OutstandingCount;
        }
        Assert.InRange(returned, stops, 2 * stops);
        await AssertQueuesAsync(waiting: 400 - _calls.Count, dead: 0);
        var left = new List<BasicGetResult>();
        while (left.Count < 400 - _calls.Count) left.Add(await GetAsync(Queue.Name, autoAck: false));
        Assert.All(left, message => Assert.Equal(0, DeliveryCount(message)));
        await _channel.BasicNackAsync(left[^1].DeliveryTag, multiple: true, requeue: true);

        await using var last = Receiver(source, (job, context, _) => Record(job, context));
        await last.StartAsync(default);
        await CommittedAsync(ids);
        await last.StopAsync(default);
        await AssertStoredOnceAsync(ids);
        Assert.Equal(400, _calls.Count);
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    // The stop does not wait for ever. What is not committed goes back, uncounted, also when the handler ignores its token.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopWhoseTimeIsOver_ReturnsTheRunningMessage_Uncounted(bool listens)
    {
        await using var source = Source();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var receiver = Receiver(source, async (job, context, ct) =>
        {
            await Record(job, context);
            await release.Task.WaitAsync(listens ? ct : default);
        }, abortWait: TimeSpan.FromMilliseconds(200));
        await receiver.StartAsync(default);
        var ids = await PublishAsync([0]);
        await Polling.WaitUntil(() => !_calls.IsEmpty);

        await receiver.StopAsync(new CancellationToken(canceled: true)).WaitAsync(Patience);

        var peek = await GetAsync(Queue.Name, autoAck: false);
        Assert.Equal((ids[0].ToString(), 0L), (peek.BasicProperties.MessageId, DeliveryCount(peek)));
        // The handler that ignored its token ends now, and what it recorded must not be sent.
        release.SetResult();
        await Task.Delay(300);
        Assert.Empty(await MarkersAsync(ids));
    }

    // Three ways not to return: until the token is canceled, for ever, and for ever on the thread of the worker.
    [Theory]
    [InlineData("listens")]
    [InlineData("ignores")]
    [InlineData("blocks")]
    public async Task HandlerThatDoesNotReturn_EndsAsADeadLetter_AndItsNeighboursAreDoneOnce(string how)
    {
        await using var source = Source();
        using var release = new ManualResetEventSlim();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        await using var receiver = Receiver(source, async (job, context, ct) =>
        {
            await Record(job, context);
            if (job.Number != 3) return;
            Interlocked.Increment(ref attempts);
            if (how == "listens") await Task.Delay(Timeout.Infinite, ct);
            else if (how == "ignores") await released.Task;
            else release.Wait(CancellationToken.None);
        }, workers: 2, group: 8, abortWait: TimeSpan.FromMilliseconds(200), timeout: TimeSpan.FromMilliseconds(300));
        try
        {
            await DeclareAsync();
            var ids = await PublishAsync(Enumerable.Range(0, 8));
            await receiver.StartAsync(default);

            var dead = await GetAsync(Queue.DeadLetterName);
            Assert.Equal((ids[3].ToString(), "rejected"), (dead.BasicProperties.MessageId, ReasonOf(dead)));
            Assert.Equal(Queue.DeliveryLimit + 1, Volatile.Read(ref attempts));
            Guid[] others = [.. ids.Where((_, i) => i != 3)];
            await CommittedAsync(others);

            // More than one worker could do alone in groups that are all full.
            var more = await PublishAsync(Enumerable.Range(10, 40));
            await CommittedAsync(more);
            await receiver.StopAsync(default).WaitAsync(Patience);
            await AssertStoredOnceAsync([.. others, .. more]);
            release.Set();
            released.SetResult();
            // The handlers that were left behind end now, and what they recorded must not be sent.
            await Task.Delay(300);
            Assert.Empty(await MarkersAsync([ids[3]]));
            await AssertQueuesAsync(waiting: 0, dead: 0);
        }
        finally
        {
            release.Set();
            released.TrySetResult();
        }
    }

    [Fact]
    public async Task HandlerThatIsLeftBehind_CountsItsMessage_AndNotTheNeighbour()
    {
        await using var source = Source();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new ListLogger();
        // Long enough to stop before they come again.
        var queue = Queue with { RetryMinimum = TimeSpan.FromSeconds(5), RetryMaximum = TimeSpan.FromSeconds(5) };
        await queue.DeclareAsync(_channel, [_name], default);
        var bodies = new CountingArrayPool();
        await using var receiver = Receiver(source, async (job, context, _) =>
        {
            await Record(job, context);
            // A worker takes what is there, so the two wait for it together.
            if (job.Number == 9) await Polling.WaitUntil(() => bodies.Held == 3);
            if (job.Number == 1) await release.Task;
        }, workers: 1, group: 2, prefetch: 3, abortWait: TimeSpan.FromMilliseconds(200), timeout: TimeSpan.FromSeconds(3), logger: log, queue: queue, bodies: bodies);
        try
        {
            await PublishAsync([9]);
            await receiver.StartAsync(default);
            await Polling.WaitUntil(() => !_calls.IsEmpty);
            var ids = await PublishAsync([0, 1]);
            await Polling.WaitUntil(() => log.Lines.Any(line => line.Contains("left behind", StringComparison.Ordinal)));
            // Waits for the settlement, and not for the handler.
            await receiver.StopAsync(default).WaitAsync(Patience);
            // Only the message that the handler still has.
            Assert.Equal(1, bodies.Held);

            var counts = new Dictionary<string, long>();
            while (counts.Count < 2)
            {
                var message = await GetAsync(queue.Name);
                counts[message.BasicProperties.MessageId!] = DeliveryCount(message);
            }
            Assert.Equal((0L, 1L), (counts[ids[0].ToString()], counts[ids[1].ToString()]));

            release.SetResult();
            await Polling.WaitUntil(() => bodies.Held == 0);
            Assert.Empty(await MarkersAsync(ids));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    // Each keeps memory and perhaps a thread. Another instance gets the messages, and this one goes on when enough of them have ended.
    [Fact]
    public async Task TooManyHandlersLeftBehind_StopTheReceiver_UntilTheyEnd()
    {
        await using var source = Source();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = Queue with { DeliveryLimit = 100 };
        await queue.DeclareAsync(_channel, [_name], default);
        await using var receiver = Receiver(source, async (job, context, _) =>
        {
            if (job.Number < 0) await release.Task;
            await Record(job, context);
        }, workers: 4, group: 1, abortWait: TimeSpan.FromMilliseconds(100), timeout: TimeSpan.FromMilliseconds(200), queue: queue);
        try
        {
            await receiver.StartAsync(default);
            var ids = await PublishAsync(Enumerable.Range(1, 20).Select(number => -number));
            await Polling.WaitUntil(() => receiver.State == RabbitMqReceiverState.Stuck);
            // The rest is with the broker, for others.
            var calls = -1;
            await Polling.WaitUntil(() => receiver.Session is null && calls == (calls = _calls.Count));
            await Task.Delay(1_000);
            Assert.InRange(_calls.Count, RabbitMqReceiver.MostLeftBehind, RabbitMqReceiver.MostLeftBehind + 4);
            Assert.Equal(RabbitMqReceiverState.Stuck, receiver.State);
            var other = await GetAsync(queue.Name, autoAck: false);
            await _channel.BasicNackAsync(other.DeliveryTag, multiple: false, requeue: true);

            release.SetResult();
            await CommittedAsync(ids);
            Assert.Equal(RabbitMqReceiverState.Receiving, receiver.State);
            await receiver.StopAsync(default).WaitAsync(Patience);
            await AssertStoredOnceAsync(ids);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task StopWhileTheReceiverIsStuck_Ends()
    {
        await using var source = Source();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var receiver = Receiver(source, (_, _, _) => new(release.Task), workers: 4, group: 1,
            abortWait: TimeSpan.FromMilliseconds(100), timeout: TimeSpan.FromMilliseconds(200));
        try
        {
            await receiver.StartAsync(default);
            await PublishAsync(Enumerable.Range(0, 20));
            await Polling.WaitUntil(() => receiver.State == RabbitMqReceiverState.Stuck);
            await receiver.StopAsync(default).WaitAsync(Patience);
            Assert.Equal(RabbitMqReceiverState.Stopped, receiver.State);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    // The channel dies while two messages run. Tag 1 of the new channel is another message, which an acknowledgement of the old tag 1 would lose.
    [Fact]
    public async Task ChannelReplacedWhileAMessageRuns_ItsOldTagSettlesNothingOnTheNewChannel()
    {
        await using var source = Source();
        var gates = Enumerable.Range(0, 2).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        await using var receiver = Receiver(source, async (job, context, ct) =>
        {
            // Only its first run waits.
            if (_calls.Count(number => number == job.Number) == 1) await gates[job.Number].Task.WaitAsync(ct);
            await Record(job, context);
        }, workers: 2, group: 1);
        await receiver.StartAsync(default);
        var first = (await PublishAsync([0]))[0];
        await Polling.WaitUntil(() => _calls.Count == 1);
        var old = receiver.Session!;
        // The broker keeps the first message away for its delay, so the second one gets the first tag.
        await old.Channel.BasicAckAsync(999, multiple: false);
        await Polling.WaitUntil(() => receiver.Session is { } session && !ReferenceEquals(session, old));
        var second = (await PublishAsync([1]))[0];
        await Polling.WaitUntil(() => _calls.Contains(1));

        gates[0].SetResult();
        await CommittedAsync([first]);
        // Its delivery on the new channel finds the marker.
        await Polling.WaitUntil(() => _calls.Count(number => number == 0) == 2 && receiver.Session!.OutstandingCount == 1);
        await receiver.StopAsync(new CancellationToken(canceled: true));

        await AssertStoredOnceAsync([first]);
        Assert.Empty(await RowsAsync("SELECT number::text FROM receiver_effects WHERE message_id = ANY($1)", [second]));
        await AssertQueuesAsync(waiting: 1, dead: 0);
        Assert.Equal(second.ToString(), (await GetAsync(Queue.Name)).BasicProperties.MessageId);
    }

    // One acknowledgement can cover all lower tags, but not that of a message that still runs.
    [Fact]
    public async Task LaterMessagesAcknowledgedFirst_LeaveTheRunningOneWithTheBroker()
    {
        await using var source = Source();
        await using var receiver = Receiver(source, async (job, context, ct) =>
        {
            // Not forever: a failed assertion stops the receiver without canceling its handlers.
            if (job.Number == 0) await Task.Delay(TimeSpan.FromSeconds(20), ct);
            await Record(job, context);
        }, workers: 2, group: 1);
        await receiver.StartAsync(default);
        var running = await PublishAsync([0]);
        var later = await PublishAsync(Enumerable.Range(1, 20));
        await CommittedAsync(later);
        await Polling.WaitUntil(() => receiver.Session!.OutstandingCount == 1);
        var session = receiver.Session;
        await AssertQueuesAsync(waiting: 1, dead: 0);
        await receiver.StopAsync(new CancellationToken(canceled: true));

        Assert.Null(session!.LostBecause);
        await AssertStoredOnceAsync(later);
        await AssertQueuesAsync(waiting: 1, dead: 0);
        Assert.Equal(running[0].ToString(), (await GetAsync(Queue.Name)).BasicProperties.MessageId);
    }

    // The commit is seen while the acknowledgement stands still in the proxy, and then the connection is cut.
    [Fact]
    public async Task ConnectionLostBetweenCommitAndAcknowledgement_RepeatsTheDelivery_AndNoEffect()
    {
        var uri = new Uri(broker.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
        await using var source = Source();
        var pause = true;
        await using var receiver = Receiver(source, (job, context, _) =>
        {
            if (Volatile.Read(ref pause)) proxy.PauseAtOnce();
            return Record(job, context);
        }, port: proxy.Port);
        await receiver.StartAsync(default);
        var ids = await PublishAsync([0, 1, 2, 3]);
        await CommittedAsync(ids);
        var calls = _calls.Count;
        Volatile.Write(ref pause, false);
        proxy.Cut();
        proxy.Resume();

        await Polling.WaitUntil(() => _calls.Count >= calls + 4);
        await Polling.WaitUntil(() => receiver.Session is { OutstandingCount: 0 });
        await receiver.StopAsync(default);
        await AssertStoredOnceAsync(ids);
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    [Fact]
    public async Task ConsumerCancelledByTheBroker_StartsAgain_WithItsQueue()
    {
        await using var source = Source();
        await using var receiver = Receiver(source, (job, context, _) => Record(job, context));
        await receiver.StartAsync(default);
        await CommittedAsync(await PublishAsync([0]));
        var old = receiver.Session;

        await _channel.QueueDeleteAsync(Queue.Name);
        await Polling.WaitUntil(() => receiver.Session is { } session && !ReferenceEquals(session, old));

        var ids = await PublishAsync([1, 2]);
        await CommittedAsync(ids);
        await receiver.StopAsync(default);
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    // Each lost connection counts an attempt for every message without an answer, so the limit is high here.
    [Fact]
    public async Task ConnectionLostAgainAndAgain_WhileAllWorkersRun_KeepsTheBodiesOfOnePrefetch()
    {
        const int Workers = 2, Prefetch = 4;
        var uri = new Uri(broker.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
        await using var source = Source();
        var bodies = new CountingArrayPool();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var receiver = Receiver(source, async (job, context, ct) =>
        {
            await gate.Task.WaitAsync(Patience * 2, ct);
            await Record(job, context);
        }, Workers, group: 1, port: proxy.Port, queue: Queue with { DeliveryLimit = 50 }, bodies: bodies);
        await receiver.StartAsync(default);
        var ids = await PublishAsync(Enumerable.Range(0, 6));
        await Polling.WaitUntil(() => _calls.Count == Workers && receiver.Session!.OutstandingCount == Prefetch);

        var held = new List<int>();
        for (var loss = 0; loss < 10; loss++)
        {
            var old = receiver.Session;
            proxy.Cut();
            await Polling.WaitUntil(() => receiver.Session is { OutstandingCount: Prefetch } session && !ReferenceEquals(session, old));
            held.Add(bodies.Held);
        }
        output.WriteLine("Arrays held after each loss: " + string.Join(' ', held));
        Assert.All(held, count => Assert.Equal(Workers + Prefetch, count));

        gate.SetResult();
        await CommittedAsync(ids);
        await AssertQueuesAsync(waiting: 0, dead: 0);
        await receiver.StopAsync(default);
        await AssertStoredOnceAsync(ids);
        Assert.Equal((0, 0), (bodies.Held, bodies.WrongReturns));
    }

    // The broker sends the next message for an answer.
    [Fact]
    public async Task Body_IsGivenBack_BeforeItsMessageHasAnAnswer()
    {
        await using var source = Source();
        var bodies = new CountingArrayPool();
        await using var receiver = Receiver(source, (job, context, _) => Record(job, context), bodies: bodies);
        await receiver.StartAsync(default);
        var open = new ConcurrentQueue<int>();
        bodies.Returning = () => open.Enqueue(receiver.Session!.OutstandingCount);
        await CommittedAsync(await PublishAsync([1]));
        await AssertQueuesAsync(waiting: 0, dead: 0);
        Assert.Equal([1], open);
    }

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(8, 16, 1)]
    [InlineData(2, 4, 5)]
    [InlineData(4, 1, 8)]
    public async Task BodiesInMemory_StayInsideTheirLimit_WhileEverythingIsCommitted(int workers, int group, int most)
    {
        await using var source = Source();
        var bodies = new CountingArrayPool();
        await using var receiver = Receiver(source, (job, context, _) => Record(job, context), workers, group, bodies: bodies, most: most);
        await receiver.StartAsync(default);
        Assert.Equal(most, receiver.Prefetch);
        var session = receiver.Session;
        var ids = await PublishAsync(Enumerable.Range(0, 300));
        await CommittedAsync(ids);
        await AssertQueuesAsync(waiting: 0, dead: 0);
        Assert.Same(session, receiver.Session);
        await receiver.StopAsync(default);
        await AssertStoredOnceAsync(ids);
        output.WriteLine($"{bodies.Most} of {most}");
        Assert.InRange(bodies.Most, 1, most);
        Assert.Equal((0, 0), (bodies.Held, bodies.WrongReturns));
    }

    // The groups of the lost session still hold arrays. The next one gets the rest, and everything when they have ended.
    [Fact]
    public async Task ConnectionLostWhileHandlersRun_ReceivesWithWhatIsFree_AndThenWithAllOfIt()
    {
        const int Workers = 2, Most = 6;
        var uri = new Uri(broker.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
        await using var source = Source();
        var bodies = new CountingArrayPool();
        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously), second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var receiver = Receiver(source, async (job, context, ct) =>
        {
            await (_calls.Count <= Workers ? first : second).Task.WaitAsync(Patience * 2, ct);
            await Record(job, context);
        }, Workers, group: 1, port: proxy.Port, bodies: bodies, prefetch: 10, most: Most);
        await receiver.StartAsync(default);
        var ids = await PublishAsync(Enumerable.Range(0, 20));
        await Polling.WaitUntil(() => _calls.Count == Workers && receiver.Session!.OutstandingCount == Most);
        var old = receiver.Session;
        proxy.Cut();
        await Polling.WaitUntil(() => receiver.Session is { OutstandingCount: Most - Workers } session && !ReferenceEquals(session, old));
        await Task.Delay(300);
        var next = receiver.Session!;
        Assert.Equal((Most - Workers, Most), (next.OutstandingCount, bodies.Held));

        first.SetResult();
        await Polling.WaitUntil(() => _calls.Count == 2 * Workers && next.OutstandingCount == Most);
        Assert.Same(next, receiver.Session);
        Assert.Equal(Most, bodies.Held);

        second.SetResult();
        await CommittedAsync(ids);
        await AssertQueuesAsync(waiting: 0, dead: 0);
        await receiver.StopAsync(default);
        await AssertStoredOnceAsync(ids);
        Assert.Equal((Most, 0, 0), (bodies.Most, bodies.Held, bodies.WrongReturns));
    }

    // Two consumers on the channel, and both must be canceled before the rest goes back.
    [Fact]
    public async Task StopAfterTheSecondConsumer_CountsNothing()
    {
        var uri = new Uri(broker.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
        await using var source = Source();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var receiver = Receiver(source, async (job, context, ct) =>
        {
            await (_calls.Count == 1 ? first.Task : Task.Delay(Timeout.Infinite, ct)).WaitAsync(ct);
            await Record(job, context);
        }, workers: 1, group: 1, port: proxy.Port, prefetch: 4, most: 4);
        await receiver.StartAsync(default);
        await PublishAsync(Enumerable.Range(0, 10));
        await Polling.WaitUntil(() => _calls.Count == 1 && receiver.Session!.OutstandingCount == 4);
        var old = receiver.Session;
        proxy.Cut();
        await Polling.WaitUntil(() => receiver.Session is { OutstandingCount: 3 } session && !ReferenceEquals(session, old));
        first.SetResult();
        await Polling.WaitUntil(() => _calls.Count == 2 && receiver.Session!.OutstandingCount == 4);
        await receiver.StopAsync(new CancellationToken(canceled: true));
        // The first is committed, and its answer was lost with the connection.
        await AssertQueuesAsync(waiting: 10, dead: 0);
        // The lost connection counted once for each of its four, and the stop for none.
        var counted = 0L;
        for (var i = 0; i < 10; i++) counted += DeliveryCount(await GetAsync(Queue.Name));
        Assert.Equal(4, counted);
    }

    // The message has its answer, and the array is still in use. The broker does not know that and sends another.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task HandlerThatIsLeftBehind_KeepsItsPlaceInTheLimit_UntilItEnds(int most)
    {
        await using var source = Source();
        var bodies = new CountingArrayPool();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var receiver = Receiver(source, async (job, context, _) =>
        {
            if (job.Number == 0) await release.Task;
            await Record(job, context);
        }, workers: 2, group: 1, abortWait: TimeSpan.FromMilliseconds(100), timeout: TimeSpan.FromMilliseconds(500),
            queue: Queue with { DeliveryLimit = 1 }, bodies: bodies, prefetch: 10, most: most);
        var leftBehind = Listen("inbox.handlers_left_behind", out var listener);
        using var _ = listener;
        try
        {
            await receiver.StartAsync(default);
            await PublishAsync([0]);
            await Polling.WaitUntil(() => _calls.Count == 1);
            var ids = await PublishAsync(Enumerable.Range(1, 40));
            if (most == 1)
            {
                await Polling.WaitUntil(() => receiver.State == RabbitMqReceiverState.Stuck);
                await Task.Delay(300);
                Assert.Equal((RabbitMqReceiverState.Stuck, 1, 1), (receiver.State, _calls.Count, bodies.Held));
                release.SetResult();
            }
            // Beside the one that is left behind when there is room.
            await CommittedAsync(ids);
            Assert.Equal(RabbitMqReceiverState.Receiving, receiver.State);
            if (most > 1) await Polling.WaitUntil(() => leftBehind() > 0);
            release.TrySetResult();
            await Polling.WaitUntil(() => bodies.Held == 0 && leftBehind() == 0);
            await receiver.StopAsync(default);
            await AssertStoredOnceAsync(ids);
            Assert.InRange(bodies.Most, 1, most);
            Assert.Equal(0, bodies.WrongReturns);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task MessageAboveTheLimit_IsADeadLetterAtOnce_AndTheNextOneIsHandled()
    {
        const int Limit = 100;
        static byte[] Sized(int number, int bytes) => [.. JsonSerializer.SerializeToUtf8Bytes(new Job(number)), .. Enumerable.Repeat((byte)' ', bytes - JsonSerializer.SerializeToUtf8Bytes(new Job(number)).Length)];
        await using var source = Source();
        var bodies = new CountingArrayPool();
        var tooLargeOnes = Listen("inbox.messages_too_large", out var listener);
        using var _ = listener;
        await using var receiver = Receiver(source, (job, context, _) => Record(job, context), bodies: bodies, most: 2, maxMessage: Limit);
        await receiver.StartAsync(default);
        Guid tooLarge = OutboxMessageIds.New(), exact = OutboxMessageIds.New();
        await PublishRawAsync(tooLarge.ToString("D"), _name, Sized(1, Limit + 1));
        await PublishRawAsync(exact.ToString("D"), _name, Sized(2, Limit));
        await CommittedAsync([exact]);

        var dead = await GetAsync(Queue.DeadLetterName);
        Assert.Equal((tooLarge.ToString("D"), "rejected", Limit + 1), (dead.BasicProperties.MessageId, ReasonOf(dead), dead.Body.Length));
        Assert.Equal([2], _calls);
        Assert.Equal(1, tooLargeOnes());
        Assert.Equal(Limit, bodies.Largest);
        await AssertQueuesAsync(waiting: 0, dead: 0);
        await receiver.StopAsync(default);
        await AssertStoredOnceAsync([exact]);
    }

    // The channel lives on, so the messages that no worker has taken are answered there, although their bodies are gone already.
    [Fact]
    public async Task ConsumerCancelledWithAFullBuffer_FreesItsBodies_AndCountsNothing()
    {
        await using var source = Source();
        var bodies = new CountingArrayPool();
        await using var receiver = Receiver(source, async (_, _, ct) => await Task.Delay(Patience * 2, ct), workers: 2, group: 1, bodies: bodies);
        await receiver.StartAsync(default);
        var ids = await PublishAsync(Enumerable.Range(0, 4));
        await Polling.WaitUntil(() => _calls.Count == 2 && receiver.Session!.OutstandingCount == 4);
        var old = receiver.Session!;
        var consumer = (await broker.ExecAsync("rabbitmqctl", "-q", "list_consumers", "queue_name", "consumer_tag", "--no-table-headers")).Stdout
            .Split('\n').Select(line => line.Trim().Split('\t')).Single(line => line[0] == Queue.Name)[1];

        await old.Channel.BasicCancelAsync(consumer);
        await Polling.WaitUntil(() => receiver.Session is { } session && !ReferenceEquals(session, old));
        Assert.Equal(2, bodies.Held);
        await receiver.StopAsync(new CancellationToken(canceled: true));

        Assert.Equal((0, 0), (bodies.Held, bodies.WrongReturns));
        Assert.Null(old.LostBecause);
        var back = new List<BasicGetResult>();
        while (back.Count < ids.Length) back.Add(await GetAsync(Queue.Name));
        Assert.Equal(ids.Select(id => id.ToString()).Order(), back.Select(message => message.BasicProperties.MessageId).Order());
        Assert.All(back, message => Assert.Equal(0, DeliveryCount(message)));
    }

    // The first session ends while message 0 runs, and gives back what its workers have not taken. The second session then uses the objects of those
    // deliveries again, so the late settlement of message 0 must not reach their list.
    [Fact]
    public async Task MessageThatOutlivesItsSession_LeavesTheTagsOfTheNextSessionAlone()
    {
        await using var source = Source();
        var gates = new ConcurrentDictionary<int, TaskCompletionSource>();
        foreach (var number in new[] { 0, 1, 2, 10, 11 }) gates[number] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var receiver = Receiver(source, async (job, context, ct) =>
        {
            if (gates.TryGetValue(job.Number, out var gate)) await gate.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            await Record(job, context);
        }, workers: 3, group: 1);
        await receiver.StartAsync(default);
        await PublishAsync(Enumerable.Range(0, 6));
        await Polling.WaitUntil(() => _calls.Count == 3 && receiver.Session!.OutstandingCount == 6);
        var old = receiver.Session!;
        await _channel.QueueDeleteAsync(Queue.Name);
        await Polling.WaitUntil(() => receiver.Session is { } session && !ReferenceEquals(session, old));
        gates[1].SetResult();
        gates[2].SetResult();
        await Polling.WaitUntil(() => old.OutstandingCount == 4);
        var running = await PublishAsync([10, 11]);
        await Polling.WaitUntil(() => _calls.Contains(10) && _calls.Contains(11));
        var later = await PublishAsync(Enumerable.Range(12, 4));
        await Polling.WaitUntil(() => receiver.Session!.OutstandingCount == 6);

        gates[0].SetResult();
        await CommittedAsync(later);
        await Polling.WaitUntil(() => receiver.Session!.OutstandingCount == 2);
        var last = receiver.Session!;
        // Whichever of them has the object that follows message 0 in the first list, the running message 10 must stay with the broker.
        gates[11].SetResult();
        await Polling.WaitUntil(() => last.OutstandingCount == 1);
        await AssertQueuesAsync(waiting: 1, dead: 0);
        gates[10].SetResult();
        await receiver.StopAsync(default);

        Assert.Null(last.LostBecause);
        await AssertStoredOnceAsync([.. running, .. later]);
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    [Fact]
    public async Task LoggerThatThrows_CostsNeitherAWorkerNorTheNextConnection()
    {
        await using var source = Source();
        await using var receiver = Receiver(source, (job, context, _) =>
            job.Number == 0 && _calls.Count == 1 ? throw new InvalidOperationException("first") : Record(job, context), workers: 1, group: 1, logger: new ThrowingLogger());
        await receiver.StartAsync(default);
        await PublishRawAsync("no id", _name, "{}"u8.ToArray());
        var ids = await PublishAsync([0, 1]);
        await CommittedAsync(ids);
        // The acknowledgement follows the commit. Without it the broker delivers again after a delay, maybe when the receiver has stopped.
        await AssertQueuesAsync(waiting: 0, dead: 1);
        var old = receiver.Session!;
        await old.Channel.BasicAckAsync(999, multiple: false);
        await Polling.WaitUntil(() => receiver.Session is { } session && !ReferenceEquals(session, old));
        var later = await PublishAsync([2]);
        await CommittedAsync(later);
        await receiver.StopAsync(default);
        await AssertStoredOnceAsync([.. ids, .. later]);
        await AssertQueuesAsync(waiting: 0, dead: 1);
    }

    private sealed class ThrowingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new IOException("The log is full.");
    }

    [Fact]
    public async Task BrokerThatIsAwayForAWhile_IsConnectedAgain()
    {
        var uri = new Uri(broker.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
        await using var source = Source();
        await using var receiver = Receiver(source, (job, context, _) => Record(job, context), port: proxy.Port);
        await receiver.StartAsync(default);
        proxy.Cut(refuseFor: TimeSpan.FromSeconds(2));
        var ids = await PublishAsync(Enumerable.Range(0, 20));
        await CommittedAsync(ids);
        await receiver.StopAsync(default);
        await AssertStoredOnceAsync(ids);
    }

    [Fact]
    public async Task StopWhileTheBrokerIsAway_Ends()
    {
        var uri = new Uri(broker.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
        await using var source = Source();
        await using var receiver = Receiver(source, (job, context, _) => Record(job, context), port: proxy.Port);
        await receiver.StartAsync(default);
        proxy.Cut(refuseFor: TimeSpan.FromMinutes(5));
        await Polling.WaitUntil(() => receiver.Session is null);
        await receiver.StopAsync(default).WaitAsync(Patience);
    }

    [Fact]
    public async Task QueueWithOtherArguments_FailsTheStart()
    {
        await _channel.QueueDeclareAsync(Queue.Name, durable: true, exclusive: false, autoDelete: false,
            new Dictionary<string, object?> { ["x-queue-type"] = "quorum", ["x-delivery-limit"] = 7 });
        await using var source = Source();
        await using var receiver = Receiver(source, (job, context, _) => Record(job, context));
        var error = await Assert.ThrowsAsync<OperationInterruptedException>(() => receiver.StartAsync(default));
        Assert.Contains("PRECONDITION_FAILED", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("4.3.0", true)]
    [InlineData("4.10.1-rc.1", true)]
    [InlineData("5.0.0", true)]
    [InlineData("4.2.9", false)]
    [InlineData("3.13.7", false)]
    [InlineData("unknown", false)]
    public void Broker_NeedsVersion43(string version, bool taken)
    {
        var properties = new Dictionary<string, object?> { ["version"] = System.Text.Encoding.UTF8.GetBytes(version) };
        if (taken) RabbitMqQueue.EnsureVersion(properties);
        else Assert.Contains(version, Assert.Throws<RabbitMqVersionException>(() => RabbitMqQueue.EnsureVersion(properties)).Message, StringComparison.Ordinal);
    }

    // The gates of the design with RabbitMQ.Client: the whole path without the decoded message, 512 B of JSON, one insert and one event.
    [Theory]
    [InlineData(16, 1_300, false)]
    [InlineData(1, 2_400, false)]
    [InlineData(16, 1_300, true)]
    [InlineData(1, 2_400, true)]
    public async Task WarmReceiver_StaysInsideItsAllocationGate(int size, int gate, bool faults)
    {
        const int Messages = 4_000, First = 1_000;
        await using var source = Source(maxAutoPrepare: 20);
        var body = JsonSerializer.SerializeToUtf8Bytes(new Padded(1, new string('x', 480)), PaddedJson);
        await DeclareAsync();
        var committed = 0;
        var route = new HandlerRoute<Padded>(new Handler<Padded>((message, context, _) =>
        {
            context.Execute($"INSERT INTO receiver_effects VALUES ({context.MessageId}, {message.Number})");
            context.Publish(new JobDone(context.MessageId, message.Number));
            Interlocked.Increment(ref committed);
            return ValueTask.CompletedTask;
        }), PaddedJson) { Fault = faults ? new(FaultedTypeId, _name) : null };
        var allocated = await WarmAllocation.MeasureAsync(async () =>
        {
            // The messages wait in the queue, so that the publisher of the test allocates outside the measured time.
            await using var receiver = Create(source, route, workers: size == 1 ? 8 : 4, group: size);
            committed = 0;
            for (var i = 0; i < Messages; i++) await PublishRawAsync(OutboxMessageIds.New().ToString("D"), _name, body, confirm: false);
            var before = GC.GetTotalAllocatedBytes(precise: true);
            for (var i = 0; i < First; i++) JsonSerializer.Deserialize(body, PaddedJson);
            var decoded = (GC.GetTotalAllocatedBytes(precise: true) - before) / (double)First;
            await receiver.StartAsync(default);
            // Without the connection and the first use of the pools.
            await Polling.WaitUntil(() => Volatile.Read(ref committed) >= First);
            var first = Volatile.Read(ref committed);
            before = GC.GetTotalAllocatedBytes(precise: true);
            await Polling.WaitUntil(() => Volatile.Read(ref committed) >= Messages && receiver.Session!.OutstandingCount == 0);
            var used = GC.GetTotalAllocatedBytes(precise: true) - before;
            await receiver.StopAsync(default);
            return (used / (double)(Messages - first)) - decoded;
        }, gate);
        output.WriteLine($"Npgsql {typeof(NpgsqlConnection).Assembly.GetName().Version}: {allocated:F0} B for each message in groups of up to {size}");
        Assert.InRange(allocated, 0, gate);
        // Workers resume on any thread, where the caches of .NET miss one box in three.
        foreach (var method in new[] { "GroupProcessor+<ProcessAsync>", "GroupProcessor+<SendAsync>", "NpgsqlRecordedBatch+<SendAsync>", "NpgsqlRecordedBatch+<ExecuteAsync>" })
        {
            var boxes = Assert.Single(BoxPoolDiagnostics.Snapshot().Pools, pool => pool.Name.Contains(method, StringComparison.Ordinal));
            Assert.InRange(boxes.Missed, 0, boxes.Rented / 10);
        }
    }

    // Messages that come one by one find all workers waiting. Only one of them is woken, so more workers cost next to nothing.
    [Fact]
    public async Task MessagesThatComeOneByOne_WakeOneWorkerEach()
    {
        const int First = 300, Messages = 500;
        await using var source = Source(maxAutoPrepare: 20);
        await DeclareAsync();
        // One wake-up is about 95 B. It was seven more for each message, 660 B, in every round.
        const int Limit = 250;
        var more = await WarmAllocation.MeasureAsync(async () =>
        {
            var one = await MeasureAsync(1);
            var eight = await MeasureAsync(8);
            output.WriteLine($"{one:F0} B for each message with one worker, {eight:F0} B with eight");
            return eight - one;
        }, Limit);
        Assert.InRange(more, double.NegativeInfinity, Limit);

        async Task<double> MeasureAsync(int workers)
        {
            var handled = 0;
            await using var receiver = Receiver(source, (_, _, _) =>
            {
                Interlocked.Increment(ref handled);
                return ValueTask.CompletedTask;
            }, workers, group: 1);
            await receiver.StartAsync(default);
            await PublishAsync(First);
            var least = double.MaxValue;
            for (var round = 0; round < 3; round++)
            {
                var before = GC.GetTotalAllocatedBytes(precise: true);
                await PublishAsync(Messages);
                least = Math.Min(least, (GC.GetTotalAllocatedBytes(precise: true) - before) / (double)Messages);
            }
            await receiver.StopAsync(default);
            return least;

            async Task PublishAsync(int count)
            {
                for (var i = 0; i < count; i++)
                {
                    var before = Volatile.Read(ref handled);
                    await PublishRawAsync(OutboxMessageIds.New().ToString("D"), _name, "{\"Number\":1}"u8.ToArray());
                    while (Volatile.Read(ref handled) == before || receiver.Session!.OutstandingCount != 0) await Task.Yield();
                }
            }
        }
    }

    public sealed record Padded(int Number, string Text);

    private static readonly JsonTypeInfo<Padded> PaddedJson = (JsonTypeInfo<Padded>)JsonSerializerOptions.Default.GetTypeInfo(typeof(Padded));

    private sealed class Handler<T>(Func<T, MessageContext, CancellationToken, ValueTask> handle) : IHandle<T>
    {
        public ValueTask HandleAsync(T message, MessageContext context, CancellationToken ct) => handle(message, context, ct);
    }

    private RabbitMqReceiver Receiver(NpgsqlDataSource source, Func<Job, MessageContext, CancellationToken, ValueTask> handle, int workers = 4,
        int group = 16, string? schema = null, int? port = null, TimeSpan? abortWait = null, ILogger? logger = null,
        TimeProvider? time = null, string[]? names = null, RabbitMqQueue? queue = null, ArrayPool<byte>? bodies = null, TimeSpan? timeout = null,
        int? prefetch = null, int? most = null, int maxMessage = 1_024) =>
        Create(source, new HandlerRoute<Job>(new Handler<Job>((job, context, ct) =>
        {
            _calls.Enqueue(job.Number);
            return handle(job, context, ct);
        }), Json), workers, group, schema, port, abortWait, logger, time, names, queue, bodies, timeout, prefetch, most, maxMessage);

    private RabbitMqReceiver Create(NpgsqlDataSource source, HandlerRoute route, int workers, int group, string? schema = null, int? port = null, TimeSpan? abortWait = null, ILogger? logger = null,
        TimeProvider? time = null, string[]? names = null, RabbitMqQueue? queue = null, ArrayPool<byte>? bodies = null, TimeSpan? timeout = null,
        int? prefetch = null, int? most = null, int maxMessage = 1_024)
    {
        var uri = new UriBuilder(broker.ConnectionString);
        if (port is { } other) (uri.Host, uri.Port) = ("127.0.0.1", other);
        var writer = new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, TestLayout.Current, schema: schema ?? TestSchema.Current);
        return new(new ConnectionFactory { Uri = uri.Uri }, new RabbitMqReceiverOptions
        {
            Queue = queue ?? Queue, Workers = workers, GroupSize = group, ReconnectMinimum = TimeSpan.FromMilliseconds(50),
            AbortWait = abortWait ?? TimeSpan.FromSeconds(5), Prefetch = (ushort)(prefetch ?? 0),
            // So many arrays, and a little that is not enough for another.
            MaxMessageBytes = most is null ? null : maxMessage, MaxBufferedBytes = (most * RabbitMqMessagingOptions.ArrayFor(maxMessage)) + 1,
        }, (names ?? [_name]).ToDictionary(name => name, _ => route),
            () => new GroupProcessor(source, writer, ConsumerId, new()
            {
                Outage = TimeSpan.FromMilliseconds(1), HandlerTimeout = timeout ?? TimeSpan.FromSeconds(30), HandlerAbort = abortWait ?? TimeSpan.FromSeconds(5),
            }, TimeProvider.System, logger ?? NullLogger.Instance),
            time ?? TimeProvider.System, logger ?? NullLogger.Instance, bodies);
    }

    /// <summary>The sum of a counter for the queue of this test.</summary>
    private Func<long> Listen(string instrumentName, out MeterListener listener)
    {
        var sum = 0L;
        var queue = Queue.Name;
        listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == OutboxInstrumentation.MeterName && instrument.Name == instrumentName) l.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            if (tags.Length == 1 && tags[0].Key == "messaging.destination.name" && Equals(tags[0].Value, queue)) Interlocked.Add(ref sum, value);
        });
        listener.Start();
        return () => Interlocked.Read(ref sum);
    }

    private Task DeclareAsync() => Queue.DeclareAsync(_channel, [_name], default);

    private async Task<Guid[]> PublishAsync(IEnumerable<int> numbers, string? name = null)
    {
        var ids = new List<Guid>();
        foreach (var number in numbers)
        {
            ids.Add(OutboxMessageIds.New());
            await PublishRawAsync(ids[^1].ToString("D"), name ?? _name, JsonSerializer.SerializeToUtf8Bytes(new Job(number)), exchange: name);
        }
        return [.. ids];
    }

    private IChannel? _confirming;

    private async Task PublishRawAsync(string? id, string? type, byte[] body, bool confirm = true, string? exchange = null, string? encoding = null)
    {
        _confirming ??= await _connection.CreateChannelAsync(new CreateChannelOptions(true, true));
        var properties = new BasicProperties { DeliveryMode = DeliveryModes.Persistent, ContentType = "application/json" };
        if (id is not null) properties.MessageId = id;
        if (type is not null) properties.Type = type;
        if (encoding is not null) properties.ContentEncoding = encoding;
        await (confirm ? _confirming : _channel).BasicPublishAsync(exchange ?? _name, "", mandatory: true, properties, body);
    }

    private async Task<BasicGetResult> GetAsync(string queue, bool autoAck = true)
    {
        for (var wait = 0; wait < 1_500; wait++)
        {
            if (await _channel.BasicGetAsync(queue, autoAck) is { } got) return got;
            await Task.Delay(20);
        }
        throw new Xunit.Sdk.XunitException($"No message arrived in {queue}.");
    }

    private static long DeliveryCount(BasicGetResult message) =>
        message.BasicProperties.Headers?.TryGetValue("x-delivery-count", out var count) == true ? Convert.ToInt64(count) : 0;

    private static string ReasonOf(BasicGetResult dead)
    {
        var death = (IDictionary<string, object>)((List<object>)dead.BasicProperties.Headers!["x-death"]!)[0];
        return System.Text.Encoding.UTF8.GetString((byte[])death["reason"]);
    }

    /// <summary>Messages in every state, so the unacknowledged and the delayed ones too.</summary>
    private async Task AssertQueuesAsync(int waiting, int dead)
    {
        var expected = $"{Queue.Name} {waiting} | {Queue.DeadLetterName} {dead}";
        var actual = "";
        for (var wait = 0; wait < 20 && actual != expected; wait++)
        {
            var listed = (await broker.ExecAsync("rabbitmqctl", "-q", "list_queues", "name", "messages", "--no-table-headers")).Stdout
                .Split('\n').Select(line => line.Split('\t')).Where(line => line.Length == 2).ToDictionary(line => line[0], line => line[1].Trim());
            actual = $"{Queue.Name} {listed.GetValueOrDefault(Queue.Name)} | {Queue.DeadLetterName} {listed.GetValueOrDefault(Queue.DeadLetterName)}";
        }
        Assert.Equal(expected, actual);
    }

    private async Task CommittedAsync(Guid[] ids)
    {
        var deadline = DateTime.UtcNow + Patience;
        while ((await MarkersAsync(ids)).Count < ids.Length)
        {
            Assert.True(DateTime.UtcNow < deadline, "Not committed in time.");
            await Task.Delay(20);
        }
    }

    private Task<List<string>> MarkersAsync(Guid[] ids) => RowsAsync(TestSchema.In(
        $"SELECT message_id::text FROM outbox.inbox_messages WHERE consumer_id = {ConsumerId} AND message_id = ANY($1)"), ids);

    /// <summary>One marker, one row and one event for each message.</summary>
    private async Task AssertStoredOnceAsync(Guid[] ids)
    {
        var expected = ids.Select(id => id.ToString()).Order().ToArray();
        Assert.Equal(expected, (await MarkersAsync(ids)).Order());
        Assert.Equal(expected, (await RowsAsync("SELECT message_id::text FROM receiver_effects WHERE message_id = ANY($1)", ids)).Order());
        Assert.Equal(expected, (await RowsAsync($"""
            SELECT substring(convert_from(content, 'UTF8') FROM '[0-9a-f-]{"{36}"}') FROM {TestLayout.Tables.FirstInsert}
            WHERE type_id = {JobDoneTypeId} AND substring(convert_from(content, 'UTF8') FROM '[0-9a-f-]{"{36}"}')::uuid = ANY($1)
            """, ids)).Order());
    }

    private async Task<List<string>> RowsAsync(string sql, Guid[] ids)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(sql);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }

    private NpgsqlDataSource Source(int maxAutoPrepare = 0) => NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString)
    {
        IncludeFailedBatchedCommand = true, MaxAutoPrepare = maxAutoPrepare, AutoPrepareMinUsages = 1,
    }.ConnectionString);

    private async Task ExecuteAsync(string sql)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
