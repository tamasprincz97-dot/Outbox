using CommunityToolkit.HighPerformance.Buffers;

namespace Princz.Outbox.Utils
{
    [Obsolete("Legacy reader: dispatch reads through IOutboxStore, and this query releases its row locks when the statement ends. Removed in 2.0.")]
    public sealed class SlicedMemoryOwner<T> : IDisposable
    {
        public required MemoryOwner<T> MemoryOwner { get; set; }

        public required int ActualCount { get; set; }

        public ArraySegment<T> GetArrayWithActualContent()
        {
            return MemoryOwner.DangerousGetArray().Slice(0, ActualCount);
        }

        public void Dispose()
        {
            MemoryOwner?.Dispose();
        }
    }
}
