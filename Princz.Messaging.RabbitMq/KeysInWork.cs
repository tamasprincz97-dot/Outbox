using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Princz.Messaging.RabbitMq;

/// <summary>Lets one delivery of each key through. The others wait here, in the order in which they came. When the one is done, the key goes
/// to the next, which comes back through the buffer: that wakes a worker as any other delivery does.</summary>
/// <remarks>A delivery that waits belongs to no worker. It stands in the list of its session and not among those that were taken, so the end of
/// the session gives it back uncounted.</remarks>
/// <param name="buffer">The buffer of the receiver.</param>
internal sealed class KeysInWork(ChannelWriter<RabbitMqDelivery> buffer)
{
    private readonly Lock _lock = new();
    // The keys in work, each with the deliveries that wait for it.
    private readonly Dictionary<int, (RabbitMqDelivery? First, RabbitMqDelivery? Last)> _keys = [];

    /// <summary>How many keys are in work.</summary>
    internal int Count
    {
        get { lock (_lock) return _keys.Count; }
    }

    /// <summary>Takes the key of a delivery. One that has it already goes on, and so does one without a key.</summary>
    /// <returns>False when the delivery waits here now, and the caller must not touch it any more.</returns>
    internal bool TryBegin(RabbitMqDelivery delivery)
    {
        if (delivery.HasKey || delivery.Key is not { } key) return true;
        lock (_lock)
        {
            ref var waiting = ref CollectionsMarshal.GetValueRefOrAddDefault(_keys, key, out var inWork);
            if (!inWork) return delivery.HasKey = true;
            // DropWaiting may have been here already. It goes on without the key, and its session refuses it.
            if (delivery.Session.IsEnding) return true;
            if (waiting.Last is { } last) last.NextOfKey = delivery;
            else waiting.First = delivery;
            waiting.Last = delivery;
            return false;
        }
    }

    /// <summary>Gives the key to the next one that waits. Does nothing for a delivery that does not have its key.</summary>
    internal void End(RabbitMqDelivery delivery)
    {
        if (!delivery.HasKey) return;
        var key = delivery.Key!.Value;
        lock (_lock)
        {
            delivery.HasKey = false;
            ref var waiting = ref CollectionsMarshal.GetValueRefOrNullRef(_keys, key);
            if (waiting.First is not { } next)
            {
                _keys.Remove(key);
                return;
            }
            waiting.First = next.NextOfKey;
            if (waiting.First is null) waiting.Last = null;
            (next.NextOfKey, next.HasKey) = (null, true);
            // Under the lock: after DropWaiting nothing that waited can come into the buffer any more.
            if (!buffer.TryWrite(next)) throw new UnreachableException("The buffer ends after DropWaiting.");
        }
    }

    /// <summary>Forgets everything that waits. Only while no session hands anything out: nothing can then begin to wait. The keys in work stay.</summary>
    /// <returns>What waited. It now belongs to the caller.</returns>
    internal List<RabbitMqDelivery> DropWaiting()
    {
        List<RabbitMqDelivery> dropped = [];
        lock (_lock)
        {
            foreach (var key in _keys.Keys)
            {
                ref var waiting = ref CollectionsMarshal.GetValueRefOrNullRef(_keys, key);
                for (var delivery = waiting.First; delivery is not null;)
                {
                    dropped.Add(delivery);
                    (delivery, delivery.NextOfKey) = (delivery.NextOfKey, null);
                }
                waiting = default;
            }
        }
        return dropped;
    }
}
