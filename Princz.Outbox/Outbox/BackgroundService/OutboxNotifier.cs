using Princz.Outbox.Threading;

namespace Princz.Outbox;

/// <summary>An in-process notification signal shared by producers and the local worker. The default notifier.</summary>
/// <remarks>
/// Signals before a wake coalesce into it, and so do signals after a wake is handed to the worker and before its wait
/// completes: the worker reads the store after it resumes, which covers them. A signal after the wait completed makes the
/// next wake, whether or not the worker has read the completed wait yet, as the channel notifier it replaced did.
/// A signal while one is pending is one volatile read, so a producer commit takes no lock then.
/// </remarks>
public sealed class OutboxNotifier : IOutboxNotifier
{
    // Replaced a bounded Channel<byte>(1) with a pending flag in front of it: a suspended wait with a cancelable token (the
    // host's stopping token) allocated about 624 B there and nothing here (docs/performance/protopromise-adoption-candidates-2026-12-09.md).
    private readonly AsyncWakeEvent _wake = new();

    public void SignalNewMessages() => _wake.Set();

    /// <summary>Waits for the next wake. Await the result exactly once before calling again.</summary>
    public ValueTask WaitAsync(CancellationToken ct) => _wake.WaitAsync(ct);
}
