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

    public void SignalNewMessages() => _channel.Writer.TryWrite(0);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask WaitAsync(CancellationToken ct)
    {
        // The reader reuses its one wait object only for a token that cannot be canceled, so a stop ends the wait with a
        // signal instead. A signal it leaves behind costs at most one extra read.
        using (ct.UnsafeRegister(static notifier => ((OutboxNotifier)notifier!).SignalNewMessages(), this))
            await _channel.Reader.ReadAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
    }
}
