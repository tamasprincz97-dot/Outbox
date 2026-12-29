using System.Data;
using Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// A duplicate returns as soon as the insert reports the conflict; its rollback and the return of its connection finish in
/// the background (<see cref="NpgsqlInboxRepository.EndDuplicateAsync"/>).
/// </summary>
public sealed class InboxDuplicateRollbackTests(TestDbInDockerFixture fixture) : IClassFixture<TestDbInDockerFixture>
{
    private string ConnectionString => fixture.TestDbInDocker.TestDbContextFactory.ConnectionString;

    private NpgsqlDataSource Source(int poolSize, out string pool) =>
        NpgsqlDataSource.Create(PoolSessions.Named(ConnectionString, out pool, poolSize));

    /// <summary>The background rollbacks hold their connections for a moment after the callers have their answers.</summary>
    private async Task<int> WaitUntilNothingIsBusyAsync(string pool)
    {
        for (var waited = 0; ; waited += 20)
        {
            var (total, busy) = await PoolSessions.CountAsync(ConnectionString, pool);
            if (busy == 0) return total;
            Assert.True(waited < 10_000, $"{busy} connections were still busy after 10 seconds.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task ThousandConcurrentDuplicates_OnAPoolOfFour_AllFinish_AndReturnTheirConnections()
    {
        await using var source = Source(poolSize: 4, out var pool);
        var repository = new NpgsqlInboxRepository(source, schema: TestSchema.Current);
        var messageId = Guid.NewGuid();
        await using (var first = await repository.BeginProcessingAsync(messageId, consumerId: 7))
        {
            Assert.NotNull(first);
            await first.CommitAsync();
        }

        var duplicates = await Task.WhenAll(Enumerable.Range(0, 1000).Select(_ => repository.BeginProcessingAsync(messageId, consumerId: 7).AsTask()))
            .WaitAsync(TimeSpan.FromSeconds(60));

        Assert.All(duplicates, Assert.Null);
        Assert.InRange(await WaitUntilNothingIsBusyAsync(pool), 1, 4);
        // Another consumer of the same message is not a duplicate, and the pool still serves it.
        await using var other = await repository.BeginProcessingAsync(messageId, consumerId: 8);
        Assert.NotNull(other);
    }

    [Fact]
    public async Task FailedBackgroundRollback_ClosesItsConnection_AndThrowsNothing()
    {
        await using var source = Source(poolSize: 4, out var pool);
        var connection = await source.OpenConnectionAsync();
        var transaction = await connection.BeginTransactionAsync();
        int backend;
        await using (var probe = new NpgsqlCommand("SELECT pg_backend_pid()", connection, transaction))
            backend = (int)(await probe.ExecuteScalarAsync())!;
        await using (var administrator = await source.OpenConnectionAsync())
        {
            await using (var terminate = new NpgsqlCommand($"SELECT pg_terminate_backend({backend})", administrator))
                await terminate.ExecuteNonQueryAsync();
            // The signal is asynchronous; the rollback must meet a backend that is already gone.
            await using var gone = new NpgsqlCommand($"SELECT count(*) FROM pg_stat_activity WHERE pid = {backend}", administrator);
            for (var waited = 0; (long)(await gone.ExecuteScalarAsync())! > 0; waited += 10)
            {
                Assert.True(waited < 10_000, "The backend was still running 10 seconds after it was terminated.");
                await Task.Delay(10);
            }
        }

        await NpgsqlInboxRepository.EndDuplicateAsync(connection, transaction);

        Assert.Equal(ConnectionState.Closed, connection.State);
        // The broken connection was closed, not returned. Npgsql also clears the pool after a terminated backend, so the
        // administrator's idle connection may be gone too.
        var (total, busy) = await PoolSessions.CountAsync(ConnectionString, pool);
        Assert.Equal(0, busy);
        Assert.InRange(total, 0, 1);
        await using var again = await source.OpenConnectionAsync();
        await using var works = new NpgsqlCommand("SELECT 1", again);
        Assert.Equal(1, await works.ExecuteScalarAsync());
    }
}
