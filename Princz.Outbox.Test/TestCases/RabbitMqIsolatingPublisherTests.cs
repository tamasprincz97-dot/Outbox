using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>What the isolating publisher asks a scripted broker, and what it replaces. No dispatcher, so nothing is paused here.</summary>
public sealed class RabbitMqIsolatingPublisherTests
{
    private const int Sick = 1, Well = 2, AlsoWell = 3;
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);
    private static readonly RabbitMqIsolationTimes Times = new()
    {
        Tick = TimeSpan.FromMilliseconds(10), Question = TimeSpan.FromMilliseconds(200), Grace = TimeSpan.FromMilliseconds(20),
        CheckAnswer = TimeSpan.FromMilliseconds(150), OpenHold = TimeSpan.FromMilliseconds(100), RoomPoll = TimeSpan.FromMilliseconds(5),
    };

    private static OutboxStoredMessage Message(int type) =>
        new(Guid.NewGuid(), type, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

    private static ValueTask<RabbitMqIsolatingOutboxPublisher> CreateAsync(ScriptedRabbitMq broker, int channels = 1, RabbitMqIsolationTimes? times = null) =>
        RabbitMqIsolatingOutboxPublisher.CreateAsync(broker.ConnectAsync, new RabbitMqOutboxPublisherOptions
        {
            RoutingKeyForType = static type => type switch { Sick => "sick", Well => "well", AlsoWell => "also-well", _ => $"key-{type}" }, ChannelCount = channels,
        }, NullLogger.Instance, times ?? Times, default);

    private static Task<OutboxPublishResult> SendAsync(RabbitMqIsolatingOutboxPublisher publisher, int type, bool probe = false,
        Observer? observer = null, bool retryLane = false, CancellationToken ct = default) =>
        publisher.PublishWithinAsync(Message(type), new OutboxSendLimit(Limit, probe) { Observer = observer, WaitsForOwnFailure = retryLane }, ct)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

    private sealed class Observer : IOutboxSendObserver
    {
        internal volatile bool LaterOneAnswered;
        internal readonly TaskCompletionSource<TimeSpan> Late = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool AnsweredAfter(long sequence) => LaterOneAnswered;
        public void AnsweredLate(TimeSpan answerTime) => Late.TrySetResult(answerTime);
    }

    [Fact]
    public async Task SilentQueue_IsNoAnswer_BesideHealthyOnes_AndItsLateConfirmationIsReported()
    {
        var broker = new ScriptedRabbitMq();
        broker.Hang("sick");
        await using var publisher = await CreateAsync(broker);
        var observer = new Observer();
        var silent = SendAsync(publisher, Sick, observer: observer);
        Assert.Equal(OutboxPublishStatus.Published, (await SendAsync(publisher, Well)).Status);

        Assert.Equal(OutboxPublishStatus.NoAnswer, (await silent).Status);
        // The channel answered, so nothing was replaced and no other connection was needed.
        Assert.Single(broker.Connections);
        broker.Heal("sick");
        Assert.True(await observer.Late.Task.WaitAsync(TimeSpan.FromSeconds(10)) >= Limit);
    }

    // The type has a third destination of its own, which neither message may touch.
    [Fact]
    public async Task MessagesOfOneType_ForTwoQueues_HaveTwoDestinations()
    {
        OutboxQueues.Add("isolating.sick", "isolating.well");
        var broker = new ScriptedRabbitMq { HungQueuesHoldTheChannel = true };
        broker.Hang("isolating.sick");
        await using var publisher = await CreateAsync(broker);
        Task<OutboxPublishResult> To(string queue) => publisher.PublishWithinAsync(Message(Sick).WithMetadata(OutboxMetadata.Format(null, null, null, null, queue)!),
            new OutboxSendLimit(Limit, IsProbe: false)).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        var sick = To("isolating.sick");
        await Polling.WaitUntil(() => broker.SentTo("isolating.sick").Length == 1, "the queue holds the channel");

        Assert.Equal(OutboxPublishStatus.Published, (await To("isolating.well")).Status);
        Assert.Equal(OutboxPublishStatus.NoAnswer, (await sick).Status);
        Assert.Equal([((IOutboxIsolatingPublisher)publisher).GetDestination("isolating.sick")], publisher.Suspects);
        Assert.Equal(["queue isolating.sick"], publisher.Suspects);
        Assert.Empty(broker.SentTo("sick"));
        Assert.Equal(OutboxPublishStatus.UnknownType, (await To("isolating.unknown")).Status);
        Assert.Empty(broker.SentTo("isolating.unknown"));
    }

    [Fact]
    public async Task MessageOfTheRetryLane_WhoseDestinationAnswersLaterOnes_WaitsForTheWholeBatch()
    {
        var broker = new ScriptedRabbitMq();
        broker.Hang("sick");
        await using var publisher = await CreateAsync(broker);
        using var batch = new CancellationTokenSource(Limit * 5);
        var started = Stopwatch.GetTimestamp();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SendAsync(publisher, Sick, observer: new Observer { LaterOneAnswered = true }, retryLane: true, ct: batch.Token));
        Assert.True(Stopwatch.GetElapsedTime(started) >= Limit * 4);
    }

    [Fact]
    public async Task HeldChannel_IsReplaced_AndOnlyTheQueueThatHeldItGivesNoAnswer()
    {
        var broker = new ScriptedRabbitMq { HungQueuesHoldTheChannel = true };
        broker.Hang("sick");
        await using var publisher = await CreateAsync(broker);
        var sick = SendAsync(publisher, Sick);
        await Polling.WaitUntil(() => broker.SentTo("sick").Length == 1, "the queue holds the channel");
        var healthy = Task.WhenAll(SendAsync(publisher, Well), SendAsync(publisher, AlsoWell));

        Assert.All(await healthy, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.Equal(OutboxPublishStatus.NoAnswer, (await sick).Status);
        // Each went once over the side connection, on a channel of its own; the healthy ones are back after one message.
        Assert.Equal(2, broker.Connections.Length);
        Assert.Equal(["queue sick"], publisher.Suspects);
        Assert.Equal(3, broker.Sends.Where(s => s.On == broker.Connections[1]).Select(s => s.Through).Distinct().Count());
        Assert.Equal(OutboxPublishStatus.Published, (await SendAsync(publisher, Well)).Status);
        Assert.Same(broker.Connections[0], broker.SentTo("well")[^1].On);

        // The probe goes over the side connection too, and its answer ends the suspicion.
        Assert.Equal(OutboxPublishStatus.NoAnswer, (await SendAsync(publisher, Sick, probe: true)).Status);
        broker.Heal("sick");
        Assert.Equal(OutboxPublishStatus.Published, (await SendAsync(publisher, Sick, probe: true)).Status);
        Assert.Empty(publisher.Suspects);
        Assert.All(broker.SentTo("sick").Skip(1), sent => Assert.Same(broker.Connections[1], sent.On));
    }

    /// <summary>
    /// The healthy message passes its limit later than the one that holds the channel, so its silence is looked into a second time,
    /// after it has been answered over the side connection. That must not make its destination a suspect again.
    /// </summary>
    [Fact]
    public async Task HeldChannel_JudgedASecondTime_MakesNoAnsweredDestinationASuspectAgain()
    {
        var broker = new ScriptedRabbitMq { HungQueuesHoldTheChannel = true };
        broker.Hang("sick");
        await using var publisher = await CreateAsync(broker);
        var sick = SendAsync(publisher, Sick);
        await Polling.WaitUntil(() => broker.SentTo("sick").Length == 1, "the queue holds the channel");
        await Task.Delay(Times.Question / 3);

        Assert.Equal(OutboxPublishStatus.Published, (await SendAsync(publisher, Well)).Status);
        Assert.Equal(OutboxPublishStatus.NoAnswer, (await sick).Status);
        // Longer than the second look can take.
        await Task.Delay(Times.Question * 2);
        Assert.Equal(["queue sick"], publisher.Suspects);
    }

    [Fact]
    public async Task ConnectionThatStandsStill_IsReplacedAtOnce_AndTheHealthyMessagesArrive()
    {
        var broker = new ScriptedRabbitMq();
        await using var publisher = await CreateAsync(broker, channels: 2);
        broker.Connections[0].Still = true;
        var results = await Task.WhenAll(SendAsync(publisher, Well), SendAsync(publisher, AlsoWell));

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.NotSame(broker.Connections[0].Proxy, publisher.MainConnection);
        await Polling.WaitUntil(() => !broker.Connections[0].Open, "the old connection is closed");
        Assert.Empty(publisher.Suspects);
        Assert.Equal(OutboxPublishStatus.Published, (await SendAsync(publisher, Well)).Status);
        Assert.Same(publisher.MainConnection, broker.SentTo("well")[^1].On.Proxy);
    }

    [Fact]
    public async Task SilentBroker_IsAnOutage_AndEndsWithTheBrokersReturn()
    {
        var broker = new ScriptedRabbitMq();
        await using var publisher = await CreateAsync(broker);
        broker.Silent = true;
        Assert.Equal(OutboxPublishStatus.Outage, (await SendAsync(publisher, Well)).Status);
        Assert.Empty(publisher.Suspects);
        broker.Silent = false;
        Assert.Equal(OutboxPublishStatus.Published, (await SendAsync(publisher, Well)).Status);
    }

    [Fact]
    public async Task BlockedConnection_IsAnOutage_WithoutAQuestion()
    {
        var broker = new ScriptedRabbitMq();
        await using var publisher = await CreateAsync(broker);
        broker.Silent = true;
        var waiting = SendAsync(publisher, Well);
        await Polling.WaitUntil(() => broker.SentTo("well").Length == 1, "the message is sent");
        await broker.Connections[0].BlockAsync("low on memory");

        var result = await waiting;
        Assert.Equal(OutboxPublishStatus.Outage, result.Status);
        Assert.Contains("low on memory", result.Error, StringComparison.Ordinal);
        Assert.Single(broker.Connections);
    }

    // Test 11 of the design: three routing keys for one queue, without a common name.
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ManyKeysOfOneSilentQueue_NeverStopTheConnection(int channels)
    {
        var broker = new ScriptedRabbitMq { QueueOf = static key => key.StartsWith("key-", StringComparison.Ordinal) ? "shared" : key };
        broker.Hang("shared");
        await using var publisher = await CreateAsync(broker, channels);
        var silent = Enumerable.Range(0, 60 * channels).Select(i => SendAsync(publisher, 10 + (i % 3))).ToArray();
        var results = await Task.WhenAll(silent);

        Assert.All(results, result => Assert.True(result.Status is OutboxPublishStatus.NoAnswer or OutboxPublishStatus.NotSent, result.ToString()));
        Assert.All(broker.Connections.SelectMany(c => c.Channels), channel => Assert.InRange(channel.MostUnanswered, 0, 31));
        Assert.DoesNotContain(broker.Connections, c => c.Still);
        Assert.Equal(OutboxPublishStatus.Published, (await SendAsync(publisher, Well)).Status);
    }

    // Test 18 of the design.
    [Fact]
    public async Task MoreHeldChannelsThanAllowed_ReplaceTheConnection_AndLateConfirmationsCompleteNothingElse()
    {
        var broker = new ScriptedRabbitMq { HungQueuesHoldTheChannel = true };
        var times = Times with { ReplaceHold = TimeSpan.Zero };
        await using var publisher = await CreateAsync(broker, times: times);
        var late = new List<Observer>();
        for (var i = 0; i <= RabbitMqIsolatingOutboxPublisher.MaxHeldChannels; i++)
        {
            broker.Hang($"key-{100 + i}");
            late.Add(new Observer());
            Assert.Same(broker.Connections[0].Proxy, publisher.MainConnection);
            Assert.Equal(OutboxPublishStatus.NoAnswer, (await SendAsync(publisher, 100 + i, observer: late[^1])).Status);
        }
        Assert.NotSame(broker.Connections[0].Proxy, publisher.MainConnection);
        await Polling.WaitUntil(() => !broker.Connections[0].Open, "the old connection is closed");

        // A new silent message on the new channels, whose numbers start at 1 again, while the old ones are answered.
        broker.Hang("sick");
        var waiting = SendAsync(publisher, Sick);
        for (var i = 0; i <= RabbitMqIsolatingOutboxPublisher.MaxHeldChannels; i++) broker.Heal($"key-{100 + i}");
        Assert.Equal(OutboxPublishStatus.NoAnswer, (await waiting).Status);
        await Task.WhenAll(late.Select(each => each.Late.Task)).WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>A message in the client's hands when its channel is replaced has no start time, so its late answer reports nothing.</summary>
    [Fact]
    public async Task MessageThatTheClientStillHeld_WhenItsChannelWasReplaced_ReportsNoAnswerTime()
    {
        var broker = new ScriptedRabbitMq();
        var channel = new RabbitMqConfirmedChannel(await (await broker.ConnectAsync(default)).CreateChannelAsync(), zeroCopy: false);
        var observer = new Observer();
        var scripted = broker.Connections[0].Channels[0];
        scripted.Full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = new RabbitMqWatch(new OutboxSendLimit(Limit) { Observer = observer }, "queue sick");
        var handing = channel.HandOverAsync(new CachedString(""), new CachedString("sick"), "text/plain", null, "sick", null, Message(Sick), limit, default).AsTask();
        await Polling.WaitUntil(() => channel.Unanswered == 1, "the send is registered");
        channel.DecideAll(new RabbitMqVerdictException(OutboxPublishResult.NoAnswer));
        await scripted.AckAsync(1);
        Assert.False(observer.Late.Task.IsCompleted);
        scripted.Full.SetResult();
        await handing;
    }

    [Fact]
    public async Task ManyAbandonedMessages_TakeTheChannelOutOfUse_WithoutInterruptingTheOthers()
    {
        var broker = new ScriptedRabbitMq();
        broker.Hang("sick");
        await using var publisher = await CreateAsync(broker);
        var silent = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => SendAsync(publisher, Sick)));
        Assert.All(silent, result => Assert.Equal(OutboxPublishStatus.NoAnswer, result.Status));

        await Polling.WaitUntil(() =>
        {
            Assert.Equal(OutboxPublishStatus.Published, SendAsync(publisher, Well).GetAwaiter().GetResult().Status);
            return broker.SentTo("well")[^1].Through != broker.SentTo("sick")[0].Through;
        }, "the healthy messages go over a new channel");
        Assert.Single(broker.Connections);
        broker.Heal("sick");
        await SendAsync(publisher, Well);
        await Polling.WaitUntil(() =>
        {
            _ = SendAsync(publisher, Well).GetAwaiter().GetResult();
            return !broker.SentTo("sick")[0].Through.Open;
        }, "the old channel is closed once it is answered");
    }

    [Fact]
    public async Task MessageThatTheClientDoesNotTake_IsNotSent()
    {
        var broker = new ScriptedRabbitMq();
        await using var publisher = await CreateAsync(broker);
        broker.Connections[0].Channels[0].Full = new TaskCompletionSource();
        Assert.Equal(OutboxPublishStatus.NotSent, (await SendAsync(publisher, Well)).Status);
        Assert.Empty(broker.SentTo("well"));
        broker.Connections[0].Channels[0].Full = null;
        Assert.Equal(OutboxPublishStatus.Published, (await SendAsync(publisher, Well)).Status);
    }

    [Fact]
    public async Task ConnectThatReturnsTheSameConnection_GivesNoSideConnection_AndLosesNothing()
    {
        var broker = new ScriptedRabbitMq();
        var only = await broker.ConnectAsync(default);
        await using var publisher = await RabbitMqIsolatingOutboxPublisher.CreateAsync(_ => Task.FromResult(only),
            new RabbitMqOutboxPublisherOptions { RoutingKey = "well" }, NullLogger.Instance, Times, default);
        Assert.Equal(OutboxPublishStatus.NotSent, (await SendAsync(publisher, Well, probe: true)).Status);
        Assert.True(only.IsOpen);
        Assert.Equal(OutboxPublishStatus.Published, (await SendAsync(publisher, Well)).Status);
    }

    [Fact]
    public async Task MessageSentAlone_GoesOverTheSideConnection_WhileOthersGoOn()
    {
        var broker = new ScriptedRabbitMq();
        broker.Hang("sick");
        await using var publisher = await CreateAsync(broker);
        await SendAsync(publisher, Well);
        var alone = publisher.PublishAloneAsync(Message(Sick)).AsTask();
        await Polling.WaitUntil(() => broker.SentTo("sick").Length == 1, "the message is sent");
        Assert.Equal(OutboxPublishStatus.Published, (await SendAsync(publisher, Well)).Status);
        Assert.False(alone.IsCompleted);
        Assert.Same(broker.Connections[1], broker.SentTo("sick")[0].On);
        Assert.Equal(OutboxPublishStatus.NoAnswer, (await alone).Status);
    }

    [Fact]
    public async Task Disposal_WaitsForTheMessagesInFlight_AndClosesEveryConnection()
    {
        var broker = new ScriptedRabbitMq { HungQueuesHoldTheChannel = true };
        broker.Hang("sick");
        var publisher = await CreateAsync(broker);
        await SendAsync(publisher, Sick);
        var last = SendAsync(publisher, Sick, probe: true);
        await Task.Delay(20);
        await publisher.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(OutboxPublishStatus.NoAnswer, (await last).Status);
        Assert.Equal(2, broker.Connections.Length);
        Assert.All(broker.Connections, connection => Assert.False(connection.Open));
        Assert.Equal(OutboxPublishStatus.Outage, (await SendAsync(publisher, Well)).Status);
    }

    [Theory]
    [InlineData("", "orders", "queue orders")]
    [InlineData("shop", "orders", "shop/orders")]
    [InlineData("shop", "", "shop")]
    public void Destination_IsTheExchangeAndTheRoutingKey(string exchange, string key, string name) =>
        Assert.Equal(name, RabbitMqIsolatingOutboxPublisher.NameOf(new RabbitMqOutboxPublisherOptions { Exchange = exchange, RoutingKey = key }, null, 1));
}
