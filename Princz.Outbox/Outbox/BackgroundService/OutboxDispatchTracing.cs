using System.Diagnostics;

namespace Princz.Outbox;

internal static class OutboxDispatchTracing
{
    // The local harness needs a shared monotonic clock and a batch-to-delivery join. Keep both out of exported phase events.
    internal static bool CaptureLocalTimings(Activity activity) => activity.GetTagItem("outbox.capture_local_timings") is true;

    internal static void AddPhase(Activity activity, string name, long timestamp)
    {
        activity.AddEvent(new ActivityEvent(name, DateTimeOffset.UtcNow - Stopwatch.GetElapsedTime(timestamp)));
        if (CaptureLocalTimings(activity)) activity.SetCustomProperty(name, timestamp);
    }

    internal static void RecordWorkerWake()
    {
        if (!OutboxInstrumentation.ActivitySource.HasListeners()) return;
        var timestamp = Stopwatch.GetTimestamp();
        using var wake = OutboxInstrumentation.ActivitySource.StartActivity("outbox.worker.wake");
        if (wake is { IsAllDataRequested: true }) AddPhase(wake, "outbox.worker.wake", timestamp);
    }
}
