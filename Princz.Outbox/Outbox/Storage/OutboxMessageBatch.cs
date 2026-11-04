using System.Buffers;
using System.Collections;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>Owns the pooled message descriptors and payloads until every asynchronous publisher has finished.</summary>
public sealed class OutboxMessageBatch : IReadOnlyList<OutboxLeasedMessage>, IDisposable
{
    private OutboxLeasedMessage[]? _messages;
    internal OutboxMessageBatch(int capacity) => _messages = ArrayPool<OutboxLeasedMessage>.Shared.Rent(Math.Max(1, capacity));

    /// <summary>Creates an owned copy for application-defined stores. Caller memory may be reused after this returns.</summary>
    public static OutboxMessageBatch CopyFrom(ReadOnlySpan<OutboxLeasedMessage> messages)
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
    public OutboxLeasedMessage this[int index]
    {
        get
        {
            ObjectDisposedException.ThrowIf(_messages is null, this);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
            return _messages[index];
        }
    }

    internal void Add(Guid id, int typeId, byte[] rentedBuffer, int length, int retryCount) =>
        _messages![Count++] = new OutboxLeasedMessage(id, typeId, rentedBuffer.AsMemory(0, length), retryCount);

    public void Dispose()
    {
        var messages = Interlocked.Exchange(ref _messages, null);
        if (messages is null) return;
        for (var i = 0; i < Count; i++)
        {
            if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(messages[i].Content, out var segment))
                ArrayPool<byte>.Shared.Return(segment.Array!);
        }
        ArrayPool<OutboxLeasedMessage>.Shared.Return(messages, clearArray: true);
    }

    public IEnumerator<OutboxLeasedMessage> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
