using System.Buffers;
using System.Collections;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>Owns the pooled message descriptors and payloads until every asynchronous publisher has finished.</summary>
public sealed class OutboxMessageBatch : IReadOnlyList<OutboxStoredMessage>, IDisposable
{
    private OutboxStoredMessage[]? _messages;
    internal OutboxMessageBatch(int capacity) => _messages = ArrayPool<OutboxStoredMessage>.Shared.Rent(Math.Max(1, capacity));

    /// <summary>Creates an owned copy for application-defined stores. Caller memory may be reused after this returns.</summary>
    public static OutboxMessageBatch CopyFrom(ReadOnlySpan<OutboxStoredMessage> messages)
    {
        var batch = new OutboxMessageBatch(messages.Length);
        try
        {
            foreach (var message in messages)
            {
                var payload = ArrayPool<byte>.Shared.Rent(message.Content.Length);
                try
                {
                    message.Content.Span.CopyTo(payload);
                    batch.Add(message.Id, message.TypeId, payload, message.Content.Length, message.RetryCount);
                }
                catch { ArrayPool<byte>.Shared.Return(payload); throw; }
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
            ObjectDisposedException.ThrowIf(_messages is null, this);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
            return _messages[index];
        }
    }

    // Count moves only after a successful store, so a failed add never makes Dispose walk past the array.
    internal void Add(Guid id, int typeId, byte[] rentedBuffer, int length, int retryCount)
    {
        _messages![Count] = new OutboxStoredMessage(id, typeId, rentedBuffer.AsMemory(0, length), retryCount);
        Count++;
    }

    public void Dispose()
    {
        var messages = Interlocked.Exchange(ref _messages, value: null);
        if (messages is null) return;
        for (var i = 0; i < Count; i++)
        {
            if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(messages[i].Content, out var segment))
                ArrayPool<byte>.Shared.Return(segment.Array!);
        }
        ArrayPool<OutboxStoredMessage>.Shared.Return(messages, clearArray: true);
    }

    public IEnumerator<OutboxStoredMessage> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
