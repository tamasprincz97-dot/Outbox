using System.Data;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The store contract, run against every dispatch connection mode in both layouts.</summary>
public abstract class OutboxStoreContractTests(LayoutDatabases databases, OutboxStorageLayout layout) : LayoutDbTestBase(databases, layout)
{
    private protected abstract NpgsqlOutboxStore CreateStore(NpgsqlDataSource source, OutboxCompletion completion = OutboxCompletion.MarkProcessed);

    private protected async Task<Guid[]> SeedAsync(int count, int size = 16)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
        var ids = new Guid[count];
        for (var i = 0; i < count; i++)
        {
            var payload = new byte[size];
            Array.Fill(payload, (byte)(i + 1));
            ids[i] = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddSeconds(i - count));
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = ids[i], TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = payload
            });
        }
        await db.SaveChangesAsync();
        return ids;
    }


    [Fact]
    public async Task ConcurrentReadsAndSaves_CompleteEveryMessageOnce()
    {
        var ids = await SeedAsync(64);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=8");
        using var store = CreateStore(source);
        var completed = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            var count = 0;
            while (true)
            {
                await using var batch = await store.ReadBatchAsync(2);
                if (batch.Messages.Count == 0) return count;
                var batchIds = batch.Messages.Select(m => m.Id).ToArray();
                count += (await batch.SaveAsync(batchIds, default)).Completed;
            }
        }));
        Assert.Equal(ids.Length, completed.Sum());
        await using var verify = TestDbContextFactory.CreateDbContext();
        Assert.Equal(64, await verify.OutboxMessages.CountAsync(m => m.ProcessedOnUtc != null));
    }

    [Fact]
    public async Task Read_OwnsRowsWithoutWritingThem_AndReturnsOnlyItsOwnPayloads()
    {
        var ids = await SeedAsync(3, 8192);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source);
        await using var first = await store.ReadBatchAsync(2);
        Assert.Equal(2, first.Messages.Count);
        Assert.Equal(ids[0], first.Messages[0].Id);
        Assert.All(first.Messages[0].Content.ToArray(), b => Assert.Equal(1, b));

        await using var second = await store.ReadBatchAsync(2);
        Assert.Equal(ids[2], Assert.Single(second.Messages).Id);
        Assert.All(first.Messages[0].Content.ToArray(), b => Assert.Equal(1, b));
        Assert.All(second.Messages[0].Content.ToArray(), b => Assert.Equal(3, b));
    }

    [Fact]
    public async Task BatchFailures_RetryDeadLetterAndReplayPreserveMessageIdentity()
    {
        var ids = await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source);
        await using (var first = await store.ReadBatchAsync(3))
        {
            var saved = await first.SaveAsync(new[] { ids[2] }, new OutboxRetry[]
            {
                new(ids[0], 0, "temporary", TimeSpan.FromMinutes(1)), new(ids[1], 0, "temporary", TimeSpan.FromMinutes(1))
            });
            Assert.Equal(new OutboxSavedOutcomes(1, 2, 0), saved);
        }
        // Waiting for their retry time: in neither lane yet.
        await using (var waiting = await store.ReadBatchAsync(3))
            Assert.Empty(waiting.Messages);
        await using (var waiting = await store.ReadBatchAsync(3, OutboxReadLane.Due))
            Assert.Empty(waiting.Messages);
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync($"UPDATE {Tables.State} SET next_retry_at = NOW() - INTERVAL '1 second' WHERE processed_on_utc IS NULL");
        await using (var fresh = await store.ReadBatchAsync(3))
            Assert.Empty(fresh.Messages);
        await using (var retry = await store.ReadBatchAsync(3, OutboxReadLane.Due))
        {
            Assert.Equal(2, retry.Messages.Count);
            Assert.All(retry.Messages, m => Assert.Equal(1, m.RetryCount));
            Assert.Equal(2, (await retry.SaveAsync(default, new OutboxRetry[]
            {
                new(ids[0], 1, "permanent", null), new(ids[1], 1, "permanent", null)
            })).Retried);
        }
        Assert.Equal(2, (await store.GetDeadLettersAsync(10)).Count);
        Assert.Equal(1, await store.ReplayAsync(ids[0]));
        // A replay clears next_retry_at, so the message rejoins the fresh lane.
        await using var replay = await store.ReadBatchAsync(3);
        var message = Assert.Single(replay.Messages);
        Assert.Equal(ids[0], message.Id);
        Assert.Equal(0, message.RetryCount);
        Assert.Single(await store.GetDeadLettersAsync(10));
    }

    // N intervals = N attempts: the dispatcher's policy gives failure k the wait intervals[k-1] and the Nth failure no wait
    // (dead letter), so the last interval is never waited. The store applies each RetryAfter as given.
    [Fact]
    public async Task Retry_WaitsTheIntervalOfEachCount_AndTheLastFailureDeadLetters()
    {
        var id = (await SeedAsync(1))[0];
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source);
        TimeSpan[] intervals = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)];
        for (var attempt = 0; attempt < intervals.Length; attempt++)
        {
            await using (var batch = await store.ReadBatchAsync(1, attempt == 0 ? OutboxReadLane.Fresh : OutboxReadLane.Due))
            {
                var message = Assert.Single(batch.Messages);
                Assert.Equal(attempt, message.RetryCount);
                Assert.Equal(1, (await batch.SaveAsync(default, new OutboxRetry[] { new(id, message.RetryCount, "failed", OutboxDispatcher.RetryAfter(message.RetryCount, intervals)) })).Retried);
            }
            await using var db = TestDbContextFactory.CreateDbContext();
            var row = await db.OutboxMessages.AsNoTracking().SingleAsync();
            Assert.Equal(attempt + 1, row.RetryCount);
            if (attempt == intervals.Length - 1)
            {
                Assert.Null(row.NextRetryAt);
                Assert.NotNull(row.FailedPermanentlyOnUtc);
                break;
            }
            var wait = await db.Database.SqlQueryRaw<double>(
                $"SELECT EXTRACT(EPOCH FROM next_retry_at - now())::float8 AS \"Value\" FROM {Tables.State}").SingleAsync();
            Assert.InRange(wait, intervals[attempt].TotalSeconds - 5, intervals[attempt].TotalSeconds + 5);
            Assert.Null(row.FailedPermanentlyOnUtc);
            // Make it due without spending a retry.
            await db.Database.ExecuteSqlRawAsync($"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 second'");
        }
        var dead = Assert.Single(await store.GetDeadLettersAsync(10));
        Assert.Equal(id, dead.Id);
        Assert.Equal(1, dead.TypeId);
        Assert.Equal(intervals.Length, dead.RetryCount);
        Assert.Equal("failed", dead.Error);
        Assert.NotEqual(default, dead.FailedOnUtc);
    }

    /// <summary>
    /// A deferral is saved with the row's count minus one, so the count the store writes (+ 1) stays as it was. Anything lower
    /// is a caller's bug and is refused before the save.
    /// </summary>
    [Fact]
    public async Task Retry_AcceptsTheCountOfADeferral_AndRefusesALowerOne()
    {
        var id = (await SeedAsync(1))[0];
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source);
        await using (var batch = await store.ReadBatchAsync(1))
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                await batch.SaveAsync(default, new OutboxRetry[] { new(id, -2, "deferred", TimeSpan.FromMinutes(1)) }));
        }
        await using (var batch = await store.ReadBatchAsync(1))
            Assert.Equal(1, (await batch.SaveAsync(default, new OutboxRetry[] { new(id, -1, "deferred", TimeSpan.FromMinutes(1)) })).Retried);

        await using var db = TestDbContextFactory.CreateDbContext();
        var row = await db.OutboxMessages.AsNoTracking().SingleAsync();
        Assert.Equal(0, row.RetryCount);
        Assert.Equal("deferred", row.Error);
        Assert.NotNull(row.NextRetryAt);
        Assert.Null(row.FailedPermanentlyOnUtc);
    }

    [Fact]
    public async Task Lanes_ClaimOnlyTheirOwnRows_EvenBehindOlderRetries()
    {
        // Oldest first: 200 rows waiting for a retry, 50 retries already due, then 50 fresh rows. One write-ordered stream
        // would reach the fresh rows only after walking every older retry.
        var ids = await SeedAsync(300);
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync($"""
                WITH r AS (SELECT id, row_number() OVER (ORDER BY id) n FROM {Tables.State})
                UPDATE {Tables.State} m SET retry_count = 1,
                  next_retry_at = CASE WHEN r.n <= 200 THEN now() + interval '1 hour' ELSE now() - interval '1 minute' END
                FROM r WHERE m.id = r.id AND r.n <= 250
                """);
        }

        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source);

        // Both held at once: neither lane waits behind the other's locks.
        await using var fresh = await store.ReadBatchAsync(100);
        await using var due = await store.ReadBatchAsync(100, OutboxReadLane.Due);

        Assert.Equal(ids[250..], fresh.Messages.Select(m => m.Id));
        Assert.All(fresh.Messages, m => Assert.Equal(0, m.RetryCount));
        Assert.Equal(ids[200..250], due.Messages.Select(m => m.Id));
        Assert.All(due.Messages, m => Assert.Equal(1, m.RetryCount));

        // Dispatchable now: the oldest due retry, not the older rows still waiting.
        await using var verify = TestDbContextFactory.CreateDbContext();
        var oldestDue = OutboxMessageIds.GetTimestamp(ids[200]).UtcDateTime;
        Assert.Equal(oldestDue, (await store.GetBacklogAsync()).OldestPending);
    }

    [Fact]
    public async Task Backlog_CapsTheDeadLetterCount()
    {
        const int Seeded = OutboxLayoutSql.DeadLetterCountCap + 1;
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
            const string Row = "gen_random_uuid(), 1, 4, 0, decode('00', 'hex')";
            await db.Database.ExecuteSqlRawAsync(Tables.Layout == OutboxStorageLayout.Split
                ? $"""
                  INSERT INTO {Tables.FirstInsert} (id, type_id, content_format, content_encoding, content) SELECT {Row} FROM generate_series(1, {Seeded});
                  INSERT INTO {Tables.State} (id, failed_permanently_on_utc) SELECT id, now() FROM {Tables.FirstInsert};
                  """
                : $"INSERT INTO {Tables.State} (id, type_id, content_format, content_encoding, content, failed_permanently_on_utc) SELECT {Row}, now() FROM generate_series(1, {Seeded})");
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source);

        Assert.Equal(OutboxLayoutSql.DeadLetterCountCap, (await store.GetBacklogAsync()).DeadLetters);
    }

    [Fact]
    public async Task ReleasedRows_AreImmediatelyReadable_WithoutSpendingARetry()
    {
        var ids = await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source);
        await using (var first = await store.ReadBatchAsync(2))
            Assert.Equal(new OutboxSavedOutcomes(1, 0, 1), await first.SaveAsync(new[] { ids[0] }, default));
        await using var next = await store.ReadBatchAsync(2);
        var released = Assert.Single(next.Messages);
        Assert.Equal(ids[1], released.Id);
        Assert.Equal(0, released.RetryCount);
        await using var db = TestDbContextFactory.CreateDbContext();
        var row = await db.OutboxMessages.SingleAsync(m => m.Id == ids[1]);
        Assert.Null(row.NextRetryAt);
        Assert.Null(row.Error);
    }

    // Every completion mode in every layout.
    [Theory]
    [InlineData(OutboxCompletion.MarkProcessed)]
    [InlineData(OutboxCompletion.DeleteMessage)]
    [InlineData(OutboxCompletion.DeleteInline)]
    public async Task Completion_UpdatesOrDeletesTheRow_AndRetriesAreUnchanged(OutboxCompletion completion)
    {
        var deleteOnComplete = completion != OutboxCompletion.MarkProcessed;
        var ids = await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source, completion);
        // Mixed: one completion and one retry (not a dead letter) in a single save; the third row is released.
        await using (var batch = await store.ReadBatchAsync(3))
        {
            Assert.Equal(new OutboxSavedOutcomes(1, 1, 1),
                await batch.SaveAsync(new[] { ids[0] }, new OutboxRetry[] { new(ids[1], 0, "temporary", TimeSpan.FromMinutes(1)) }));
        }
        // Completions only, on the store's next save command of that shape.
        await using (var batch = await store.ReadBatchAsync(3))
            Assert.Equal(1, (await batch.SaveAsync(new[] { ids[2] }, default)).Completed);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.AsNoTracking().ToDictionaryAsync(m => m.Id);
        if (deleteOnComplete)
            Assert.Equal([ids[1]], rows.Keys);
        else
            Assert.All(new[] { ids[0], ids[2] }, id => Assert.NotNull(rows[id].ProcessedOnUtc));
        Assert.Equal(1, rows[ids[1]].RetryCount);
        Assert.NotNull(rows[ids[1]].NextRetryAt);
        Assert.Null(rows[ids[1]].ProcessedOnUtc);
        // DeleteMessage removes the completed messages from both tables.
        await db.Database.OpenConnectionAsync();
        await using var count = new NpgsqlCommand($"SELECT count(*) FROM {Tables.FirstInsert}", (NpgsqlConnection)db.Database.GetDbConnection());
        Assert.Equal((long)rows.Count, (long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task DeleteMessage_KeepsTheCountGuard_AndCommitsNothingOnAViolation()
    {
        var ids = await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source, OutboxCompletion.DeleteMessage);
        await using (var batch = await store.ReadBatchAsync(2))
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await batch.SaveAsync(new[] { Guid.NewGuid() }, default));
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                TestSchema.In("CREATE FUNCTION outbox.test_skip_delete() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NULL; END $$;") +
                $"CREATE TRIGGER test_skip_delete BEFORE DELETE ON {Tables.State} FOR EACH ROW " +
                TestSchema.In($"WHEN (OLD.id = '{ids[1]}') EXECUTE FUNCTION outbox.test_skip_delete()"));
        }

        try
        {
            // Only the second row's delete is suppressed, so the first one's would commit without the guard.
            await using var batch = await store.ReadBatchAsync(2);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await batch.SaveAsync(ids, default));
            Assert.Equal(PostgresErrorCodes.DivisionByZero, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        }
        finally
        {
            await using var db = TestDbContextFactory.CreateDbContext();
            await db.Database.ExecuteSqlRawAsync(
                TestSchema.In($"DROP TRIGGER IF EXISTS test_skip_delete ON {Tables.State}; DROP FUNCTION IF EXISTS outbox.test_skip_delete()"));
        }
        await using (var verify = TestDbContextFactory.CreateDbContext())
            Assert.Equal(2, await verify.OutboxMessages.CountAsync());
        await using var again = await store.ReadBatchAsync(2);
        Assert.Equal(2, (await again.SaveAsync(ids, default)).Completed);
    }

    private const int Inline = 512, OutOfLine = 8192;

    /// <summary>Rows with random, so incompressible, contents: 8 KB goes out of line (TOAST), 512 B stays in the row.</summary>
    private async Task<Guid[]> SeedRandomAsync(params int[] sizes)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
        var ids = new Guid[sizes.Length];
        for (var i = 0; i < sizes.Length; i++)
        {
            ids[i] = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddSeconds(i - sizes.Length));
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = ids[i], TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None,
                Content = RandomNumberGenerator.GetBytes(sizes[i]),
            });
        }
        await db.SaveChangesAsync();
        // The premise: PostgreSQL 17 names the TOAST chunk of exactly the out-of-line contents.
        await db.Database.OpenConnectionAsync();
        await using var stored = new NpgsqlCommand($"SELECT id, pg_column_toast_chunk_id(content) IS NOT NULL FROM {Tables.FirstInsert}",
            (NpgsqlConnection)db.Database.GetDbConnection());
        await using var reader = await stored.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            Assert.Equal(sizes[Array.IndexOf(ids, reader.GetGuid(0))] == OutOfLine, reader.GetBoolean(1));
        return ids;
    }

    private async Task<(int Messages, int Records, int Processed)> CountRowsAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        var messages = await db.OutboxMessages.CountAsync();
        var processed = await db.OutboxMessages.CountAsync(m => m.ProcessedOnUtc != null);
        await db.Database.OpenConnectionAsync();
        await using var count = new NpgsqlCommand($"SELECT count(*) FROM {Tables.FirstInsert}", (NpgsqlConnection)db.Database.GetDbConnection());
        return (messages, (int)(long)(await count.ExecuteScalarAsync())!, processed);
    }

    [Fact]
    public async Task DeleteInline_DeletesTheRowsStoredInline_AndMarksTheRowStoredOutOfLine()
    {
        var ids = await SeedRandomAsync(Inline, OutOfLine, Inline);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source, OutboxCompletion.DeleteInline);
        await using (var batch = await store.ReadBatchAsync(3))
        {
            Assert.Equal([Inline, OutOfLine, Inline], batch.Messages.Select(m => m.Content.Length));
            // Out of batch order, so the routing has to search.
            Assert.Equal(3, (await batch.SaveAsync(new[] { ids[2], ids[1], ids[0] }, default)).Completed);
        }
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            var kept = Assert.Single(await db.OutboxMessages.AsNoTracking().ToListAsync());
            Assert.Equal(ids[1], kept.Id);
            Assert.NotNull(kept.ProcessedOnUtc);
        }
        // Under Split the deleted messages' records went with their state rows.
        Assert.Equal((1, 1, 1), await CountRowsAsync());
        // A batch of one kind: every row deleted, or every row marked.
        ids = await SeedRandomAsync(Inline, Inline);
        await using (var batch = await store.ReadBatchAsync(2)) Assert.Equal(2, (await batch.SaveAsync(ids, default)).Completed);
        Assert.Equal((0, 0, 0), await CountRowsAsync());
        ids = await SeedRandomAsync(OutOfLine, OutOfLine);
        await using (var batch = await store.ReadBatchAsync(2)) Assert.Equal(2, (await batch.SaveAsync(ids, default)).Completed);
        Assert.Equal((2, 2, 2), await CountRowsAsync());
    }

    [Fact]
    public async Task DeleteInline_KeepsTheGuardOfBothStatements_AndCommitsNothingOnAViolation()
    {
        var ids = await SeedRandomAsync(Inline, OutOfLine);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source, OutboxCompletion.DeleteInline);
        // The mark finds its row already processed, inside the batch's own transaction.
        await using (var batch = await store.ReadBatchAsync(2))
        {
            await using (var steal = new NpgsqlCommand($"UPDATE {Tables.State} SET processed_on_utc = now() WHERE id = $1", ((NpgsqlOutboxReadBatch)batch).Connection)
                { Parameters = { new NpgsqlParameter<Guid> { TypedValue = ids[1] } } })
            {
                await steal.ExecuteNonQueryAsync();
            }

            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await batch.SaveAsync(ids, default));
            Assert.Equal(PostgresErrorCodes.DivisionByZero, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        }
        Assert.Equal((2, 2, 0), await CountRowsAsync());
        // The delete loses its row to a trigger; the mark before the COMMIT would have succeeded.
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                TestSchema.In("CREATE FUNCTION outbox.test_skip_inline_delete() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NULL; END $$;") +
                $"CREATE TRIGGER test_skip_inline_delete BEFORE DELETE ON {Tables.State} FOR EACH ROW " +
                TestSchema.In($"WHEN (OLD.id = '{ids[0]}') EXECUTE FUNCTION outbox.test_skip_inline_delete()"));
        }

        try
        {
            await using var batch = await store.ReadBatchAsync(2);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await batch.SaveAsync(ids, default));
            Assert.Equal(PostgresErrorCodes.DivisionByZero, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        }
        finally
        {
            await using var db = TestDbContextFactory.CreateDbContext();
            await db.Database.ExecuteSqlRawAsync(
                TestSchema.In($"DROP TRIGGER IF EXISTS test_skip_inline_delete ON {Tables.State}; DROP FUNCTION IF EXISTS outbox.test_skip_inline_delete()"));
        }
        Assert.Equal((2, 2, 0), await CountRowsAsync());
        await using (var again = await store.ReadBatchAsync(2)) Assert.Equal(2, (await again.SaveAsync(ids, default)).Completed);
        Assert.Equal((1, 1, 1), await CountRowsAsync());
    }

    /// <summary>The ownership check: the walk in batch order passes the dispatcher's order, and any other order, a duplicate or
    /// a foreign id goes on to the sorted check, which passes or throws as it did alone.</summary>
    [Fact]
    public async Task Save_ChecksOwnership_InBatchOrderOrNot_AndRejectsDuplicatesAndForeignIds()
    {
        await SeedAsync(6);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source);
        var later = TimeSpan.FromMinutes(1);

        async Task<string> RejectedAsync(Func<Guid[], (Guid[] Confirmed, OutboxRetry[] Failures)> outcomes)
        {
            await using var batch = await store.ReadBatchAsync(6);
            var (confirmed, failures) = outcomes([.. batch.Messages.Select(m => m.Id)]);
            return (await Assert.ThrowsAsync<InvalidOperationException>(async () => await batch.SaveAsync(confirmed, failures))).Message;
        }

        const string Duplicate = "An outbox message has more than one outcome.";
        const string Foreign = "An outbox outcome does not belong to this batch.";
        Assert.Equal(Duplicate, await RejectedAsync(ids => ([ids[0], ids[0], ids[1]], [])));
        Assert.Equal(Duplicate, await RejectedAsync(ids => ([ids[0], ids[1]], [new(ids[1], 0, "x", later)])));
        Assert.Equal(Foreign, await RejectedAsync(ids => ([ids[0], ids[1], Guid.CreateVersion7()], [])));
        Assert.Equal(Foreign, await RejectedAsync(ids => ([ids[0]], [new(ids[2], 0, "x", later), new(Guid.CreateVersion7(), 0, "x", later)])));
        // Shuffled but owned: the walk gives up and the sorted check passes.
        await using (var batch = await store.ReadBatchAsync(6))
        {
            var ids = batch.Messages.Select(m => m.Id).ToArray();
            Assert.Equal(new OutboxSavedOutcomes(2, 1, 3),
                await batch.SaveAsync(new[] { ids[4], ids[1] }, new OutboxRetry[] { new(ids[3], 0, "x", later) }));
        }
        // In batch order, as the dispatcher sends them: the three rows left.
        await using (var batch = await store.ReadBatchAsync(6))
        {
            var ids = batch.Messages.Select(m => m.Id).ToArray();
            Assert.Equal(3, ids.Length);
            Assert.Equal(new OutboxSavedOutcomes(2, 1, 0),
                await batch.SaveAsync(new[] { ids[0], ids[2] }, new OutboxRetry[] { new(ids[1], 0, "x", later) }));
        }
    }

    public static TheoryData<string> UnstorableErrors => new()
    {
        new string('x', 3999) + "\U0001F600 split by truncation",
        "broker said \0 nul",
    };

    [Theory]
    [MemberData(nameof(UnstorableErrors))]
    public async Task Retry_ErrorPostgresCannotStoreAsIs_StillRecordsTheFailure(string error)
    {
        var ids = await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source);
        await using (var batch = await store.ReadBatchAsync(1))
            Assert.Equal(1, (await batch.SaveAsync(default, new OutboxRetry[] { new(ids[0], 0, error, TimeSpan.FromMinutes(2)) })).Retried);
        await using var db = TestDbContextFactory.CreateDbContext();
        var row = await db.OutboxMessages.SingleAsync();
        Assert.Equal(1, row.RetryCount);
        Assert.False(string.IsNullOrEmpty(row.Error));
    }

    [Fact]
    public async Task RepeatedDisposalAndCanceledRead_LeaveOtherBatchesAndConnectionsUsable()
    {
        var ids = await SeedAsync(3, 8192);
        // Each held batch owns a connection, so two batches need two.
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=2;Timeout=2");
        using var store = CreateStore(source);
        var first = await store.ReadBatchAsync(1);
        await using var second = await store.ReadBatchAsync(1);
        await first.DisposeAsync();
        await first.DisposeAsync();
        // The abandoned batch rolled back, so its row is the oldest eligible one again.
        await using var third = await store.ReadBatchAsync(1);
        Assert.Equal(ids[0], third.Messages[0].Id);
        Assert.Equal(ids[1], second.Messages[0].Id);
        Assert.All(second.Messages[0].Content.ToArray(), b => Assert.Equal(2, b));
        Assert.All(third.Messages[0].Content.ToArray(), b => Assert.Equal(1, b));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var unused = await store.ReadBatchAsync(1, ct: canceled.Token);
        });
        Assert.Equal(1, (await second.SaveAsync(new[] { ids[1] }, default)).Completed);
    }

    [Fact]
    public async Task StaleMessageList_NeverReadsTheNextBatch()
    {
        var ids = await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source);
        var first = await store.ReadBatchAsync(1);
        var stale = first.Messages;
        Assert.Equal(ids[0], stale[0].Id);
        await first.SaveAsync(new[] { ids[0] }, default);
        await first.DisposeAsync();
        // The second batch reuses the pooled buffers the stale list once read.
        await using var second = await store.ReadBatchAsync(1);
        Assert.Equal(ids[1], second.Messages[0].Id);
        Assert.Empty(stale);
        Assert.Throws<ObjectDisposedException>(() => stale[0]);
    }

    [Fact]
    public async Task EmptyRead_ReturnsASharedEmptyBatch_AndGivesTheConnectionBack()
    {
        await SeedAsync(0);
        // One connection: a second read succeeds only if the empty read gave it back.
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1;Timeout=2");
        using var store = CreateStore(source);
        var empty = await store.ReadBatchAsync(10);
        Assert.Same(empty, await store.ReadBatchAsync(10));
        Assert.Empty(empty.Messages);
        Assert.Equal(new OutboxSavedOutcomes(0, 0, 0), await empty.SaveAsync(default, default));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await empty.SaveAsync(new[] { Guid.NewGuid() }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await empty.SaveAsync(default, new OutboxRetry[] { new(Guid.NewGuid(), 0, "error", null) }));
        await empty.DisposeAsync();
        await empty.DisposeAsync();

        var ids = await SeedAsync(1);
        await using var batch = await store.ReadBatchAsync(10);
        Assert.Equal(1, (await batch.SaveAsync(ids, default)).Completed);
    }
}

public abstract class PooledOutboxStoreContractTests(LayoutDatabases databases, OutboxStorageLayout layout)
    : OutboxStoreContractTests(databases, layout)
{
    private protected override NpgsqlOutboxStore CreateStore(NpgsqlDataSource source, OutboxCompletion completion = OutboxCompletion.MarkProcessed) =>
        new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Completion = completion, Layout = Layout };

    /// <summary>An empty read returns before its rollback; a rollback that fails must not hand a broken connection back.</summary>
    [Fact]
    public async Task FailedBackgroundRollback_OfAnEmptyRead_ClosesItsConnection_AndThrowsNothing()
    {
        await using var source = NpgsqlDataSource.Create(PoolSessions.Named(TestDbContextFactory.ConnectionString, out var pool, maxPoolSize: 4));
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = Layout };
        var connection = await source.OpenConnectionAsync();
        var transaction = await connection.BeginTransactionAsync();
        int backend;
        await using (var probe = new NpgsqlCommand("SELECT pg_backend_pid()", connection, transaction))
            backend = (int)(await probe.ExecuteScalarAsync())!;
        await using (var administrator = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString))
        {
            await using (var terminate = administrator.CreateCommand($"SELECT pg_terminate_backend({backend})"))
                await terminate.ExecuteNonQueryAsync();
            // The signal is asynchronous; the rollback must meet a backend that is already gone.
            await using var gone = administrator.CreateCommand($"SELECT count(*) FROM pg_stat_activity WHERE pid = {backend}");
            for (var waited = 0; (long)(await gone.ExecuteScalarAsync())! > 0; waited += 10)
            {
                Assert.True(waited < 10_000, "The backend was still running 10 seconds after it was terminated.");
                await Task.Delay(10);
            }
        }

        await NpgsqlOutboxReadBatch.EndInBackgroundAsync(connection, transaction, store);

        Assert.Equal(ConnectionState.Closed, connection.State);
        var (total, busy) = await PoolSessions.CountAsync(TestDbContextFactory.ConnectionString, pool);
        Assert.Equal(0, busy);
        Assert.Equal(0, total);
        var ids = await SeedAsync(1);
        await using var batch = await store.ReadBatchAsync(1);
        Assert.Equal(1, (await batch.SaveAsync(ids, default)).Completed);
    }

    /// <summary>
    /// The pooled save moves to whichever connection its batch gets. Its positional batch commands make a move a prepared
    /// statement lookup; the named multi-statement command before them rewrote its SQL into new strings on every move.
    /// </summary>
    [Fact]
    public async Task SaveMovingBetweenConnections_AllocatesNoMoreThanStayingOnOne()
    {
        await using var one = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
        await using var two = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=2");
        // Two physical connections idle in Npgsql's first-in, first-out queue: each batch takes the one the last did not use.
        await using (await two.OpenConnectionAsync())
        await using (await two.OpenConnectionAsync()) { }
        using var staying = CreateStore(one);
        using var moving = CreateStore(two);
        const int Batches = 40;
        var ids = new Guid[1];

        async Task<double> RoundAsync(NpgsqlOutboxStore store, bool alternates)
        {
            await SeedAsync(Batches);
            var last = 0;
            var before = GC.GetTotalAllocatedBytes(precise: true);
            for (var b = 0; b < Batches; b++)
            {
                await using var batch = await store.ReadBatchAsync(1);
                var pid = ((NpgsqlOutboxReadBatch)batch).Connection.ProcessID;
                if (b > 0 && alternates != (pid != last)) Assert.Fail($"Batch {b} ran on backend {pid} after {last}.");
                last = pid;
                ids[0] = batch.Messages[0].Id;
                await batch.SaveAsync(ids, default);
            }
            return (GC.GetTotalAllocatedBytes(precise: true) - before) / (double)Batches;
        }

        // A round can be far too high (the counter is process-wide, so work that other tests left behind adds to it) or far too
        // low (several rounds in a row, when the JIT replaces the hot methods), so no lowest round can be trusted. The two
        // rounds of a pair run next to each other, and the median holds until half of the twenty pairs are disturbed.
        var (stays, moves) = (new List<double>(), new List<double>());
        for (var round = 0; round < 21; round++)
        {
            var stay = await RoundAsync(staying, alternates: false);
            var move = await RoundAsync(moving, alternates: true);
            if (round == 0) continue; // it prepares both connections and warms the JIT
            stays.Add(stay);
            moves.Add(move);
        }
        var differences = moves.Zip(stays, (move, stay) => move - stay).Order().ToArray();
        var difference = (differences[9] + differences[10]) / 2;
        // The rewrite this guards against cost about 575 B per moved save.
        Assert.True(difference < 200, $"Per batch, the median of moving minus staying: {difference:F0} B; "
            + $"staying {string.Join(", ", stays.Select(d => d.ToString("F0")))}; moving {string.Join(", ", moves.Select(d => d.ToString("F0")))}.");
    }
}

[Collection(Name)]
public sealed class SingleTablePooledOutboxStoreContractTests(LayoutDatabases databases)
    : PooledOutboxStoreContractTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "PooledOutboxStoreContract";
}

[Collection(SingleTablePooledOutboxStoreContractTests.Name)]
public sealed class SplitPooledOutboxStoreContractTests(LayoutDatabases databases)
    : PooledOutboxStoreContractTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTablePooledOutboxStoreContractTests.Name)]
public sealed class PooledOutboxStoreContractCollection : ICollectionFixture<LayoutDatabases>;

/// <summary>The EF registration path: lanes opened from clones of a DbContext's connection.</summary>
public abstract class LaneFromDbContextOutboxStoreContractTests(LayoutDatabases databases, OutboxStorageLayout layout)
    : OutboxStoreContractTests(databases, layout)
{
    private protected override NpgsqlOutboxStore CreateStore(NpgsqlDataSource source, OutboxCompletion completion = OutboxCompletion.MarkProcessed) =>
        new NpgsqlLaneOutboxStore(EFCoreOutboxStores.ConnectionTemplate(TestDbContextFactory.CreateDbContext), lanes: 2) { Schema = TestSchema.Current, Completion = completion, Layout = Layout };
}

[Collection(Name)]
public sealed class SingleTableLaneFromDbContextOutboxStoreContractTests(LayoutDatabases databases)
    : LaneFromDbContextOutboxStoreContractTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "LaneFromDbContextOutboxStoreContract";
}

[Collection(SingleTableLaneFromDbContextOutboxStoreContractTests.Name)]
public sealed class SplitLaneFromDbContextOutboxStoreContractTests(LayoutDatabases databases)
    : LaneFromDbContextOutboxStoreContractTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTableLaneFromDbContextOutboxStoreContractTests.Name)]
public sealed class LaneFromDbContextOutboxStoreContractCollection : ICollectionFixture<LayoutDatabases>;

[Collection(Name)]
public sealed class SingleTableLaneOutboxStoreContractTests(LayoutDatabases databases)
    : LaneOutboxStoreContractTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "LaneOutboxStoreContract";
}

[Collection(SingleTableLaneOutboxStoreContractTests.Name)]
public sealed class SplitLaneOutboxStoreContractTests(LayoutDatabases databases)
    : LaneOutboxStoreContractTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTableLaneOutboxStoreContractTests.Name)]
public sealed class LaneOutboxStoreContractCollection : ICollectionFixture<LayoutDatabases>;

public abstract class LaneOutboxStoreContractTests(LayoutDatabases databases, OutboxStorageLayout layout)
    : OutboxStoreContractTests(databases, layout)
{
    private protected override NpgsqlOutboxStore CreateStore(NpgsqlDataSource source, OutboxCompletion completion = OutboxCompletion.MarkProcessed) =>
        new NpgsqlLaneOutboxStore(source, lanes: 2) { Schema = TestSchema.Current, Completion = completion, Layout = Layout };

    private static NpgsqlConnection Connection(IOutboxReadBatch batch) => ((NpgsqlOutboxReadBatch)batch).Connection;
    private static int Pid(IOutboxReadBatch batch) => Connection(batch).ProcessID;

    private static async Task<long> PreparedCountAsync(IOutboxReadBatch batch)
    {
        await using var count = new NpgsqlCommand("SELECT count(*) FROM pg_prepared_statements", Connection(batch));
        return (long)(await count.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task Lane_IsReusedAcrossBatches_AndPreparesOnlyOnce()
    {
        await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source);
        NpgsqlConnection first;
        long prepared;
        await using (var batch = await store.ReadBatchAsync(1))
        {
            first = Connection(batch);
            await batch.SaveAsync(new[] { batch.Messages[0].Id }, default);
            prepared = await PreparedCountAsync(batch);
        }
        // The pool would hand back the same backend too, but a new connection object: only a held lane is the same one.
        await using var next = await store.ReadBatchAsync(1);
        Assert.Same(first, Connection(next));
        await next.SaveAsync(new[] { next.Messages[0].Id }, default);
        Assert.Equal(prepared, await PreparedCountAsync(next));
    }

    [Fact]
    public async Task EmptyRead_KeepsTheLane()
    {
        var ids = await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source);
        NpgsqlConnection first;
        await using (var batch = await store.ReadBatchAsync(1))
        {
            first = Connection(batch);
            await batch.SaveAsync(ids, default);
        }
        await using (await store.ReadBatchAsync(1)) { }
        var more = await SeedAsync(1);
        await using var next = await store.ReadBatchAsync(1);
        Assert.Same(first, Connection(next));
        Assert.Equal(more[0], next.Messages[0].Id);
    }

    [Fact]
    public async Task KilledLaneConnection_IsDropped_AndTheNextBatchSucceeds()
    {
        var ids = await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = CreateStore(source);
        int killed;
        await using (var batch = await store.ReadBatchAsync(1)) killed = Pid(batch);
        // The lane is idle now; its backend dies under it.
        await using (var admin = await source.OpenConnectionAsync())
        await using (var kill = new NpgsqlCommand($"SELECT pg_terminate_backend({killed}, 5000)", admin))
            await kill.ExecuteNonQueryAsync();
        // Npgsql notices the dead socket on the first use, so the first read after the kill fails; it must drop the lane.
        await Assert.ThrowsAnyAsync<NpgsqlException>(async () => { await using var stale = await store.ReadBatchAsync(1); });
        await using var next = await store.ReadBatchAsync(1);
        Assert.NotEqual(killed, Pid(next));
        Assert.Equal(1, (await next.SaveAsync(ids, default)).Completed);
    }

    [Fact]
    public async Task BrokenLane_DropsEveryIdleLane_SoOnlyOneBatchFails()
    {
        var ids = await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Application Name=lane-broken");
        using var store = CreateStore(source);
        // Two lanes idle at once, as after two concurrent batches.
        var first = await store.ReadBatchAsync(1);
        var second = await store.ReadBatchAsync(1);
        await first.DisposeAsync();
        await second.DisposeAsync();
        // A restart in miniature: every lane's backend dies while idle.
        await using (var admin = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString))
        await using (var kill = admin.CreateCommand("SELECT pg_terminate_backend(pid, 5000) FROM pg_stat_activity WHERE application_name = 'lane-broken'"))
            await kill.ExecuteNonQueryAsync();
        await Assert.ThrowsAnyAsync<NpgsqlException>(async () => { await using var stale = await store.ReadBatchAsync(1); });
        // The other dead lane was dropped with the broken one, and not left in the pool; the next batch must not fail on it.
        await using var next = await store.ReadBatchAsync(1);
        Assert.Equal(1, (await next.SaveAsync(ids, default)).Completed);
    }

    [Fact]
    public async Task IdleLanes_AreCappedAtTheLaneCount()
    {
        await SeedAsync(4);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Application Name=lane-cap");
        using var store = CreateStore(source);
        // Four batches at once need four lanes; only two (the lane count) stay open once they end.
        var batches = new List<IOutboxReadBatch>();
        for (var i = 0; i < 4; i++) batches.Add(await store.ReadBatchAsync(1));
        foreach (var batch in batches) await batch.DisposeAsync();
        // Dropped lanes go back to the data source's pool; Clear() closes those, leaving only the held lanes.
        source.Clear();
        await using var admin = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var count = admin.CreateCommand("SELECT count(*) FROM pg_stat_activity WHERE application_name = 'lane-cap'");
        // A closed session leaves pg_stat_activity a moment after the client lets go of it.
        var open = 0L;
        for (var attempt = 0; attempt < 50 && (open = (long)(await count.ExecuteScalarAsync())!) != 2; attempt++) await Task.Delay(100);
        Assert.Equal(2L, open);
    }
}
