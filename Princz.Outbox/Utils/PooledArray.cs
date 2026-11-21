using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Princz.Outbox.Utils
{
    [StructLayout(LayoutKind.Auto)]
    public readonly struct PooledArray<T> : IDisposable
    {
        private readonly T[] _array;
        public int Length { get; }

        public static PooledArray<T> Empty { get; } = new PooledArray<T>();

        public PooledArray()
        {
            _array = [];
            Length = 0;
        }

        public PooledArray(int length)
        {
            _array = ArrayPool<T>.Shared.Rent(length);
            Length = length;
        }

        public Span<T> Span => _array.AsSpan(0, Length);
        public Memory<T> Memory => _array.AsMemory(0, Length);
        public ArraySegment<T> Segment => new(_array, 0, Length);

        public T[] Array => _array;

        public void Dispose()
        {
            if (_array is { Length: > 0 })
                ArrayPool<T>.Shared.Return(_array, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<T>());
        }
    }
}
