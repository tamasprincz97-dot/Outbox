using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql.Pooling
{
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
            // 3. Reset logic (Optional)
            // For max performance, we don't strictly need to clear values since we overwrite them.
            // But checking if parameters match ensures the object wasn't corrupted.
            if (command.Parameters.Count != 4)
                return false;

            return true;
        }
    }
}
