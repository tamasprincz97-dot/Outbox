using Princz.Outbox.Test.TestUtils;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The SQL of docs/guide.md, "Sending published events again", read from the guide itself and run the way psql runs it
/// (each <c>:'name'</c> replaced by a quoted literal), so the document cannot drift from what is tested.
/// </summary>
public abstract partial class ResendPublishedEventsTests(LayoutDatabases databases, OutboxStorageLayout layout) : LayoutDbTestBase(databases, layout)
{
    private const int BatchSize = 100;
    private const int ConsumerId = 7;

    // ------------------------------------------------------------------ the guide's statements

    /// <summary>The dry run and the resend statement of this layout, with the variables set.</summary>
    private sealed record Guide(string Count, string Resend);

    private Guide GuideSql(DateTimeOffset from, DateTimeOffset to, DateTime started, int[]? types)
    {
        var directory = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(directory, "docs", "guide.md")))
            directory = Path.GetDirectoryName(directory) ?? throw new FileNotFoundException("docs/guide.md was not found above the test output.");
        var guide = File.ReadAllText(Path.Combine(directory, "docs", "guide.md")).Replace("\r\n", "\n", StringComparison.Ordinal);
        var start = guide.IndexOf("\n### Sending published events again\n", StringComparison.Ordinal);
        Assert.True(start >= 0, "docs/guide.md has no section \"Sending published events again\".");
        var end = guide.IndexOf("\n#", start + 1, StringComparison.Ordinal);
        var section = TestSchema.In(end < 0 ? guide[start..] : guide[start..end]);
        var table = Layout == OutboxStorageLayout.Split ? TestSchema.In("outbox.outbox_message_state") : TestSchema.In("outbox.outbox_messages");
        var blocks = SqlBlock().Matches(section).Select(m => m.Groups[1].Value).ToArray();
        var block = Assert.Single(blocks, b => b.Contains("UPDATE " + table + " ", StringComparison.Ordinal));
        // psql sends a variable that is not set as the text :'name', so every name the statements use must be set by the setup block.
        var setup = Assert.Single(blocks, b => b.Contains(@"\gset", StringComparison.Ordinal));
        var defined = SetVariable().Matches(setup).Select(m => m.Groups[1].Value).Concat(GsetVariable().Matches(setup).Select(m => m.Groups[1].Value)).ToHashSet();
        Assert.Empty(Variable().Matches(block).Select(m => m.Groups[1].Value).Where(name => !defined.Contains(name)));
        // psql leaves out what follows "--"; a resend of every type leaves out the line with :'types', as the guide says.
        var lines = block.Split('\n')
            .Where(line => types is not null || !line.Contains(":'types'", StringComparison.Ordinal))
            .Select(line => line.Contains("--", StringComparison.Ordinal) ? line[..line.IndexOf("--", StringComparison.Ordinal)] : line);
        var statements = string.Join('\n', lines).Split(';').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        Assert.Equal(2, statements.Length);
        Assert.StartsWith("SELECT count(*)", statements[0], StringComparison.Ordinal);
        var values = new Dictionary<string, string>
        {
            ["from"] = Literal(from.UtcDateTime), ["to"] = Literal(to.UtcDateTime), ["started"] = Literal(started),
            ["types"] = "{" + string.Join(',', types ?? []) + "}",
        };
        string Set(string sql) => Variable().Replace(sql, m => "'" + values[m.Groups[1].Value] + "'");
        return new Guide(Set(statements[0]), Set(statements[1]));

        static string Literal(DateTime time) => time.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "+00";
    }

    [GeneratedRegex(@"```sql\n(.*?)```", RegexOptions.Singleline)]
    private static partial Regex SqlBlock();

    [GeneratedRegex(@":'(\w+)'")]
    private static partial Regex Variable();

    [GeneratedRegex(@"^\\set (\w+) ", RegexOptions.Multiline)]
    private static partial Regex SetVariable();

    [GeneratedRegex(@"\bAS (\w+) \\gset")]
    private static partial Regex GsetVariable();

    // ------------------------------------------------------------------ helpers

    private NpgsqlDataSource Source() => NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Application Name=resend-tests");

    /// <summary>Inserts one row per (time, type) through the layout's insert statement; returns the ids in that order.</summary>
    private static async Task<Guid[]> InsertAsync(NpgsqlDataSource source, OutboxStorageLayout layout, IReadOnlyList<(DateTimeOffset Time, int Type)> rows)
    {
        var ids = rows.Select(r => OutboxMessageIds.New(r.Time)).ToArray();
        await using var command = source.CreateCommand(OutboxLayoutSql.For(layout, TestSchema.Current).InsertUnnestPositional);
        command.Parameters.Add(new NpgsqlParameter { Value = ids });
        command.Parameters.Add(new NpgsqlParameter { Value = rows.Select(r => r.Type).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = rows.Select(_ => (short)OutboxContentEncoding.None).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = (short)OutboxContentFormat.Raw });
        command.Parameters.Add(new NpgsqlParameter { Value = rows.Select(_ => (string?)null).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = rows.Select(_ => (Guid?)null).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = rows.Select(_ => "{}"u8.ToArray()).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = rows.Select(_ => (string?)null).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync();
        return ids;
    }

    private async Task ResetAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(Tables.Truncate + TestSchema.In("; TRUNCATE outbox.inbox_messages"));
    }

    private static async Task<int> ExecuteAsync(NpgsqlDataSource source, string sql, params object[] parameters)
    {
        await using var command = source.CreateCommand(sql);
        foreach (var parameter in parameters) command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        return await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlDataSource source, string sql, params object[] parameters)
    {
        await using var command = source.CreateCommand(sql);
        foreach (var parameter in parameters) command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string> ExplainAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand("EXPLAIN " + sql);
        await using var reader = await command.ExecuteReaderAsync();
        var plan = new List<string>();
        while (await reader.ReadAsync()) plan.Add(reader.GetString(0));
        return string.Join('\n', plan);
    }

    /// <summary>Every state row as text, so a row that should not change can be compared whole.</summary>
    private async Task<Dictionary<Guid, string>> SnapshotAsync(NpgsqlDataSource source)
    {
        var rows = new Dictionary<Guid, string>();
        await using var command = source.CreateCommand($"SELECT id, s::text FROM {Tables.State} s");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(reader.GetGuid(0), reader.GetString(1));
        return rows;
    }

    private OutboxDispatcher Dispatcher(NpgsqlDataSource source, IOutboxPublisher publisher, params TimeSpan[] retryIntervals) =>
        new(PooledStore(source), publisher,
            Options.Create(new OutboxOptions { BatchSize = BatchSize, RetryIntervals = retryIntervals is [] ? [TimeSpan.FromMinutes(1)] : retryIntervals }),
            NullLogger<OutboxDispatcher>.Instance);

    /// <summary>Dispatches one lane until a batch comes back short; returns the rows read.</summary>
    private static async Task<int> DrainAsync(OutboxDispatcher dispatcher, OutboxReadLane lane)
    {
        int total = 0, acquired;
        do
        {
            var result = await dispatcher.DispatchAsync(lane);
            Assert.Equal(result.Acquired, result.Acknowledged);
            acquired = result.Acquired;
            total += acquired;
        } while (acquired == BatchSize);
        return total;
    }

    private static async Task<DateTime> NowAsync(NpgsqlDataSource source) => await ScalarAsync<DateTime>(source, "SELECT clock_timestamp()");

    /// <summary>Rows spaced 10 ms apart from a whole millisecond an hour ago, so each id has its own millisecond.</summary>
    private static (DateTimeOffset Start, List<(DateTimeOffset Time, int Type)> Rows) Spaced(int count, Func<int, int> type)
    {
        var now = DateTimeOffset.UtcNow.AddHours(-1);
        var start = new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
        return (start, Enumerable.Range(0, count).Select(i => (start.AddMilliseconds(10 * i), type(i))).ToList());
    }

    // ------------------------------------------------------------------ tests

    /// <summary>
    /// 2,500 published rows of two types. The window covers rows 100 to 2,449, and type 1 only. Of its 2,115 type-1 rows, 20 are
    /// pending, 20 wait for a retry and 20 are dead-lettered, so 2,055 are sent again: 1,000, 1,000, 55, then 0, with the
    /// dispatcher publishing each run's rows before the next run.
    /// </summary>
    [Fact]
    public async Task Resend_ChangesAtMostAThousandRowsPerRun_InIdOrder_AndEndsAlthoughTheDispatcherSendsThemAgain()
    {
        await ResetAsync();
        await using var source = Source();
        var (start, rows) = Spaced(2500, i => i % 10 == 9 ? 2 : 1);
        var ids = await InsertAsync(source, Layout, rows);
        var publisher = new RecordingPublisher();
        var dispatcher = Dispatcher(source, publisher);
        Assert.Equal(2500, await DrainAsync(dispatcher, OutboxReadLane.Fresh));

        var inWindow = Enumerable.Range(100, 2350).Where(i => rows[i].Type == 1).ToList();
        var pending = inWindow.Where(i => i >= 200).Take(20).Select(i => ids[i]).ToArray();
        var waiting = inWindow.Where(i => i >= 400).Take(20).Select(i => ids[i]).ToArray();
        var dead = inWindow.Where(i => i >= 600).Take(20).Select(i => ids[i]).ToArray();
        await ExecuteAsync(source, $"UPDATE {Tables.State} SET processed_on_utc = NULL WHERE id = ANY($1)", pending);
        await ExecuteAsync(source, $"UPDATE {Tables.State} SET processed_on_utc = NULL, next_retry_at = clock_timestamp() + interval '1 hour', retry_count = 1, error = 'boom' WHERE id = ANY($1)", waiting);
        await ExecuteAsync(source, $"UPDATE {Tables.State} SET processed_on_utc = NULL, failed_permanently_on_utc = clock_timestamp(), retry_count = 1, error = 'gone' WHERE id = ANY($1)", dead);
        var special = pending.Concat(waiting).Concat(dead).ToHashSet();
        var expected = inWindow.Select(i => ids[i]).Where(id => !special.Contains(id)).ToList();
        Assert.Equal(2055, expected.Count);

        var before = await SnapshotAsync(source);
        var started = await NowAsync(source);
        var sql = GuideSql(start.AddMilliseconds(1000), start.AddMilliseconds(24500), started, [1]);
        Assert.Equal(2055L, await ScalarAsync<long>(source, sql.Count));

        publisher.Clear();
        int[] changed = [0, 0, 0, 0];
        var published = new List<Guid[]>();
        for (var run = 0; run < changed.Length; run++)
        {
            changed[run] = await ExecuteAsync(source, sql.Resend);
            // Fresh rows are never read here: the pending ones must stay as they are.
            await DrainAsync(dispatcher, OutboxReadLane.Due);
            published.Add(publisher.Take());
        }
        Assert.Equal([1000, 1000, 55, 0], changed);
        Assert.Equal(expected.Take(1000).ToHashSet(), published[0].ToHashSet());
        Assert.Equal(expected.Skip(1000).Take(1000).ToHashSet(), published[1].ToHashSet());
        Assert.Equal(expected.Skip(2000).ToHashSet(), published[2].ToHashSet());
        Assert.Empty(published[3]);
        Assert.Equal(0L, await ScalarAsync<long>(source, sql.Count));

        var after = await SnapshotAsync(source);
        var resent = expected.ToHashSet();
        Assert.Empty(after.Where(row => !resent.Contains(row.Key) && before[row.Key] != row.Value).Select(row => row.Value));
        Assert.Equal(2055L, await ScalarAsync<long>(source,
            $"SELECT count(*) FROM {Tables.State} WHERE id = ANY($1) AND processed_on_utc > $2 AND retry_count = 0 AND error IS NULL " +
            "AND next_retry_at IS NOT NULL AND failed_permanently_on_utc IS NULL", expected.ToArray(), started));
    }

    /// <summary>
    /// A run passes over a row that another session holds, so it reports UPDATE 0 while that row is still published. The dry
    /// run takes no locks and still counts it, which is why the guide repeats the runs until the dry run returns 0.
    /// </summary>
    [Fact]
    public async Task Resend_PassesOverALockedRow_WhichTheDryRunStillCounts()
    {
        await ResetAsync();
        await using var source = Source();
        var (start, rows) = Spaced(3, _ => 1);
        var ids = await InsertAsync(source, Layout, rows);
        Assert.Equal(3, await DrainAsync(Dispatcher(source, new RecordingPublisher()), OutboxReadLane.Fresh));
        var sql = GuideSql(start, start.AddSeconds(1), await NowAsync(source), [1]);

        await using var other = await source.OpenConnectionAsync();
        await using (var transaction = await other.BeginTransactionAsync())
        {
            await using (var command = new NpgsqlCommand($"SELECT 1 FROM {Tables.State} WHERE id = $1 FOR UPDATE", other, transaction))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = ids[2] });
                await command.ExecuteNonQueryAsync();
            }
            Assert.Equal(2, await ExecuteAsync(source, sql.Resend));
            Assert.Equal(0, await ExecuteAsync(source, sql.Resend));
            Assert.Equal(1L, await ScalarAsync<long>(source, sql.Count));
            await transaction.RollbackAsync();
        }

        Assert.Equal(1, await ExecuteAsync(source, sql.Resend));
        Assert.Equal(0L, await ScalarAsync<long>(source, sql.Count));
    }

    /// <summary>
    /// Clearing only processed_on_utc puts the rows back into the fresh lane with the lowest ids, so the next fresh batch is
    /// resent rows and the new events wait behind all of them. This is why the guide's statement sets next_retry_at.
    /// </summary>
    [Fact]
    public async Task ClearingProcessedOnly_SendsTheOldRowsBeforeNewEvents()
    {
        await ResetAsync();
        await using var source = Source();
        var (_, rows) = Spaced(300, _ => 1);
        var ids = await InsertAsync(source, Layout, rows);
        var publisher = new RecordingPublisher();
        var dispatcher = Dispatcher(source, publisher);
        await DrainAsync(dispatcher, OutboxReadLane.Fresh);
        publisher.Clear();

        await ExecuteAsync(source, $"UPDATE {Tables.State} SET processed_on_utc = NULL WHERE id = ANY($1)", ids[..200]);
        var fresh = await InsertAsync(source, Layout, [.. Enumerable.Range(0, 5).Select(_ => (DateTimeOffset.UtcNow, 1))]);

        Assert.Equal(BatchSize, (await dispatcher.DispatchAsync(OutboxReadLane.Fresh)).Acquired);
        var first = publisher.Take();
        Assert.Equal(ids[..BatchSize].ToHashSet(), first.ToHashSet());
        Assert.Empty(first.Intersect(fresh));
    }

    /// <summary>
    /// A resent row has no charged attempt, so an unavailable broker puts it off without spending one: by its age, at most
    /// fifteen minutes. After a failed result has spent the first attempt, it is charged like any other retry.
    /// </summary>
    [Fact]
    public async Task ResentRow_IsPutOffWithoutSpendingAnAttempt_UntilAFailedResultSpentTheFirst()
    {
        await ResetAsync();
        await using var source = Source();
        var (start, rows) = Spaced(1, _ => 1);
        await InsertAsync(source, Layout, rows);
        var publisher = new RecordingPublisher();
        var dispatcher = Dispatcher(source, publisher, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        Assert.Equal(1, await DrainAsync(dispatcher, OutboxReadLane.Fresh));
        Assert.Equal(1, await ExecuteAsync(source, GuideSql(start, start.AddSeconds(1), await NowAsync(source), [1]).Resend));

        Assert.Equal("0 no broker 15 waiting", await TryAsync(OutboxPublishResult.Unavailable("no broker")));
        Assert.Equal("0 no queue 15 waiting", await TryAsync(OutboxPublishResult.MissingDestination("no queue")));
        Assert.Equal("1 refused 1 waiting", await TryAsync(OutboxPublishResult.Failed("refused")));
        Assert.EndsWith(" dead", await TryAsync(OutboxPublishResult.Unavailable("no broker")), StringComparison.Ordinal);

        // Makes the row due, sends it once, and reads its count, its error, the minutes until the next try and its state.
        async Task<string> TryAsync(OutboxPublishResult result)
        {
            publisher.Result = result;
            await ExecuteAsync(source, $"UPDATE {Tables.State} SET next_retry_at = clock_timestamp()");
            Assert.Equal(1, (await dispatcher.DispatchAsync(OutboxReadLane.Due)).Acquired);
            return await ScalarAsync<string>(source,
                "SELECT concat_ws(' ', retry_count, error, round(extract(epoch FROM next_retry_at - clock_timestamp()) / 60), " +
                $"CASE WHEN failed_permanently_on_utc IS NULL THEN 'waiting' ELSE 'dead' END) FROM {Tables.State}");
        }
    }

    /// <summary>The guide's statement puts the rows into the retry lane, so a fresh batch holds only the new events.</summary>
    [Fact]
    public async Task ResentRows_WaitInTheRetryLane_WhileTheFreshLanePublishesNewEvents()
    {
        await ResetAsync();
        await using var source = Source();
        var (start, rows) = Spaced(300, _ => 1);
        var ids = await InsertAsync(source, Layout, rows);
        var publisher = new RecordingPublisher();
        var dispatcher = Dispatcher(source, publisher);
        await DrainAsync(dispatcher, OutboxReadLane.Fresh);
        publisher.Clear();

        var sql = GuideSql(start, start.AddMilliseconds(2000), await NowAsync(source), [1]);
        Assert.Equal(200, await ExecuteAsync(source, sql.Resend));
        var fresh = await InsertAsync(source, Layout, [.. Enumerable.Range(0, 5).Select(_ => (DateTimeOffset.UtcNow, 1))]);

        Assert.Equal(5, (await dispatcher.DispatchAsync(OutboxReadLane.Fresh)).Acquired);
        Assert.Equal(fresh.ToHashSet(), publisher.Take().ToHashSet());
        Assert.Equal(200, await DrainAsync(dispatcher, OutboxReadLane.Due));
        Assert.Equal(ids[..200].ToHashSet(), publisher.Take().ToHashSet());
    }

    /// <summary>With statistics on 20,000 rows, both statements read only the window's range of the primary key.</summary>
    [Fact]
    public async Task Statements_UseThePrimaryKeyRange()
    {
        await ResetAsync();
        await using var source = Source();
        var (start, rows) = Spaced(20_000, i => 1 + i % 2);
        await InsertAsync(source, Layout, rows);
        await ExecuteAsync(source, $"UPDATE {Tables.State} SET processed_on_utc = clock_timestamp()");
        foreach (var table in OutboxLayoutSql.For(Layout, TestSchema.Current).Tables) await ExecuteAsync(source, TestSchema.In($"ANALYZE outbox.{table}"));

        var sql = GuideSql(start.AddSeconds(100), start.AddSeconds(101), await NowAsync(source), [1]);
        var key = $"\"PK_{OutboxLayoutSql.For(Layout, TestSchema.Current).Tables[^1]}\"";
        foreach (var statement in new[] { sql.Count, sql.Resend })
        {
            var plan = await ExplainAsync(source, statement);
            Assert.True(plan.Contains(key, StringComparison.Ordinal) && plan.Contains("Index Cond: ((id >= ", StringComparison.Ordinal)
                && !plan.Contains("Seq Scan", StringComparison.Ordinal), plan);
        }
        Assert.Equal(50, await ExecuteAsync(source, sql.Resend));
    }

    /// <summary>On hourly partitions the statements run, change only the window's rows, and plan only its partition.</summary>
    [Fact]
    public async Task PartitionedTables_AcceptTheStatements_AndPruneToTheWindow()
    {
        await using var administrator = Source();
        var name = "resend_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync(administrator, $"CREATE DATABASE {name}");
        var connectionString = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { Database = name }.ConnectionString;
        try
        {
            await using (var context = OutboxContentColumnsTests.CreateContext(Layout, connectionString))
            {
                await context.Database.EnsureCreatedAsync();
                await context.Database.ExecuteSqlRawAsync(OutboxSchema.PostCreateSql(Layout, schema: TestSchema.Current));
            }
            await using var source = NpgsqlDataSource.Create(connectionString);
            await ExecuteAsync(source, OutboxPartitioning.EnableSql(Layout, TimeSpan.FromHours(1), 3, schema: TestSchema.Current));

            var now = DateTimeOffset.UtcNow;
            var hour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
            var rows = Enumerable.Range(0, 10).Select(i => (hour.AddMinutes(-30).AddMilliseconds(10 * i), 1))
                .Concat(Enumerable.Range(0, 10).Select(i => (hour.AddMinutes(1).AddMilliseconds(10 * i), 1))).ToList();
            var ids = await InsertAsync(source, Layout, rows);
            var state = OutboxLayoutSql.For(Layout, TestSchema.Current).Tables[^1];
            await ExecuteAsync(source, TestSchema.In($"UPDATE outbox.{state} SET processed_on_utc = clock_timestamp()"));

            var sql = GuideSql(hour, hour.AddHours(1), await NowAsync(source), [1]);
            foreach (var statement in new[] { sql.Count, sql.Resend })
            {
                var plan = await ExplainAsync(source, statement);
                Assert.Contains($"{state}_p{hour:yyyyMMddHHmmss}", plan, StringComparison.Ordinal);
                foreach (var table in OutboxLayoutSql.For(Layout, TestSchema.Current).Tables)
                    Assert.DoesNotContain($"{table}_p{hour.AddHours(-1):yyyyMMddHHmmss}", plan, StringComparison.Ordinal);
            }

            Assert.Equal(10L, await ScalarAsync<long>(source, sql.Count));
            Assert.Equal(10, await ExecuteAsync(source, sql.Resend));
            Assert.Equal(0, await ExecuteAsync(source, sql.Resend));
            Assert.Equal(10L, await ScalarAsync<long>(source,
                TestSchema.In($"SELECT count(*) FROM outbox.{state} WHERE id = ANY($1) AND processed_on_utc IS NULL AND next_retry_at IS NOT NULL"), ids[10..]));

            // ReplayManyAsync on the same tables, with dead letters in two partitions.
            await ExecuteAsync(source, TestSchema.In($"UPDATE outbox.{state} SET processed_on_utc = NULL, next_retry_at = NULL, failed_permanently_on_utc = now() - interval '1 minute'"));
            using var store = PooledStore(source);
            var letters = new OutboxDeadLetterFilter { FailedBefore = DateTime.UtcNow, TypeId = 1 };
            Assert.Equal(20, (await store.CountDeadLettersAsync(letters)).Replayable);
            Assert.Equal(20, await store.ReplayManyAsync(letters));
            Assert.Equal(0, (await store.CountDeadLettersAsync(letters)).Replayable);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await ExecuteAsync(administrator, $"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
        }
    }

    /// <summary>
    /// Every message of the window is delivered again; a consumer with an inbox runs its handler only for the 4 whose marker
    /// it lost, and finds the other 6 duplicates. This resend leaves out the type line, as the guide allows.
    /// </summary>
    [Fact]
    public async Task InboxConsumer_HandlesOnlyTheMessagesWhoseMarkerIsMissing()
    {
        await ResetAsync();
        await using var source = Source();
        var (start, rows) = Spaced(10, i => 1 + i % 2);
        var ids = await InsertAsync(source, Layout, rows);
        var consumer = new InboxConsumer(source);
        var dispatcher = Dispatcher(source, consumer);
        Assert.Equal(10, await DrainAsync(dispatcher, OutboxReadLane.Fresh));
        Assert.Equal(ids.ToHashSet(), consumer.TakeHandled().ToHashSet());

        Guid[] lost = [ids[1], ids[4], ids[6], ids[9]];
        Assert.Equal(4, await ExecuteAsync(source, TestSchema.In("DELETE FROM outbox.inbox_messages WHERE message_id = ANY($1)"), lost));

        var sql = GuideSql(start, start.AddSeconds(1), await NowAsync(source), types: null);
        Assert.Equal(10, await ExecuteAsync(source, sql.Resend));
        Assert.Equal(10, await DrainAsync(dispatcher, OutboxReadLane.Due));
        Assert.Equal(20, consumer.Deliveries);
        Assert.Equal(lost.ToHashSet(), consumer.TakeHandled().ToHashSet());
    }

    // ------------------------------------------------------------------ publishers

    private sealed class RecordingPublisher : IOutboxPublisher
    {
        private ConcurrentQueue<Guid> _ids = new();
        internal OutboxPublishResult Result = OutboxPublishResult.Published;
        internal void Clear() => _ids = new();
        internal Guid[] Take() => Interlocked.Exchange(ref _ids, new()).ToArray();
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            _ids.Enqueue(message.Id);
            return new(Result);
        }
    }

    /// <summary>A consumer whose handler runs in the transaction of its inbox marker; it records the messages it handled.</summary>
    private sealed class InboxConsumer(NpgsqlDataSource source) : IOutboxPublisher
    {
        private readonly ConcurrentQueue<Guid> _handled = new();
        private int _deliveries;
        internal int Deliveries => Volatile.Read(ref _deliveries);
        internal Guid[] TakeHandled()
        {
            var handled = new List<Guid>();
            while (_handled.TryDequeue(out var id)) handled.Add(id);
            return [.. handled];
        }

        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _deliveries);
            await using var connection = await source.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            if (await NpgsqlInbox.TryClaimAsync(connection, transaction, message.Id, ConsumerId, TestSchema.Current, ct)) _handled.Enqueue(message.Id);
            await transaction.CommitAsync(ct);
            return OutboxPublishResult.Published;
        }
    }
}

[Collection(Name)]
public sealed class SingleTableResendPublishedEventsTests(LayoutDatabases databases) : ResendPublishedEventsTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "ResendPublishedEventsTests";
}

[Collection(SingleTableResendPublishedEventsTests.Name)]
public sealed class SplitResendPublishedEventsTests(LayoutDatabases databases) : ResendPublishedEventsTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTableResendPublishedEventsTests.Name)]
public sealed class ResendPublishedEventsTestsCollection : ICollectionFixture<LayoutDatabases>;
