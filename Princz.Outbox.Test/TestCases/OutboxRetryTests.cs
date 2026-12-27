using System.Runtime.CompilerServices;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary><see cref="OutboxRetry"/> keeps its delay as ticks and a flag, behind the same public surface. No database.</summary>
public sealed class OutboxRetryTests
{
    [Fact]
    public void Layout_IsFortyBytes_OnA64BitProcess()
    {
        // Guid 16, reference 8, ticks 8, count 4, flag 1, padded to 8. The size is pinned for 64-bit references only.
        if (!Environment.Is64BitProcess) return;
        Assert.Equal(40, Unsafe.SizeOf<OutboxRetry>());
    }

    /// <summary>The count a store saves: one more than the row's for a failure, unchanged for a deferral.</summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(4, 5)]
    [InlineData(-1, 0)]
    public void NextRetryCount_IsTheCountToStore(int retryCount, int stored) =>
        Assert.Equal(stored, new OutboxRetry(Guid.CreateVersion7(), retryCount, "broker said no", null).NextRetryCount);

    [Fact]
    public void RetryAfter_RoundTripsNullAndAValue_ThroughEqualityWithAndDeconstruct()
    {
        var id = Guid.CreateVersion7();
        var delay = TimeSpan.FromTicks(123_456_789);
        var retry = new OutboxRetry(id, 2, "broker said no", delay);
        Assert.Equal(delay, retry.RetryAfter);
        Assert.Equal(new OutboxRetry(id, 2, "broker said no", delay), retry);

        var deadLetter = retry with { RetryAfter = null };
        Assert.Null(deadLetter.RetryAfter);
        Assert.NotEqual(retry, deadLetter);
        Assert.Equal(new OutboxRetry(id, 2, "broker said no", null), deadLetter);
        Assert.Equal(new OutboxRetry(id, 2, "broker said no", null).GetHashCode(), deadLetter.GetHashCode());
        // A zero delay is a value, not a dead letter.
        Assert.NotEqual(deadLetter, deadLetter with { RetryAfter = TimeSpan.Zero });
        Assert.Equal(retry, deadLetter with { RetryAfter = delay });

        var (deconstructedId, count, error, after) = retry;
        Assert.Equal((id, 2, "broker said no", (TimeSpan?)delay), (deconstructedId, count, error, after));
        Assert.Equal(id, (retry with { RetryCount = 3 }).Id);
        Assert.Contains("RetryAfter = ", retry.ToString(), StringComparison.Ordinal);
    }
}
