using System.Data;
using CommunityToolkit.Diagnostics;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

// The statements of the one-line call (StandaloneOutbox): one insert that commits by itself, and the comparison with a row that
// was there before it.
public sealed partial class NpgsqlOutboxWriter
{
    /// <summary>
    /// The most inserts of one call. A row that is deleted between the insert and the read costs one more, and three were needed
    /// at most beside constant deletes. Only a row that stays hidden gets here: a trigger that drops the insert, or a row security
    /// policy that hides the stored row.
    /// </summary>
    internal const int MaxStandaloneInserts = 1000;

    internal void Return(NpgsqlArrayWriteBuffer buffer) => _buffers.Return(buffer);

    /// <summary>A pooled buffer with the one message, for <see cref="StoreStandaloneAsync"/>. The caller returns it. Every mistake is thrown here.</summary>
    internal NpgsqlArrayWriteBuffer SerializeStandalone<T>(T message, Guid? eventId, Guid? messageId, out Guid id) where T : notnull =>
        SerializeOne(message, eventId, messageId, "outbox.For(connection, transaction).InsertManyAsync", out id);

    /// <summary>
    /// Stores the message of <paramref name="row"/> unless its id is stored, on an open connection without a transaction.
    /// PostgreSQL commits the one statement by itself, and the row count is used only after the whole answer was read.
    /// <see cref="OutboxStoreResult.AlreadyStored"/> is returned only after the comparison with the stored row; when that row is
    /// gone by then, the insert runs again.
    /// </summary>
    /// <exception cref="OutboxCommitUnknownException">The insert was sent, and its outcome is unknown.</exception>
    /// <exception cref="InvalidOperationException">The id is stored with another message; this call stored nothing.</exception>
    internal async Task<OutboxStoreResult> StoreStandaloneAsync(NpgsqlConnection connection, NpgsqlArrayWriteBuffer row, Guid id,
        CancellationToken ct)
    {
        var insert = row.BindInsertIfAbsent(connection);
        // Set on every use: the command is pooled. Without a limit a silent server would hold the call for ever.
        var timeout = insert.CommandTimeout = NpgsqlOutboxCommit.TimeoutSeconds(connection);
        await PrepareWithinAsync(connection, insert, timeout, ct);
        var repeated = false;
        for (var attempt = 0; attempt < MaxStandaloneInserts; attempt++)
        {
            // Nothing of this attempt was sent, and the ones before it stored nothing: a plain cancellation.
            ct.ThrowIfCancellationRequested();
            int inserted;
            try
            {
                inserted = await insert.ExecuteNonQueryAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.SerializationFailure && !repeated)
            {
                // Where the default isolation is stricter than READ COMMITTED, an insert that waited for the first one fails so.
                repeated = true;
                continue;
            }
            catch (Exception ex) when (NpgsqlOutboxCommit.IsUnknown(ex, null))
            {
                throw new OutboxCommitUnknownException([id], ex);
            }
            if (inserted > 0)
            {
                OutboxInstrumentation.MessagesEnqueued.Add(1);
                return OutboxStoreResult.Stored;
            }
            if (await IsStoredAsync(connection, row, id, timeout, ct))
                return OutboxStoreResult.AlreadyStored;
        }
        return ThrowHelper.ThrowInvalidOperationException<OutboxStoreResult>($"The event {id} was not stored: PostgreSQL inserted no row "
            + "and shows no row with this id. A trigger drops the insert, or a row security policy hides the stored row.");
    }

    /// <summary>
    /// Prepares the insert. The preparation follows the command timeout of the connection and not that of the command, so without
    /// one (0) it gets the limit here. The insert was not sent, so the end of the limit is an ordinary transient error.
    /// </summary>
    private static async Task PrepareWithinAsync(NpgsqlConnection connection, NpgsqlCommand insert, int seconds, CancellationToken ct)
    {
        if (connection.CommandTimeout > 0)
        {
            await insert.EnsurePreparedAsync(ct);
            return;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            await insert.EnsurePreparedAsync(limit.Token);
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested)
        {
            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ex.Message, ex, ct);
            throw new NpgsqlException("The insert was not sent: preparing it exceeded the time limit.",
                new TimeoutException($"Preparing the insert took longer than {seconds} s.", ex));
        }
    }

    /// <summary>
    /// Whether the message of <paramref name="row"/> is stored under <paramref name="id"/>; false when no such row exists. This is
    /// the only place that says what counts as the same message: the type, the format, the content before compression
    /// and the metadata, which holds the outside message id.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another message is stored under the id.</exception>
    private async Task<bool> IsStoredAsync(NpgsqlConnection connection, NpgsqlArrayWriteBuffer row, Guid id, int timeout, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand(_sql.StoredMessage, connection) { CommandTimeout = timeout };
        select.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await select.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
        if (!await reader.ReadAsync(ct))
            return false;
        var (typeId, format, encoding, content, metadata) = row.Single;
        var differs =
            reader.GetInt32(0) != typeId ? "type"
            : reader.GetInt16(1) != (short)format ? "format"
            : !SameContent(await reader.GetFieldValueAsync<byte[]>(3, ct), (OutboxContentEncoding)reader.GetInt16(2), content, encoding, id) ? "content"
            : (await reader.IsDBNullAsync(4, ct) ? null : reader.GetString(4)) != metadata ? "message id"
            : null;
        return differs is null || ThrowHelper.ThrowInvalidOperationException<bool>(
            $"The event id {id} is already stored, and the {differs} differs. This call stored nothing. Either another message has this id, "
            + "or the same message serialized to other bytes this time. A call with a new id stores a second message, which is sent too.");
    }

    // The same bytes in the same encoding are the same content. Otherwise the compression can be what differs.
    private bool SameContent(ReadOnlyMemory<byte> stored, OutboxContentEncoding storedEncoding, ReadOnlyMemory<byte> content,
        OutboxContentEncoding encoding, Guid id)
    {
        if (storedEncoding == encoding && stored.Span.SequenceEqual(content.Span))
            return true;
        if (!serializer.TryDecompress(stored, storedEncoding, out var storedPlain) || !serializer.TryDecompress(content, encoding, out var plain))
            return ThrowHelper.ThrowInvalidOperationException<bool>($"The event id {id} is stored, but the registered serializer cannot "
                + $"decompress {storedEncoding} or {encoding}, so the two messages cannot be compared. Nothing was stored.");
        return storedPlain.Span.SequenceEqual(plain.Span);
    }
}
