using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql.Pooling
{
    [Obsolete("Used only by NpgsqlOutboxUnitOfWorkV2. Removed in 2.0.")]
    public sealed class NpgsqlBatchCommandPoolingPolicy : IPooledObjectPolicy<NpgsqlBatchCommand>
    {
        private const string _insertSql = "INSERT INTO outbox.outbox_messages " +
                "(id, occurred_on_utc, type_id, content) " +
                "VALUES($1, $2, $3, $4);";

        public NpgsqlBatchCommand Create()
        {
            var command = new NpgsqlBatchCommand()
            {
                CommandText = _insertSql,
                CommandType = System.Data.CommandType.Text
            };

            command.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid });
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { NpgsqlDbType = NpgsqlDbType.TimestampTz });
            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer });
            command.Parameters.Add(new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea });

            return command;
        }

        public bool Return(NpgsqlBatchCommand command)
        {
            if (command.Parameters.Count != 4
                || command.Parameters[0] is not NpgsqlParameter<Guid> id
                || command.Parameters[1] is not NpgsqlParameter<DateTimeOffset> timestamp
                || command.Parameters[2] is not NpgsqlParameter<int> type
                || command.Parameters[3] is not NpgsqlParameter<ReadOnlyMemory<byte>> content)
                return false;
            id.TypedValue = default;
            timestamp.TypedValue = default;
            type.TypedValue = default;
            content.TypedValue = default;
            return true;
        }
    }
}
