using System.Buffers;

namespace Princz.Outbox;

/// <summary>
/// Counts who still reads a batch's payload slab: the batch itself (one share) and every zero-copy send in flight.
/// A batch that ends while sends are in flight moves its slab here, and the last release returns it to the pool.
/// </summary>
internal sealed class OutboxPayloadHold : IDisposable
{
    // Starts at the batch's own share.
    private int _holds = 1;
    // Set before the batch drops its share, so whoever reaches zero sees it.
    private byte[]? _detached;

    /// <summary>Adds one hold. The owner to dispose is this object, so a hold allocates nothing.</summary>
    internal OutboxPayloadHold Retain()
    {
        Interlocked.Increment(ref _holds);
        return this;
    }

    /// <summary>
    /// Adds one hold unless the last one has already ended and the slab may be back in the pool. For a strict lease, whose
    /// caller can reach a hold that has gone stale.
    /// </summary>
    internal bool TryRetain()
    {
        var holds = Volatile.Read(ref _holds);
        while (holds > 0)
        {
            var seen = Interlocked.CompareExchange(ref _holds, holds + 1, holds);
            if (seen == holds) return true;
            holds = seen;
        }
        return false;
    }

    /// <summary>Ends one hold. The last one returns a slab that its batch left behind.</summary>
    public void Dispose()
    {
        if (Interlocked.Decrement(ref _holds) == 0 && _detached is { Length: > 0 } slab) ArrayPool<byte>.Shared.Return(slab);
    }

    /// <summary>True when only the batch holds the slab, so the batch may reuse it.</summary>
    internal bool IsIdle => Volatile.Read(ref _holds) == 1;

    /// <summary>For tests: the last hold has ended, and a slab left here went back to the pool.</summary>
    internal bool IsReleased => Volatile.Read(ref _holds) == 0;

    /// <summary>The batch ended with sends in flight: the slab is theirs now, and the batch's share ends.</summary>
    internal void EndWith(byte[] slab)
    {
        _detached = slab;
        Dispose();
    }
}
