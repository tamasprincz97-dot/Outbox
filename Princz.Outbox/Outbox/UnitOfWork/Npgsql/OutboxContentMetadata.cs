using System.Runtime.InteropServices;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql
{
    [StructLayout(LayoutKind.Auto)]
    public readonly struct OutboxContentMetadata
    {
        public readonly Guid MessageId;
        public readonly DateTimeOffset TimeStamp;
        public readonly int TypeId;
        public readonly int Offset;
        public readonly int Size;

        public OutboxContentMetadata(
            Guid messageId,
            DateTimeOffset timeStamp,
            int typeId,
            int offset,
            int size)
        {
            MessageId = messageId;
            TimeStamp = timeStamp;
            TypeId = typeId;
            Offset = offset;
            Size = size;
        }
    }
}
