using Outbox.EndToEnd;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The end-to-end benchmark's commit-freeze detector (benchmarks/Outbox.EndToEnd/CommitFreezes.cs).</summary>
public sealed class CommitFreezesTests
{
    /// <summary>Commit times every <paramref name="step"/> ms from <paramref name="from"/> to <paramref name="to"/>, both included.</summary>
    private static IEnumerable<double> Steady(double from, double to, double step = 5)
    {
        for (var at = from; at <= to; at += step) yield return at;
    }

    [Fact]
    public void SteadyStream_HasNoFreeze()
    {
        var result = CommitFreezes.Measure(Steady(0, 2000), 2);

        Assert.Equal(0, result.Freezes);
        Assert.Equal(0, result.FrozenMs);
        Assert.Equal(0, result.StalledSeconds);
        Assert.Equal([0, 0], result.FrozenMsBySecond);
    }

    [Theory]
    [InlineData(108, 0, 0)]
    [InlineData(108.5, 1, 8.5)]
    public void OnlyAGapAboveEightMilliseconds_IsAFreeze(double resumesAt, int freezes, double frozenMs)
    {
        var result = CommitFreezes.Measure([.. Steady(0, 100), .. Steady(resumesAt, 1000), 1000], 1);

        Assert.Equal(freezes, result.Freezes);
        Assert.Equal(frozenMs, result.FrozenMs);
    }

    [Fact]
    public void FreezeAcrossASecondBoundary_IsSplit()
    {
        var result = CommitFreezes.Measure([.. Steady(0, 850), .. Steady(1050, 2000)], 2);

        Assert.Equal(1, result.Freezes);
        Assert.Equal(200, result.FrozenMs);
        Assert.Equal([150, 50], result.FrozenMsBySecond);
        Assert.Equal(1, result.StalledSeconds);
    }

    [Fact]
    public void FreezeOverSeveralSeconds_FillsTheSecondsBetween()
    {
        var result = CommitFreezes.Measure([.. Steady(0, 950), .. Steady(3025, 4000)], 4);

        Assert.Equal(1, result.Freezes);
        Assert.Equal([50, 1000, 1000, 25], result.FrozenMsBySecond);
        Assert.Equal(2, result.StalledSeconds);
    }

    [Theory]
    [InlineData(560, 0)]
    [InlineData(560.5, 1)]
    public void SecondIsStalled_OnlyAboveAHundredMilliseconds(double secondFreezeEnds, int stalledSeconds)
    {
        // Two freezes in one second: 40 ms and 60 or 60.5 ms.
        var result = CommitFreezes.Measure(
            [.. Steady(0, 200), .. Steady(240, 500), .. Steady(secondFreezeEnds, 1000), 1000], 1);

        Assert.Equal(2, result.Freezes);
        Assert.Equal(stalledSeconds, result.StalledSeconds);
    }

    [Fact]
    public void UnsortedInput_GivesTheSameResult()
    {
        double[] sorted = [.. Steady(0, 850), .. Steady(1050, 2000)];
        var shuffled = sorted.ToArray();
        new Random(1).Shuffle(shuffled);

        Assert.Equivalent(CommitFreezes.Measure(sorted, 2), CommitFreezes.Measure(shuffled, 2), strict: true);
    }

    [Fact]
    public void NoCommits_FreezeTheWholeWindow()
    {
        var result = CommitFreezes.Measure([], 1.5);

        Assert.Equal(1, result.Freezes);
        Assert.Equal(1500, result.FrozenMs);
        Assert.Equal([1000, 500], result.FrozenMsBySecond);
        Assert.Equal(2, result.StalledSeconds);
    }

    [Fact]
    public void WindowEdges_CountAndCommitsOutsideAreIgnored()
    {
        // -5 and 1000 lie outside [0, 1000): neither may shorten or lengthen the stretch at its edge.
        var result = CommitFreezes.Measure([-5, .. Steady(20, 970), 1000, 1300], 1);

        Assert.Equal(2, result.Freezes);
        Assert.Equal([50], result.FrozenMsBySecond);
        Assert.Equal(50, result.FrozenMs);
    }
}
