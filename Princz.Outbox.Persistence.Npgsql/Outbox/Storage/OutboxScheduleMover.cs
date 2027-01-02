using System.Data;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Moves due messages from <c>scheduled_messages</c> into the outbox of <paramref name="store"/>, so always into the one that is
/// dispatched. A move is one transaction with one statement that deletes and inserts: it happens wholly or not at all.
/// </summary>
/// <remarks>
/// Claims take the lowest ids first, so a later message waits behind everything that has moved. A move therefore only fills the
/// outbox up to <see cref="Cap"/> waiting messages, which is about 50 ms of work at 10,000 messages a second. One process moves at
/// a time, or two would fill the same room; <c>SKIP LOCKED</c> alone would keep the moves apart.
/// </remarks>
internal sealed class OutboxScheduleMover(NpgsqlOutboxStore store)
{
    /// <summary>The number of waiting messages in the outbox up to which a move fills it.</summary>
    internal const int Cap = 500;

    /// <summary>The smallest move, and what moves without room when the scheduled messages have waited long enough.</summary>
    internal const int Floor = 50;

    private readonly OutboxScheduleSql _sql = store.Sql.Schedule;
    private readonly long _lockKey = OutboxSchemaName.ScheduleLockKey(store.Schema);
    // Used again by every move: 8 KB for a full one.
    private readonly List<Guid> _ids = new(Cap);

    /// <summary>The time until the next message is due by the clock of the database: zero when one is, at most <paramref name="limit"/>.</summary>
    internal async ValueTask<TimeSpan> NextDueAsync(TimeSpan limit, CancellationToken ct)
    {
        await using var connection = await store.OpenAsync(ct);
        await using var command = new NpgsqlCommand(_sql.NextDue, connection)
        {
            Parameters = { new NpgsqlParameter<TimeSpan> { NpgsqlDbType = NpgsqlDbType.Interval, TypedValue = limit } },
        };
        return await command.ExecuteScalarAsync(ct) is double seconds ? TimeSpan.FromSeconds(seconds) : limit;
    }

    /// <summary>
    /// Moves what the outbox has room for. <paramref name="starved"/> moves <see cref="Floor"/> messages also without room. More: the
    /// move stopped at its limit, so messages may still be due.
    /// </summary>
    internal async ValueTask<(int Moved, bool More)> MoveAsync(bool starved, CancellationToken ct)
    {
        await using var connection = await store.OpenAsync(ct);
        // SKIP LOCKED works only here, whatever the default of the database is.
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        int pending;
        var bound = store.FreshBound;
        await using (var enter = new NpgsqlCommand(bound is null ? _sql.Enter : _sql.EnterFrom, connection, transaction)
        {
            Parameters =
            {
                new NpgsqlParameter<long> { NpgsqlDbType = NpgsqlDbType.Bigint, TypedValue = _lockKey },
                new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = Cap },
            },
        })
        {
            if (bound is { } lowest) enter.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = lowest });
            // ! The statement always returns one number.
            pending = (int)(await enter.ExecuteScalarAsync(ct))!;
        }
        if (pending < 0) return (0, false);
        var room = Cap - pending;
        var limit = room >= Floor ? room : starved ? Floor : 0;
        if (limit == 0) return (0, true);
        int moved;
        await using (var move = CreateMove(connection, transaction, limit)) moved = await move.ExecuteNonQueryAsync(ct);
        // Without the token: a stop waits for the answer instead of leaving the outcome open.
        await transaction.CommitAsync(CancellationToken.None);
        return (moved, moved == limit);
    }

    /// <summary>The move of at most <paramref name="limit"/> messages, with ids of this moment. Run it before the next one is
    /// made, which takes over the list of the ids.</summary>
    internal NpgsqlCommand CreateMove(NpgsqlConnection connection, NpgsqlTransaction transaction, int limit)
    {
        var now = store.TimeProvider.GetUtcNow();
        _ids.Clear();
        for (var i = 0; i < limit; i++) _ids.Add(OutboxMessageIds.New(now));
        // Guid.CompareTo compares the fields unsigned, which is the order of PostgreSQL, so the first due gets the lowest id.
        _ids.Sort();
        return new NpgsqlCommand(_sql.Move, connection, transaction)
        {
            Parameters =
            {
                new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = limit },
                new NpgsqlParameter<List<Guid>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = _ids },
            },
        };
    }
}
