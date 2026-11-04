namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>Coalesces local notifications after durable outbox commits.</summary>
public interface IOutboxNotifier
{
    void SignalNewMessages();
}
