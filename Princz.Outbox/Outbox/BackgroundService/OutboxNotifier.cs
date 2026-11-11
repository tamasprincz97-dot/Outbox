using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Princz.Outbox.Outbox.BackgroundService;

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
    public async ValueTask WaitAsync(CancellationToken ct) => await _channel.Reader.ReadAsync(ct);
}
