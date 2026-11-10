using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql;

/// <summary>
/// The Batch writer's batch, one insert command per message with its typed parameters, pooled per provider and reused across
/// commits: a warm commit of up to as many messages as the buffer has seen allocates no command or parameter. It holds a
/// connection only while a unit of work commits.
/// </summary>
/// <remarks>
/// A prepared batch command keeps its statement when it moves to another connection (NpgsqlCommandReuseTests), so the batch
/// is never prepared explicitly; and under auto-prepare (<paramref name="autoPrepare"/>) every commit builds fresh batch
/// commands around the same parameters, since an auto-prepared one is pinned the same way.
/// ponytail: without auto-prepare each insert is parsed per commit; prepare per connection if parse cost shows.
/// </remarks>
internal sealed class NpgsqlBatchWriteBuffer(OutboxLayoutSql sql, string? notifySql, bool autoPrepare = false) : IPooledResettable
{
    private readonly NpgsqlBatch _batch = new();
    private readonly List<Insert> _inserts = [];
    private NpgsqlBatchCommand? _notify, _commit;

    /// <summary>Beyond this many cached inserts the buffer is not kept.</summary>
    private const int MaxRetained = 1024;

    private sealed class Insert
    {
        internal readonly NpgsqlParameter<Guid> Id = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
        internal readonly NpgsqlParameter<int> Type = new() { NpgsqlDbType = NpgsqlDbType.Integer };
        internal readonly NpgsqlParameter<short> Format = new() { NpgsqlDbType = NpgsqlDbType.Smallint };
        internal readonly NpgsqlParameter<short> Encoding = new() { NpgsqlDbType = NpgsqlDbType.Smallint };
        internal readonly NpgsqlParameter<Guid?> Correlation = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
        internal readonly NpgsqlParameter<string?> TraceParent = new() { NpgsqlDbType = NpgsqlDbType.Text };
        internal readonly NpgsqlParameter<ReadOnlyMemory<byte>> Content = new() { NpgsqlDbType = NpgsqlDbType.Bytea };
        internal NpgsqlBatchCommand Command;

        internal Insert(string text) => Command = Create(text);

        /// <summary>A new command around the same parameters, which leave the old one.</summary>
        internal void Renew()
        {
            var text = Command.CommandText;
            Command.Parameters.Clear();
            Command = Create(text);
        }

        private NpgsqlBatchCommand Create(string text) => new(text)
        {
            Parameters = { Id, Type, Format, Encoding, Correlation, TraceParent, Content },
        };
    }

    /// <summary>The cached insert commands (tests).</summary>
    internal int Cached => _inserts.Count;

    /// <summary>
    /// Fills one insert per row (payloads sliced from <paramref name="content"/>), then the NOTIFY and, with
    /// <paramref name="end"/>, the COMMIT, and attaches the batch to this unit's connection and transaction.
    /// </summary>
    internal NpgsqlBatch Bind(NpgsqlConnection connection, NpgsqlTransaction transaction, List<OutboxContentMetadata> rows,
        ReadOnlyMemory<byte> content, OutboxContentFormat format, bool end)
    {
        var commands = _batch.BatchCommands;
        for (var i = 0; i < rows.Count; i++)
        {
            if (i == _inserts.Count) _inserts.Add(new Insert(sql.Insert));
            var insert = _inserts[i];
            if (autoPrepare) insert.Renew();
            var row = rows[i];
            insert.Id.TypedValue = row.MessageId;
            insert.Type.TypedValue = row.TypeId;
            insert.Format.TypedValue = (short)format;
            insert.Encoding.TypedValue = (short)row.Encoding;
            insert.Correlation.TypedValue = row.CorrelationId;
            insert.TraceParent.TypedValue = row.TraceParent;
            insert.Content.TypedValue = content.Slice(row.Offset, row.Size);
            commands.Add(insert.Command);
        }
        if (autoPrepare) _notify = _commit = null;
        if (notifySql is not null) commands.Add(_notify ??= new NpgsqlBatchCommand(notifySql));
        if (end) commands.Add(_commit ??= new NpgsqlBatchCommand("COMMIT"));
        _batch.Connection = connection;
        _batch.Transaction = transaction;
        return _batch;
    }

    public bool TryReset()
    {
        // Releases the connection, the payload slices and the traceparent strings.
        _batch.BatchCommands.Clear();
        _batch.Transaction = null;
        _batch.Connection = null;
        foreach (var insert in _inserts)
        {
            insert.Content.TypedValue = default;
            insert.TraceParent.TypedValue = null;
        }
        return _inserts.Count <= MaxRetained;
    }

    public void Dispose()
    {
        TryReset();
        _batch.Dispose();
    }
}
