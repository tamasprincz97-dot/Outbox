using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;

namespace Princz.Outbox;

/// <summary>Takes the wakes a <see cref="OutboxWakeRelay"/> hands to a running drain.</summary>
internal interface IOutboxWakeSink
{
    /// <summary>A wake arrived. Called under the relay's lock: must not block or call back into the relay.</summary>
    void OnWake();
}

/// <summary>
/// The background worker's one reader of the notifier, for more than one lane. A wake goes to the running drain when one is
/// attached, so an idle lane serves it during a hung batch, and to the worker otherwise. One long-lived loop awaits the
/// notifier, and the worker waits on a reused value-task source, so a wake allocates nothing beyond the notifier's own wait.
/// </summary>
internal sealed class OutboxWakeRelay(IOutboxNotifier notifier) : IValueTaskSource
{
    private readonly Lock _lock = new();
    private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
    private IOutboxWakeSink? _sink;
    private bool _pending;
    private bool _waiting;
    private ExceptionDispatchInfo? _ended;

    /// <summary>Reads the notifier until it throws: on the host's stop, or a failure the worker's wait then rethrows.</summary>
    internal async Task RunAsync(CancellationToken ct)
    {
        // Off the worker's start: a notifier whose wait completes synchronously must not spin on the host's StartAsync.
        await Task.Yield();
        try
        {
            while (true)
            {
                await notifier.WaitAsync(ct);
                OutboxDispatchTracing.RecordWorkerWake();
                lock (_lock)
                {
                    if (_sink is not null) _sink.OnWake();
                    else if (_waiting)
                    {
                        _waiting = false;
                        _core.SetResult(true);
                    }
                    else _pending = true;
                }
            }
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                _ended = ExceptionDispatchInfo.Capture(ex);
                if (_waiting)
                {
                    _waiting = false;
                    _core.SetException(ex);
                }
            }
        }
    }

    /// <summary>The worker's wait for the next wake no drain took. Await it exactly once before calling again.</summary>
    internal ValueTask WaitAsync()
    {
        lock (_lock)
        {
            _ended?.Throw();
            if (_pending)
            {
                _pending = false;
                return default;
            }
            _core.Reset();
            _waiting = true;
            return new ValueTask(this, _core.Version);
        }
    }

    /// <summary>Hands later wakes to <paramref name="sink"/>, and one that arrived since the worker's wait returned.</summary>
    internal void Attach(IOutboxWakeSink sink)
    {
        lock (_lock)
        {
            _sink = sink;
            if (!_pending) return;
            _pending = false;
            sink.OnWake();
        }
    }

    /// <summary>Wakes go to the worker again.</summary>
    internal void Detach()
    {
        lock (_lock) _sink = null;
    }

    void IValueTaskSource.GetResult(short token) => _core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}
