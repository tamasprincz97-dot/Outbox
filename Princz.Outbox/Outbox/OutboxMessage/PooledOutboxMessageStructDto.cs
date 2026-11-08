using System.Buffers;
using System.Runtime.InteropServices;

namespace Princz.Outbox.Outbox.OutboxMessage
{
    [StructLayout(LayoutKind.Auto)]
    [Obsolete("Legacy reader: dispatch reads through IOutboxStore, and this query releases its row locks when the statement ends. Removed in 2.0.")]
    public readonly ref struct PooledOutboxMessageStructDto : IOutboxMessage
    {
        private readonly Utils.PooledArray<byte> _pooledArray = Utils.PooledArray<byte>.Empty;
        private readonly byte[] _rentedArray = [];
        private readonly bool _needsDisposing = false;

        public static readonly int StackAllocThreshold = 512;

        public readonly Guid Id;
        public readonly int TypeId;
        public readonly Span<byte> Content;

        Guid IOutboxMessage.Id => Id;

        int IOutboxMessage.TypeId => TypeId;

        Span<byte> IOutboxMessage.Content => Content;

        public PooledOutboxMessageStructDto(Guid id, int typeId, Utils.PooledArray<byte> contentPooledArray)
        {
            Id = id;
            TypeId = typeId;
            _pooledArray = contentPooledArray;
            _needsDisposing = true;
            Content = _pooledArray.Span;
        }

        public PooledOutboxMessageStructDto(Guid id, int typeId, Span<byte> content)
        {
            Id = id;
            TypeId = typeId;
            Content = content;
        }

        public PooledOutboxMessageStructDto(Guid id, int typeId, byte[] rentedArray, int contentLength)
        {
            Id = id;
            TypeId = typeId;
            _rentedArray = rentedArray;
            _needsDisposing = true;
            Content = _rentedArray.AsSpan(0, contentLength);
        }

        public void Dispose()
        {
            if (!_needsDisposing)
                return;

            if (_pooledArray.Length > 0)
                _pooledArray.Dispose();

            if (_rentedArray != Array.Empty<byte>())
                ArrayPool<byte>.Shared.Return(_rentedArray);
        }
    }
}
