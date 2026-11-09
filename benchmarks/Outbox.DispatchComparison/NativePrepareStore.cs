using System.Data;
using System.Runtime.CompilerServices;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.Storage;
using CoreCommandPool = Princz.Outbox.Outbox.Storage.NpgsqlCommandPool;

namespace Outbox.DispatchComparison;

/// <summary>
/// Paired benchmark controls differing only in explicit PrepareAsync calls.
/// Uses the actual core command cache, SQL, owned batch and payload reader through
/// the existing Outbox.Tuning friend assembly; this is not a production store.
/// </summary>
internal sealed class NativePrepareStore(NpgsqlDataSource source, bool explicitlyPrepare) : IOutboxStore, IAsyncDisposable
{
    private readonly NpgsqlPooledOutboxStore _administration = new(source);
    private readonly CoreCommandPool _claim = new(() =>
    {
        var command = new NpgsqlCommand(NpgsqlOutboxStore.ClaimSql);
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<TimeSpan> { NpgsqlDbType = NpgsqlDbType.Interval });
        command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer });
        return command;
    });
    private readonly CoreCommandPool _complete = new(() =>
    {
        var command = new NpgsqlCommand(NpgsqlOutboxStore.CompleteSql);
        command.Parameters.Add(new NpgsqlParameter<List<Guid>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = new(128) });
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text });
        return command;
    });

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxMessageBatch> ClaimAsync(int size, string token, TimeSpan lease, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        var command = _claim.Rent(connection);
        var batch = new OutboxMessageBatch(size);
        try
        {
            ((NpgsqlParameter<string>)command.Parameters[0]).TypedValue = token;
            ((NpgsqlParameter<TimeSpan>)command.Parameters[1]).TypedValue = lease;
            ((NpgsqlParameter<int>)command.Parameters[2]).TypedValue = size;
            if (explicitlyPrepare) await command.PrepareAsync(ct).ConfigureAwait(false);
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
            await NpgsqlOutboxStore.ReadBatchAsync(reader, batch, ct).ConfigureAwait(false);
            return batch;
        }
        catch { batch.Dispose(); throw; }
        finally { _claim.Return(command); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> ids, string token, CancellationToken ct = default)
    {
        if (ids.IsEmpty) return 0;
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        var command = _complete.Rent(connection);
        try
        {
            var values = ((NpgsqlParameter<List<Guid>>)command.Parameters[0]).TypedValue!;
            foreach (var id in ids.Span) values.Add(id);
            ((NpgsqlParameter<string>)command.Parameters[1]).TypedValue = token;
            if (explicitlyPrepare) await command.PrepareAsync(ct).ConfigureAwait(false);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _complete.Return(command); }
    }

    public ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string token, TimeSpan[] intervals, CancellationToken ct = default) => _administration.RetryAsync(failures, token, intervals, ct);
    public ValueTask<int> RenewAsync(string token, TimeSpan duration, CancellationToken ct = default) => _administration.RenewAsync(token, duration, ct);
    public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => _administration.GetDeadLettersAsync(limit, ct);
    public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => _administration.ReplayAsync(id, ct);
    public ValueTask<DateTime?> GetOldestPendingAsync(CancellationToken ct = default) => _administration.GetOldestPendingAsync(ct);
    public ValueTask<int> ReleaseAsync(ReadOnlyMemory<Guid> ids, string token, CancellationToken ct = default) => _administration.ReleaseAsync(ids, token, ct);
    public ValueTask DisposeAsync() { _claim.Dispose(); _complete.Dispose(); return _administration.DisposeAsync(); }
}
