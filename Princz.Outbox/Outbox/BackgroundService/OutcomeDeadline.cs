using System.Runtime.InteropServices;
using Microsoft.Extensions.ObjectPool;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>Bounds the save phase while allowing confirmed outcomes to survive a host stop.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly struct OutcomeDeadline : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(5);
    private static readonly ObjectPool<CancellationTokenSource> Sources =
        new DefaultObjectPoolProvider().Create(new DefaultPooledObjectPolicy<CancellationTokenSource>());

    private readonly CancellationTokenSource _source;
    private readonly CancellationTokenRegistration _hostStop;
    private readonly bool _reusable;

    internal OutcomeDeadline(bool reusable, CancellationToken ct)
    {
        _reusable = reusable;
        _source = reusable ? Sources.Get() : new CancellationTokenSource();
        _source.CancelAfter(Timeout);
        _hostStop = ct.UnsafeRegister(static state => ((CancellationTokenSource)state!).CancelAfter(ShutdownGrace), _source);
    }

    internal CancellationToken Token => _source.Token;

    public void Dispose()
    {
        // Wait for any host callback before resetting or freeing the source. TryReset also disarms its timer.
        _hostStop.Dispose();
        if (_reusable && _source.TryReset())
            Sources.Return(_source);
        else
            _source.Dispose();
    }
}
