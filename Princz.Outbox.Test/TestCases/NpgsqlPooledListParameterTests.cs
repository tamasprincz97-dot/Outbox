using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The connection is lost while a large command is sent. Npgsql has measured every list by then, and keeps the size of those it
/// did not send; the pooled command must not use them for the lists of the next caller.
/// </summary>
public sealed class NpgsqlPooledListParameterTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    public sealed record LargeCommit(int Number);

    // More than one write buffer of ids, and still a size that the pools keep.
    private const int Many = 1000;

    [Fact]
    public async Task Insert_AfterALostConnection_StoresTheNextCommit()
    {
        MessageTypeHelper.Add(9874, typeof(LargeCommit));
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var writer = Writer();
        using var buffer = writer.CreateBuffer();
        await using (var lost = await source.OpenConnectionAsync())
        {
            await using var transaction = await lost.BeginTransactionAsync();
            for (var i = 0; i < Many; i++) writer.Append(buffer, new LargeCommit(i), null, null, "");
            await EndAsync(source, lost);
            await Assert.ThrowsAnyAsync<NpgsqlException>(() => buffer.Bind(lost, transaction, buffer.Payload.WrittenMemory, end: false).ExecuteNonQueryAsync());
        }
        Assert.True(buffer.TryReset());

        for (var i = 0; i < 3; i++) writer.Append(buffer, new LargeCommit(i), null, null, "");
        await using var connection = await source.OpenConnectionAsync();
        await using var next = await connection.BeginTransactionAsync();
        Assert.Equal(3, await buffer.Bind(connection, next, buffer.Payload.WrittenMemory, end: false).ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task Save_AfterALostConnection_SavesTheNextBatch()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var save = new NpgsqlOutboxSaveCommand(OutboxLayoutSql.For(TestLayout.Current, TestSchema.Current));
        await using (var lost = await source.OpenConnectionAsync())
        {
            await using var transaction = await lost.BeginTransactionAsync();
            var batch = save.Bind(lost, transaction, Ids(Many), Failures(Ids(Many)));
            await save.EnsurePreparedAsync(default);
            await EndAsync(source, lost);
            await Assert.ThrowsAnyAsync<NpgsqlException>(() => batch.ExecuteNonQueryAsync());
        }
        Assert.True(save.TryReset());

        MessageTypeHelper.Add(9874, typeof(LargeCommit));
        using var buffer = Writer().CreateBuffer();
        Guid[] ids = [.. Enumerable.Range(0, 6).Select(i => Writer().Append(buffer, new LargeCommit(i), null, null, ""))];
        await using var connection = await source.OpenConnectionAsync();
        await using var next = await connection.BeginTransactionAsync();
        await buffer.Bind(connection, next, buffer.Payload.WrittenMemory, end: false).ExecuteNonQueryAsync();
        // Its guard fails the save when it does not reach each of these rows.
        var healthy = save.Bind(connection, next, ids.AsSpan(0, 3), Failures(ids[3..]));
        await save.EnsurePreparedAsync(default);
        await healthy.ExecuteNonQueryAsync();
    }

    private static NpgsqlOutboxWriter Writer() => new(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System,
        new NpgsqlOutboxWriterTests.CountingNotifier(), TestLayout.Current, schema: TestSchema.Current);

    private static Guid[] Ids(int count) => [.. Enumerable.Range(0, count).Select(static _ => OutboxMessageIds.New())];

    private static OutboxRetry[] Failures(Guid[] ids) => [.. ids.Select(static id => new OutboxRetry(id, 1, "failed", TimeSpan.Zero))];

    private static async Task EndAsync(NpgsqlDataSource source, NpgsqlConnection connection)
    {
        await using var end = source.CreateCommand($"SELECT pg_terminate_backend({connection.ProcessID}, 5000)");
        Assert.Equal(true, await end.ExecuteScalarAsync());
    }
}
