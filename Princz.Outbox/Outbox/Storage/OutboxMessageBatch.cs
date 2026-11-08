using System.Buffers;
using System.Collections;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>
/// Owns the message descriptors and one contiguous payload buffer until every asynchronous publisher has finished.
/// A store can reuse the same instance, with its arrays, for later batches.
/// </summary>
public sealed class OutboxMessageBatch : IReadOnlyList<OutboxStoredMessage>, IDisposable
{
    // ponytail: a slab above this is given back after its batch, so one oversized batch does not stay pinned in a pool.
    private const int RetainedPayloadBytes = 1 << 20;

    // Offsets instead of Memory: no references, so storing one needs no GC write barrier, the GC never scans the
    // array, and growing the slab leaves every descriptor valid.
    private readonly record struct Descriptor(Guid Id, int TypeId, int Offset, int Length, int RetryCount);

    private Descriptor[] _messages;
    private byte[] _payload = [];
    private int _payloadUsed;
    private readonly bool _reusable;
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
                message.Content.Span.CopyTo(batch.ReservePayload(message.Content.Length).Span);
                batch.Add(message.Id, message.TypeId, message.Content.Length, message.RetryCount);
            }
            return batch;
        }
        catch { batch.Dispose(); throw; }
    }

    public int Count { get; private set; }

    public OutboxStoredMessage this[int index]
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _released) != 0, this);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
            var message = _messages[index];
            return new OutboxStoredMessage(message.Id, message.TypeId, _payload.AsMemory(message.Offset, message.Length), message.RetryCount);
        }
    }

    /// <summary>The space for the next payload, at the end of the slab. <see cref="Add"/> commits it.</summary>
    internal Memory<byte> ReservePayload(int length)
    {
        var needed = _payloadUsed + length;
        if (needed > _payload.Length) GrowPayload(needed);
        return _payload.AsMemory(_payloadUsed, length);
    }

    /// <summary>Count moves only after the payload is in place, so a failed read never exposes a partial message.</summary>
    internal void Add(Guid id, int typeId, int length, int retryCount)
    {
        _messages[Count] = new Descriptor(id, typeId, _payloadUsed, length, retryCount);
        _payloadUsed += length;
        Count++;
    }

    /// <summary>Readies a reused instance for a batch of up to <paramref name="capacity"/> messages.</summary>
    internal void Lease(int capacity)
    {
        if (_messages.Length < capacity)
        {
            ArrayPool<Descriptor>.Shared.Return(_messages);
            _messages = ArrayPool<Descriptor>.Shared.Rent(capacity);
        }
        Volatile.Write(ref _released, 0);
    }

    /// <summary>Ends a reused instance's batch and keeps its arrays for the next one. Its owner calls this once per batch.</summary>
    internal void Recycle()
    {
        Volatile.Write(ref _released, 1);
        Count = 0;
        _payloadUsed = 0;
        if (_payload.Length > RetainedPayloadBytes) ReturnPayload();
    }

    /// <summary>
    /// A reused instance only ends its batch here; its owner keeps the arrays. Any other instance gives them back.
    /// </summary>
    public void Dispose()
    {
        if (_reusable)
        {
            Volatile.Write(ref _released, 1);
            return;
        }
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        ReleaseArrays();
    }

    /// <summary>Gives the arrays back when a reused instance is dropped instead of pooled.</summary>
    internal void ReleaseArrays()
    {
        ReturnPayload();
        ArrayPool<Descriptor>.Shared.Return(_messages);
        _messages = [];
    }

    private void GrowPayload(int needed)
    {
        var grown = ArrayPool<byte>.Shared.Rent(Math.Max(needed, _payload.Length * 2));
        _payload.AsSpan(0, _payloadUsed).CopyTo(grown);
        // Cleared, so payload bytes do not linger in the shared pool.
        _payload.AsSpan(0, _payloadUsed).Clear();
        ReturnPayload();
        _payload = grown;
    }

    private void ReturnPayload()
    {
        if (_payload.Length > 0) ArrayPool<byte>.Shared.Return(_payload);
        _payload = [];
    }

    public IEnumerator<OutboxStoredMessage> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
