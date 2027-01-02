namespace Princz.Messaging;

/// <summary>Lets one line a minute through, for all workers of one queue.</summary>
internal sealed class KeyWaitLog
{
    private static readonly TimeSpan Pause = TimeSpan.FromMinutes(1);

    // Zero before the first line.
    private long _last;

    internal bool Allows(TimeProvider time)
    {
        var now = time.GetTimestamp();
        var last = Volatile.Read(ref _last);
        // Of two workers at the same time, one writes the line.
        return (last == 0 || time.GetElapsedTime(last, now) >= Pause) && Interlocked.CompareExchange(ref _last, now, last) == last;
    }
}
