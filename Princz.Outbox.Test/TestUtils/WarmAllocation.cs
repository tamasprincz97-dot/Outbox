using System.Diagnostics;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// Measures what warm code allocates. Warm means promoted by tiered compilation: its call counting starts about 100 ms after
/// a method is first called, so a test that runs alone, or is the first to reach a path, can finish its warm-up and its
/// measurement in unoptimized code, which allocates where optimized code does not. A round warms up and measures again after
/// waiting past that delay; a real allocation per message stays in every round. The limit is a time, not a number of rounds:
/// promotion took more than 2 s in one CI run, and until then even the runtime's span searches allocate.
/// </summary>
internal static class WarmAllocation
{
    // Spent in full only by a test that fails.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TierUpWait = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Runs <paramref name="round"/> (its own warm-up, then the measured loop) until it measures less than
    /// <paramref name="limit"/>, for at most 30 seconds with a wait before each repeat, and returns the last measurement.
    /// </summary>
    internal static async Task<double> MeasureAsync(Func<Task<double>> round, double limit)
    {
        var started = Stopwatch.GetTimestamp();
        var measured = await round();
        while (measured >= limit && Stopwatch.GetElapsedTime(started) < Patience)
        {
            await Task.Delay(TierUpWait);
            measured = await round();
        }
        return measured;
    }
}
