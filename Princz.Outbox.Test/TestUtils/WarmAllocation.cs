namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// Measures what warm code allocates. Warm means promoted by tiered compilation: its call counting starts about 100 ms after
/// a method is first called, so a test that runs alone, or is the first to reach a path, can finish its warm-up and its
/// measurement in unoptimized code, which allocates where optimized code does not. A round warms up and measures again after
/// waiting past that delay; a real allocation per message stays in every round.
/// </summary>
internal static class WarmAllocation
{
    private const int Rounds = 10;
    private static readonly TimeSpan TierUpWait = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Runs <paramref name="round"/> (its own warm-up, then the measured loop) until it measures less than
    /// <paramref name="limit"/>, at most 10 times with a wait before each repeat, and returns the last measurement.
    /// </summary>
    internal static async Task<double> MeasureAsync(Func<Task<double>> round, double limit)
    {
        var measured = double.MaxValue;
        for (var i = 0; i < Rounds && measured >= limit; i++)
        {
            if (i > 0) await Task.Delay(TierUpWait);
            measured = await round();
        }
        return measured;
    }
}
