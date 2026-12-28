using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;
using static Princz.Outbox.Test.TestCases.RabbitMqPublisherFastPathTests;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// A destination whose messages the broker does not answer, as a quorum queue without a majority does. Past 32 unanswered
/// messages for one queue on one channel, RabbitMQ stops reading the whole connection, so the publisher must stop sending
/// there first. The fake channel holds every confirm back; the test answers the ones it wants.
/// </summary>
public sealed class RabbitMqStalledDestinationTests
{
    private const int Sick = 1, Well = 2, SickByAnotherKey = 3;

    private static OutboxStoredMessage Message(int type) =>
        new(Guid.NewGuid(), type, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

    /// <summary>One publisher on one fake channel that holds every confirm back. Disposal first closes the channel, which ends
    /// every send still waiting.</summary>
    private sealed class Setup(FakeConnection connection, ConfirmingChannel channel, RabbitMqOutboxPublisher publisher) : IAsyncDisposable
    {
        internal ConfirmingChannel Channel => channel;
        internal RabbitMqOutboxPublisher Publisher => publisher;

        public async ValueTask DisposeAsync()
        {
            await channel.ShutDownAsync(new ShutdownEventArgs(ShutdownInitiator.Application, 200, "The test is over."));
            await publisher.DisposeAsync();
            connection.Dispose();
        }
    }

    private static async Task<Setup> CreateAsync()
    {
        var connection = new FakeConnection(capacity: 1_000);
        var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy, new RabbitMqOutboxPublisherOptions
        {
            RoutingKey = "well",
            RoutingKeyForType = static type => type switch { Sick => "sick", SickByAnotherKey => "sick-too", _ => "well" },
            ChannelCount = 1,
        });
        var channel = connection.Channels.Single();
        channel.Paused = true;
        return new Setup(connection, channel, publisher);
    }

    /// <summary>Sends <paramref name="count"/> messages and lets each pass its deadline before the broker answers it.</summary>
    private static async Task TimeOutAsync(RabbitMqOutboxPublisher publisher, int type, int count)
    {
        for (var i = 0; i < count; i++)
        {
            using var deadline = new CancellationTokenSource();
            var publish = publisher.PublishAsync(Message(type), deadline.Token).AsTask();
            await deadline.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish);
        }
    }

    private static Task<OutboxPublishResult> Within(ValueTask<OutboxPublishResult> publish) => publish.AsTask().WaitAsync(TimeSpan.FromSeconds(30));

    [Fact]
    public async Task SixteenTimedOutSends_RefuseTheNextToThatDestination_UntilTheBrokerAnswers()
    {
        await using var setup = await CreateAsync();
        var (channel, publisher) = (setup.Channel, setup.Publisher);
        await TimeOutAsync(publisher, Sick, 16);
        Assert.Equal(16, channel.Published);

        var refused = publisher.PublishAsync(Message(Sick));
        Assert.True(refused.IsCompleted, "A send to the destination with 16 unanswered sends past their deadline is refused at once.");
        var result = await refused;
        Assert.Equal(OutboxPublishStatus.Unavailable, result.Status);
        Assert.Contains("'sick'", result.Error);
        Assert.Equal(16, channel.Published);

        // Another destination on the same channel still goes out.
        var healthy = publisher.PublishAsync(Message(Well));
        Assert.Equal(17, channel.Published);
        await channel.AckAsync(17);
        Assert.Equal(OutboxPublishStatus.Published, (await Within(healthy)).Status);

        // A late answer gives the destination back.
        await channel.AckAsync(16, multiple: true);
        var again = publisher.PublishAsync(Message(Sick));
        Assert.Equal(18, channel.Published);
        await channel.AckAsync(18);
        Assert.Equal(OutboxPublishStatus.Published, (await Within(again)).Status);
    }

    [Fact]
    public async Task OneTimedOutSend_CapsTheDestinationAt31Unanswered()
    {
        await using var setup = await CreateAsync();
        var (channel, publisher) = (setup.Channel, setup.Publisher);
        await TimeOutAsync(publisher, Sick, 1);
        var waiting = Enumerable.Range(0, 30).Select(_ => publisher.PublishAsync(Message(Sick)).AsTask()).ToArray();
        Assert.Equal(31, channel.Published);

        var result = await Within(publisher.PublishAsync(Message(Sick)));
        Assert.Equal(OutboxPublishStatus.Unavailable, result.Status);
        Assert.Equal(31, channel.Published);

        await channel.AckAsync(31, multiple: true);
        Assert.All(await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(30)), each => Assert.Equal(OutboxPublishStatus.Published, each.Status));
    }

    [Fact]
    public async Task TwoKeysOfOneQueue_ShareTheLimitOf16TimedOutSendsOnTheChannel()
    {
        await using var setup = await CreateAsync();
        var (channel, publisher) = (setup.Channel, setup.Publisher);
        await TimeOutAsync(publisher, Sick, 10);
        await TimeOutAsync(publisher, SickByAnotherKey, 6);
        Assert.Equal(16, channel.Published);

        Assert.Equal(OutboxPublishStatus.Unavailable, (await Within(publisher.PublishAsync(Message(Sick)))).Status);
        Assert.Equal(OutboxPublishStatus.Unavailable, (await Within(publisher.PublishAsync(Message(SickByAnotherKey)))).Status);
        Assert.Equal(16, channel.Published);
    }

    [Fact]
    public async Task ADestinationWithManyInFlightAndNoneTimedOut_IsNeverRefused()
    {
        await using var setup = await CreateAsync();
        var (channel, publisher) = (setup.Channel, setup.Publisher);
        // Beside a destination that is refused.
        await TimeOutAsync(publisher, Sick, 16);
        var healthy = Enumerable.Range(0, 200).Select(_ => publisher.PublishAsync(Message(Well)).AsTask()).ToArray();
        Assert.Equal(216, channel.Published);
        for (ulong tag = 17; tag <= 216; tag++) await channel.AckAsync(tag);
        Assert.All(await Task.WhenAll(healthy).WaitAsync(TimeSpan.FromSeconds(30)), each => Assert.Equal(OutboxPublishStatus.Published, each.Status));
    }

    [Fact]
    public async Task ABatch_RefusesTheStalledDestination_AndSendsTheRest()
    {
        await using var setup = await CreateAsync();
        var (channel, publisher) = (setup.Channel, setup.Publisher);
        await TimeOutAsync(publisher, Sick, 16);
        OutboxStoredMessage[] batch = [Message(Sick), Message(Well), Message(Sick), Message(Well)];
        var results = Enumerable.Repeat(OutboxPublishResult.NotSent, batch.Length).ToArray();

        var publishing = publisher.PublishBatchAsync(batch, results, maxInFlight: 16).AsTask();
        await Polling.WaitUntil(() => channel.Published == 18, "both healthy messages are sent");
        await channel.AckAsync(17);
        await channel.AckAsync(18);
        await publishing.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal([OutboxPublishStatus.Unavailable, OutboxPublishStatus.Published, OutboxPublishStatus.Unavailable, OutboxPublishStatus.Published],
            results.Select(each => each.Status));
        Assert.Equal(18, channel.Published);
    }
}
