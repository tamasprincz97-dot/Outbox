using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The writers' time-order check with one clock reading per unit of work (N21): an id under the kept upper bound skips the
/// clock, one above it reads the clock again, and a maximum age reads it for every id.
/// </summary>
public sealed class OutboxEventIdTests
{
    private static readonly TimeSpan Skew = OutboxOptions.DefaultMaxIdClockSkew;
    private static readonly DateTimeOffset Start = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);

    private static ProductAddedEvent Message(DateTimeOffset at) =>
        new() { Id = 1, Name = "clock", CreationDate = at.UtcDateTime, OutboxMessageId = OutboxMessageIds.New(at) };

    [Fact]
    public void IdsUnderTheKeptBound_ReadTheClockOnce()
    {
        var clock = new CountingClock(Start);
        long upper = 0;
        for (var i = 0; i < 100; i++)
            OutboxEventId.ForEnqueue(Message(Start.AddMilliseconds(-i)), clock, Skew, maxAge: null, ref upper);

        Assert.Equal(1, clock.Reads);
        Assert.Equal((Start + Skew).ToUnixTimeMilliseconds(), upper);
    }

    [Fact]
    public void IdAboveTheBound_ReadsTheClockAgain_AndAFutureIdIsStillRejected()
    {
        var clock = new CountingClock(Start);
        long upper = 0;
        OutboxEventId.ForEnqueue(Message(Start), clock, Skew, maxAge: null, ref upper);

        clock.Now = Start.AddMinutes(5);
        OutboxEventId.ForEnqueue(Message(Start.AddMinutes(5)), clock, Skew, maxAge: null, ref upper);
        Assert.Equal(2, clock.Reads);

        var keptUpper = upper;
        Assert.ThrowsAny<ArgumentException>(() => OutboxEventId.ForEnqueue(Message(clock.Now + Skew + TimeSpan.FromSeconds(1)), clock, Skew, maxAge: null, ref upper));
        Assert.Equal(keptUpper, upper);
        Assert.ThrowsAny<ArgumentException>(() => OutboxEventId.ForEnqueue(Message(OutboxMessageIds.MinTimestamp.AddMilliseconds(-1)), clock, Skew, maxAge: null, ref upper));
    }

    // The accepted risk: within one unit, a clock stepped backwards still accepts ids up to the bound of the earlier reading.
    [Fact]
    public void ClockSteppedBackwards_AcceptsIdsUpToTheEarlierBound()
    {
        var clock = new CountingClock(Start);
        long upper = 0;
        OutboxEventId.ForEnqueue(Message(Start), clock, Skew, maxAge: null, ref upper);

        clock.Now = Start.AddMinutes(-10);
        var late = Message(Start.AddSeconds(30));
        OutboxEventId.ForEnqueue(late, clock, Skew, maxAge: null, ref upper);
        Assert.Equal(1, clock.Reads);
        Assert.ThrowsAny<ArgumentException>(() => OutboxEventId.ForEnqueue(late, clock.Now, Skew));
    }

    [Fact]
    public void MaximumAge_ReadsTheClockForEveryId()
    {
        var clock = new CountingClock(Start);
        long upper = 0;
        var maxAge = TimeSpan.FromMinutes(1);
        var old = Message(Start.AddSeconds(-30));
        OutboxEventId.ForEnqueue(old, clock, Skew, maxAge, ref upper);
        OutboxEventId.ForEnqueue(Message(Start), clock, Skew, maxAge, ref upper);
        Assert.Equal(2, clock.Reads);

        clock.Now = Start.AddMinutes(1);
        Assert.ThrowsAny<ArgumentException>(() => OutboxEventId.ForEnqueue(old, clock, Skew, maxAge, ref upper));
    }

    // A skew past DateTimeOffset.MaxValue turns the future check off; the kept bound saturates instead of throwing.
    [Fact]
    public void AbsurdSkew_SaturatesTheBound()
    {
        var clock = new CountingClock(Start);
        long upper = 0;
        OutboxEventId.ForEnqueue(Message(Start), clock, TimeSpan.MaxValue, maxAge: null, ref upper);
        OutboxEventId.ForEnqueue(Message(Start.AddYears(5)), clock, TimeSpan.MaxValue, maxAge: null, ref upper);
        Assert.Equal(DateTimeOffset.MaxValue.ToUnixTimeMilliseconds(), upper);
        Assert.Equal(1, clock.Reads);
    }

    private sealed class CountingClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public int Reads { get; private set; }

        public override DateTimeOffset GetUtcNow()
        {
            Reads++;
            return Now;
        }
    }
}
