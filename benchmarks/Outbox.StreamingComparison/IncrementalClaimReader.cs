using System.Buffers;
using System.Data;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.Storage;

namespace Outbox.StreamingComparison;

/// <summary>
/// Benchmark-only committed metadata claim followed by a token-fenced payload iterator.
/// Each yielded payload is valid until the next MoveNextAsync or DisposeAsync.
/// Callers must await publication before advancing. No production store API changes.
/// </summary>
internal sealed class IncrementalClaimReader(NpgsqlDataSource source) : IDisposable
{
    private const string ClaimSql = """
        WITH claimed AS (
            UPDATE outbox.outbox_messages SET locked_by = $1, leased_until = clock_timestamp() + $2
            WHERE id IN (
                SELECT id FROM outbox.outbox_messages
                WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
                  AND (leased_until IS NULL OR leased_until < clock_timestamp())
                  AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
                ORDER BY occurred_on_utc, id LIMIT $3 FOR UPDATE SKIP LOCKED
            )
            RETURNING id, occurred_on_utc
        )
        SELECT id FROM claimed ORDER BY occurred_on_utc, id
        """;
    private const string ReadSql = """
        SELECT id, type_id, retry_count, octet_length(content), content
        FROM outbox.outbox_messages
        WHERE id = ANY($1) AND locked_by = $2 AND processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
          AND leased_until > clock_timestamp()
        ORDER BY occurred_on_utc, id
        """;
    private readonly Princz.Outbox.Outbox.Storage.NpgsqlCommandPool _claim = new(() =>
    {
        var command = new NpgsqlCommand(ClaimSql);
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<TimeSpan> { NpgsqlDbType = NpgsqlDbType.Interval });
        command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer });
        return command;
    });
    private readonly Princz.Outbox.Outbox.Storage.NpgsqlCommandPool _read = new(() =>
    {
        var command = new NpgsqlCommand(ReadSql);
        command.Parameters.Add(new NpgsqlParameter<List<Guid>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = new(128) });
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text });
        return command;
    });
    internal long OutstandingPayloadBytes { get; private set; }
    internal long PeakPayloadBytes { get; private set; }
    internal int PayloadRents { get; private set; }
    internal int PayloadReturns { get; private set; }
    internal int ActiveReaders { get; private set; }
    internal double MetadataReadScopeMilliseconds { get; private set; }
    internal double PayloadReadScopeMilliseconds { get; private set; }
    private long _leaseDeadline;
    internal void EnsureLeaseNotExpired()
    {
        if (Stopwatch.GetTimestamp() >= _leaseDeadline)
            throw new InvalidOperationException("Benchmark claim lease expired before publication");
    }
    internal void ResetMetrics()
    {
        if (OutstandingPayloadBytes != 0 || ActiveReaders != 0) throw new InvalidOperationException("Previous iterator still owns resources");
        PeakPayloadBytes = 0; PayloadRents = 0; PayloadReturns = 0;
        MetadataReadScopeMilliseconds = 0; PayloadReadScopeMilliseconds = 0;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<int> ClaimIdsAsync(Memory<Guid> destination, string token, TimeSpan lease, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (destination.IsEmpty) throw new ArgumentOutOfRangeException(nameof(destination));
        var start = Stopwatch.GetTimestamp();
        _leaseDeadline = checked(start + (long)(lease.TotalSeconds * Stopwatch.Frequency));
        try
        {
            await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
            var command = _claim.Rent(connection);
            try
            {
                ((NpgsqlParameter<string>)command.Parameters[0]).TypedValue = token;
                ((NpgsqlParameter<TimeSpan>)command.Parameters[1]).TypedValue = lease;
                ((NpgsqlParameter<int>)command.Parameters[2]).TypedValue = destination.Length;
                await command.PrepareAsync(ct).ConfigureAwait(false);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                var count = 0;
                while (await reader.ReadAsync(ct).ConfigureAwait(false)) destination.Span[count++] = reader.GetGuid(0);
                // Reader and connection are disposed, including ReadyForQuery/implicit commit,
                // before the caller can start externally visible publication.
                return count;
            }
            finally { _claim.Return(command); }
        }
        finally { MetadataReadScopeMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds; }
    }

    internal async IAsyncEnumerable<OutboxLeasedMessage> ReadClaimedAsync(ReadOnlyMemory<Guid> ids, string token,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (ids.IsEmpty) yield break;
        var start = Stopwatch.GetTimestamp();
        try
        {
            await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
            var command = _read.Rent(connection);
            try
            {
                var values = ((NpgsqlParameter<List<Guid>>)command.Parameters[0]).TypedValue!;
                foreach (var id in ids.Span) values.Add(id);
                ((NpgsqlParameter<string>)command.Parameters[1]).TypedValue = token;
                await command.PrepareAsync(ct).ConfigureAwait(false);
                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
                ActiveReaders++;
                try
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var id = reader.GetGuid(0);
                        var type = reader.GetInt32(1);
                        var retry = reader.GetInt32(2);
                        var length = reader.GetInt32(3);
                        var payload = ArrayPool<byte>.Shared.Rent(length);
                        PayloadRents++;
                        OutstandingPayloadBytes += payload.Length;
                        PeakPayloadBytes = Math.Max(PeakPayloadBytes, OutstandingPayloadBytes);
                        try
                        {
                            await using (var stream = reader.GetStream(4))
                                await stream.ReadExactlyAsync(payload.AsMemory(0, length), ct).ConfigureAwait(false);
                            EnsureLeaseNotExpired();
                            yield return new OutboxLeasedMessage(id, type, payload.AsMemory(0, length), retry);
                            ct.ThrowIfCancellationRequested();
                        }
                        finally
                        {
                            OutstandingPayloadBytes -= payload.Length;
                            PayloadReturns++;
                            ArrayPool<byte>.Shared.Return(payload);
                        }
                    }
                }
                finally { ActiveReaders--; }
            }
            finally { _read.Return(command); }
        }
        finally { PayloadReadScopeMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds; }
    }

    // Paired control: identical two SQL statements/projection/stream reading to the iterator,
    // but retain all rented payloads and close the reader before starting publication.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<OutboxMessageBatch> ReadFullBatchAsync(ReadOnlyMemory<Guid> ids, string token, CancellationToken ct = default)
    {
        var batch = new OutboxMessageBatch(Math.Max(1, ids.Length));
        if (ids.IsEmpty) return batch;
        var start = Stopwatch.GetTimestamp();
        try
        {
            await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
            var command = _read.Rent(connection);
            try
            {
                var values = ((NpgsqlParameter<List<Guid>>)command.Parameters[0]).TypedValue!;
                foreach (var id in ids.Span) values.Add(id);
                ((NpgsqlParameter<string>)command.Parameters[1]).TypedValue = token;
                await command.PrepareAsync(ct).ConfigureAwait(false);
                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var id = reader.GetGuid(0);
                    var type = reader.GetInt32(1);
                    var retry = reader.GetInt32(2);
                    var length = reader.GetInt32(3);
                    var payload = ArrayPool<byte>.Shared.Rent(length);
                    try
                    {
                        await using (var stream = reader.GetStream(4))
                            await stream.ReadExactlyAsync(payload.AsMemory(0, length), ct).ConfigureAwait(false);
                        EnsureLeaseNotExpired();
                        batch.Add(id, type, payload, length, retry);
                    }
                    catch { ArrayPool<byte>.Shared.Return(payload); throw; }
                }
                return batch;
            }
            finally { _read.Return(command); }
        }
        catch { batch.Dispose(); throw; }
        finally { PayloadReadScopeMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds; }
    }

    public void Dispose() { _claim.Dispose(); _read.Dispose(); }
}
