namespace Outbox.EndToEnd;

/// <summary>
/// Finds the moments in which no commit of either kind (producer or business) completed. On disk the server can freeze
/// every commit for about 25 ms, some 15 times a second, for tens of seconds. A run mean hides that.
/// </summary>
/// <remarks>
/// The detector counts commits, so an option that changes the number of commits (group size, events per transaction)
/// changes its result a little. It is a covariate to compare runs by, not a reason to drop a run. It sees the commit times
/// the harness took, so a pause of the harness process looks the same as a pause of the server.
/// </remarks>
internal static class CommitFreezes
{
    /// <summary>A longer gap between two neighbouring commits is a freeze.</summary>
    private const double FreezeAboveMs = 8;

    /// <summary>A second that holds more freeze time than this is stalled.</summary>
    public const double StalledAboveMs = 100;

    /// <summary>Looks only inside the offer window, [0, <paramref name="windowSeconds"/>). The stretches from 0 to the first
    /// commit and from the last commit to the window's end count as gaps too. The time of a freeze is split over the whole
    /// seconds it overlaps.</summary>
    /// <param name="commitTimesMs">Milliseconds from the measured start, in any order.</param>
    /// <param name="windowSeconds">Length of the offer window.</param>
    public static (int Freezes, double FrozenMs, int StalledSeconds, double[] FrozenMsBySecond) Measure(
        IEnumerable<double> commitTimesMs, double windowSeconds)
    {
        var windowMs = windowSeconds * 1000;
        var bySecond = new double[(int)Math.Ceiling(windowSeconds)];
        var freezes = 0;
        double frozenMs = 0, previous = 0;
        foreach (var at in commitTimesMs.Where(at => at >= 0 && at < windowMs).Order().Append(windowMs))
        {
            if (at - previous > FreezeAboveMs)
            {
                freezes++;
                frozenMs += at - previous;
                for (var second = (int)(previous / 1000); second < bySecond.Length && second * 1000.0 < at; second++)
                    bySecond[second] += Math.Min(at, (second + 1) * 1000.0) - Math.Max(previous, second * 1000.0);
            }

            previous = at;
        }

        return (freezes, frozenMs, bySecond.Count(static frozen => frozen > StalledAboveMs), bySecond);
    }
}
