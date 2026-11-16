using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary><see cref="OutboxMessageIds.EnsureTimeOrdered"/>'s range, checked on ticks. No database.</summary>
public sealed class OutboxMessageIdsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 0, 0, 5, 250, TimeSpan.Zero);
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(1);

    [Fact]
    public void EnsureTimeOrdered_AcceptsTheBoundsAndRejectsOneMillisecondPastThem()
    {
        var age = TimeSpan.FromDays(7);
        OutboxMessageIds.EnsureTimeOrdered(OutboxMessageIds.New(Now + Skew), Now, Skew, age);
        OutboxMessageIds.EnsureTimeOrdered(OutboxMessageIds.New(Now - age), Now, Skew, age);
        OutboxMessageIds.EnsureTimeOrdered(OutboxMessageIds.New(OutboxMessageIds.MinTimestamp), Now, Skew);
        Assert.Throws<ArgumentException>(() => OutboxMessageIds.EnsureTimeOrdered(OutboxMessageIds.New(Now + Skew + TimeSpan.FromMilliseconds(1)), Now, Skew, age));
        Assert.Throws<ArgumentException>(() => OutboxMessageIds.EnsureTimeOrdered(OutboxMessageIds.New(Now - age - TimeSpan.FromMilliseconds(1)), Now, Skew, age));
        Assert.Throws<ArgumentException>(() => OutboxMessageIds.EnsureTimeOrdered(OutboxMessageIds.New(OutboxMessageIds.MinTimestamp.AddMilliseconds(-1)), Now, Skew));
        // A local offset changes nothing: the check reads UTC.
        OutboxMessageIds.EnsureTimeOrdered(OutboxMessageIds.New(Now + Skew), Now.ToOffset(TimeSpan.FromHours(-8)), Skew);
    }

    /// <summary>The DateTimeOffset arithmetic threw ArgumentOutOfRangeException here; ticks widen the range instead.</summary>
    [Fact]
    public void EnsureTimeOrdered_WithAnAbsurdSkewOrAge_DoesNotThrowForAValidId()
    {
        OutboxMessageIds.EnsureTimeOrdered(OutboxMessageIds.New(Now), Now, TimeSpan.MaxValue);
        OutboxMessageIds.EnsureTimeOrdered(OutboxMessageIds.New(Now), DateTimeOffset.MaxValue, TimeSpan.MaxValue);
        OutboxMessageIds.EnsureTimeOrdered(OutboxMessageIds.New(OutboxMessageIds.MinTimestamp), Now, Skew, TimeSpan.MaxValue);
        // A rejected id still gets an ArgumentException, whose message formats the clamped bounds.
        Assert.Throws<ArgumentException>(() => OutboxMessageIds.EnsureTimeOrdered(Guid.Empty, Now, TimeSpan.MaxValue, TimeSpan.MaxValue));
    }
}
