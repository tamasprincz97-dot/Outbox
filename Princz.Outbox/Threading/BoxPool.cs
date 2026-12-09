namespace Princz.Outbox.Threading;

/// <summary>
/// A bounded stack of idle boxes shared by every thread, one instance per box type. A rent from an empty pool returns
/// null and the caller allocates; a return to a full pool drops the box.
/// </summary>
/// <remarks>
/// ponytail: one lock per box type, taken twice per operation. If <see cref="BoxPoolCounters.Contended"/> shows up, the
/// upgrade is a lock-free bounded array with an Interlocked index, still shared by all threads. Per-core stripes without
/// sharing would bring back the locality misses this pool exists to avoid.
/// </remarks>
internal sealed class BoxPool<TBox> where TBox : class
{
    /// <summary>Idle boxes kept per generated method, process-wide.</summary>
    private const int Capacity = 256;

    private readonly Lock _lock = new();
    private readonly TBox?[] _items = new TBox?[Capacity];
    private readonly string _name;
    private int _count;

    // Counters, all written under _lock.
    private long _rented;
    private long _missed;
    private long _returned;
    private long _dropped;
    private int _peakRetained;
    private long _peakOutstanding;
    private long _contended;

    /// <summary>Registers the pool with <see cref="BoxPoolDiagnostics"/> under <paramref name="name"/>.</summary>
    public BoxPool(string name)
    {
        _name = name;
        BoxPoolDiagnostics.Register(Snapshot);
    }

    /// <summary>An idle box, or null when the pool is empty.</summary>
    public TBox? TryRent()
    {
        Enter();
        try
        {
            _rented++;
            TBox? box = null;
            if (_count > 0)
            {
                box = _items[--_count];
                _items[_count] = null;
            }
            else
            {
                _missed++;
            }

            var outstanding = _rented - _returned;
            if (outstanding > _peakOutstanding) _peakOutstanding = outstanding;
            return box;
        }
        finally
        {
            _lock.Exit();
        }
    }

    /// <summary>Keeps <paramref name="box"/> for the next rent, or drops it when the pool is full.</summary>
    public void Return(TBox box)
    {
        Enter();
        try
        {
            _returned++;
            if (_count < _items.Length)
            {
                _items[_count++] = box;
                if (_count > _peakRetained) _peakRetained = _count;
            }
            else
            {
                _dropped++;
            }
        }
        finally
        {
            _lock.Exit();
        }
    }

    /// <summary>Counts the acquisitions that had to wait, then holds the lock.</summary>
    private void Enter()
    {
        if (_lock.TryEnter()) return;
        _lock.Enter();
        _contended++;
    }

    private BoxPoolCounters Snapshot()
    {
        lock (_lock)
            return new BoxPoolCounters(_name, _rented, _missed, _returned, _dropped, _count, _peakRetained, _peakOutstanding, _contended);
    }
}

/// <summary>The counters of one pool at one moment.</summary>
/// <param name="Name">The state machine type's full name; "total" for the sum over all pools.</param>
/// <param name="Rented">Rents attempted, hits and misses.</param>
/// <param name="Missed">Rents from an empty pool, so a new box was allocated.</param>
/// <param name="Returned">Returns attempted.</param>
/// <param name="Dropped">Returns to a full pool.</param>
/// <param name="Retained">Idle boxes held now.</param>
/// <param name="PeakRetained">Most idle boxes held at once. In the total, the sum of the pools' peaks.</param>
/// <param name="PeakOutstanding">Highest Rented minus Returned. In the total, the sum of the pools' peaks.</param>
/// <param name="Contended">Lock acquisitions that had to wait.</param>
internal readonly record struct BoxPoolCounters(string Name, long Rented, long Missed, long Returned, long Dropped, int Retained,
    int PeakRetained, long PeakOutstanding, long Contended);

/// <summary>Every pool's counters, ordered by name, and their sum.</summary>
internal sealed record BoxPoolSnapshot(IReadOnlyList<BoxPoolCounters> Pools, BoxPoolCounters Total);

/// <summary>The registry of every <see cref="BoxPool{TBox}"/> in the process. A pool registers when it is created.</summary>
internal static class BoxPoolDiagnostics
{
    private static readonly Lock s_lock = new();
    private static readonly List<Func<BoxPoolCounters>> s_pools = [];

    internal static void Register(Func<BoxPoolCounters> snapshot)
    {
        lock (s_lock) s_pools.Add(snapshot);
    }

    /// <summary>Reads each pool under its own lock, so the pools are not read at one common instant.</summary>
    public static BoxPoolSnapshot Snapshot()
    {
        var pools = new List<BoxPoolCounters>();
        lock (s_lock)
        {
            foreach (var snapshot in s_pools) pools.Add(snapshot());
        }

        pools.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        var total = new BoxPoolCounters("total", 0, 0, 0, 0, 0, 0, 0, 0);
        foreach (var p in pools)
        {
            total = total with
            {
                Rented = total.Rented + p.Rented,
                Missed = total.Missed + p.Missed,
                Returned = total.Returned + p.Returned,
                Dropped = total.Dropped + p.Dropped,
                Retained = total.Retained + p.Retained,
                PeakRetained = total.PeakRetained + p.PeakRetained,
                PeakOutstanding = total.PeakOutstanding + p.PeakOutstanding,
                Contended = total.Contended + p.Contended,
            };
        }

        return new BoxPoolSnapshot(pools, total);
    }
}
