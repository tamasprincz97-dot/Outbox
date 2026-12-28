using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Xunit;
using static Princz.Outbox.Test.TestCases.RabbitMqPublisherFastPathTests;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The confirm waiters of one channel while some sends to a destination stay unanswered past their deadline and healthy
/// traffic goes on beside them: what they hold stays bounded by the sends really unanswered, a late answer still gives the
/// destination back, and it never settles another message.
/// </summary>
public sealed class RabbitMqConfirmRingTests
{
    private static readonly CachedString NoExchange = new("");
    private static readonly CachedString SickKey = new("sick");
    private static readonly CachedString WellKey = new("well");

    private static OutboxStoredMessage Message() =>
        new(Guid.NewGuid(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

    private static RabbitMqConfirmedChannel.ConfirmWaiter Arm(RabbitMqConfirmedChannel confirms, ulong sequence, CachedString key,
        OutboxStoredMessage? message = null) =>
        confirms.Arm(sequence, NoExchange, key, message ?? Message(), "application/octet-stream", null, "1", null);

    /// <summary>Sends <paramref name="count"/> messages to "sick" from <paramref name="first"/> on, each past its deadline at once.</summary>
    private static async Task AbandonAsync(RabbitMqConfirmedChannel confirms, ulong first, int count)
    {
        for (var sequence = first; sequence < first + (ulong)count; sequence++)
        {
            using var deadline = new CancellationTokenSource();
            var waiting = Arm(confirms, sequence, SickKey).WaitAsync(deadline.Token).AsTask();
            await deadline.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
    }

    /// <summary>Healthy sends to "well", one in flight at a time, each confirmed singly.</summary>
    private static async Task HealthyAsync(RabbitMqConfirmedChannel confirms, ConfirmingChannel channel, ulong first, ulong last)
    {
        for (var sequence = first; sequence <= last; sequence++)
        {
            var waiting = Arm(confirms, sequence, WellKey).WaitAsync(CancellationToken.None).AsTask();
            await channel.AckAsync(sequence);
            await waiting;
        }
    }

    private static void AssertSickRefused(RabbitMqConfirmedChannel confirms, ulong sequence) =>
        Assert.Throws<RabbitMqDestinationStalledException>(() => Arm(confirms, sequence, SickKey));

    private static (ConfirmingChannel Channel, RabbitMqConfirmedChannel Confirms) Create()
    {
        var channel = new ConfirmingChannel(capacity: 10, nack: null) { Paused = true };
        return (channel, new RabbitMqConfirmedChannel(channel, zeroCopy: false));
    }

    // 4096 = 64 * 64, so 4161 takes the slot of sequence 1 in a ring of any size up to 64.
    private const ulong LastHealthy = 4160, Colliding = 4161;

    [Fact]
    public async Task SixteenAbandonedSends_BesideSteadyHealthyTraffic_KeepTheRingAtItsFirstSize()
    {
        var (channel, confirms) = Create();
        using var _ = channel;
        await AbandonAsync(confirms, 1, RabbitMqConfirmedChannel.MaxAbandoned);
        await HealthyAsync(confirms, channel, 17, LastHealthy);

        Assert.Equal(RabbitMqConfirmedChannel.InitialPendingSlots, confirms.PendingSlots);
        AssertSickRefused(confirms, Colliding);
    }

    [Fact]
    public async Task LateSingleAcks_GiveTheDestinationBack_AndSettleNoOtherMessage()
    {
        var (channel, confirms) = Create();
        using var _ = channel;
        await AbandonAsync(confirms, 1, RabbitMqConfirmedChannel.MaxAbandoned);
        await HealthyAsync(confirms, channel, 17, LastHealthy);
        var colliding = Arm(confirms, Colliding, WellKey);
        var waiting = colliding.WaitAsync(CancellationToken.None).AsTask();

        for (ulong sequence = 1; sequence <= 16; sequence++) await channel.AckAsync(sequence);

        Assert.False(waiting.IsCompleted, "A late ack settled the message that took its slot.");
        var again = Arm(confirms, Colliding + 1, SickKey).WaitAsync(CancellationToken.None).AsTask();
        await channel.AckAsync(Colliding);
        await channel.AckAsync(Colliding + 1);
        await Task.WhenAll(waiting, again).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ALateMultipleAck_SettlesTheAbandonedSendsAndTheOneInFlight()
    {
        var (channel, confirms) = Create();
        using var _ = channel;
        await AbandonAsync(confirms, 1, RabbitMqConfirmedChannel.MaxAbandoned);
        await HealthyAsync(confirms, channel, 17, LastHealthy);
        var waiting = Arm(confirms, Colliding, WellKey).WaitAsync(CancellationToken.None).AsTask();
        var later = Arm(confirms, Colliding + 1, WellKey).WaitAsync(CancellationToken.None).AsTask();

        await channel.AckAsync(Colliding, multiple: true);

        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(later.IsCompleted, "A multiple-ack settled a message past its tag.");
        var again = Arm(confirms, Colliding + 2, SickKey).WaitAsync(CancellationToken.None).AsTask();
        await channel.AckAsync(Colliding + 2, multiple: true);
        await Task.WhenAll(later, again).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task LateNacks_GiveTheDestinationBack()
    {
        var (channel, confirms) = Create();
        using var _ = channel;
        await AbandonAsync(confirms, 1, RabbitMqConfirmedChannel.MaxAbandoned);
        await HealthyAsync(confirms, channel, 17, 200);
        var waiting = Arm(confirms, 201, WellKey).WaitAsync(CancellationToken.None).AsTask();

        for (ulong sequence = 1; sequence <= 16; sequence++) await channel.NackAsync(sequence);

        Assert.False(waiting.IsCompleted, "A late nack settled another message.");
        var again = Arm(confirms, 202, SickKey).WaitAsync(CancellationToken.None).AsTask();
        await channel.AckAsync(202);
        await again.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AReturn_ReachesAMessageInFlight_AndALateOneMarksNoOther()
    {
        var (channel, confirms) = Create();
        using var _ = channel;
        var abandoned = Message();
        using (var deadline = new CancellationTokenSource())
        {
            var stalled = Arm(confirms, 1, SickKey, abandoned).WaitAsync(deadline.Token).AsTask();
            await deadline.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stalled);
        }
        await HealthyAsync(confirms, channel, 2, 200);
        var returned = Message();
        var inFlight = Arm(confirms, 201, WellKey, returned).WaitAsync(CancellationToken.None).AsTask();
        var other = Arm(confirms, 202, WellKey).WaitAsync(CancellationToken.None).AsTask();

        await channel.ReturnAsync(abandoned.Id);
        await channel.AckAsync(1);
        await channel.ReturnAsync(returned.Id);
        await channel.AckAsync(201);
        await channel.AckAsync(202);

        await Assert.ThrowsAsync<PublishReturnException>(() => inFlight.WaitAsync(TimeSpan.FromSeconds(10)));
        await other.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// The first try of a row passed its deadline unanswered and the retry of the same row is in flight beside it: the
    /// retry's return is the retry's, so its ack does not read Published and the row is not completed.
    /// </summary>
    [Fact]
    public async Task AReturn_OfARetry_BesideItsUnansweredFirstTry_ReachesTheRetry()
    {
        var (channel, confirms) = Create();
        using var _ = channel;
        var row = Message();
        using (var deadline = new CancellationTokenSource())
        {
            var first = Arm(confirms, 1, SickKey, row).WaitAsync(deadline.Token).AsTask();
            await deadline.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }
        var retry = Arm(confirms, 2, SickKey, row).WaitAsync(CancellationToken.None).AsTask();

        await channel.ReturnAsync(row.Id);
        await channel.AckAsync(2);

        await Assert.ThrowsAsync<PublishReturnException>(() => retry.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task AShutdown_EndsTheMessagesInFlight_WithAbandonedSendsSetAside()
    {
        var (channel, confirms) = Create();
        using var _ = channel;
        await AbandonAsync(confirms, 1, RabbitMqConfirmedChannel.MaxAbandoned);
        await HealthyAsync(confirms, channel, 17, 200);
        var waiting = Arm(confirms, 201, WellKey).WaitAsync(CancellationToken.None).AsTask();

        await channel.ShutDownAsync(new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "CONNECTION_FORCED"));

        await Assert.ThrowsAsync<OperationInterruptedException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Throws<OperationInterruptedException>(() => Arm(confirms, 202, WellKey));
        // A confirm after the shutdown finds nothing to settle.
        await channel.AckAsync(16, multiple: true);
    }
}
