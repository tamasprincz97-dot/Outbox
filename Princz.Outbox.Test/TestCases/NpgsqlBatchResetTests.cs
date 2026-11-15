using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// Pins the Npgsql 10.0.3 behaviour the pooled save batch relies on: assigning a batch command's CommandText to itself
/// drops its prepared statement, so a prepared <see cref="NpgsqlBatch"/> can move to another physical connection and be
/// prepared there (a lookup when that connection already has the statement). Without the reset it fails with 26000
/// (NpgsqlCommandReuseTests.PreparedBatchCommand_CannotMoveToAnotherConnection). If Npgsql changes either, these fail.
/// </summary>
public sealed class NpgsqlBatchResetTests : IAsyncLifetime
{
    private readonly TestDbInDocker _database = new();
    private NpgsqlDataSource _dataSource = null!;

    public async Task InitializeAsync()
    {
        await _database.InitializeAsync();
        // No auto-prepare: only the explicit preparation under test may create statements.
        _dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(_database.ConnectionString) { MaxAutoPrepare = 0 }.ConnectionString);
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var create = new NpgsqlCommand("CREATE TABLE reset_probe (id int PRIMARY KEY, done boolean NOT NULL DEFAULT false)", connection);
        await create.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        await _dataSource.DisposeAsync();
        await _database.DisposeAsync();
    }

    private static async Task<long> PreparedCount(NpgsqlConnection connection)
    {
        await using var count = new NpgsqlCommand("SELECT count(*) FROM pg_prepared_statements", connection);
        return (long)(await count.ExecuteScalarAsync())!;
    }

    private static void Reset(NpgsqlBatch batch)
    {
        foreach (var command in batch.BatchCommands) command.CommandText = command.CommandText;
    }

    // The save's shape: a guarded positional statement that names $1 twice, then COMMIT, in one round trip.
    private static NpgsqlBatch GuardedSave(NpgsqlParameter<int[]> ids) => new()
    {
        BatchCommands =
        {
            new NpgsqlBatchCommand("""
                WITH updated AS (UPDATE reset_probe SET done = true WHERE id = ANY($1) AND NOT done RETURNING id)
                SELECT 1 / CASE WHEN count(*) = cardinality($1) THEN 1 ELSE 0 END FROM updated
                """) { Parameters = { ids } },
            new NpgsqlBatchCommand("COMMIT"),
        },
    };

    private async Task Seed(params int[] ids)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var insert = new NpgsqlCommand("INSERT INTO reset_probe (id) SELECT unnest($1)", connection)
        {
            Parameters = { new NpgsqlParameter<int[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, TypedValue = ids } },
        };
        await insert.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task PreparedBatch_ResetByCommandText_MovesBetweenConnections_AndReusesEachConnectionsStatements()
    {
        await Seed(1, 2, 3, 4);
        await using var a = await _dataSource.OpenConnectionAsync();
        await using var b = await _dataSource.OpenConnectionAsync();
        Assert.NotEqual(a.ProcessID, b.ProcessID);
        var ids = new NpgsqlParameter<int[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer };
        await using var batch = GuardedSave(ids);

        foreach (var (connection, id) in new[] { (a, 1), (b, 2), (a, 3), (b, 4) })
        {
            await using var transaction = await connection.BeginTransactionAsync();
            batch.Connection = connection;
            batch.Transaction = transaction;
            Reset(batch);
            ids.TypedValue = [id];
            await batch.PrepareAsync();
            await batch.ExecuteNonQueryAsync();
            batch.Transaction = null;
            // The COMMIT in the batch ended the transaction: a new one can begin on the same connection.
            await using (await connection.BeginTransactionAsync()) { }
        }

        // Each connection created the guarded statement and the COMMIT once, though the batch was prepared there twice.
        Assert.Equal(2, await PreparedCount(a));
        Assert.Equal(2, await PreparedCount(b));
        await using var done = new NpgsqlCommand("SELECT count(*) FROM reset_probe WHERE done", a);
        Assert.Equal(4L, (long)(await done.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task PreparedBatch_GuardFails_SkipsTheCommit()
    {
        await Seed(10);
        await using var a = await _dataSource.OpenConnectionAsync();
        await using var b = await _dataSource.OpenConnectionAsync();
        var ids = new NpgsqlParameter<int[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer };
        await using var batch = GuardedSave(ids);
        await using (var warm = await a.BeginTransactionAsync())
        {
            batch.Connection = a;
            batch.Transaction = warm;
            ids.TypedValue = [];
            await batch.PrepareAsync();
            await batch.ExecuteNonQueryAsync();
        }

        // Moved and reset, with one id that matches no row: the guard divides by zero and the COMMIT never runs.
        await using var transaction = await b.BeginTransactionAsync();
        batch.Connection = b;
        batch.Transaction = transaction;
        Reset(batch);
        ids.TypedValue = [10, 11];
        await batch.PrepareAsync();
        var error = await Assert.ThrowsAsync<PostgresException>(() => batch.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.DivisionByZero, error.SqlState);
        await transaction.RollbackAsync();
        await using var done = new NpgsqlCommand("SELECT count(*) FROM reset_probe WHERE done", b);
        Assert.Equal(0L, (long)(await done.ExecuteScalarAsync())!);
    }
}
