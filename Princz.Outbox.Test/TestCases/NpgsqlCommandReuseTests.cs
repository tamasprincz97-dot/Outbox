using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// Pins the Npgsql behavior the unpinned command pools rely on: a command or batch object may move between physical
/// connections, and preparing it again on a connection that already has its statement is a lookup, not a new statement.
/// </summary>
public sealed class NpgsqlCommandReuseTests : IAsyncLifetime
{
    private readonly TestDbInDocker _database = new();
    private NpgsqlDataSource _dataSource = null!;

    public async Task InitializeAsync()
    {
        await _database.InitializeAsync();
        await using (var db = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(_database.ConnectionString).Options))
            await db.Database.MigrateAsync();
        // No auto-prepare: only the explicit preparation under test may create statements.
        _dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(_database.ConnectionString) { MaxAutoPrepare = 0 }.ConnectionString);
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

    [Fact]
    public async Task PreparedCommand_MovesBetweenConnections_AndReusesEachConnectionsStatement()
    {
        // Both open at once, so they are two physical connections.
        await using var a = await _dataSource.OpenConnectionAsync();
        await using var b = await _dataSource.OpenConnectionAsync();
        Assert.NotEqual(a.ProcessID, b.ProcessID);
        await using var command = new NpgsqlCommand("SELECT $1 + 1");
        var value = new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer };
        command.Parameters.Add(value);

        foreach (var (connection, input) in new[] { (a, 1), (b, 2), (a, 3), (b, 4) })
        {
            command.Connection = connection;
            value.TypedValue = input;
            Assert.False(command.IsPrepared); // a move always reads as unprepared
            await command.PrepareAsync();
            Assert.True(command.IsPrepared);
            Assert.Equal(input + 1, (int)(await command.ExecuteScalarAsync())!);
        }

        // Each connection prepared the statement once, though the command was prepared there twice.
        Assert.Equal(1, await PreparedCount(a));
        Assert.Equal(1, await PreparedCount(b));
    }

    [Fact]
    public async Task PreparedCommand_MovedWithoutPreparing_RunsUnprepared()
    {
        await using var a = await _dataSource.OpenConnectionAsync();
        await using var b = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT 42", a);
        await command.PrepareAsync();
        Assert.Equal(42, (int)(await command.ExecuteScalarAsync())!);

        command.Connection = b;
        Assert.Equal(42, (int)(await command.ExecuteScalarAsync())!);
        Assert.Equal(0, await PreparedCount(b));
    }

    [Fact]
    public async Task MultiStatementCommand_WithNamedParameters_MovesAndEndsTheTransaction()
    {
        await using var a = await _dataSource.OpenConnectionAsync();
        await using var b = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT @v::int + 1; COMMIT");
        var value = new NpgsqlParameter<int>("v", NpgsqlDbType.Integer);
        command.Parameters.Add(value);

        foreach (var (connection, input) in new[] { (a, 1), (b, 2), (a, 3) })
        {
            await using var transaction = await connection.BeginTransactionAsync();
            command.Connection = connection;
            command.Transaction = transaction;
            value.TypedValue = input;
            await command.EnsurePreparedAsync(CancellationToken.None);
            Assert.Equal(input + 1, (int)(await command.ExecuteScalarAsync())!);
            command.Transaction = null;
            // The COMMIT ended the transaction: a new one can begin on the same connection.
            await using (await connection.BeginTransactionAsync()) { }
        }

        Assert.Equal(2, await PreparedCount(a)); // the SELECT and the COMMIT, once each
        Assert.Equal(2, await PreparedCount(b));
    }

    /// <summary>
    /// Why the pooled save resets its batch before it moves: a prepared batch command moved to another connection executes the
    /// first connection's statement name there, even after preparing again (NpgsqlBatchResetTests shows the reset). If Npgsql
    /// fixes this, this test fails.
    /// </summary>
    [Fact]
    public async Task PreparedBatchCommand_CannotMoveToAnotherConnection()
    {
        await using var a = await _dataSource.OpenConnectionAsync();
        await using var b = await _dataSource.OpenConnectionAsync();
        await using var batch = new NpgsqlBatch(a) { BatchCommands = { new NpgsqlBatchCommand("SELECT 1") } };
        await batch.PrepareAsync();
        await batch.ExecuteNonQueryAsync();

        batch.Connection = b;
        await batch.PrepareAsync();
        var error = await Assert.ThrowsAsync<PostgresException>(() => batch.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InvalidSqlStatementName, error.SqlState);
    }

    [Fact]
    public async Task PreparedCommand_SurvivesItsConnectionBeingKilled()
    {
        await using var command = new NpgsqlCommand("SELECT 7");
        int killedPid;
        await using (var a = await _dataSource.OpenConnectionAsync())
        await using (var killer = await _dataSource.OpenConnectionAsync())
        {
            command.Connection = a;
            await command.PrepareAsync();
            Assert.Equal(7, (int)(await command.ExecuteScalarAsync())!);
            killedPid = a.ProcessID;
            await using var kill = new NpgsqlCommand($"SELECT pg_terminate_backend({killedPid})", killer);
            await kill.ExecuteScalarAsync();
        }

        // The pool may hand out the killed connection first; using it fails, and the next open gets a new one.
        for (var attempt = 0; ; attempt++)
        {
            await using var connection = await _dataSource.OpenConnectionAsync();
            command.Connection = connection;
            try
            {
                if (!command.IsPrepared) await command.PrepareAsync();
                Assert.Equal(7, (int)(await command.ExecuteScalarAsync())!);
                Assert.NotEqual(killedPid, connection.ProcessID);
                return;
            }
            catch (Exception ex) when (attempt == 0 && ex is NpgsqlException or InvalidOperationException) { }
        }
    }
}

