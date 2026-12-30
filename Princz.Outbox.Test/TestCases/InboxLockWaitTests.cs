using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The inbox claim with a lock-wait limit: the limit holds for the claim only, the caller's lock_timeout is back afterwards,
/// and limit, insert and restore take one round trip. Each case runs for one message and for a group.
/// </summary>
public sealed class InboxLockWaitTests(TestDbInDockerFixture fixture) : IClassFixture<TestDbInDockerFixture>
{
    private const int ConsumerId = 7_101;
    private const int LimitMilliseconds = 100;
    private static NpgsqlInboxCommands Commands => NpgsqlInboxCommands.For(TestSchema.Current);
    private const string SavedSetting = "outbox.claim_previous_lock_timeout";

    private string ConnectionString => fixture.TestDbInDocker.TestDbContextFactory.ConnectionString;

    private NpgsqlDataSource Source(Action<NpgsqlConnectionStringBuilder>? configure = null)
    {
        // No auto-prepare: only the claim's own preparation may create statements.
        var builder = new NpgsqlConnectionStringBuilder(ConnectionString) { MaxAutoPrepare = 0 };
        configure?.Invoke(builder);
        return NpgsqlDataSource.Create(builder.ConnectionString);
    }

    /// <summary>Claims one message, alone or as a group of one; true when its marker is new.</summary>
    private static async Task<bool> ClaimAsync(bool group, NpgsqlConnection connection, NpgsqlTransaction transaction, Guid messageId,
        int? limit = LimitMilliseconds, CancellationToken ct = default) =>
        group
            ? (await NpgsqlInboxInsertMany.InsertAsync(Commands, connection, transaction, [messageId], ConsumerId, limit, ct)).Contains(messageId)
            : await NpgsqlInboxInsert.TryInsertAsync(Commands, connection, transaction, messageId, ConsumerId, limit, ct);

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Assert.IsType<T>(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static Task<string> LockTimeoutAsync(NpgsqlConnection connection) =>
        ScalarAsync<string>(connection, "SELECT current_setting('lock_timeout')");

    // PostgreSQL shows the setting in the largest whole unit, so the claim reads every unit it can print.
    [Theory]
    [InlineData(false, "0", "0")]
    [InlineData(false, "50", "50ms")]
    [InlineData(false, "100", "100ms")]
    [InlineData(false, "3000", "3s")]
    [InlineData(false, "1500", "1500ms")]
    [InlineData(false, "120000", "2min")]
    [InlineData(false, "7200000", "2h")]
    [InlineData(false, "86400000", "1d")]
    [InlineData(false, "2147483647", "2147483647ms")]
    [InlineData(true, "0", "0")]
    [InlineData(true, "50", "50ms")]
    [InlineData(true, "120000", "2min")]
    [InlineData(true, "2147483647", "2147483647ms")]
    public async Task Claim_RestoresTheTransactionsLockTimeout_ForANewMessageAndADuplicate(bool group, string setting, string shown)
    {
        await using var source = Source();
        await using var connection = await source.OpenConnectionAsync();
        var messageId = Guid.CreateVersion7();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(connection, $"SET LOCAL lock_timeout = {setting}");
            Assert.True(await ClaimAsync(group, connection, transaction, messageId));
            Assert.Equal(shown, await LockTimeoutAsync(connection));
            Assert.False(await ClaimAsync(group, connection, transaction, messageId));
            Assert.Equal(shown, await LockTimeoutAsync(connection));
            await transaction.CommitAsync();
        }

        // The claim changed the setting for its transaction only, and so its saved value.
        Assert.Equal("0", await LockTimeoutAsync(connection));
        Assert.Equal("", await ScalarAsync<string>(connection, $"SELECT current_setting('{SavedSetting}')"));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Claim_LeavesTheSessionsLockTimeout_AfterACommitAndARollback(bool group, bool commit)
    {
        await using var source = Source();
        await using var connection = await source.OpenConnectionAsync();
        await ExecuteAsync(connection, "SET lock_timeout = '4s'");
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.True(await ClaimAsync(group, connection, transaction, Guid.CreateVersion7()));
            Assert.Equal("4s", await LockTimeoutAsync(connection));
            if (commit) await transaction.CommitAsync();
            else await transaction.RollbackAsync();
        }

        Assert.Equal("4s", await LockTimeoutAsync(connection));
    }

    // A tighter setting of the caller must win over the configured limit. The claim casts the setting to interval, so a style is set.
    [Theory]
    [InlineData(false, "0", 100, 100)]
    [InlineData(false, "60000", 100, 100)]
    [InlineData(false, "100", 20_000, 100)]
    [InlineData(true, "0", 100, 100)]
    [InlineData(true, "60000", 100, 100)]
    [InlineData(true, "100", 20_000, 100)]
    public async Task BlockedClaim_TimesOutAfterTheTighterLimit(bool group, string setting, int limit, int expected)
    {
        await using var source = Source();
        var messageId = Guid.CreateVersion7();
        await using var blocker = await source.OpenConnectionAsync();
        await using var blocking = await blocker.BeginTransactionAsync();
        Assert.True(await ClaimAsync(group, blocker, blocking, messageId, limit: null));

        await using var connection = await source.OpenConnectionAsync();
        await ExecuteAsync(connection, "SET intervalstyle = 'sql_standard'");
        // Warm, so the clock covers the wait and not the first use.
        await using (var warm = await connection.BeginTransactionAsync())
            Assert.True(await ClaimAsync(group, connection, warm, Guid.CreateVersion7(), limit));

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(connection, $"SET LOCAL lock_timeout = {setting}");
            var start = Stopwatch.GetTimestamp();
            var error = await Assert.ThrowsAsync<InboxClaimTimeoutException>(() => ClaimAsync(group, connection, transaction, messageId, limit));
            Assert.InRange(Stopwatch.GetElapsedTime(start).TotalMilliseconds, expected * 0.9, 10_000);
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        }

        // The rolled-back transaction leaves nothing behind, and the same connection claims once the blocker is gone.
        Assert.Equal("0", await LockTimeoutAsync(connection));
        await blocking.RollbackAsync();
        await using var retry = await connection.BeginTransactionAsync();
        Assert.True(await ClaimAsync(group, connection, retry, messageId));
    }

    // Parsing the insert takes the table's lock too, so on a connection that has not run it yet the limit must come first.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ClaimBehindATableLock_TimesOut_AlsoOnAFreshConnection(bool group, bool warm)
    {
        await using var source = Source(static options => options.CommandTimeout = 10);
        await using var blocker = await source.OpenConnectionAsync();
        await using var connection = await source.OpenConnectionAsync();
        if (warm)
        {
            await using var first = await connection.BeginTransactionAsync();
            Assert.True(await ClaimAsync(group, connection, first, Guid.CreateVersion7()));
        }

        await using var blocking = await blocker.BeginTransactionAsync();
        // What CREATE INDEX without CONCURRENTLY holds.
        await ExecuteAsync(blocker, TestSchema.In("LOCK TABLE outbox.inbox_messages IN SHARE MODE"));

        await using var transaction = await connection.BeginTransactionAsync();
        var error = await Assert.ThrowsAsync<InboxClaimTimeoutException>(() => ClaimAsync(group, connection, transaction, Guid.CreateVersion7()));
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedOutClaim_RolledBackToASavepoint_RestoresTheLockTimeout_AndTheTransactionGoesOn(bool group)
    {
        await using var source = Source();
        var messageId = Guid.CreateVersion7();
        await using var blocker = await source.OpenConnectionAsync();
        await using var blocking = await blocker.BeginTransactionAsync();
        Assert.True(await ClaimAsync(group, blocker, blocking, messageId, limit: null));

        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, "SET LOCAL lock_timeout = '5s'");
        await transaction.SaveAsync("claim");
        await Assert.ThrowsAsync<InboxClaimTimeoutException>(() => ClaimAsync(group, connection, transaction, messageId));
        await transaction.RollbackAsync("claim");

        Assert.Equal("5s", await LockTimeoutAsync(connection));
        await transaction.SaveAsync("claim");
        Assert.True(await ClaimAsync(group, connection, transaction, Guid.CreateVersion7()));
        await transaction.ReleaseAsync("claim");
        Assert.Equal("5s", await LockTimeoutAsync(connection));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedClaim_Canceled_Throws_AndTheConnectionServesTheNextClaim(bool group)
    {
        await using var source = Source();
        var messageId = Guid.CreateVersion7();
        await using var blocker = await source.OpenConnectionAsync();
        await using var blocking = await blocker.BeginTransactionAsync();
        Assert.True(await ClaimAsync(group, blocker, blocking, messageId, limit: null));

        await using var connection = await source.OpenConnectionAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ClaimAsync(group, connection, transaction, messageId, limit: 30_000, stop.Token).WaitAsync(TimeSpan.FromSeconds(15)));
        }

        await using var next = await connection.BeginTransactionAsync();
        Assert.True(await ClaimAsync(group, connection, next, Guid.CreateVersion7()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedClaim_CommandTimeoutBelowTheLimit_IsNotReportedAsAClaimTimeout(bool group)
    {
        await using var source = Source(static options => options.CommandTimeout = 1);
        var messageId = Guid.CreateVersion7();
        await using var blocker = await source.OpenConnectionAsync();
        await using var blocking = await blocker.BeginTransactionAsync();
        Assert.True(await ClaimAsync(group, blocker, blocking, messageId, limit: null));

        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var error = await Assert.ThrowsAsync<NpgsqlException>(() => ClaimAsync(group, connection, transaction, messageId, limit: 30_000));
        Assert.IsType<TimeoutException>(error.InnerException);
    }

    [Fact]
    public async Task GroupClaim_WithALimit_ReturnsOnlyNewIds_OnceEach()
    {
        await using var source = Source();
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Guid known = Guid.CreateVersion7(), first = Guid.CreateVersion7(), second = Guid.CreateVersion7();
        Assert.True(await ClaimAsync(group: false, connection, transaction, known));

        var claimed = await NpgsqlInboxInsertMany.InsertAsync(Commands, connection, transaction, [second, known, first, second], ConsumerId,
            LimitMilliseconds, CancellationToken.None);

        Assert.True(claimed.SetEquals([first, second]));
        Assert.Empty(await NpgsqlInboxInsertMany.InsertAsync(Commands, connection, transaction, [known, first], ConsumerId, LimitMilliseconds,
            CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedMarker_IsReportedAsItsOwnError_NotAsAClaimTimeout(bool group)
    {
        await using var source = Source();
        await using var connection = await source.OpenConnectionAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => ClaimAsync(group, connection, transaction, Guid.Empty));
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        }

        await using var next = await connection.BeginTransactionAsync();
        Assert.True(await ClaimAsync(group, connection, next, Guid.CreateVersion7()));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ClaimThatGetsTheLockWithinTheLimit_SeesTheOutcome_AndRestoresTheLockTimeout(bool group, bool commit)
    {
        await using var source = Source();
        var messageId = Guid.CreateVersion7();
        await using var blocker = await source.OpenConnectionAsync();
        await using var blocking = await blocker.BeginTransactionAsync();
        Assert.True(await ClaimAsync(group, blocker, blocking, messageId, limit: null));

        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var waiting = ClaimAsync(group, connection, transaction, messageId, limit: 30_000);
        await using (var observer = await source.OpenConnectionAsync())
        {
            for (var waited = 0; !await ScalarAsync<bool>(observer, $"SELECT cardinality(pg_blocking_pids({connection.ProcessID})) > 0"); waited += 10)
            {
                Assert.True(waited < 10_000 && !waiting.IsCompleted, "The claim did not wait for the marker.");
                await Task.Delay(10);
            }
        }

        if (commit) await blocking.CommitAsync();
        else await blocking.RollbackAsync();

        // A committed marker makes it a duplicate; a rolled-back one leaves the message new.
        Assert.Equal(!commit, await waiting.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal("0", await LockTimeoutAsync(connection));
    }

    // Pooled batches move between connections. Preparing the insert would wait for the table without the limit, so the claim
    // leaves no prepared statement unless the application turned automatic preparation on; that must survive the move too.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 20)]
    [InlineData(true, 0)]
    [InlineData(true, 20)]
    public async Task PooledClaims_MoveBetweenConnections_WithAndWithoutAutoPrepare(bool group, int maxAutoPrepare)
    {
        await using var source = Source(options => (options.MaxAutoPrepare, options.AutoPrepareMinUsages) = (maxAutoPrepare, 1));
        await using var a = await source.OpenConnectionAsync();
        await using var b = await source.OpenConnectionAsync();
        for (var i = 0; i < 6; i++)
        {
            var connection = i % 2 == 0 ? a : b;
            await using var transaction = await connection.BeginTransactionAsync();
            var messageId = Guid.CreateVersion7();
            Assert.True(await ClaimAsync(group, connection, transaction, messageId));
            Assert.False(await ClaimAsync(group, connection, transaction, messageId));
            await transaction.CommitAsync();
        }

        foreach (var connection in new[] { a, b })
        {
            var claims = await ScalarAsync<long>(connection, "SELECT count(*) FROM pg_prepared_statements WHERE statement LIKE '%inbox_messages%'");
            Assert.Equal(maxAutoPrepare > 0, claims > 0);
        }
    }

    // A send that fails while Npgsql auto-prepares leaves the batch marked as being prepared (Npgsql 10.0.3). Back in the pool it
    // would fail claims on healthy connections, also of other data sources. A large group makes the write itself fail.
    [Fact]
    public async Task ClaimOnATerminatedConnection_DoesNotBreakLaterClaimsOnHealthyOnes()
    {
        await using var failing = Source(static options => (options.MaxAutoPrepare, options.AutoPrepareMinUsages) = (20, 1));
        await using var healthy = Source();
        var ids = Enumerable.Range(0, 3_000).Select(static _ => Guid.CreateVersion7()).ToArray();
        for (var round = 0; round < 3; round++)
        {
            await using (var connection = await failing.OpenConnectionAsync())
            {
                await using var transaction = await connection.BeginTransactionAsync();
                await TerminateAsync(healthy, connection);
                await Assert.ThrowsAnyAsync<Exception>(async () => await NpgsqlInboxInsertMany.InsertAsync(Commands, connection, transaction, ids, ConsumerId,
                    LimitMilliseconds, CancellationToken.None));
            }

            for (var i = 0; i < 5; i++)
            {
                await using var connection = await healthy.OpenConnectionAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                Assert.True(await ClaimAsync(group: true, connection, transaction, Guid.CreateVersion7()));
            }
        }
    }

    // Npgsql 10.0.3 clears the being-prepared mark when NextResult fails, not when Read does: a group claim that loses its answer
    // among the ids, in the call that auto-prepares it, leaves its batch unusable. The cut is counted, not timed: the results
    // before the ids take under a kilobyte, each id row 27 bytes.
    [Fact]
    public async Task GroupClaimThatLosesItsAnswerAmongTheIds_DoesNotBreakTheNextClaimOnAHealthyConnection()
    {
        var server = new NpgsqlConnectionStringBuilder(ConnectionString);
        await using var proxy = PausableTcpProxy.Start(server.Host!, server.Port);
        await using var failing = Source(options => (options.Host, options.Port, options.MaxAutoPrepare, options.AutoPrepareMinUsages) =
            ("127.0.0.1", proxy.Port, 20, 1));
        await using var healthy = Source();
        var ids = Enumerable.Range(0, 5_000).Select(static _ => Guid.CreateVersion7()).ToArray();
        await WithEmptyPoolAsync(Commands.LimitedMany, async () =>
        {
            await using (var connection = await failing.OpenConnectionAsync())
            {
                await using var transaction = await connection.BeginTransactionAsync();
                proxy.CutServerAfter(50_000);
                await Assert.ThrowsAnyAsync<NpgsqlException>(async () => await NpgsqlInboxInsertMany.InsertAsync(Commands, connection, transaction, ids,
                    ConsumerId, LimitMilliseconds, CancellationToken.None));
            }

            // Takes the failed claim's batch if the pool kept it.
            await using var next = await healthy.OpenConnectionAsync();
            await using var nextTransaction = await next.BeginTransactionAsync();
            Assert.True(await ClaimAsync(group: true, next, nextTransaction, Guid.CreateVersion7()));
        });
    }

    /// <summary>Runs with the pool emptied, so a claim takes the batch the claim before it returned, or builds one. Test
    /// collections run one at a time (xunit.runner.json), so no other test uses the pool meanwhile.</summary>
    private static async Task WithEmptyPoolAsync<T>(ObjectPool<NpgsqlLockLimitedInsert<T>> pool, Func<Task> test)
    {
        // A kept batch resets to true, a new one to false.
        var kept = new List<NpgsqlLockLimitedInsert<T>>();
        NpgsqlLockLimitedInsert<T> insert;
        while ((insert = pool.Get()).TryReset())
        {
            Assert.True(kept.Count < 1_000, "A new batch must not reset to true: the pool would never look empty.");
            kept.Add(insert);
        }
        insert.Dispose();
        try { await test(); }
        finally { kept.ForEach(pool.Return); }
    }

    [Fact]
    public async Task LimitedInsert_IsKeptByThePool_OnlyWhenItsWholeAnswerWasRead()
    {
        await using var source = Source();
        using var insert = new NpgsqlLockLimitedInsert<int>("SELECT $1 + $2", NpgsqlDbType.Integer);
        await using (var connection = await source.OpenConnectionAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await (await insert.ExecuteAsync(connection, transaction, 1, ConsumerId, LimitMilliseconds, CancellationToken.None)).DisposeAsync();
            Assert.False(insert.TryReset());

            await using (var reader = await insert.ExecuteAsync(connection, transaction, 1, ConsumerId, LimitMilliseconds, CancellationToken.None))
            {
                while (await reader.NextResultAsync()) { }
                insert.AnswerRead();
            }

            Assert.True(insert.TryReset());
        }

        // A new send forgets the answer before it.
        await using var terminated = await source.OpenConnectionAsync();
        await using var lost = await terminated.BeginTransactionAsync();
        await using (var other = Source()) await TerminateAsync(other, terminated);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await insert.ExecuteAsync(terminated, lost, 1, ConsumerId, LimitMilliseconds, CancellationToken.None));
        Assert.False(insert.TryReset());
    }

    // The pool keeps only batches whose callers say the answer was read, so a caller that stops saying it silently stops pooling.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claim_ReturnsItsBatchToThePool(bool group)
    {
        await using var source = Source();
        if (group) await ReturnsItsBatchAsync(Commands.LimitedMany);
        else await ReturnsItsBatchAsync(Commands.LimitedOne);

        Task ReturnsItsBatchAsync<T>(ObjectPool<NpgsqlLockLimitedInsert<T>> pool) => WithEmptyPoolAsync(pool, async () =>
        {
            await using (var connection = await source.OpenConnectionAsync())
            {
                await using var transaction = await connection.BeginTransactionAsync();
                Assert.True(await ClaimAsync(group, connection, transaction, Guid.CreateVersion7()));
            }

            var returned = pool.Get();
            try { Assert.True(returned.TryReset(), "The claim's batch did not go back to the pool."); }
            finally { pool.Return(returned); }
        });
    }

    private static async Task TerminateAsync(NpgsqlDataSource administrator, NpgsqlConnection victim)
    {
        await using var connection = await administrator.OpenConnectionAsync();
        Assert.True(await ScalarAsync<bool>(connection, $"SELECT pg_terminate_backend({victim.ProcessID}, 10000)"));
    }

    // Npgsql starts one activity per command or batch it executes, and without preparation each is one round trip.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claim_TakesOneRoundTrip_AlsoTheFirstOnAConnection(bool group)
    {
        await using var source = Source();
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        Assert.Equal(1, await CountCommandsAsync(() => ClaimAsync(group, connection, transaction, Guid.CreateVersion7())));
        Assert.Equal(1, await CountCommandsAsync(() => ClaimAsync(group, connection, transaction, Guid.CreateVersion7())));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClaimWithoutALimit_NeverTouchesTheSettings(bool group)
    {
        await using var source = Source();
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        Assert.Equal(1, await CountCommandsAsync(() => ClaimAsync(group, connection, transaction, Guid.CreateVersion7(), limit: null)));
        Assert.True(await ScalarAsync<bool>(connection, $"SELECT current_setting('{SavedSetting}', true) IS NULL"));
    }

    [Fact]
    public async Task GroupClaim_WithALimit_DoesNotKeepTheCallersIds()
    {
        await using var source = Source();
        var ids = await ClaimAndForgetAsync(source);
        for (var i = 0; i < 10 && ids.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Yield();
        }

        Assert.False(ids.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ClaimAndForgetAsync(NpgsqlDataSource source)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Guid[] ids = [Guid.CreateVersion7(), Guid.CreateVersion7()];
        Assert.Equal(2, (await NpgsqlInboxInsertMany.InsertAsync(Commands, connection, transaction, ids, ConsumerId, LimitMilliseconds, CancellationToken.None)).Count);
        return new WeakReference(ids);
    }

    private static async Task<int> CountCommandsAsync(Func<Task<bool>> claim)
    {
        var commands = 0;
        using var root = new Activity(nameof(CountCommandsAsync)).SetIdFormat(ActivityIdFormat.W3C).Start();
        var trace = root.TraceId;
        // The listener is process-wide, so only this trace's activities count.
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Npgsql",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = activity => { if (activity.TraceId == trace) Interlocked.Increment(ref commands); },
        };
        ActivitySource.AddActivityListener(listener);
        Assert.True(await claim());
        return commands;
    }
}
