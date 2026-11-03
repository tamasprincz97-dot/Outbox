using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.Storage;

namespace Outbox.Comparisons;

/// <summary>Measures only. The library's claim, with completion deleting the row instead of marking it, which gives up processed history.</summary>
internal sealed class DeleteOnCompleteStore(NpgsqlDataSource db) : IOutboxStore, IDisposable
{
    private readonly NpgsqlOutboxStore _inner = new(db);
    public async ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("DELETE FROM outbox.outbox_messages WHERE id = ANY($1) AND locked_by = $2 AND processed_on_utc IS NULL", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = messageIds.ToArray() });
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = claimToken });
        await command.PrepareAsync(ct);
        return await command.ExecuteNonQueryAsync(ct);
    }
    public ValueTask<OutboxMessageBatch> ClaimAsync(int batchSize, string claimToken, TimeSpan leaseDuration, CancellationToken ct = default) => _inner.ClaimAsync(batchSize, claimToken, leaseDuration, ct);
    public ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string claimToken, TimeSpan[] retryIntervals, CancellationToken ct = default) => _inner.RetryAsync(failures, claimToken, retryIntervals, ct);
    public ValueTask<int> RenewAsync(string claimToken, TimeSpan leaseDuration, CancellationToken ct = default) => _inner.RenewAsync(claimToken, leaseDuration, ct);
    public ValueTask<int> ReleaseAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default) => _inner.ReleaseAsync(messageIds, claimToken, ct);
    public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => _inner.GetDeadLettersAsync(limit, ct);
    public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => _inner.ReplayAsync(id, ct);
    public void Dispose() => _inner.Dispose();
}

/// <summary>
/// Measures only. One dispatcher holds a session advisory lock, so it reads with a plain SELECT and commits nothing until completion.
/// It writes no lease, cannot retry or release, and copies each payload twice, so it shows the most this idea could gain and is not usable as it stands.
/// </summary>
internal sealed class PlainSelectStore(NpgsqlDataSource db) : IOutboxStore, IDisposable
{
    private const long LockKey = 7_203_114;
    private NpgsqlConnection? _lock;
    private int _lastCount;

    public async ValueTask<OutboxMessageBatch> ClaimAsync(int batchSize, string claimToken, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        if (_lock is null)
        {
            _lock = await db.OpenConnectionAsync(ct);
            await using var take = new NpgsqlCommand($"select pg_try_advisory_lock({LockKey})", _lock);
            Program.Assert((bool)(await take.ExecuteScalarAsync(ct))!, "another dispatcher holds the lock");
        }
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT id, type_id, content, retry_count FROM outbox.outbox_messages
            WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
            ORDER BY occurred_on_utc, id LIMIT $1
            """, connection);
        command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = batchSize });
        await command.PrepareAsync(ct);
        var messages = new List<OutboxLeasedMessage>(batchSize);
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                messages.Add(new OutboxLeasedMessage(reader.GetGuid(0), reader.GetInt32(1), reader.GetFieldValue<byte[]>(2), reader.GetInt32(3)));
        _lastCount = messages.Count;
        return OutboxMessageBatch.CopyFrom(messages.ToArray());
    }
    public async ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("UPDATE outbox.outbox_messages SET processed_on_utc = clock_timestamp() WHERE id = ANY($1) AND processed_on_utc IS NULL", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = messageIds.ToArray() });
        await command.PrepareAsync(ct);
        return await command.ExecuteNonQueryAsync(ct);
    }
    public ValueTask<int> RenewAsync(string claimToken, TimeSpan leaseDuration, CancellationToken ct = default) => ValueTask.FromResult(_lastCount);
    public ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string claimToken, TimeSpan[] retryIntervals, CancellationToken ct = default) => throw new NotSupportedException();
    public ValueTask<int> ReleaseAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default) => throw new NotSupportedException();
    public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
    public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    public void Dispose() => _lock?.Dispose();
}
