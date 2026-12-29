using Princz.Outbox.Test.TestUtils;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// Pins the reset the Batch writer's pooled batch relies on (Npgsql 10.0.3): assigning a prepared batch command its own
/// CommandText drops the statement of the connection it ran on, so preparing it on another connection finds or creates that
/// connection's statement. Without the reset it executes the first connection's statement name there and fails with 26000
/// (<see cref="NpgsqlCommandReuseTests.PreparedBatchCommand_CannotMoveToAnotherConnection"/>). If Npgsql changes this, these fail.
/// </summary>
public sealed class NpgsqlBatchCommandResetTests : IAsyncLifetime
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
    public async Task PreparedBatchCommand_ResetByItsOwnCommandText_MovesBetweenConnections()
    {
        await using var a = await _dataSource.OpenConnectionAsync();
        await using var b = await _dataSource.OpenConnectionAsync();
        Assert.NotEqual(a.ProcessID, b.ProcessID);
        var value = new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer };
        var command = new NpgsqlBatchCommand("SELECT $1 + 1") { Parameters = { value } };
        await using var batch = new NpgsqlBatch { BatchCommands = { command } };

        foreach (var (connection, input) in new[] { (a, 1), (b, 2), (a, 3), (b, 4) })
        {
            command.CommandText = command.CommandText;
            batch.Connection = connection;
            value.TypedValue = input;
            await batch.PrepareAsync();
            Assert.Equal(input + 1, (int)(await batch.ExecuteScalarAsync())!);
        }

        // Each connection prepared the statement once, though the batch was prepared there twice.
        Assert.Equal(1, await PreparedCount(a));
        Assert.Equal(1, await PreparedCount(b));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchWriteBuffer_MovesBetweenConnections_PreparingEachStatementOncePerConnection(bool commitWithInsert)
    {
        await using var a = await _dataSource.OpenConnectionAsync();
        await using var b = await _dataSource.OpenConnectionAsync();
        using var buffer = new NpgsqlBatchWriteBuffer(OutboxLayoutSql.For(OutboxStorageLayout.SingleTable, TestSchema.Current));
        var content = "{}"u8.ToArray();
        var saved = 0L;
        // Varying counts: a later commit reuses inserts that last ran on the other connection, or were left out.
        foreach (var (connection, count) in new[] { (a, 2), (b, 3), (a, 3), (b, 1), (a, 2) })
        {
            await using var transaction = await connection.BeginTransactionAsync();
            var rows = Enumerable.Range(0, count)
                .Select(_ => new OutboxContentMetadata(OutboxMessageIds.New(), 1, 0, content.Length, OutboxContentEncoding.None, OutboxContentFormat.Raw)).ToArray();
            var batch = buffer.Bind(connection, transaction, rows, content, commitWithInsert);
            await batch.PrepareAsync();
            await batch.ExecuteNonQueryAsync();
            if (!commitWithInsert) await transaction.CommitAsync();
            Assert.True(buffer.TryReset());
            saved += count;
        }

        // The insert, and the COMMIT when it rides along, once on each connection.
        var statements = commitWithInsert ? 2 : 1;
        Assert.Equal(statements, await PreparedCount(a));
        Assert.Equal(statements, await PreparedCount(b));
        await using var stored = _dataSource.CreateCommand(TestSchema.In("SELECT count(*) FROM outbox.outbox_messages"));
        Assert.Equal(saved, await stored.ExecuteScalarAsync());
    }
}
