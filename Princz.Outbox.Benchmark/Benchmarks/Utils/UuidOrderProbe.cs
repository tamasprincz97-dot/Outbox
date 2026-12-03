using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Benchmark.Utils;

internal static class UuidOrderProbe
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 0)
        {
            Console.Error.WriteLine("Usage: uuid-order (set OUTBOX_UUID_PROBE_CONNECTION to a PostgreSQL connection string)");
            return 2;
        }

        var connectionString = Environment.GetEnvironmentVariable("OUTBOX_UUID_PROBE_CONNECTION");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Console.Error.WriteLine("Set OUTBOX_UUID_PROBE_CONNECTION to a PostgreSQL connection string.");
            return 2;
        }

        await using var source = NpgsqlDataSource.Create(connectionString);
        await using var command = source.CreateCommand("""
            SELECT ordinal
            FROM unnest($1::uuid[]) WITH ORDINALITY AS sample(id, ordinal)
            ORDER BY id
            """);
        var ids = new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid };
        command.Parameters.Add(ids);

        // Separate timestamps so randomness within one millisecond cannot obscure the timestamp byte order.
        const int count = 4096;
        const long timestampBoundary = 417L << 32;
        var start = DateTimeOffset.FromUnixTimeMilliseconds(timestampBoundary - count / 2);
        Console.WriteLine("Generator | Rows | Adjacent decreases in insertion order | Inserts below prior maximum");
        foreach (var (name, create) in new (string Name, Func<DateTimeOffset, Guid> Create)[]
        {
            ("ByteAether (outbox)", OutboxMessageIds.New),
            ("Cysharp ToGuid", static time => Ulid.NewUlid(time).ToGuid()),
            ("Guid v7", Guid.CreateVersion7),
        })
        {
            ids.TypedValue = Enumerable.Range(0, count).Select(i => create(start.AddMilliseconds(i))).ToArray();
            var rankByInsert = new int[count];
            await using var reader = await command.ExecuteReaderAsync();
            var rank = 0;
            while (await reader.ReadAsync()) rankByInsert[(int)reader.GetInt64(0) - 1] = rank++;
            if (rank != count) throw new InvalidOperationException("The UUID probe did not read every input row.");

            var maxRank = 0;
            var adjacentDecreases = 0;
            var belowMaximum = 0;
            for (var i = 1; i < count; i++)
            {
                if (rankByInsert[i] < rankByInsert[i - 1]) adjacentDecreases++;
                if (rankByInsert[i] < maxRank) belowMaximum++;
                maxRank = Math.Max(maxRank, rankByInsert[i]);
            }
            Console.WriteLine($"{name} | {count} | {adjacentDecreases} | {belowMaximum}");
        }

        return 0;
    }
}
