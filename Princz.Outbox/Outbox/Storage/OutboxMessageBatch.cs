using System.Buffers;
using System.Collections;

namespace Princz.Outbox;

/// <summary>
/// Owns the message descriptors and one contiguous payload buffer until every asynchronous publisher has finished.
/// A store can reuse the same instance, with its arrays, for later batches; it then hands out a per-batch owner instead,
/// so a reference kept past its batch never reads the next one.
/// </summary>
/// <remarks>
/// It is the <see cref="OutboxStoredMessage.ContentLease"/> of its messages. A transport that still reads a payload when
/// the batch ends takes a hold through it; the slab then stays with those holds, and the batch goes on with a new one.
/// </remarks>
public sealed class OutboxMessageBatch : IReadOnlyList<OutboxStoredMessage>, IPooledResettable, IOutboxContentLease, IOutboxBatchIds
{
    // ponytail: a slab above this is given back after its batch, so one oversized batch does not stay pinned in a pool.
    private const int RetainedPayloadBytes = 1 << 20;
    // ponytail: the same for descriptors (64 bytes each on .NET 10 x64): a batch above 1024 messages rents a fresh array each time.
    private const int RetainedDescriptors = 1024;

    // The traceparent follows the payload, and the metadata follows the traceparent. Offsets stay valid if the slab grows.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private readonly record struct Descriptor(Guid Id, int TypeId, int Offset, int Length, int TraceParentLength,
        int MetadataLength, int RetryCount, OutboxContentFormat Format, OutboxContentEncoding Encoding, Guid? CorrelationId);

    private Descriptor[] _messages;
    // A plain pooled slab: a buffer-writer object would cost about 184 B for every CopyFrom.
    private byte[] _slab = [];
    // The size of a slab that was left to a send's hold, for the first rent of the next batch; 0 otherwise.
    private int _slabHint;
    private int _written;
    private int _maxPayload = Array.MaxLength;
    private readonly bool _reusable;
    // Live while 0. Any other value ends reads: Ended for a single-use instance, Pooled between a reused instance's
    // batches, and Dropped once its pool lets it go.
    private const int Live = 0, Ended = 1, Pooled = 2, Dropped = 3;
    private int _released;
    // Made by the first hold, so a batch nobody holds costs no object. It lasts while only the batch has a share.
    private OutboxPayloadHold? _hold;
    // Set by Lease when strict content leases are on: this batch's messages carry it instead of the batch, and the end of
    // the batch invalidates it, so a hold through a message of an earlier batch fails instead of holding this one.
    private StrictLease? _lease;

    internal OutboxMessageBatch(int capacity, bool reusable = false)
    {
        _messages = ArrayPool<Descriptor>.Shared.Rent(Math.Max(1, capacity));
        _reusable = reusable;
    }

    /// <summary>Creates an owned copy for application-defined stores. Caller memory may be reused after this returns.</summary>
    public static OutboxMessageBatch CopyFrom(ReadOnlySpan<OutboxStoredMessage> messages)
    {
        var batch = new OutboxMessageBatch(messages.Length);
        try
        {
            // One slab for the whole copy, instead of doubling up from 128 bytes.
            long total = 0;
            foreach (ref readonly var message in messages) 
                total += (long)message.Content.Length + message.TraceParent.Length + message.Metadata.Length;
            if (total > 0) batch.ReservePayload(checked((int)total));
            foreach (ref readonly var message in messages)
            {
                var contentLength = message.Content.Length;
                var traceParentLength = message.TraceParent.Length;
                var data = batch.ReservePayload(checked(contentLength + traceParentLength + message.Metadata.Length)).Span;
                message.Content.Span.CopyTo(data);
                message.TraceParent.Span.CopyTo(data[contentLength..]);
                message.Metadata.Span.CopyTo(data[(contentLength + traceParentLength)..]);
                batch.Add(message.Id, message.TypeId, contentLength, message.RetryCount, message.Format, message.Encoding,
                    traceParentLength, message.CorrelationId, message.Metadata.Length);
            }
            return batch;
        }
        catch { batch.Dispose(); throw; }
    }

    public int Count { get; private set; }

    /// <summary>How many descriptors the current array holds; for tests of the retention limit.</summary>
    internal int DescriptorCapacity => _messages.Length;

    /// <summary>How many payload bytes the current slab holds; for tests of the retention limit.</summary>
    internal int PayloadCapacity => _slab.Length;

    public OutboxStoredMessage this[int index]
    {
        get
        {
            ref readonly var message = ref GetDescriptor(index);
            return new OutboxStoredMessage(message.Id, message.TypeId, _slab.AsMemory(message.Offset, message.Length),
                message.RetryCount, message.Format, message.Encoding,
                _slab.AsMemory(message.Offset + message.Length, message.TraceParentLength), message.CorrelationId,
                (IOutboxContentLease?)_lease ?? this)
            {
                Metadata = _slab.AsMemory(message.Offset + message.Length + message.TraceParentLength, message.MetadataLength),
            };
        }
    }

    /// <summary>Reads the id without building payload or traceparent slices.</summary>
    internal Guid GetId(int index) => GetDescriptor(index).Id;

    /// <summary>Copies every id, in order, into the start of <paramref name="destination"/>, with one liveness check.</summary>
    internal void CopyIdsTo(Span<Guid> destination)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _released) != Live, this);
        var source = _messages.AsSpan(0, Count);
        destination = destination[..source.Length];
        for (var i = 0; i < source.Length; i++) destination[i] = source[i].Id;
    }

    void IOutboxBatchIds.CopyIdsTo(Span<Guid> destination) => CopyIdsTo(destination);

    private ref readonly Descriptor GetDescriptor(int index)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _released) != Live, this);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
        return ref _messages[index];
    }

    /// <summary>
    /// Holds the payload slab of the current batch. Every hold of one batch is the same object, and the instance keeps it
    /// for its next batch unless a batch ended with a hold outstanding. So a hold allocates the first time, and the first
    /// time after such an end. With strict content leases the messages carry a <see cref="StrictLease"/> instead.
    /// </summary>
    /// <exception cref="ObjectDisposedException">This batch object is currently inactive.</exception>
    IDisposable IOutboxContentLease.Retain()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _released) != Live, this);
        return CurrentHold().Retain();
    }

    /// <summary>The hold of the current slab, made by the first caller that needs one.</summary>
    private OutboxPayloadHold CurrentHold()
    {
        var hold = Volatile.Read(ref _hold);
        if (hold is not null) return hold;
        var created = new OutboxPayloadHold();
        return Interlocked.CompareExchange(ref _hold, created, null) ?? created;
    }

    /// <summary>A send that still reads the slab keeps it; this batch then starts over with a new slab and a new hold.</summary>
    private void EndPayload()
    {
        // The strict lease is marked ended, with a full fence, before the hold count is read below; see StrictLease.Retain.
        if (_lease is { } lease)
        {
            _lease = null;
            lease.End();
        }
        // No send starts at the end of a batch, so the count can only fall while this runs: a reading that has gone
        // stale costs one slab that could have been reused, and is still correct.
        if (_hold is not { IsIdle: false } hold) return;
        // The next batch is likely as large, so its slab starts at this size and does not double back up from nothing.
        _slabHint = Math.Min(_slab.Length, RetainedPayloadBytes);
        hold.EndWith(_slab);
        _slab = [];
        _hold = null;
    }

    /// <summary>The space for the next payload, at the end of the slab. <see cref="Add"/> commits it.</summary>
    internal Memory<byte> ReservePayload(int length)
    {
        if (length > _slab.Length - _written) GrowSlab(length, pending: 0);
        return _slab.AsMemory(_written, length);
    }

    /// <summary>
    /// Reserves <paramref name="length"/> bytes after the <paramref name="pending"/> bytes of the same message that are already
    /// in the slab: the traceparent after the payload, the metadata after both.
    /// </summary>
    internal Memory<byte> ReserveAfter(int pending, int length)
    {
        var total = checked(pending + length);
        if (total > _slab.Length - _written) GrowSlab(total, pending);
        return _slab.AsMemory(_written + pending, length);
    }

    private void GrowSlab(int length, int pending)
    {
        var required = (long)_written + length;
        if (required > _maxPayload) throw new OutboxBatchFullException();
        var grown = ArrayPool<byte>.Shared.Rent((int)Math.Min(_maxPayload,
            Math.Max(required, Math.Max(Math.Max(128L, _slabHint), 2L * _slab.Length))));
        _slabHint = 0;
        _slab.AsSpan(0, _written + pending).CopyTo(grown);
        ReturnSlab();
        _slab = grown;
    }

    private void ReturnSlab()
    {
        if (_slab.Length > 0) ArrayPool<byte>.Shared.Return(_slab);
        _slab = [];
    }

    /// <summary>Count moves only after the payload is in place, so a failed read never exposes a partial message.</summary>
    internal void Add(Guid id, int typeId, int length, int retryCount, OutboxContentFormat format, OutboxContentEncoding encoding,
        int traceParentLength = 0, Guid? correlationId = null, int metadataLength = 0)
    {
        _messages[Count] = new Descriptor(id, typeId, _written, length, traceParentLength, metadataLength, retryCount, format, encoding, correlationId);
        _written += length + traceParentLength + metadataLength;
        Count++;
    }

    /// <summary>
    /// Readies a reused instance for a batch of up to <paramref name="capacity"/> messages. With
    /// <paramref name="strictContentLeases"/> the batch's messages carry a lease of their own, bound to this batch. Tests
    /// lower <paramref name="maxPayload"/>.
    /// </summary>
    internal void Lease(int capacity, bool strictContentLeases = false, int? maxPayload = null)
    {
        _maxPayload = maxPayload ?? Array.MaxLength;
        if (strictContentLeases) _lease = new StrictLease(this);
        if (_messages.Length < capacity)
        {
            if (_messages.Length > 0) ArrayPool<Descriptor>.Shared.Return(_messages);
            _messages = ArrayPool<Descriptor>.Shared.Rent(capacity);
        }
        Volatile.Write(ref _released, Live);
    }

    /// <summary>Ends a reused instance's batch and keeps its arrays for the next one. The store's pool calls this once per batch.</summary>
    bool IPooledResettable.TryReset()
    {
        Volatile.Write(ref _released, Pooled);
        EndPayload();
        Count = 0;
        // An oversized slab goes back to the shared pool; the next batch rents a fresh one, starting at the retained size.
        _written = 0;
        if (_slab.Length > RetainedPayloadBytes)
        {
            _slabHint = RetainedPayloadBytes;
            ReturnSlab();
        }
        if (_messages.Length > RetainedDescriptors)
        {
            ArrayPool<Descriptor>.Shared.Return(_messages);
            _messages = [];
        }
        return true;
    }

    /// <summary>
    /// A reused instance gives its arrays back only when its pool drops it; its batches end through the pool's reset.
    /// Any other instance gives them back here.
    /// </summary>
    public void Dispose()
    {
        if (_reusable)
        {
            if (Interlocked.CompareExchange(ref _released, Dropped, Pooled) == Pooled) ReleaseArrays();
            return;
        }
        if (Interlocked.Exchange(ref _released, Ended) != Live) return;
        ReleaseArrays();
    }


    private void ReleaseArrays()
    {
        EndPayload();
        _written = 0;
        ReturnSlab();
        if (_messages.Length > 0) ArrayPool<Descriptor>.Shared.Return(_messages);
        _messages = [];
    }

    /// <summary>
    /// The content lease of one batch when <see cref="OutboxOptions.StrictContentLeases"/> is on. Every hold gets its own
    /// owner, which releases once however often it is disposed, and a hold taken after the batch ended throws even when the
    /// batch object already serves a later batch. It costs this object per batch and one owner per hold.
    /// </summary>
    private sealed class StrictLease(OutboxMessageBatch batch) : IOutboxContentLease
    {
        private int _ended;

        /// <summary>Called by the batch, on the dispatcher's thread, when the batch ends.</summary>
        internal void End() => Interlocked.Exchange(ref _ended, 1);

        public IDisposable Retain()
        {
            if (Volatile.Read(ref _ended) != 0) ThrowEnded();
            // If the batch ends meanwhile, this can be a later batch's hold, or one whose slab already went back to the
            // pool. TryRetain refuses the second, as the pool must not get the slab twice; the check below gives the first back.
            var hold = batch.CurrentHold();
            if (!hold.TryRetain()) ThrowEnded();
            // End marks this lease before the batch reads the hold count, and both that mark and TryRetain are full fences.
            // So either the end sees this hold and leaves the slab with it, or this read sees the mark and gives the hold back.
            if (Volatile.Read(ref _ended) != 0)
            {
                hold.Dispose();
                ThrowEnded();
            }
            return new Owner(hold);
        }

        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        private static void ThrowEnded() =>
            throw new ObjectDisposedException(nameof(OutboxMessageBatch), "The batch of this message has ended; take the hold before the publish call returns.");
    }

    /// <summary>One strict hold. A second dispose, also a concurrent one, finds nothing to release.</summary>
    private sealed class Owner(OutboxPayloadHold hold) : IDisposable
    {
#pragma warning disable CA2213 // Dispose does dispose it, through the Exchange that makes a second call find nothing.
        private OutboxPayloadHold? _hold = hold;
#pragma warning restore CA2213

        public void Dispose() => Interlocked.Exchange(ref _hold, null)?.Dispose();
    }

    /// <summary>Enumerates without allocating when the batch is typed as itself; through an interface the enumerator is boxed.</summary>
    public Enumerator GetEnumerator() => new(this);

    IEnumerator<OutboxStoredMessage> IEnumerable<OutboxStoredMessage>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Reads the batch by index, so a disposed batch throws as its indexer does.</summary>
    public struct Enumerator : IEnumerator<OutboxStoredMessage>
    {
        private readonly OutboxMessageBatch _batch;
        private int _index;

        internal Enumerator(OutboxMessageBatch batch)
        {
            _batch = batch;
            _index = -1;
        }

        public readonly OutboxStoredMessage Current => _batch[_index];

        readonly object IEnumerator.Current => Current;

        public bool MoveNext() => ++_index < _batch.Count;

        public void Reset() => _index = -1;

        public readonly void Dispose() { }
    }
}

/// <summary>The next payload does not fit: one array holds all payloads of a batch. A store then claims fewer rows.</summary>
internal sealed class OutboxBatchFullException() : InvalidOperationException("The payloads of this outbox batch do not fit in one array.");

/// <summary>A read batch that knows whether its claim took fewer rows than asked for because their payloads did not fit in one array.</summary>
internal interface IOutboxCutRead
{
    /// <summary>Rows may wait behind this batch, as behind a full one, however few rows it has.</summary>
    bool CutShort { get; }
}

/// <summary>A message list that copies its ids in one call, so the dispatcher reads no whole message for an id.</summary>
internal interface IOutboxBatchIds
{
    /// <summary>Copies every id, in order, into the start of <paramref name="destination"/>.</summary>
    void CopyIdsTo(Span<Guid> destination);
}
