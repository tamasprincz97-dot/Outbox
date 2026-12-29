using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Xunit.Abstractions;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>§6 test 1: the statement contract every <c>OutboxLayoutSql</c> instance keeps. No database.</summary>
public sealed partial class OutboxLayoutSqlTests
{
    public static TheoryData<OutboxStorageLayout> Layouts => new() { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split };

    private static readonly string[] ReadColumns =
        ["id", "type_id", "retry_count", "octet_length(content)", "content", "content_format", "content_encoding", "convert_to(traceparent, 'UTF8')", "correlation_id",
            "pg_column_size(content)", "convert_to(metadata, 'UTF8')"];

    [GeneratedRegex(@"^\s*SELECT (?<columns>[^\r\n]+)\r?\n\s*FROM", RegexOptions.Multiline)]
    private static partial Regex SelectList();

    [GeneratedRegex(@", (?![^()]*\))")]
    private static partial Regex ColumnSeparator();

    [GeneratedRegex(@"\$(\d+)")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\b[cr]\.")]
    private static partial Regex Alias();

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Reads_ReturnTheElevenColumnContract(OutboxStorageLayout layout)
    {
        var sql = OutboxLayoutSql.For(layout, TestSchema.Current);
        foreach (var read in new[] { sql.FreshRead, sql.FreshReadFrom, sql.DueRead })
        {
            // The first SELECT whose list spans its own line: the outer one (Split claims lock in a CTE on one line and read
            // the record in a LATERAL after it). The read loop consumes these columns by ordinal.
            var columns = SelectList().Matches(read)[0].Groups["columns"].Value;
            Assert.Equal(ReadColumns, ColumnSeparator().Split(Alias().Replace(columns, "")));
            Assert.Contains("FOR NO KEY UPDATE SKIP LOCKED", read, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Saves_KeepTheCountGuard_AndBindExactlyTheStatementsPlaceholders(OutboxStorageLayout layout)
    {
        var sql = OutboxLayoutSql.For(layout, TestSchema.Current);
        foreach (var completion in Enum.GetValues<OutboxCompletion>())
        {
            using var command = new NpgsqlOutboxSaveCommand(sql, completion);
            var mark = completion == OutboxCompletion.DeleteInline;
            var shapes = new List<(bool Complete, bool Retry, bool Mark, string Statement)>
            {
                (true, false, false, sql.CompleteSql(completion)), (false, true, false, sql.Retry),
            };
            // DeleteInline also marks the rows stored out of line, in a statement of its own.
            if (mark) shapes.Add((false, false, true, sql.Complete));
            foreach (var (complete, retry, marks, statement) in shapes)
            {
                Assert.Contains("1 / CASE WHEN count(*) = cardinality(", statement, StringComparison.Ordinal);
                Assert.Contains(statement, command.TextOf(complete, retry, mark: marks), StringComparison.Ordinal);
                var bound = BoundParameters(command.BatchOf(complete, retry, mark: marks), statement);
                Assert.All(bound, p => Assert.Equal("", p.ParameterName));
                Assert.Equal(Placeholder().Matches(statement).Select(m => int.Parse(m.Groups[1].Value)).Distinct().Order(),
                    Enumerable.Range(1, bound.Count));
            }
        }
    }

    // The positional parameters the save binds to one statement of a shape.
    private static List<NpgsqlParameter> BoundParameters(NpgsqlBatch batch, string statement) =>
        batch.BatchCommands.Cast<NpgsqlBatchCommand>().Single(c => c.CommandText == statement).Parameters.ToList();

    [Theory]
    [MemberData(nameof(Layouts))]
    public void DeleteInline_SavesTheDeleteAndTheMark_EachWithItsOwnGuard_ThenCommits(OutboxStorageLayout layout)
    {
        var sql = OutboxLayoutSql.For(layout, TestSchema.Current);
        using var command = new NpgsqlOutboxSaveCommand(sql, OutboxCompletion.DeleteInline);
        Assert.Equal(string.Join(";\n", sql.DeleteMessage, sql.Complete, sql.Retry, "COMMIT"), command.TextOf(complete: true, retry: true, mark: true));
        Assert.Equal(string.Join(";\n", sql.Complete, "COMMIT", "BEGIN ISOLATION LEVEL READ COMMITTED", "SELECT 1", sql.FreshRead),
            command.TextOf(complete: false, retry: false, chained: true, mark: true));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void FreshReadFrom_IsFreshRead_WithTheLowerIdBoundInASubSelect(OutboxStorageLayout layout)
    {
        var sql = OutboxLayoutSql.For(layout, TestSchema.Current);
        Assert.DoesNotContain("$2", sql.FreshRead, StringComparison.Ordinal);
        Assert.Equal(sql.FreshRead, sql.FreshReadFrom.Replace(" AND id >= (SELECT $2::uuid)", "", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void ChainedClaim_SendsTheBoundedText_OnlyWhileThereIsABound_AndKeepsEachBatch(OutboxStorageLayout layout)
    {
        var sql = OutboxLayoutSql.For(layout, TestSchema.Current);
        using var command = new NpgsqlOutboxSaveCommand(sql);
        using var connection = new NpgsqlConnection();
        Guid[] confirmed = [OutboxMessageIds.New()];
        var bound = OutboxMessageIds.New();

        NpgsqlBatchCommand Claim(Guid? freshBound, out NpgsqlBatch batch)
        {
            batch = command.Bind(connection, null!, confirmed, [], nextBatchSize: 10, freshBound: freshBound);
            var claim = batch.BatchCommands[batch.BatchCommands.Count - 1];
            Assert.True(command.TryReset());
            return claim;
        }

        var plain = Claim(null, out var plainBatch);
        Assert.Equal(sql.FreshRead, plain.CommandText);
        Assert.Equal(10, Assert.Single(plain.Parameters).Value);
        var from = Claim(bound, out var fromBatch);
        Assert.Equal(sql.FreshReadFrom, from.CommandText);
        Assert.Equal(new object[] { 10, bound }, from.Parameters.Select(p => p.Value));
        Assert.Same(command.BatchOf(complete: true, retry: false, from: true), fromBatch);
        // The bound comes and goes: each text keeps its own batch, so neither is built or prepared again.
        Claim(null, out var again);
        Assert.Same(plainBatch, again);
        Claim(bound, out again);
        Assert.Same(fromBatch, again);
    }

    /// <summary>DeleteInline routes each confirmed id by its message's flag, in batch order or not, with the batch's ids in
    /// stack scratch space (small batch) or rented (above 256), and rejects an id of another batch.</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(300)]
    public void DeleteInline_RoutesOutOfOrderConfirms_AndRejectsAForeignId(int size)
    {
        var messages = Enumerable.Range(0, size).Select(i => new OutboxStoredMessage(OutboxMessageIds.New(), 1, new byte[4], 0,
            OutboxContentFormat.Raw, OutboxContentEncoding.None)).ToArray();
        using var batch = OutboxMessageBatch.CopyFrom(messages);
        var external = Enumerable.Range(0, size).Select(i => i % 2 == 1).ToArray();
        var sql = OutboxLayoutSql.For(OutboxStorageLayout.SingleTable);
        using var command = new NpgsqlOutboxSaveCommand(sql, OutboxCompletion.DeleteInline);
        // In order first (the fast path), then backwards from the end, then the start again: every lookup but the first misses.
        Guid[] confirmed = [messages[0].Id, messages[1].Id, messages[size - 1].Id, messages[size - 2].Id, messages[2].Id];
        var bound = command.Bind(null!, null!, confirmed, [], messages: batch, external: external);
        Assert.Equal(confirmed.Where((_, i) => !external[Array.FindIndex(messages, m => m.Id == confirmed[i])]), Ids(bound, sql.DeleteMessage));
        Assert.Equal(confirmed.Where((_, i) => external[Array.FindIndex(messages, m => m.Id == confirmed[i])]), Ids(bound, sql.Complete));
        command.TryReset();

        var error = Assert.Throws<InvalidOperationException>(() =>
            command.Bind(null!, null!, [messages[0].Id, messages[1].Id, Guid.CreateVersion7()], [], messages: batch, external: external));
        Assert.Equal("An outbox outcome does not belong to this batch.", error.Message);

        static List<Guid> Ids(NpgsqlBatch batch, string statement) =>
            (List<Guid>)BoundParameters(batch, statement).Single().Value!;
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void CopyTargets_MatchTheirColumnLists_InOrder_AndTheFirstTargetIsTheFirstTable(OutboxStorageLayout layout)
    {
        var sql = OutboxLayoutSql.For(layout, TestSchema.Current);
        string[] record = ["id", "type_id", "content_format", "content_encoding", "correlation_id", "traceparent", "metadata", "content"];
        var tables = new List<string>();
        foreach (var target in sql.Copy)
        {
            var match = Regex.Match(target.Sql, $@"^COPY {TestSchema.Current}\.(\w+) \(([^)]*)\) FROM STDIN \(FORMAT BINARY\)$");
            Assert.True(match.Success, target.Sql);
            string[] expected = target.Columns == CopyColumns.Record ? record : ["id"];
            Assert.Equal(expected, match.Groups[2].Value.Split(", "));
            tables.Add(match.Groups[1].Value);
        }
        // Tables is the insert order, so Tables[0] is the first COPY target (records under Split).
        Assert.Equal(sql.Tables, tables);
    }
}

/// <summary>§6 tests 3, 4 and 6 in both layouts; the Split subclass adds tests 2 and 7.</summary>
public abstract class OutboxLayoutContractTests(LayoutDatabases databases, OutboxStorageLayout layout) : LayoutDbTestBase(databases, layout)
{
    private protected static readonly TimeSpan[] OneRetry = [TimeSpan.FromMinutes(1)];

    private protected async Task<Guid[]> SeedAsync(int count, DateTimeOffset? at = null)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
        var ids = new Guid[count];
        var start = at ?? DateTimeOffset.UtcNow.AddMinutes(-1);
        for (var i = 0; i < count; i++)
        {
            ids[i] = OutboxMessageIds.New(start.AddMilliseconds(i));
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = ids[i], TypeId = TestDataFactory.ProductAddedEventTypeId, ContentFormat = OutboxContentFormat.Raw,
                ContentEncoding = OutboxContentEncoding.None, Content = Content(i),
            });
        }
        await db.SaveChangesAsync();
        return ids;
    }

    private protected static byte[] Content(int i) => Enumerable.Range(0, 64).Select(b => (byte)(b + i)).ToArray();

    private protected async Task<T> ScalarAsync<T>(string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.AddWithValue(value);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private protected async Task ExecuteAsync(string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.AddWithValue(value);
        await command.ExecuteNonQueryAsync();
    }

    private protected Task<long> CountAsync(string table) => ScalarAsync<long>($"SELECT count(*) FROM {table}");

    // O-6: EF leaves the dispatch state out of the INSERT, so values set on a new entity never reach the row. Under Split the
    // state row is still inserted, with its id only.
    [Fact]
    public async Task EfInsert_IgnoresDispatchStateSetOnANewEntity_AndInsertsEveryTable()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
        var id = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddMinutes(-1));
        var at = DateTime.UtcNow;
        db.OutboxMessages.Add(new OutboxMessageEntity
        {
            Id = id, TypeId = TestDataFactory.ProductAddedEventTypeId, ContentFormat = OutboxContentFormat.Raw,
            ContentEncoding = OutboxContentEncoding.None, Content = Content(1),
            ProcessedOnUtc = at, Error = "set by the caller", RetryCount = 5, NextRetryAt = at, FailedPermanentlyOnUtc = at,
        });
        await db.SaveChangesAsync();

        Assert.Equal(1L, await CountAsync(Tables.FirstInsert));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM {Tables.State} WHERE id = $1 AND processed_on_utc IS NULL " +
            "AND error IS NULL AND retry_count = 0 AND next_retry_at IS NULL AND failed_permanently_on_utc IS NULL", id));
    }

    // §6 test 3: DeleteMessage and retention remove the message from every table, and the purge counts are message counts.
    [Fact]
    public async Task DeleteMessageAndPurge_RemoveEveryRowOfEveryTable_AndCountMessages()
    {
        var ids = await SeedAsync(4);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using (var deleting = PooledStore(source, OutboxCompletion.DeleteMessage))
        await using (var batch = await deleting.ReadBatchAsync(10))
            Assert.Equal(4, (await batch.SaveAsync(ids, default)).Completed);
        Assert.Equal(0L, await CountAsync(Tables.FirstInsert));
        Assert.Equal(0L, await CountAsync(Tables.State));

        ids = await SeedAsync(7, DateTimeOffset.UtcNow.AddHours(-1));
        using var store = PooledStore(source);
        await using (var batch = await store.ReadBatchAsync(10))
        {
            // Four complete, three exhaust their only retry and become dead letters.
            Assert.Equal(new OutboxSavedOutcomes(4, 3, 0), await batch.SaveAsync(ids[..4],
                ids[4..].Select(id => new OutboxRetry(id, 0, "terminal", null)).ToArray()));
        }

        var later = DateTime.UtcNow.AddMinutes(1);
        // Batches of 3 walk the keyset more than once.
        var purged = await store.PurgeAsync(later, later, DateTime.UtcNow.AddDays(-1), batchSize: 3);
        Assert.Equal((4, 3), (purged.Processed, purged.Failed));
        Assert.Equal(0L, await CountAsync(Tables.FirstInsert));
        Assert.Equal(0L, await CountAsync(Tables.State));
    }

    // §6 test 4: dead letters report type_id; a replay re-pends the message and it republishes with its content.
    [Fact]
    public async Task DeadLetter_ReportsItsType_AndReplayRepublishesItsContent()
    {
        var ids = await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        await using (var batch = await store.ReadBatchAsync(10))
        {
            Assert.Equal(new OutboxSavedOutcomes(1, 1, 0),
                await batch.SaveAsync(ids[..1], new OutboxRetry[] { new(ids[1], 0, "boom", null) }));
        }

        var dead = Assert.Single(await store.GetDeadLettersAsync(10));
        Assert.Equal((ids[1], TestDataFactory.ProductAddedEventTypeId, 1, "boom"), (dead.Id, dead.TypeId, dead.RetryCount, dead.Error));

        Assert.Equal(1, await store.ReplayAsync(ids[1]));
        Assert.Empty(await store.GetDeadLettersAsync(10));
        var publisher = new RecordingPublisher();
        var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions { RetryIntervals = OneRetry }),
            NullLogger<OutboxDispatcher>.Instance);
        Assert.Equal(1, (await dispatcher.DispatchAsync()).Acknowledged);
        var published = Assert.Single(publisher.Messages);
        Assert.Equal((ids[1], TestDataFactory.ProductAddedEventTypeId, 0), (published.Id, published.TypeId, published.RetryCount));
        Assert.Equal(Content(1), published.Content);
    }

    [Fact]
    public async Task Replay_RefusesADeadLetterOlderThanTheWindow_WhichStaysStored()
    {
        var ids = await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        await using (var batch = await store.ReadBatchAsync(10))
            await batch.SaveAsync(default, new OutboxRetry[] { new(ids[0], 0, "boom", null) });
        await using var provider = new ServiceCollection().AddLogging()
            .Configure<OutboxOptions>(static options => options.ReplayWindow = TimeSpan.FromMilliseconds(1))
            .AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()))
            .AddOutboxStorageLayout(Layout).AddTestSchema().AddNpgsqlOutboxServices(source).BuildServiceProvider();
        var strict = provider.GetRequiredService<IOutboxStore>();
        await Task.Delay(20);

        Assert.Equal(ids[0], (await Assert.ThrowsAsync<OutboxReplayTooOldException>(async () => await strict.ReplayAsync(ids[0]))).MessageId);
        Assert.Equal(0, await strict.ReplayAsync(OutboxMessageIds.New()));
        Assert.Equal("boom", Assert.Single(await store.GetDeadLettersAsync(10)).Error);
        Assert.Equal(1, await store.ReplayAsync(ids[0]));
    }

    private Task FailAsync(Guid[] ids, string error = "boom", int minutesAgo = 5) => ExecuteAsync(
        $"UPDATE {Tables.State} SET retry_count = 5, error = $2, failed_permanently_on_utc = now() - make_interval(mins => $3) WHERE id = ANY($1)",
        ids, error, minutesAgo);

    private static async Task<Guid[]> DueAsync(IOutboxStore store)
    {
        await using var batch = await store.ReadBatchAsync(2000, OutboxReadLane.Due);
        Assert.All(batch.Messages, message => Assert.Equal(1, message.RetryCount));
        return batch.Messages.Select(message => message.Id).Order().ToArray();
    }

    [Fact]
    public async Task ReplayMany_TakesOnlyTheLettersOfItsFilter_ThroughTheRetryLane()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var all = new OutboxDeadLetterFilter { FailedBefore = DateTime.UtcNow };
        // Letters: 0 another type, 1 another error, 2 failed long ago, 3 failed just now, 4 none of these. 5 and 6 are no letters.
        foreach (var (filter, expected) in new (OutboxDeadLetterFilter, int[])[]
        {
            (all, [0, 1, 2, 3, 4]),
            (all with { TypeId = 42 }, [0]),
            (all with { TypeId = 43 }, []),
            (all with { ErrorContains = "100%_" }, [1]),
            (all with { FailedBefore = all.FailedBefore.AddMinutes(-3) }, [0, 1, 2, 4]),
            (all with { FailedFrom = all.FailedBefore.AddMinutes(-30) }, [0, 1, 3, 4]),
            (all with { FailedFrom = all.FailedBefore.AddMinutes(-30), FailedBefore = all.FailedBefore.AddMinutes(-3), TypeId = TestDataFactory.ProductAddedEventTypeId, ErrorContains = "boom" }, [4]),
        })
        {
            var ids = await SeedAsync(7);
            await ExecuteAsync($"UPDATE {Tables.FirstInsert} SET type_id = 42 WHERE id = $1", ids[0]);
            await FailAsync([ids[0], ids[4]]);
            await FailAsync([ids[1]], "disk 100%_full");
            await FailAsync([ids[2]], minutesAgo: 60);
            await FailAsync([ids[3]], minutesAgo: 1);
            await ExecuteAsync($"UPDATE {Tables.State} SET processed_on_utc = now() WHERE id = $1", ids[6]);

            Assert.Equal(new OutboxDeadLetterCount(expected.Length, 0, null, false), await store.CountDeadLettersAsync(filter));
            Assert.Equal(expected.Length, await store.ReplayManyAsync(filter));

            Assert.Equal(expected.Select(i => ids[i]), await DueAsync(store));
            Assert.Equal(5 - expected.Length, (await store.GetDeadLettersAsync(10)).Count);
            await using var fresh = await store.ReadBatchAsync(10);
            Assert.Equal(ids[5], Assert.Single(fresh.Messages).Id);
        }
    }

    // The loop of docs/guide.md, "Sending many dead letters again".
    [Fact]
    public async Task ReplayMany_ALetterThatFailsAgainDuringTheJob_IsNotTakenTwice()
    {
        var ids = await SeedAsync(3);
        await FailAsync(ids);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var letters = new OutboxDeadLetterFilter { FailedBefore = DateTime.UtcNow };
        var sent = new List<Guid>();

        var count = await store.CountDeadLettersAsync(letters);
        for (var run = 0; count.Replayable > 0; run++)
        {
            Assert.True(run < 5, "The job does not end.");
            if (!count.RetriesDue) await store.ReplayManyAsync(letters);
            Assert.True((await store.CountDeadLettersAsync(letters)).RetriesDue);
            await using (var batch = await store.ReadBatchAsync(10, OutboxReadLane.Due))
            {
                sent.AddRange(batch.Messages.Select(message => message.Id));
                await batch.SaveAsync(default, batch.Messages.Select(message => new OutboxRetry(message.Id, message.RetryCount, "again", null)).ToArray());
            }
            count = await store.CountDeadLettersAsync(letters);
        }

        Assert.Equal(ids, sent.Order());
        Assert.False(count.RetriesDue);
        Assert.All(await store.GetDeadLettersAsync(10), letter => Assert.Equal((2, "again"), (letter.RetryCount, letter.Error)));
        Assert.Equal(3, (await store.CountDeadLettersAsync(letters with { FailedBefore = DateTime.UtcNow })).Replayable);
    }

    [Fact]
    public async Task ReplayMany_PassesOverALockedRow_WhichTheNextDryRunFinds()
    {
        var ids = await SeedAsync(2);
        await FailAsync(ids);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Command Timeout=5");
        using var store = PooledStore(source);
        var letters = new OutboxDeadLetterFilter { FailedBefore = DateTime.UtcNow };
        await using (var other = await source.OpenConnectionAsync())
        await using (var transaction = await other.BeginTransactionAsync())
        {
            await using var held = new NpgsqlCommand($"SELECT 1 FROM {Tables.State} WHERE id = $1 FOR UPDATE", other, transaction);
            held.Parameters.AddWithValue(ids[0]);
            await held.ExecuteNonQueryAsync();

            Assert.Equal(1, await store.ReplayManyAsync(letters));
            Assert.Equal(0, await store.ReplayManyAsync(letters));
            Assert.Equal(1, (await store.CountDeadLettersAsync(letters)).Replayable);
        }
        Assert.Equal(1, await store.ReplayManyAsync(letters));
        Assert.Equal(ids, await DueAsync(store));
    }

    [Fact]
    public async Task ReplayMany_LeavesALetterOlderThanTheWindow_AndTheDryRunCountsItApart()
    {
        var ids = await SeedAsync(3);
        await FailAsync(ids);
        var old = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddDays(-2));
        foreach (var table in new[] { Tables.FirstInsert, Tables.State }.Distinct())
            await ExecuteAsync($"UPDATE {table} SET id = $2 WHERE id = $1", ids[0], old);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var provider = new ServiceCollection().AddLogging()
            .Configure<OutboxOptions>(static options =>
            {
                options.ReplayWindow = TimeSpan.FromDays(1);
                options.RetryIntervals = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero];
            })
            .AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()))
            .AddOutboxStorageLayout(Layout).AddTestSchema().AddNpgsqlOutboxServices(source).BuildServiceProvider();
        var store = provider.GetRequiredService<IOutboxStore>();
        var letters = new OutboxDeadLetterFilter { FailedBefore = DateTime.UtcNow };

        Assert.Equal(new OutboxDeadLetterCount(2, 1, 2, false), await store.CountDeadLettersAsync(letters));
        Assert.Equal(2, await store.ReplayManyAsync(letters));
        Assert.Equal(new OutboxDeadLetterCount(0, 1, 2, true), await store.CountDeadLettersAsync(letters));
        var left = Assert.Single(await store.GetDeadLettersAsync(10));
        Assert.Equal((old, 5, "boom"), (left.Id, left.RetryCount, left.Error));
    }

    [Fact]
    public async Task ReplayMany_TakesAtMost1000RowsARun_OldestFailureFirst()
    {
        var ids = await SeedAsync(1003);
        await FailAsync(ids);
        // The three newest failures belong to the lowest ids.
        await FailAsync(ids[..3], minutesAgo: 1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var letters = new OutboxDeadLetterFilter { FailedBefore = DateTime.UtcNow };

        Assert.Equal(1000, await store.ReplayManyAsync(letters));
        Assert.Equal(ids[3..], await DueAsync(store));
        Assert.Equal(3, (await store.CountDeadLettersAsync(letters)).Replayable);
        Assert.Equal(3, await store.ReplayManyAsync(letters));
        Assert.Equal(0, (await store.CountDeadLettersAsync(letters)).Replayable);
    }

    // Few dead letters in a large history: both statements read only the dead-letter index, with the filter's time as its range.
    [Fact]
    public async Task ReplayMany_AndItsDryRun_ReadTheDeadLetterIndex()
    {
        var ids = await SeedAsync(3000);
        await ExecuteAsync($"UPDATE {Tables.State} SET processed_on_utc = now()");
        await ExecuteAsync($"UPDATE {Tables.State} SET processed_on_utc = NULL WHERE id = ANY($1)", ids[..5]);
        await FailAsync(ids[..5]);
        await ExecuteAsync($"ANALYZE {Tables.FirstInsert}; ANALYZE {Tables.State}");
        var sql = OutboxLayoutSql.For(Layout, TestSchema.Current);
        foreach (var statement in new[] { sql.CountDeadLetters, sql.ReplayMany })
        {
            var plan = await ScalarAsync<string>("EXPLAIN (FORMAT JSON) " + statement.Replace("$1", "now()", StringComparison.Ordinal)
                .Replace("$2", "NULL::timestamptz", StringComparison.Ordinal).Replace("$3", "1", StringComparison.Ordinal)
                .Replace("$4", "'boom'", StringComparison.Ordinal).Replace("$5", "interval '30 days'", StringComparison.Ordinal));
            Assert.Contains("dead_letters", plan, StringComparison.Ordinal);
            Assert.DoesNotContain("Seq Scan", plan, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ReplayMany_RefusesAFailedBeforeInTheFuture_WhichWouldNeverEnd()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await store.ReplayManyAsync(new OutboxDeadLetterFilter { FailedBefore = DateTime.UtcNow.AddMinutes(5) }));
    }

    // docs/monitoring.md, "Rows that cannot be sent": both statements are the document's.
    [Fact]
    public async Task RowsThatCannotBeSent_AreSetAsideAndBroughtBack_WithTheDocumentedStatements()
    {
        const int batchSize = 100;
        var ids = await SeedAsync(batchSize + 7);
        var (stuck, retried, dead, healthy) = (ids[..batchSize], ids[batchSize], ids[batchSize + 1], ids[(batchSize + 2)..]);
        await ExecuteAsync($"UPDATE {Tables.FirstInsert} SET type_id = 42 WHERE NOT id = ANY($1)", healthy);
        await ExecuteAsync($"UPDATE {Tables.State} SET retry_count = 2, next_retry_at = now() + interval '1 hour' WHERE id = $1", retried);
        await ExecuteAsync($"UPDATE {Tables.State} SET retry_count = 5, error = 'boom', failed_permanently_on_utc = now() WHERE id = $1", dead);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new RecordingPublisher { UnknownTypeId = 42 };
        var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions { BatchSize = batchSize }),
            NullLogger<OutboxDispatcher>.Instance);

        // A full batch at the head: the healthy rows behind it are never read.
        for (var i = 0; i < 2; i++) Assert.Equal((batchSize, 0), Counts(await dispatcher.DispatchAsync()));

        await ExecuteAsync(Layout == OutboxStorageLayout.Split
            ? TestSchema.In("""
              UPDATE outbox.outbox_message_state s
              SET failed_permanently_on_utc = clock_timestamp(), next_retry_at = NULL, error = 'set aside by hand'
              FROM outbox.outbox_message_records r
              WHERE r.id = s.id AND r.type_id = 42 AND s.processed_on_utc IS NULL AND s.failed_permanently_on_utc IS NULL
              """)
            : TestSchema.In("""
              UPDATE outbox.outbox_messages
              SET failed_permanently_on_utc = clock_timestamp(), next_retry_at = NULL, error = 'set aside by hand'
              WHERE type_id = 42 AND processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
              """));

        Assert.Equal((healthy.Length, healthy.Length), Counts(await dispatcher.DispatchAsync()));
        Assert.Equal(healthy, publisher.Messages.Select(message => message.Id).Order());
        Assert.Equal(ids.Except(healthy), (await store.GetDeadLettersAsync(1000)).Select(letter => letter.Id).Order());

        publisher.UnknownTypeId = null;
        await ExecuteAsync(Layout == OutboxStorageLayout.Split
            ? TestSchema.In("""
              UPDATE outbox.outbox_message_state
              SET failed_permanently_on_utc = NULL, error = NULL, retry_count = 0, next_retry_at = clock_timestamp()
              WHERE failed_permanently_on_utc IS NOT NULL AND processed_on_utc IS NULL AND error = 'set aside by hand'
                AND id >= outbox.id_upper_bound(statement_timestamp() - interval '30 days')
              """)
            : TestSchema.In("""
              UPDATE outbox.outbox_messages
              SET failed_permanently_on_utc = NULL, error = NULL, retry_count = 0, next_retry_at = clock_timestamp()
              WHERE failed_permanently_on_utc IS NOT NULL AND processed_on_utc IS NULL AND error = 'set aside by hand'
                AND id >= outbox.id_upper_bound(statement_timestamp() - interval '30 days')
              """));

        // They go out through the retry lane, not in front of new messages, except the message that had failed by itself.
        Assert.Equal((0, 0), Counts(await dispatcher.DispatchAsync()));
        Assert.Equal((batchSize, batchSize), Counts(await dispatcher.DispatchAsync(OutboxReadLane.Due)));
        Assert.Equal((1, 1), Counts(await dispatcher.DispatchAsync(OutboxReadLane.Due)));
        Assert.Equal(ids.Where(id => id != dead), publisher.Messages.Select(message => message.Id).Order());
        var left = Assert.Single(await store.GetDeadLettersAsync(1000));
        Assert.Equal((dead, 5, "boom"), (left.Id, left.RetryCount, left.Error));

        static (int, int) Counts(OutboxDispatchResult result) => (result.Acquired, result.Acknowledged);
    }

    // §6 test 6: a claim locks only what dispatch changes. A reader taking FOR KEY SHARE on the claimed messages' first
    // table (records under Split) and a concurrent purge do not block the save, and the purge skips rows another session
    // locked instead of waiting for them.
    [Fact]
    public async Task ClaimedRows_KeyShareReaderAndPurge_NeverBlockTheSave_AndPurgeSkipsLockedRows()
    {
        var ids = await SeedAsync(4, DateTimeOffset.UtcNow.AddHours(-1));
        // ids[0..2] pending; ids[2], ids[3] processed a minute ago.
        await ExecuteAsync($"UPDATE {Tables.State} SET processed_on_utc = now() - interval '1 minute' WHERE id = ANY($1)", ids[2..]);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var limit = TimeSpan.FromSeconds(5);
        await using var batch = await store.ReadBatchAsync(10);
        Assert.Equal(ids[..2], batch.Messages.Select(m => m.Id));

        await using var reader = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await reader.OpenAsync();
        await using var transaction = await reader.BeginTransactionAsync();
        await using (var timeout = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'", reader, transaction))
            await timeout.ExecuteNonQueryAsync();
        await using (var keyShare = new NpgsqlCommand($"SELECT count(*) FROM (SELECT id FROM {Tables.FirstInsert} WHERE id = ANY($1) FOR KEY SHARE) s", reader, transaction))
        {
            keyShare.Parameters.AddWithValue(ids[..2]);
            Assert.Equal(2L, await keyShare.ExecuteScalarAsync());
        }
        await using (var hold = new NpgsqlCommand($"SELECT id FROM {Tables.State} WHERE id = $1 FOR UPDATE", reader, transaction))
        {
            hold.Parameters.AddWithValue(ids[2]);
            await hold.ExecuteScalarAsync();
        }

        var later = DateTime.UtcNow.AddMinutes(1);
        await using var purgeSource = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var purger = PooledStore(purgeSource);
        var purged = await purger.PurgeAsync(later, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(-1), 10).AsTask().WaitAsync(limit);
        Assert.Equal(1, purged.Processed); // ids[3]; ids[2] is locked and skipped
        Assert.Equal(new OutboxSavedOutcomes(2, 0, 0), await batch.SaveAsync(ids[..2], default).AsTask().WaitAsync(limit));

        await transaction.CommitAsync();
        Assert.Equal(3, (await purger.PurgeAsync(later, later, DateTime.UtcNow.AddDays(-1), 10)).Processed);
        Assert.Equal(0L, await CountAsync(Tables.FirstInsert));
        Assert.Equal(0L, await CountAsync(Tables.State));
    }

    private sealed class RecordingPublisher : IOutboxPublisher
    {
        public List<(Guid Id, int TypeId, int RetryCount, byte[] Content)> Messages { get; } = [];
        public int? UnknownTypeId { get; set; }
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            if (message.TypeId == UnknownTypeId) return new(OutboxPublishResult.UnknownType);
            Messages.Add((message.Id, message.TypeId, message.RetryCount, message.Content.ToArray()));
            return new(OutboxPublishResult.Published);
        }
    }
}

[Collection(Name)]
public sealed class SingleTableOutboxLayoutContractTests(LayoutDatabases databases)
    : OutboxLayoutContractTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "OutboxLayoutContractTests";
}

[Collection(SingleTableOutboxLayoutContractTests.Name)]
public sealed class SplitOutboxLayoutContractTests(LayoutDatabases databases)
    : OutboxLayoutContractTests(databases, OutboxStorageLayout.Split)
{
    private static readonly string Records = TestSchema.In("outbox.outbox_message_records");

    private async Task<Dictionary<Guid, string>> RecordVersionsAsync()
    {
        await using var connection = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT id, xmin::text || '/' || ctid::text FROM {Records}", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var versions = new Dictionary<Guid, string>();
        while (await reader.ReadAsync()) versions[reader.GetGuid(0)] = reader.GetString(1);
        return versions;
    }

    // §6 test 2: the record (payload) is written once. Completion, retry, exhaustion and replay touch only state.
    [Fact]
    public async Task Record_IsNeverRewritten_ByCompleteRetryExhaustionOrReplay()
    {
        var ids = await SeedAsync(3);
        var before = await RecordVersionsAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        await using (var batch = await store.ReadBatchAsync(10))
        {
            Assert.Equal(new OutboxSavedOutcomes(1, 2, 0), await batch.SaveAsync(ids[..1],
                ids[1..].Select(id => new OutboxRetry(id, 0, "temporary", TimeSpan.FromMinutes(1))).ToArray()));
        }

        await ExecuteAsync($"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 second' WHERE next_retry_at IS NOT NULL");
        await using (var due = await store.ReadBatchAsync(10, OutboxReadLane.Due))
            Assert.Equal(2, (await due.SaveAsync(default, ids[1..].Select(id => new OutboxRetry(id, 1, "exhausted", null)).ToArray())).Retried);
        Assert.Equal(2, (await store.GetDeadLettersAsync(10)).Count);
        Assert.Equal(1, await store.ReplayAsync(ids[1]));
        await using (var replayed = await store.ReadBatchAsync(10))
            Assert.Equal(1, (await replayed.SaveAsync(ids[1..2], default)).Completed);
        Assert.Equal(before, await RecordVersionsAsync());

        // The saving statements themselves, in one transaction: they update state rows and no record.
        await using var connection = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // Deltas: the backend's counters can still hold earlier transactions' counts that were not flushed yet.
        var records = await ScalarInAsync(connection, transaction, $"SELECT pg_stat_get_xact_tuples_updated('{Records}'::regclass)");
        var state = await ScalarInAsync(connection, transaction, TestSchema.In("SELECT pg_stat_get_xact_tuples_updated('outbox.outbox_message_state'::regclass)"));
        await ExecuteInAsync(connection, transaction, TestSchema.In("UPDATE outbox.outbox_message_state SET failed_permanently_on_utc = NULL, next_retry_at = NULL WHERE id = $1"), ids[2]);
        await using (var complete = new NpgsqlCommand(OutboxLayoutSql.For(OutboxStorageLayout.Split, TestSchema.Current).Complete, connection, transaction))
        {
            complete.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = [ids[2]] });
            await complete.ExecuteNonQueryAsync();
        }
        Assert.Equal(0L, await ScalarInAsync(connection, transaction, $"SELECT pg_stat_get_xact_tuples_updated('{Records}'::regclass)") - records);
        // Two state updates: the reset above and the completion.
        Assert.Equal(2L, await ScalarInAsync(connection, transaction, TestSchema.In("SELECT pg_stat_get_xact_tuples_updated('outbox.outbox_message_state'::regclass)")) - state);
        await transaction.RollbackAsync();
    }

    private static async Task ExecuteInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, Guid id)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(id);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    // §6 test 7: both Split claims lock state rows found through their own lane index inside the CTE.
    [Fact]
    public async Task Claims_LockRowsOverTheirLaneIndexScan_InsideTheCte()
    {
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var ids = Enumerable.Range(0, 4000).Select(i => OutboxMessageIds.New(start.AddMilliseconds(i))).ToArray();
        await ExecuteAsync($"""
            INSERT INTO {Records} (id, type_id, content_format, content_encoding, content)
                SELECT id, 1, 4, 0, decode('00', 'hex') FROM unnest($1::uuid[]) AS u(id)
            """, ids);
        await ExecuteAsync($"INSERT INTO {Tables.State} (id) SELECT id FROM unnest($1::uuid[]) AS u(id)", ids);
        // 3,000 processed, 600 due retries, 400 fresh.
        await ExecuteAsync($"""
            WITH n AS (SELECT id, row_number() OVER (ORDER BY id) AS n FROM {Tables.State})
            UPDATE {Tables.State} s SET
                processed_on_utc = CASE WHEN n.n <= 3000 THEN now() END,
                next_retry_at = CASE WHEN n.n > 3000 AND n.n <= 3600 THEN now() - interval '1 minute' END,
                retry_count = CASE WHEN n.n > 3000 AND n.n <= 3600 THEN 1 ELSE 0 END
            FROM n WHERE s.id = n.id;
            ANALYZE {Records}; ANALYZE {Tables.State};
            """);
        // The fresh claim without a lower id bound and with one inside the fresh rows.
        foreach (var (read, index) in new[]
        {
            (OutboxLayoutSql.For(OutboxStorageLayout.Split, TestSchema.Current).FreshRead, "IX_outbox_message_state_fresh"),
            (OutboxLayoutSql.For(OutboxStorageLayout.Split, TestSchema.Current).FreshReadFrom.Replace("$2", $"'{ids[3800]}'", StringComparison.Ordinal), "IX_outbox_message_state_fresh"),
            (OutboxLayoutSql.For(OutboxStorageLayout.Split, TestSchema.Current).DueRead, "IX_outbox_message_state_due"),
        })
        {
            var plan = JsonDocument.Parse(await ScalarAsync<string>("EXPLAIN (FORMAT JSON) " + read.Replace("$1", "100", StringComparison.Ordinal)));
            var cte = Nodes(plan.RootElement[0].GetProperty("Plan")).Single(n => n.TryGetProperty("Subplan Name", out var name) && name.GetString() == "CTE c");
            // Limit -> LockRows -> Index Scan: the lock is taken on rows the lane index returns, in order.
            var lockRows = Assert.Single(Nodes(cte), n => n.GetProperty("Node Type").GetString() == "LockRows");
            var scan = lockRows.GetProperty("Plans")[0];
            Assert.Equal(("Index Scan", index), (scan.GetProperty("Node Type").GetString(), scan.GetProperty("Index Name").GetString()));
        }
    }

    private static IEnumerable<JsonElement> Nodes(JsonElement node)
    {
        yield return node;
        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray())
            {
                foreach (var descendant in Nodes(child))
                    yield return descendant;
            }
        }
    }
}

[CollectionDefinition(SingleTableOutboxLayoutContractTests.Name)]
public sealed class OutboxLayoutContractTestsCollection : ICollectionFixture<LayoutDatabases>;

/// <summary>§6 tests 8 and 12: a layout against the other layout's database, and allocation parity between the layouts.</summary>
[Collection(Name)]
public sealed class OutboxLayoutCrossTests(LayoutDatabases databases, ITestOutputHelper output)
{
    internal const string Name = "OutboxLayoutCrossTests";

    // §6 test 8: a Split store on a single-table database fails on its first read; a marker that contradicts the EF model
    // fails at resolve.
    [Fact]
    public async Task Mismatch_SplitStoreOnSingleTable_Throws42P01_AndAMarkerContradictingTheModelThrowsAtResolve()
    {
        var single = databases.Factory(OutboxStorageLayout.SingleTable);
        await using var source = NpgsqlDataSource.Create(single.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = OutboxStorageLayout.Split };
        var error = await Assert.ThrowsAsync<PostgresException>(async () => { await using var batch = await store.ReadBatchAsync(10); });
        Assert.Equal(PostgresErrorCodes.UndefinedTable, error.SqlState);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(single);
        services.AddOutboxStorageLayout(OutboxStorageLayout.Split);
        services.AddOutboxServices<FirstMicroserviceDbContext>();
        await using var provider = services.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IOutboxStore>());
    }

    // §6 test 12: a warm read-and-complete loop allocates the same per batch in both layouts (the statements differ only in
    // text, and both read the same nine columns).
    [Fact]
    public async Task SteadyStateReadAndSave_AllocatesTheSameInBothLayouts()
    {
        await using var single = new AllocationLoop(databases.Factory(OutboxStorageLayout.SingleTable), OutboxStorageLayout.SingleTable);
        await using var split = new AllocationLoop(databases.Factory(OutboxStorageLayout.Split), OutboxStorageLayout.Split);
        // The rounds alternate between the layouts and are compared in pairs. The process-wide counter also sees work that
        // earlier tests left running and Npgsql's continuations, and whether an await completes synchronously depends on I/O
        // timing; measured one layout after the other, that moved a single layout by up to 640 B on the same code. Adjacent
        // rounds share those conditions, so the median of the paired differences cancels them.
        // Warm-up: rounds of both layouts until neither layout's bytes per batch fall any more, so neither is measured on code
        // tiered compilation has not optimized yet. At least two pairs (the first warms the pool and the prepared statements)
        // and 2 s; at most 5 s, after which it measures anyway and says so.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double lastSingle = await single.RoundAsync(), lastSplit = await split.RoundAsync();
        var warmUpPairs = 1;
        while (clock.Elapsed < TimeSpan.FromSeconds(5))
        {
            double previousSingle = lastSingle, previousSplit = lastSplit;
            lastSingle = await single.RoundAsync();
            lastSplit = await split.RoundAsync();
            warmUpPairs++;
            if (clock.Elapsed >= TimeSpan.FromSeconds(2) && lastSingle >= previousSingle && lastSplit >= previousSplit) break;
        }
        output.WriteLine($"Warm-up: {clock.Elapsed.TotalSeconds:F1} s, {warmUpPairs} pairs{(clock.Elapsed >= TimeSpan.FromSeconds(5) ? " (cap reached)" : "")}.");

        const int Pairs = 16;
        var differences = new List<double>(Pairs);
        for (var pair = 0; pair < Pairs; pair++)
        {
            lastSingle = await single.RoundAsync();
            lastSplit = await split.RoundAsync();
            differences.Add(lastSplit - lastSingle);
        }
        differences.Sort();
        var difference = differences[differences.Count / 2];
        var size = Math.Max(lastSingle, lastSplit);
        var pairs = string.Join(", ", differences.Select(d => d.ToString("F0")));
        output.WriteLine($"Per batch, Split minus SingleTable: median {difference:F0} B of about {size:F0} B; pairs {pairs}.");
        // ponytail: process-wide byte counter, so allow 5% (about 87 B of a ~1.75 KB batch): 3% failed at +66 B and -84 B on
        // the same code. One extra object per message (>= 24 B x 10 = 240 B) is still above it; a per-thread counter would be
        // exact but misses the work Npgsql continues on pool threads.
        Assert.True(Math.Abs(difference) <= size * 0.05,
            $"Per batch, Split minus SingleTable: median {difference:F0} B of about {size:F0} B; pairs {pairs}.");
    }

    /// <summary>One layout's warm read-and-complete loop: each round stores 1,000 rows, then reads and completes them in batches of 10.</summary>
    private sealed class AllocationLoop(Princz.Outbox.Test.TestContainers.TestDbContextFactory<FirstMicroserviceDbContext> factory, OutboxStorageLayout layout) : IAsyncDisposable
    {
        private const int Batches = 100, Size = 10;
        private readonly NpgsqlDataSource _source = NpgsqlDataSource.Create(factory.ConnectionString + ";Maximum Pool Size=1");
        private readonly OutboxTestTables _tables = OutboxTestTables.For(layout);
        private readonly Guid[] _ids = new Guid[Size];
        private NpgsqlPooledOutboxStore? _store;
        private Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxUnitOfWorkProvider? _provider;

        /// <summary>Bytes allocated per batch in this round.</summary>
        public async Task<double> RoundAsync()
        {
            _store ??= new NpgsqlPooledOutboxStore(_source) { Schema = TestSchema.Current, Layout = layout };
            _provider ??= new Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxUnitOfWorkProvider(_source,
                TestDataFactory.JsonOutboxSerializer, TimeProvider.System, writerMode: Princz.Outbox.Persistence.Npgsql.OutboxWriterMode.Array, layout: layout,
                schema: TestSchema.Current);
            await using (var connection = await _source.OpenConnectionAsync())
            await using (var truncate = new NpgsqlCommand(_tables.Truncate, connection))
                await truncate.ExecuteNonQueryAsync();
            await using (var unit = await _provider.CreateUnitOfWorkAsync())
            {
                for (var i = 0; i < Batches * Size; i++)
                {
                    unit.AddOutboxMessage(new ExampleServices.IntegrationEvents.ProductAddedEvent
                    {
                        Id = i, Name = "parity", CreationDate = DateTime.UnixEpoch, OutboxMessageId = OutboxMessageIds.New(),
                    });
                }

                await unit.CommitAsync();
            }
            var before = GC.GetTotalAllocatedBytes(precise: true);
            for (var b = 0; b < Batches; b++)
            {
                await using var batch = await _store.ReadBatchAsync(Size);
                for (var i = 0; i < Size; i++) _ids[i] = batch.Messages[i].Id;
                await batch.SaveAsync(_ids, default);
            }
            return (GC.GetTotalAllocatedBytes(precise: true) - before) / (double)Batches;
        }

        public async ValueTask DisposeAsync()
        {
            _store?.Dispose();
            await _source.DisposeAsync();
        }
    }
}

[CollectionDefinition(OutboxLayoutCrossTests.Name)]
public sealed class OutboxLayoutCrossTestsCollection : ICollectionFixture<LayoutDatabases>;
