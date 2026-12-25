namespace Princz.Outbox;

/// <summary>
/// The time limit of one phase of a batch (read, publish or save): a token that fires when the limit passes or the host
/// stops. Reused from phase to phase and batch to batch, so a warm batch allocates no source, timer or registration.
/// </summary>
/// <remarks>
/// <para>
/// One phase at a time: <see cref="Start"/>, the phase's calls, <see cref="Stop"/>. Stop is called after those calls have
/// returned.
/// </para>
/// <para>
/// A canceled token never goes back to live, so a source that fired is replaced, and its token stays canceled for whoever
/// still holds it. A source that did not fire is reset. After <see cref="CancellationTokenSource.TryReset"/> returned true
/// its timer can no longer fire, but it may have fired during that call, so Stop then checks the source as well. Stop
/// removes the host-stop registration first (waiting for a callback that is running), so nothing of a stopped phase can
/// cancel a later one.
/// </para>
/// <para>
/// A reset source hands the next phase the same token. Whoever keeps a token after its call has returned therefore sees a
/// later phase's limit; the publisher and store contracts say not to.
/// </para>
/// </remarks>
#pragma warning disable CA1001 // Pooled for the dispatcher's lifetime and never disposed: between phases its source has no armed timer and no registration.
internal sealed class OutboxPhaseDeadline
#pragma warning restore CA1001
{
    private CancellationTokenSource _source = new();
    private CancellationTokenRegistration _hostStop;
    private TimeSpan _graceAfterStop;

    /// <summary>
    /// Starts a phase. The token fires after <paramref name="limit"/>, or when <paramref name="hostStop"/> fires: at once,
    /// or <paramref name="graceAfterStop"/> later for a phase that has to finish after a host stop.
    /// </summary>
    internal CancellationToken Start(TimeSpan limit, CancellationToken hostStop, TimeSpan graceAfterStop = default)
    {
        _graceAfterStop = graceAfterStop;
        _source.CancelAfter(limit);
        // Runs here and now when the host has already stopped.
        // ! The state is this deadline, passed in the same call.
        _hostStop = hostStop.UnsafeRegister(static state => ((OutboxPhaseDeadline)state!).OnHostStop(), this);
        return _source.Token;
    }

    /// <summary>Ends the phase: its limit and a host stop no longer fire the token. Safe to call when no phase is running.</summary>
    internal void Stop()
    {
        _hostStop.Dispose();
        _hostStop = default;
        // A limit that passes inside TryReset clears the source's timer, and TryReset takes a source without a timer for one
        // that can be reset. The source is marked as canceled before its timer is cleared, so this check always sees it.
        if (_source.TryReset() && !_source.IsCancellationRequested) return;
        _source.Dispose();
#pragma warning disable ZA1102 // The field owns it: the source it replaces was disposed on the line above.
        _source = new CancellationTokenSource();
#pragma warning restore ZA1102
    }

    private void OnHostStop()
    {
        if (_graceAfterStop > TimeSpan.Zero) _source.CancelAfter(_graceAfterStop);
        else _source.Cancel();
    }
}
