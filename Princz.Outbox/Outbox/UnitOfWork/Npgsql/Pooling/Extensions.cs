using Npgsql;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql.Pooling
{
    public static class Extensions
    {
        public static void SetValues(this NpgsqlBatchCommand command, in OutboxContentMetadata outboxMessage, in ReadOnlyMemory<byte> content)
        {
            (command.Parameters[0] as NpgsqlParameter<Guid>)!.TypedValue = outboxMessage.MessageId;
            (command.Parameters[1] as NpgsqlParameter<DateTimeOffset>)!.TypedValue = outboxMessage.TimeStamp;
            (command.Parameters[2] as NpgsqlParameter<int>)!.TypedValue = outboxMessage.TypeId;
            (command.Parameters[3] as NpgsqlParameter<ReadOnlyMemory<byte>>)!.TypedValue = content;
        }

        public static void SetValues(this NpgsqlCommand command, in OutboxContentMetadata outboxMessage, in ReadOnlyMemory<byte> content)
        {
            (command.Parameters[0] as NpgsqlParameter<Guid>)!.TypedValue = outboxMessage.MessageId;
            (command.Parameters[1] as NpgsqlParameter<DateTimeOffset>)!.TypedValue = outboxMessage.TimeStamp;
            (command.Parameters[2] as NpgsqlParameter<int>)!.TypedValue = outboxMessage.TypeId;
            (command.Parameters[3] as NpgsqlParameter<ReadOnlyMemory<byte>>)!.TypedValue = content;
        }
    }
}
