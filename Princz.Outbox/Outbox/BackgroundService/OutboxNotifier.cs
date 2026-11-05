using System.Threading.Channels;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>A bounded notification channel shared by producers and the local worker.</summary>
public sealed class OutboxNotifier : IOutboxNotifier
{
    private readonly Channel<byte> _channel = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        AllowSynchronousContinuations = false
    });

    public void SignalNewMessages() => _channel.Writer.TryWrite(0);

    internal ValueTask<byte> WaitAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAsync(cancellationToken);
}
