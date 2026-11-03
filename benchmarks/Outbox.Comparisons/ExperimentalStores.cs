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
