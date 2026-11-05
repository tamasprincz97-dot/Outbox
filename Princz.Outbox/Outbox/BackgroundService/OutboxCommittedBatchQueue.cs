using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// Bounded local handoff after a durable commit. The database lease is inserted in the same
/// transaction as the message; a crash loses only this cache and polling recovers expired leases.
/// Queue saturation falls back to ordinary, unleased inserts without blocking the producer.
/// </summary>
public sealed class OutboxCommittedBatchQueue : IDisposable
{
    private readonly Channel<CommittedBatch> _batches = Channel.CreateUnbounded<CommittedBatch>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false, AllowSynchronousContinuations = false });
    private readonly SemaphoreSlim _slots;
    private readonly int _maxBytes;
    private readonly int _maxMessages;
    private int _disposed;
    private int _readAttempts;
    private volatile bool _hasDispatcher;
    private volatile bool _dispatcherStopped;

    internal bool HasQueued => _batches.Reader.TryPeek(out _);

    /// <summary>New saves stop taking leases that nothing here would publish, so other instances can claim them at once.</summary>
    internal void MarkDispatcherStopped() => _dispatcherStopped = true;

    public OutboxCommittedBatchQueue(IOptions<OutboxOptions> options)
    {
        _slots = new SemaphoreSlim(options.Value.CommittedBatchCapacity, options.Value.CommittedBatchCapacity);
        _maxBytes = options.Value.MaxCommittedBatchBytes;
        _maxMessages = options.Value.OutboxProcessorBatchSize;
    }

    internal Reservation? TryReserve(int messageCount, int payloadBytes)
    {
        // Until a local dispatcher reads, nothing would drain the queue: leased rows would wait out their lease on a producer-only host.
        if (!_hasDispatcher || _dispatcherStopped || messageCount > _maxMessages || payloadBytes > _maxBytes || Volatile.Read(ref _disposed) != 0 || !_slots.Wait(0)) return null;
        return new Reservation(this);
    }

    internal bool TryRead(out CommittedBatch? batch, bool afterPolling = false)
    {
        _hasDispatcher = true;
        // A perpetually busy cache must not starve unleased fallback rows or crash recovery.
        // One database poll per 16 attempts bounds that delay across all local dispatchers.
        if (!afterPolling && Interlocked.Increment(ref _readAttempts) % 16 == 0)
        {
            batch = null;
            return false;
        }
        if (!_batches.Reader.TryRead(out var next))
        {
            batch = null;
            return false;
        }
        batch = next;
        return true;
    }

    internal sealed class Reservation(OutboxCommittedBatchQueue owner) : IDisposable
    {
        private int _released;
        internal void Enqueue(OutboxMessageBatch batch, string token, long started)
        {
            try
            {
                if (owner._batches.Writer.TryWrite(new CommittedBatch(batch, token, started, this))) return;
            }
            catch (Exception)
            {
                // The database already committed. A cache admission failure must not
                // report a failed business transaction and invite the caller to repeat it.
            }
            batch.Dispose();
            Dispose(); // The durable lease still recovers through polling.
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) owner._slots.Release();
        }
    }

    internal readonly record struct CommittedBatch(OutboxMessageBatch Messages, string Token, long Started, Reservation Reservation) : IDisposable
    {
        public void Dispose() { Messages.Dispose(); Reservation.Dispose(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _batches.Writer.TryComplete();
        while (_batches.Reader.TryRead(out var batch)) batch.Dispose();
    }
}
