using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The fresh claim's lower id bound, set by each backlog query (FreshClaimBound): it skips the dead index entries of completed
/// rows, never hides a row a backlog query saw, and finds a row that became visible later with an older id at the next query.
/// The store's clock is manual; the rows' ids are set relative to it. The stores ignore the statistics' share of pending rows,
/// because autovacuum may analyze a table at any moment, except in the tests of that gate, which analyze explicitly.
/// </summary>
public sealed class OutboxFreshClaimBoundTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private readonly ManualClock _clock = new(DateTimeOffset.UtcNow);

    private NpgsqlPooledOutboxStore Store(NpgsqlDataSource source, bool ignorePendingShare = true) =>
        new(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, TimeProvider = _clock, IgnorePendingShare = ignorePendingShare };

    private NpgsqlDataSource Source() => NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);

    private async Task TruncateAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
    }

    /// <summary>Inserts a row with an id of time <paramref name="at"/>: fresh, due (a minute ago) or dead.</summary>
    private async Task<Guid> InsertAsync(DateTimeOffset at, bool due = false, bool dead = false)
    {
        var id = OutboxMessageIds.New(at);
        await using var db = TestDbContextFactory.CreateDbContext();
        db.OutboxMessages.Add(new OutboxMessageEntity
        {
            Id = id, TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = [1],
        });
        await db.SaveChangesAsync();
        // The writers insert fresh rows only, so the state columns are set afterwards.
        if (due || dead)
        {
            var sql = $"UPDATE {TestLayout.Tables.State} SET retry_count = 1, " +
                (due ? "next_retry_at = now() - interval '1 minute'" : "failed_permanently_on_utc = now()") + " WHERE id = {0}";
            await db.Database.ExecuteSqlRawAsync(sql, id);
        }
        return id;
    }

    /// <summary>Inserts <paramref name="count"/> fresh rows 1 ms apart, from <paramref name="age"/> before the clock on.</summary>
    private async Task<Guid[]> InsertManyAsync(int count, TimeSpan age)
    {
        var start = _clock.GetUtcNow() - age;
        var ids = Enumerable.Range(0, count).Select(i => OutboxMessageIds.New(start.AddMilliseconds(i))).ToArray();
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync($"INSERT INTO {TestLayout.Tables.FirstInsert} (id, type_id, content_format, content_encoding, content) " +
            "SELECT id, 1, 4, 0, decode('00', 'hex') FROM unnest({0}::uuid[]) AS u(id)", ids);
        if (TestLayout.Current == OutboxStorageLayout.Split)
            await db.Database.ExecuteSqlRawAsync($"INSERT INTO {TestLayout.Tables.State} (id) SELECT id FROM unnest({{0}}::uuid[]) AS u(id)", ids);
        return ids;
    }

    /// <summary>Marks the rows processed, as a save does; ANALYZE afterwards sets the statistics the gate reads.</summary>
    private async Task CompleteAsync(params Guid[] ids)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync($"UPDATE {TestLayout.Tables.State} SET processed_on_utc = now() WHERE id = ANY({{0}})", ids);
    }

    private async Task AnalyzeAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync($"ANALYZE {TestLayout.Tables.State}");
    }

    /// <summary>A row whose id is <paramref name="age"/> older than the clock.</summary>
    private Task<Guid> InsertAsync(TimeSpan age, bool due = false, bool dead = false) => InsertAsync(_clock.GetUtcNow() - age, due, dead);

    /// <summary>The ids one claim of a lane gets; disposing the batch rolls the claim back.</summary>
    private static async Task<Guid[]> ClaimAsync(IOutboxStore store, OutboxReadLane lane = OutboxReadLane.Fresh)
    {
        await using var batch = await store.ReadBatchAsync(100, lane);
        return batch.Messages.Select(m => m.Id).ToArray();
    }

    private static readonly TimeSpan Old = TimeSpan.FromMinutes(1);

    /// <summary>
    /// A backlog query 5 s before the clock, as the worker runs them: only a query that follows another within 15 s sets a
    /// bound.
    /// </summary>
    private async Task PreviousQueryAsync(params NpgsqlOutboxStore[] stores)
    {
        foreach (var store in stores) await store.GetBacklogAsync();
        _clock.Advance(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task OlderRow_IsHiddenUntilTheNextBacklogQuery_ThenEveryClaimReadsAllForTenMinutes_ThenABoundAgain()
    {
        await TruncateAsync();
        await using var source = Source();
        using var store = Store(source);
        await PreviousQueryAsync(store);
        var t0 = _clock.GetUtcNow();
        await store.GetBacklogAsync();
        // Committed after the query with an id older than the bound (t0 - 10 s): hidden.
        var a = await InsertAsync(t0 - Old);
        Assert.Empty(await ClaimAsync(store));

        // The next query sees it below the bound it set, so claims read everything.
        _clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(OutboxMessageIds.GetTimestamp(a).UtcDateTime, (await store.GetBacklogAsync()).OldestPending);
        Assert.Equal([a], await ClaimAsync(store));

        // For ten minutes, whatever the queries see: an even older row is claimed at once.
        _clock.Advance(TimeSpan.FromMinutes(9));
        await store.GetBacklogAsync();
        var b = await InsertAsync(t0 - Old * 2);
        Assert.Equal([b, a], await ClaimAsync(store));

        // After that two queries 5 s apart set a bound again, at the oldest pending row they saw (b); an older row is hidden again.
        _clock.Advance(TimeSpan.FromMinutes(1));
        await PreviousQueryAsync(store);
        await store.GetBacklogAsync();
        await InsertAsync(t0 - Old * 3);
        Assert.Equal([b, a], await ClaimAsync(store));
    }

    [Fact]
    public async Task Bound_Expires15SecondsAfterItsQueryStarted_WithoutAnotherQuery()
    {
        await TruncateAsync();
        await using var source = Source();
        using var store = Store(source);
        await PreviousQueryAsync(store);
        await store.GetBacklogAsync();
        var a = await InsertAsync(Old);
        _clock.Advance(TimeSpan.FromSeconds(14.999));
        Assert.Empty(await ClaimAsync(store));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal([a], await ClaimAsync(store));
    }

    [Fact]
    public async Task PendingLockedAndRolledBackRows_KeepTheBoundAtOrBelowTheirIds_InEveryStore()
    {
        await TruncateAsync();
        await using var source = Source();
        using var first = Store(source);
        using var second = Store(source);
        var locked = await InsertAsync(Old * 3);
        var rolledBack = await InsertAsync(Old * 2);
        var pending = await InsertAsync(Old);
        await PreviousQueryAsync(first, second);

        Assert.Equal([locked, rolledBack], (await ClaimAsync(first)).Take(2));
        await using (var claim = await first.ReadBatchAsync(1))
        {
            Assert.Equal([locked], claim.Messages.Select(m => m.Id));
            // Both stores query while the oldest row is locked and the second was released by a rolled back claim.
            await first.GetBacklogAsync();
            await second.GetBacklogAsync();
            Assert.Equal([rolledBack, pending], await ClaimAsync(second));
            Assert.Equal([rolledBack, pending], await ClaimAsync(first));
        }
        // The open claim rolled back: every row is claimed again, by either store.
        Assert.Equal([locked, rolledBack, pending], await ClaimAsync(second));
        Assert.Equal([locked, rolledBack, pending], await ClaimAsync(first));
    }

    [Fact]
    public async Task Replay_OfAnOldDeadLetter_IsClaimedByTheNextRead()
    {
        await TruncateAsync();
        await using var source = Source();
        using var store = Store(source);
        var dead = await InsertAsync(Old, dead: true);
        await PreviousQueryAsync(store);
        // Dead letters are not pending: the bound is the clock - 10 s, above the dead letter's id.
        await store.GetBacklogAsync();
        Assert.Equal(1, await store.ReplayAsync(dead));
        Assert.Equal([dead], await ClaimAsync(store));
    }

    [Fact]
    public async Task ChainedClaim_UsesTheSameBound()
    {
        await TruncateAsync();
        await using var source = Source();
        using var store = Store(source);
        await PreviousQueryAsync(store);
        var fresh = await InsertAsync(TimeSpan.FromSeconds(5));
        await store.GetBacklogAsync();
        var hidden = await InsertAsync(Old);
        await using var batch = await store.ReadBatchAsync(100);
        Assert.Equal([fresh], batch.Messages.Select(m => m.Id));
        var (_, next) = await batch.SaveAndReadNextAsync(new[] { fresh }, default, batchSize: 100);
        // Disposed even when the assertion fails, so its open claim does not block the next test.
        await using (next) Assert.Empty(next?.Messages ?? []);

        _clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal([hidden], await ClaimAsync(store));
    }

    [Fact]
    public async Task DueLane_IgnoresTheBound()
    {
        await TruncateAsync();
        await using var source = Source();
        using var store = Store(source);
        await PreviousQueryAsync(store);
        await store.GetBacklogAsync();
        var due = await InsertAsync(Old, due: true);
        Assert.Equal([due], await ClaimAsync(store, OutboxReadLane.Due));
    }

    [Fact]
    public async Task OnlyTheFreshTime_MovesTheBound_NotAnOlderDueRetry()
    {
        await TruncateAsync();
        await using var source = Source();
        using var store = Store(source);
        await InsertAsync(Old * 2, due: true);
        await PreviousQueryAsync(store);
        await store.GetBacklogAsync();
        // The bound is the clock - 10 s, not the due retry's time, so a late fresh row older than that is hidden.
        await InsertAsync(Old);
        Assert.Empty(await ClaimAsync(store));
    }

    [Fact]
    public async Task Backlog_IsTheEarlierOfTheFreshAndTheDueTime_EachAlone_AndNone()
    {
        await TruncateAsync();
        await using var source = Source();
        using var store = Store(source);
        Assert.Null((await store.GetBacklogAsync()).OldestPending);

        var due = await InsertAsync(Old * 2, due: true);
        Assert.Equal(OutboxMessageIds.GetTimestamp(due).UtcDateTime, (await store.GetBacklogAsync()).OldestPending);
        await InsertAsync(Old);
        Assert.Equal(OutboxMessageIds.GetTimestamp(due).UtcDateTime, (await store.GetBacklogAsync()).OldestPending);
        var older = await InsertAsync(Old * 3);
        Assert.Equal(OutboxMessageIds.GetTimestamp(older).UtcDateTime, (await store.GetBacklogAsync()).OldestPending);

        await TruncateAsync();
        var fresh = await InsertAsync(Old);
        await InsertAsync(TimeSpan.Zero, dead: true);
        Assert.Equal(new OutboxBacklog(OutboxMessageIds.GetTimestamp(fresh).UtcDateTime, 1), await store.GetBacklogAsync());
    }

    [Fact]
    public async Task Bound_IsOff_WhileTheStatisticsSayMostRowsArePending_AndOnAfterAnAnalyzeSaysOtherwise()
    {
        await TruncateAsync();
        await using var source = Source();
        using var store = Store(source, ignorePendingShare: false);
        // Statistics taken while every row was pending (an outage, a seeded table), then most rows completed. The gate reads
        // tables of at least 1,000 rows. Fewer than 1,000 rows change after the ANALYZE, so autovacuum
        // (autovacuum_analyze_threshold) does not analyze again.
        var ids = await InsertManyAsync(1200, TimeSpan.FromHours(1));
        await AnalyzeAsync();
        await CompleteAsync(ids[..700]);

        // Two queries 5 s apart set no bound: a late row older than every pending one is claimed at once.
        await PreviousQueryAsync(store);
        await store.GetBacklogAsync();
        var late = await InsertAsync(TimeSpan.FromHours(2));
        Assert.Equal(late, (await ClaimAsync(store))[0]);
        await CompleteAsync(late);

        // After an ANALYZE that sees most rows completed, the next query sets the bound, at the oldest pending row.
        await AnalyzeAsync();
        _clock.Advance(TimeSpan.FromSeconds(5));
        await store.GetBacklogAsync();
        var hidden = await InsertAsync(TimeSpan.FromHours(3));
        var claimed = await ClaimAsync(store);
        Assert.Equal(ids[700], claimed[0]);
        Assert.DoesNotContain(hidden, claimed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundedClaim_ReadsFewPagesOfTheFreshIndex_PastTheCompletedRows(bool scheduleCount)
    {
        await TruncateAsync();
        // 4,900 completed rows leave dead entries at the start of the fresh index; the statistics see them completed.
        var ids = await InsertManyAsync(5000, TimeSpan.FromHours(1));
        await CompleteAsync(ids[..4900]);
        await AnalyzeAsync();

        await using var source = Source();
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // The count before a move of scheduled messages walks the same index.
        var sql = OutboxLayoutSql.For(TestLayout.Current, TestSchema.Current);
        await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + (scheduleCount ? sql.Schedule.EnterFrom : sql.FreshReadFrom),
            connection, transaction);
        if (scheduleCount) command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = 1 });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 100 });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = FreshClaimBound.LowestId(OutboxMessageIds.GetUnixMilliseconds(ids[4900])) });
        using var plan = JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
        await transaction.RollbackAsync();

        var table = TestLayout.Tables.State[TestSchema.In("outbox.").Length..];
        var scan = Assert.Single(Nodes(plan.RootElement[0].GetProperty("Plan")),
            n => n.TryGetProperty("Relation Name", out var name) && name.GetString() == table);
        Assert.Equal(TestLayout.Current == OutboxStorageLayout.Split ? "IX_outbox_message_state_fresh" : "IX_outbox_messages_fresh",
            scan.GetProperty("Index Name").GetString());
        Assert.Equal(100, scan.GetProperty("Actual Rows").GetDouble());
        // The 100 pending rows and their index entries, not the 4,900 dead entries before them.
        Assert.InRange(scan.GetProperty("Shared Hit Blocks").GetInt64() + scan.GetProperty("Shared Read Blocks").GetInt64(), 1, 30);
    }

    private static IEnumerable<JsonElement> Nodes(JsonElement node) =>
        node.TryGetProperty("Plans", out var children) ? children.EnumerateArray().SelectMany(Nodes).Prepend(node) : [node];

    [Fact]
    public void Bound_IsNotSet_WhileTheStatisticsSayMoreThanHalfTheRowsArePending_ButAHiddenRowStillStartsAHold()
    {
        var bound = new FreshClaimBound();
        bound.Observed(1_000_000, null);
        bound.Observed(1_005_000, null, pendingShare: 0.51f);
        Assert.Null(bound.At(1_005_000));
        bound.Observed(1_010_000, null, pendingShare: 0.5f);
        Assert.Equal(FreshClaimBound.LowestId(1_000_000), bound.At(1_010_000));
        // A row below that bound is found by a query whose statistics turn the bound off: claims read everything for 10 minutes.
        bound.Observed(1_015_000, 900_000, pendingShare: 0.9f);
        bound.Observed(1_020_000, null, pendingShare: 0.1f);
        bound.Observed(1_025_000, null, pendingShare: 0.1f);
        Assert.Null(bound.At(1_025_000));
    }

    [Fact]
    public void Bound_IsSet_OnlyByAQueryThatFollowsAnotherWithin15Seconds()
    {
        // A long PollInterval, or no worker, reads everything: a late row would otherwise wait for the next poll.
        var bound = new FreshClaimBound();
        bound.Observed(1_000_000, null);
        Assert.Null(bound.At(1_000_000));
        bound.Observed(1_015_000, null);
        Assert.Equal(FreshClaimBound.LowestId(1_005_000), bound.At(1_015_000));
        bound.Observed(1_030_001, null);
        Assert.Null(bound.At(1_030_001));
    }

    [Fact]
    public void QueryStartedBeforeABound_ChangesNothing()
    {
        var bound = new FreshClaimBound();
        bound.Observed(1_000_000, null);
        bound.Observed(1_005_000, null);
        bound.Observed(1_004_000, null);
        Assert.Equal(FreshClaimBound.LowestId(995_000), bound.At(1_005_000));
    }

    [Fact]
    public void Replay_OutranksAQueryThatStartedInItsMillisecondOrEarlier_AndKeepsAHold()
    {
        var bound = new FreshClaimBound();
        bound.Observed(990_000, null);
        bound.Clear(1_000_000);
        bound.Observed(1_000_000, null);
        Assert.Null(bound.At(1_000_000));
        bound.Observed(1_000_001, null);
        Assert.Equal(FreshClaimBound.LowestId(990_001), bound.At(1_000_001));

        // A row below that bound starts a hold; a replay does not end it.
        bound.Observed(1_005_000, 900_000);
        bound.Clear(1_006_000);
        bound.Observed(1_010_000, null);
        bound.Observed(1_015_000, null);
        Assert.Null(bound.At(1_015_000));
    }

    [Fact]
    public void Bound_IsNotUsed_AfterTheClockWentBackPastItsQuery()
    {
        // Rows written after the clock went back carry ids older than the bound.
        var bound = new FreshClaimBound();
        bound.Observed(995_000, null);
        bound.Observed(1_000_000, null);
        Assert.Equal(FreshClaimBound.LowestId(990_000), bound.At(1_000_000));
        Assert.Null(bound.At(999_999));
    }

    [Fact]
    public void LowestIdOfAMillisecond_SortsBelowEveryIdOfThatMillisecond()
    {
        var ms = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var bound = FreshClaimBound.LowestId(ms);
        Assert.Equal(ms, OutboxMessageIds.GetUnixMilliseconds(bound));
        Assert.Equal(ms.ToString("x12", System.Globalization.CultureInfo.InvariantCulture), bound.ToString("N")[..12]);
        Assert.Equal(new string('0', 20), bound.ToString("N")[12..]);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
