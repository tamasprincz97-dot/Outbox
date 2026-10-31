using CommunityToolkit.HighPerformance.Buffers;

namespace Princz.Outbox.Utils
{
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
