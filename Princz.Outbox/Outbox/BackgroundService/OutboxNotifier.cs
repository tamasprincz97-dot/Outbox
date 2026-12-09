using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Princz.Outbox;

/// <summary>A bounded in-process notification channel shared by producers and the local worker. The default notifier.</summary>
public sealed class OutboxNotifier : IOutboxNotifier
{
    private readonly Channel<byte> _channel = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        AllowSynchronousContinuations = false
    });

    // 1 from the signal that writes the wake until the reader takes it: later signals skip the channel's lock, which every
    // producer commit would otherwise take. A producer preempted between the flag and the write delays one wake; the poll
    // bounds that.
    private int _pending;

    public void SignalNewMessages()
    {
        if (Volatile.Read(ref _pending) != 0 || Interlocked.Exchange(ref _pending, 1) != 0) return;
        _channel.Writer.TryWrite(0);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    public async ValueTask WaitAsync(CancellationToken ct)
    {
        await _channel.Reader.ReadAsync(ct);
        // After the read and before the caller reads the store (a full fence): a signal skipped before this point is covered
        // by that read, and one after it writes the next wake.
        Interlocked.Exchange(ref _pending, 0);
    }
}
