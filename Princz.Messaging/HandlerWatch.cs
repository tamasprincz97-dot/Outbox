namespace Princz.Messaging;

/// <summary>Watches the handler of one worker from outside, because a handler that never returns also never gives its thread back.
/// First it cancels the token; then it says that the handler is left behind.</summary>
/// <remarks>The timer is not set for each message. It looks when the time of the first can be over, and then waits for the rest of the present
/// one. So a healthy message costs two short locks and no memory.</remarks>
internal sealed class HandlerWatch : IDisposable
{
    private readonly TimeSpan _limit, _abortWait;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource _leftBehind = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ITimer? _timer;
    private CancellationTokenSource? _handling;
    private CancellationToken _stop;
    private long _since;
    private bool _running, _set, _canceled, _left;

    /// <param name="limit">The time of one handler. <see cref="Timeout.InfiniteTimeSpan"/> for none.</param>
    /// <param name="abortWait">How long it may still take after its token was canceled.</param>
    /// <param name="time">The clock.</param>
    internal HandlerWatch(TimeSpan limit, TimeSpan abortWait, TimeProvider time)
    {
        (_limit, _abortWait, _time) = (limit, abortWait, time);
        if (limit != Timeout.InfiniteTimeSpan)
            _timer = time.CreateTimer(static watch => ((HandlerWatch)watch!).Look(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Ends when a handler is left behind. Its worker must then not be waited for, and nothing that it uses may be used again.</summary>
    internal Task LeftBehind => _leftBehind.Task;

    /// <summary>A handler begins.</summary>
    /// <param name="stop">Canceled when the service no longer waits for its handlers. From then on none is left behind.</param>
    /// <returns>The token for the handler.</returns>
    internal CancellationToken Begin(CancellationToken stop)
    {
        if (_timer is null) return stop;
        lock (_lock)
        {
            if (_handling is null || _stop != stop)
            {
                _handling?.Dispose();
                (_handling, _stop) = (CancellationTokenSource.CreateLinkedTokenSource(stop), stop);
            }
            (_running, _since) = (true, _time.GetTimestamp());
            if (!_set) Set(_limit);
            return _handling.Token;
        }
    }

    /// <summary>The handler has returned.</summary>
    /// <param name="canceled">Whether it was over its time.</param>
    /// <returns>False when it was left behind: somebody else has settled its group.</returns>
    internal bool End(out bool canceled)
    {
        lock (_lock)
        {
            (_running, canceled) = (false, _canceled);
            if (_left) return false;
            if (!canceled) return true;
            // The timer is set for the end of this one, which can be later than that of the next.
            _canceled = _set = false;
            _handling!.Dispose();
            _handling = null;
            return true;
        }
    }

    private void Look()
    {
        lock (_lock)
        {
            _set = false;
            if (!_running || _left || _stop.IsCancellationRequested) return;
            var rest = (_canceled ? _abortWait : _limit) - _time.GetElapsedTime(_since);
            if (rest > TimeSpan.Zero)
            {
                Set(rest);
                return;
            }
            if (_canceled)
            {
                _left = true;
                _leftBehind.SetResult();
                return;
            }
            (_canceled, _since) = (true, _time.GetTimestamp());
            // What waits for the token runs elsewhere: it is code of the handler, which can block or throw.
            _ = _handling!.CancelAsync().ContinueWith(static canceled => canceled.Exception, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            Set(_abortWait);
        }
    }

    // In whole milliseconds, as the timer counts, and not zero, or it would run in a circle for the last part of one.
    private void Set(TimeSpan rest)
    {
        _set = true;
        _timer!.Change(TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(rest.TotalMilliseconds))), Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        _timer?.Dispose();
        lock (_lock)
        {
            _handling?.Dispose();
            _handling = null;
        }
    }
}
