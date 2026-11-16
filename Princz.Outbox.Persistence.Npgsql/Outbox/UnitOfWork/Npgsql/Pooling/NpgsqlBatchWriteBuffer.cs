using System.Runtime.InteropServices;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The Batch writer's batch, one insert per message with its typed parameters, pooled per provider and reused across
/// commits: a warm commit of up to as many messages as the buffer has seen allocates no parameter. It holds a connection
/// only while a unit of work commits.
/// </summary>
/// <remarks>
/// The batch is prepared on every commit, which finds the connection's statement after the first time (no round trip).
/// A prepared batch command keeps its statement when it moves to another connection and fails there with 26000
/// (NpgsqlCommandReuseTests), so every commit first resets each command by assigning it its own text, which drops the
/// statement (NpgsqlBatchCommandResetTests).
/// </remarks>
internal sealed class NpgsqlBatchWriteBuffer(OutboxLayoutSql sql) : IPooledResettable
{
    private readonly NpgsqlBatch _batch = new();
    private readonly List<Insert> _inserts = [];
    private readonly NpgsqlBatchCommand _commit = new("COMMIT");
    // The inserts the last Bind filled, set before its loop so a bind that fails midway is still cleared in full.
    private int _bound;

    /// <summary>Beyond this many cached inserts the buffer is not kept.</summary>
    private const int MaxRetained = 1024;

    [StructLayout(LayoutKind.Auto)]
    private readonly struct Insert
    {
        internal readonly NpgsqlParameter<Guid> Id = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
        internal readonly NpgsqlParameter<int> Type = new() { NpgsqlDbType = NpgsqlDbType.Integer };
        internal readonly NpgsqlParameter<short> Format = new() { NpgsqlDbType = NpgsqlDbType.Smallint };
        internal readonly NpgsqlParameter<short> Encoding = new() { NpgsqlDbType = NpgsqlDbType.Smallint };
        internal readonly NpgsqlParameter<Guid?> Correlation = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
        internal readonly NpgsqlParameter<string?> TraceParent = new() { NpgsqlDbType = NpgsqlDbType.Text };
        internal readonly NpgsqlParameter<ReadOnlyMemory<byte>> Content = new() { NpgsqlDbType = NpgsqlDbType.Bytea };
        internal readonly NpgsqlBatchCommand Command;

        internal Insert(string text) => Command = new(text)
        {
            Parameters = { Id, Type, Format, Encoding, Correlation, TraceParent, Content },
        };
    }

    /// <summary>Drops the statement the command was prepared with, which belongs to the connection it last ran on.</summary>
    private static NpgsqlBatchCommand Reset(NpgsqlBatchCommand command)
    {
#pragma warning disable S1656 // Deliberate: the setter is what drops the prepared statement.
        command.CommandText = command.CommandText;
#pragma warning restore S1656
        return command;
    }

    /// <summary>The cached insert commands (tests).</summary>
    internal int Cached => _inserts.Count;

    /// <summary>
    /// Fills one insert per row (payloads sliced from <paramref name="content"/>), then the NOTIFY and, with
    /// <paramref name="end"/>, the COMMIT, and attaches the batch to this unit's connection and transaction.
    /// </summary>
    internal NpgsqlBatch Bind(NpgsqlConnection connection, NpgsqlTransaction transaction, ReadOnlySpan<OutboxContentMetadata> rows,
        ReadOnlyMemory<byte> content, OutboxContentFormat format, bool end)
    {
        var commands = _batch.BatchCommands;
        while (_inserts.Count < rows.Length) _inserts.Add(new Insert(sql.Insert));
        _bound = rows.Length;
        var inserts = CollectionsMarshal.AsSpan(_inserts)[..rows.Length];
        for (var i = 0; i < inserts.Length; i++)
        {
            ref readonly var insert = ref inserts[i];
            ref readonly var row = ref rows[i];
            insert.Id.TypedValue = row.MessageId;
            insert.Type.TypedValue = row.TypeId;
            insert.Format.TypedValue = (short)format;
            insert.Encoding.TypedValue = (short)row.Encoding;
            insert.Correlation.TypedValue = row.CorrelationId;
            insert.TraceParent.TypedValue = row.TraceParent;
            insert.Content.TypedValue = content.Slice(row.Offset, row.Size);
            commands.Add(Reset(insert.Command));
        }
        if (end) commands.Add(Reset(_commit));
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
        // Only the inserts the last unit bound hold anything; the rest were cleared when their unit ended.
        foreach (ref readonly var insert in CollectionsMarshal.AsSpan(_inserts)[.._bound])
        {
            insert.Content.TypedValue = default;
            insert.TraceParent.TypedValue = null;
        }
        _bound = 0;
        return _inserts.Count <= MaxRetained;
    }

    public void Dispose()
    {
        TryReset();
        _batch.Dispose();
    }
}
