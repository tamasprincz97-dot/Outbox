using System.Buffers;
using System.Collections;
using DotNext.Buffers;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>
/// Owns the message descriptors and one contiguous payload buffer until every asynchronous publisher has finished.
/// A store can reuse the same instance, with its arrays, for later batches; it then hands out a per-batch owner instead,
/// so a reference kept past its batch never reads the next one.
/// </summary>
public sealed class OutboxMessageBatch : IReadOnlyList<OutboxStoredMessage>, IDisposable, IPooledResettable
{
    // ponytail: a slab above this is given back after its batch, so one oversized batch does not stay pinned in a pool.
    private const int RetainedPayloadBytes = 1 << 20;
    // ponytail: the same for descriptors (about 72 bytes each, so 72 KB): a batch above 1024 messages rents a fresh array each time.
    private const int RetainedDescriptors = 1024;

    // Offsets instead of Memory, so growing the slab leaves every descriptor valid. The traceparent is the one reference: null
    // unless the producer was traced, and cleared when the batch ends so a pooled array does not keep it alive.
    private readonly record struct Descriptor(Guid Id, int TypeId, int Offset, int Length, int RetryCount,
        OutboxContentFormat Format, OutboxContentEncoding Encoding, string? TraceParent, Guid? CorrelationId);

    private Descriptor[] _messages;
    private readonly PoolingArrayBufferWriter<byte> _payload = new();
    private readonly bool _reusable;
    // Live while 0. Any other value ends reads: Ended for a single-use instance, Pooled between a reused instance's
    // batches, and Dropped once its pool lets it go.
    private const int Live = 0, Ended = 1, Pooled = 2, Dropped = 3;
    private int _released;
    // Whether a descriptor of the current batch holds a traceparent, so an untraced batch skips the clear.
    private bool _traced;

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
                message.Content.Span.CopyTo(batch.ReservePayload(message.Content.Length).Span);
                batch.Add(message.Id, message.TypeId, message.Content.Length, message.RetryCount, message.Format, message.Encoding,
                    message.TraceParent, message.CorrelationId);
            }
            return batch;
        }
        catch { batch.Dispose(); throw; }
    }

    public int Count { get; private set; }

    /// <summary>How many descriptors the current array holds; for tests of the retention limit.</summary>
    internal int DescriptorCapacity => _messages.Length;

    public OutboxStoredMessage this[int index]
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _released) != 0, this);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
            var message = _messages[index];
            return new OutboxStoredMessage(message.Id, message.TypeId, _payload.WrittenMemory.Slice(message.Offset, message.Length),
                message.RetryCount, message.Format, message.Encoding, message.TraceParent, message.CorrelationId);
        }
    }

    /// <summary>The space for the next payload, at the end of the slab. <see cref="Add"/> commits it.</summary>
    internal Memory<byte> ReservePayload(int length) => _payload.GetMemory(length)[..length];

    /// <summary>Count moves only after the payload is in place, so a failed read never exposes a partial message.</summary>
    internal void Add(Guid id, int typeId, int length, int retryCount, OutboxContentFormat format, OutboxContentEncoding encoding,
        string? traceParent = null, Guid? correlationId = null)
    {
        _messages[Count] = new Descriptor(id, typeId, _payload.WrittenCount, length, retryCount, format, encoding, traceParent, correlationId);
        _traced |= traceParent is not null;
        _payload.Advance(length);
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
        ClearTraceParents();
        Count = 0;
        // An oversized slab goes back to the shared pool; the next batch rents a fresh one.
        _payload.Clear(reuseBuffer: _payload.Capacity <= RetainedPayloadBytes);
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

    private void ClearTraceParents()
    {
        if (!_traced) return;
        _messages.AsSpan(0, Count).Clear();
        _traced = false;
    }

    private void ReleaseArrays()
    {
        ClearTraceParents();
        _payload.Clear(reuseBuffer: false);
        if (_messages.Length > 0) ArrayPool<Descriptor>.Shared.Return(_messages);
        _messages = [];
    }

    public IEnumerator<OutboxStoredMessage> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
