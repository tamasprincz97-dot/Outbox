using System.Buffers;
using System.Collections;

namespace Princz.Outbox;

/// <summary>
/// Owns the message descriptors and one contiguous payload buffer until every asynchronous publisher has finished.
/// A store can reuse the same instance, with its arrays, for later batches; it then hands out a per-batch owner instead,
/// so a reference kept past its batch never reads the next one.
/// </summary>
public sealed class OutboxMessageBatch : IReadOnlyList<OutboxStoredMessage>, IPooledResettable
{
    // ponytail: a slab above this is given back after its batch, so one oversized batch does not stay pinned in a pool.
    private const int RetainedPayloadBytes = 1 << 20;
    // ponytail: the same for descriptors (about 72 bytes each, so 72 KB): a batch above 1024 messages rents a fresh array each time.
    private const int RetainedDescriptors = 1024;

    // The traceparent follows the payload. Offsets stay valid if the slab grows.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    private readonly record struct Descriptor(Guid Id, int TypeId, int Offset, int Length, int TraceParentLength,
        int RetryCount, OutboxContentFormat Format, OutboxContentEncoding Encoding, Guid? CorrelationId);

    private Descriptor[] _messages;
    // A plain pooled slab: a buffer-writer object would cost about 184 B for every CopyFrom.
    private byte[] _slab = [];
    private int _written;
    private readonly bool _reusable;
    // Live while 0. Any other value ends reads: Ended for a single-use instance, Pooled between a reused instance's
    // batches, and Dropped once its pool lets it go.
    private const int Live = 0, Ended = 1, Pooled = 2, Dropped = 3;
    private int _released;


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
            foreach (var message in messages)
            {
                var contentLength = message.Content.Length;
                var traceParentLength = message.TraceParent.Length;
                var data = batch.ReservePayload(checked(contentLength + traceParentLength)).Span;
                message.Content.Span.CopyTo(data);
                message.TraceParent.Span.CopyTo(data[contentLength..]);
                batch.Add(message.Id, message.TypeId, contentLength, message.RetryCount, message.Format, message.Encoding,
                    traceParentLength, message.CorrelationId);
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
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _released) != 0, this);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
            var message = _messages[index];
            return new OutboxStoredMessage(message.Id, message.TypeId, _slab.AsMemory(message.Offset, message.Length),
                message.RetryCount, message.Format, message.Encoding,
                _slab.AsMemory(message.Offset + message.Length, message.TraceParentLength), message.CorrelationId);
        }
    }

    /// <summary>The space for the next payload, at the end of the slab. <see cref="Add"/> commits it.</summary>
    internal Memory<byte> ReservePayload(int length)
    {
        if (length > _slab.Length - _written) GrowSlab(length, pending: 0);
        return _slab.AsMemory(_written, length);
    }

    /// <summary>Reserves the traceparent after a payload already read into the slab.</summary>
    internal Memory<byte> ReserveTraceParent(int payloadLength, int traceParentLength)
    {
        var length = checked(payloadLength + traceParentLength);
        if (length > _slab.Length - _written) GrowSlab(length, pending: payloadLength);
        return _slab.AsMemory(_written + payloadLength, traceParentLength);
    }

    private void GrowSlab(int length, int pending)
    {
        var required = checked(_written + length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(required, Array.MaxLength);
        var grown = ArrayPool<byte>.Shared.Rent((int)Math.Min(Array.MaxLength,
            Math.Max(required, Math.Max(128L, 2L * _slab.Length))));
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
        int traceParentLength = 0, Guid? correlationId = null)
    {
        _messages[Count] = new Descriptor(id, typeId, _written, length, traceParentLength, retryCount, format, encoding, correlationId);
        _written += length + traceParentLength;
        Count++;
    }

    /// <summary>Readies a reused instance for a batch of up to <paramref name="capacity"/> messages.</summary>
    internal void Lease(int capacity)
    {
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
        Count = 0;
        // An oversized slab goes back to the shared pool; the next batch rents a fresh one.
        _written = 0;
        if (_slab.Length > RetainedPayloadBytes) ReturnSlab();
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
        _written = 0;
        ReturnSlab();
        if (_messages.Length > 0) ArrayPool<Descriptor>.Shared.Return(_messages);
        _messages = [];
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
