using System.Runtime.InteropServices;

namespace Princz.Outbox.Persistence.Npgsql
{
    [StructLayout(LayoutKind.Auto)]
    public readonly struct OutboxContentMetadata
    {
        public readonly Guid MessageId;
        public readonly int TypeId;
        public readonly int Offset;
        public readonly int Size;
        /// <summary>What the serializer applied to this message; the format is the serializer's, the same for every message.</summary>
        public readonly OutboxContentEncoding Encoding;
        /// <summary>The enqueuing Activity's W3C traceparent; null when none was recorded.</summary>
        public readonly string? TraceParent;
        /// <summary>The event's business correlation id (<see cref="IOutboxCorrelated"/>); null when it has none.</summary>
        public readonly Guid? CorrelationId;

        public OutboxContentMetadata(
            Guid messageId,
            int typeId,
            int offset,
            int size,
            OutboxContentEncoding encoding,
            string? traceParent = null,
            Guid? correlationId = null)
        {
            MessageId = messageId;
            TypeId = typeId;
            Offset = offset;
            Size = size;
            Encoding = encoding;
            TraceParent = traceParent;
            CorrelationId = correlationId;
        }
    }
}
