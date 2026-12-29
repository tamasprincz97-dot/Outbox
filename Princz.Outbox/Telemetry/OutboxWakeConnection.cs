using System.Diagnostics.Metrics;

namespace Princz.Outbox;

/// <summary>
/// One notifier's connection that hears commits, as <c>outbox.wake_connected</c> shows it. The notifier's loop holds it for as
/// long as it runs and calls <see cref="Set"/> at each change; only that loop uses it.
/// </summary>
internal sealed class OutboxWakeConnection : IDisposable
{
    internal static readonly Kind ListenNotify = new("listen_notify");
    internal static readonly Kind Wal = new("wal");

    private readonly Kind _kind;
    private bool _connected;

    internal OutboxWakeConnection(Kind kind)
    {
        _kind = kind;
        Interlocked.Increment(ref kind.Running);
    }

    internal void Set(bool connected)
    {
        if (_connected == connected) return;
        _connected = connected;
        Interlocked.Add(ref _kind.Connected, connected ? 1 : -1);
    }

    public void Dispose()
    {
        Set(false);
        Interlocked.Decrement(ref _kind.Running);
    }

    internal static IEnumerable<Measurement<int>> Read()
    {
        foreach (var kind in (Kind[])[ListenNotify, Wal])
        {
            var running = Volatile.Read(ref kind.Running);
            if (running > 0) yield return new(Volatile.Read(ref kind.Connected) >= running ? 1 : 0, new KeyValuePair<string, object?>("kind", kind.Name));
        }
    }

    /// <summary>The totals of all notifiers of one kind in this process.</summary>
    internal sealed class Kind(string name)
    {
        internal readonly string Name = name;
        internal int Running;
        internal int Connected;
    }
}
