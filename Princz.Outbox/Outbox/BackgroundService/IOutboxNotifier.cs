namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// Wakes the fresh-lane worker. Producers signal after a durable commit; the worker waits. Signals coalesce: any number of
/// them before a wait complete one wait. A missed signal costs latency only, because the worker also polls
/// (<see cref="Options.OutboxOptions.PollInterval"/>).
/// </summary>
public interface IOutboxNotifier
{
    /// <summary>Signals that new messages may be ready. Must not throw or block; it runs after the producer's commit.</summary>
    void SignalNewMessages();

    /// <summary>
    /// The worker's own wake-up (startup, poll, retry after an error): it must reach this process's waiter only. Defaults to
    /// <see cref="SignalNewMessages"/>; a notifier whose signal leaves the process overrides it.
    /// </summary>
    void Wake() => SignalNewMessages();

    /// <summary>Completes when a signal arrived since the previous wait completed, or at once if one is pending.</summary>
    ValueTask WaitAsync(CancellationToken ct);
}
