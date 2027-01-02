using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Messaging;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="IHandleInTransaction{T}"/> without a broker: each case ends with the settlement and with what is committed, where the row of the
/// handler, the marker and the event are there together or not at all.
/// </summary>
public sealed partial class TransactionHandlerTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    public sealed record Job(int Number);

    public sealed record JobDone(Guid Message);

    private const int ConsumerId = 7_912;
    private const int JobDoneTypeId = 9877;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private readonly ConcurrentQueue<int> _calls = new();

    public async Task InitializeAsync()
    {
        MessageTypeHelper.Add(JobDoneTypeId, typeof(JobDone));
        await ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS tx_effects (message_id uuid NOT NULL, number int NOT NULL CHECK (number >= 0));
            CREATE TABLE IF NOT EXISTS tx_deferred (number int UNIQUE DEFERRABLE INITIALLY DEFERRED);
            CREATE TABLE IF NOT EXISTS tx_counters (id uuid PRIMARY KEY, value int NOT NULL);
            TRUNCATE tx_deferred;
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>What a healthy message does: one row and one event.</summary>
    private static async ValueTask WriteAsync(Job job, TransactionContext context, CancellationToken ct = default)
    {
        await SqlAsync(context, $"INSERT INTO tx_effects VALUES ('{context.MessageId}', {job.Number})", ct);
        context.Publish(new JobDone(context.MessageId));
    }

    private static async Task<object?> SqlAsync(TransactionContext context, string sql, CancellationToken ct = default)
    {
        await using var command = new NpgsqlCommand(sql, context.Connection, context.Transaction);
        return await command.ExecuteScalarAsync(ct);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task RowMarkerAndEvent_AreCommittedTogether_AndARepeatedDeliveryRunsNothing(int maxAutoPrepare)
    {
        await using var source = Source(maxAutoPrepare);
        using var processor = Processor(source, WriteAsync);
        for (var round = 0; round < 4; round++)
        {
            var group = Group(2, round * 2);
            await processor.ProcessAsync(group, default);
            AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge);
            await processor.ProcessAsync(group, default);
            Assert.All(group, delivery => Assert.Equal((Settlement.Acknowledge, true), (delivery.Settlement, delivery.Duplicate)));
            await AssertStoredAsync(group, 1);
        }
        Assert.Equal(Enumerable.Range(0, 8), _calls);
    }

    // A migration while the host runs: the server refuses the old plan once for each connection, and the message is not to blame.
    [Fact]
    public async Task TableThatGetsAColumnBetweenTwoMessages_CostsNoAttempt()
    {
        await ExecuteAsync("DROP TABLE IF EXISTS tx_shape; CREATE TABLE tx_shape (a int)");
        await using var source = Source(maxAutoPrepare: 20);
        using var processor = Processor(source, async (job, context, ct) =>
        {
            await SqlAsync(context, "SELECT * FROM tx_shape", ct);
            await WriteAsync(job, context, ct);
        });
        var group = Group(3);
        await processor.ProcessAsync(group, default);
        await ExecuteAsync("ALTER TABLE tx_shape ADD COLUMN b int");
        group = Group(1);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge);
        await AssertStoredAsync(group, 1);
    }

    [Fact]
    public async Task HandlerWithoutAnEvent_CommitsItsRow()
    {
        await using var source = Source();
        using var processor = Processor(source, async (job, context, ct) => await SqlAsync(context, $"INSERT INTO tx_effects VALUES ('{context.MessageId}', 1)", ct));
        var group = Group(1);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge);
        Assert.Equal((1, 1, 0), await StoredAsync(group[0]));
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("statement")]
    [InlineData("caught statement")]
    [InlineData("caught statement without an event")]
    [InlineData("at the commit")]
    [InlineData("open reader")]
    [InlineData("event")]
    public async Task HandlerThatFails_IsRejected_AndNothingOfItStays(string how)
    {
        await ExecuteAsync("INSERT INTO tx_deferred VALUES (1)");
        await using var source = Source();
        using var processor = Processor(source, async (job, context, ct) =>
        {
            if (how != "caught statement without an event") await WriteAsync(job, context, ct);
            if (job.Number != 0) return;
            switch (how)
            {
                case "throws": throw new InvalidOperationException("Not today.");
                case "statement": await SqlAsync(context, $"INSERT INTO tx_effects VALUES ('{context.MessageId}', -1)", ct); break;
                case "at the commit": await SqlAsync(context, "INSERT INTO tx_deferred VALUES (1)", ct); break;
                case "open reader": await new NpgsqlCommand("SELECT generate_series(1, 100000)", context.Connection, context.Transaction).ExecuteReaderAsync(ct); break;
                case "event":
                    var used = OutboxMessageIds.New();
                    context.Publish(new JobDone(context.MessageId), new() { EventId = used });
                    context.Publish(new JobDone(context.MessageId), new() { EventId = used });
                    break;
                default:
                    try { await SqlAsync(context, "SELECT 1 / 0", ct); }
                    catch (PostgresException) { /* The transaction is aborted now. */ }
                    break;
            }
        });
        var group = Group(1);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Reject);
        await AssertStoredAsync(group, 0);

        // The worker and its connection are healthy.
        group = Group(1, 5);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge);
    }

    [Fact]
    public async Task ErrorBehindASavepoint_DoesNotFailTheMessage()
    {
        await using var source = Source();
        using var processor = Processor(source, async (job, context, ct) =>
        {
            await context.Transaction.SaveAsync("before", ct);
            try { await SqlAsync(context, "SELECT 1 / 0", ct); }
            catch (PostgresException) { await context.Transaction.RollbackAsync("before", ct); }
            await WriteAsync(job, context, ct);
        });
        var group = Group(1);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge);
        await AssertStoredAsync(group, 1);
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("COMMIT")]
    [InlineData("commit and throw")]
    [InlineData("roll back")]
    [InlineData("dispose")]
    [InlineData("close")]
    public async Task HandlerThatEndsTheTransaction_MakesADeadLetter_AndIsNeverAcknowledgedInSilence(string how)
    {
        await using var source = Source();
        using var processor = Processor(source, async (job, context, ct) =>
        {
            await WriteAsync(job, context, ct);
            if (how == "COMMIT") await SqlAsync(context, "COMMIT", ct);
            else if (how == "roll back") await context.Transaction.RollbackAsync(ct);
            else if (how == "dispose") await context.Transaction.DisposeAsync();
            else if (how == "close") await context.Connection.CloseAsync();
            else await context.Transaction.CommitAsync(ct);
            if (how == "commit and throw") throw new InvalidOperationException("Too late.");
        });
        var group = Group(1);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.DeadLetter);
        Assert.Equal(0, (await StoredAsync(group[0])).Events);
    }

    [Fact]
    public async Task UnreadableBody_IsADeadLetter_UnlessItsMessageIsDone()
    {
        await using var source = Source();
        using var processor = Processor(source, WriteAsync);
        var group = Group(2);
        await processor.ProcessAsync(group[..1], default);
        foreach (var delivery in group) delivery.Body = "{"u8.ToArray();
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge, Settlement.DeadLetter);
    }

    // Without the lock or the level, one of the two increments would be lost.
    [Theory]
    [InlineData(IsolationLevel.ReadCommitted, " FOR UPDATE")]
    [InlineData(IsolationLevel.RepeatableRead, "")]
    [InlineData(IsolationLevel.Serializable, "")]
    public async Task TwoHandlersOfOneRow_LoseNoUpdate_AndNoAttemptCounts(IsolationLevel level, string locking)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync($"INSERT INTO tx_counters VALUES ('{id}', 0)");
        await using var source = Source();
        using var bothRead = new CountdownEvent(2);
        var levels = new ConcurrentBag<string>();
        Func<Job, TransactionContext, CancellationToken, ValueTask> handle = async (job, context, ct) =>
        {
            levels.Add((string)(await SqlAsync(context, "SHOW transaction_isolation", ct))!);
            var value = (int)(await SqlAsync(context, $"SELECT value FROM tx_counters WHERE id = '{id}'{locking}", ct))!;
            if (locking.Length == 0 && bothRead.CurrentCount > 0)
            {
                bothRead.Signal();
                await Task.Run(() => bothRead.Wait(Patience, ct), ct);
            }
            await SqlAsync(context, $"UPDATE tx_counters SET value = {value + 1} WHERE id = '{id}'", ct);
            context.Publish(new JobDone(context.MessageId));
        };
        using var one = Processor(source, handle, level: level);
        using var other = Processor(source, handle, level: level);
        var (first, second) = (Group(1), Group(1, 1));
        await Task.WhenAll(one.ProcessAsync(first, default).AsTask(), other.ProcessAsync(second, default).AsTask()).WaitAsync(Patience);

        AssertSettled([.. first, .. second], Settlement.Acknowledge, Settlement.Acknowledge);
        Assert.Equal(2, await ScalarAsync($"SELECT value FROM tx_counters WHERE id = '{id}'"));
        Assert.Equal(locking.Length > 0 ? 2 : 3, _calls.Count);
        Assert.All(levels, seen => Assert.Equal(level.ToString().ToUpperInvariant(), seen.Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant()));
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public async Task Deadlock_IsRepeatedThreeTimes_InANewTransaction_AndNeverCounted(int times, bool wrapped)
    {
        await using var source = Source();
        var transactions = new ConcurrentBag<string>();
        using var processor = Processor(source, async (job, context, ct) =>
        {
            transactions.Add((string)(await SqlAsync(context, "SELECT pg_current_xact_id()::text", ct))!);
            await WriteAsync(job, context, ct);
            if (_calls.Count > times) return;
            try { await SqlAsync(context, "DO $$ BEGIN RAISE EXCEPTION 'met' USING ERRCODE = '40P01'; END $$", ct); }
            // As EF Core does.
            catch (PostgresException e) when (wrapped) { throw new InvalidOperationException("Not saved.", e); }
        });
        var group = Group(1);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, times == 3 ? Settlement.Acknowledge : Settlement.Return);
        await AssertStoredAsync(group, times == 3 ? 1 : 0);
        Assert.Equal(4, _calls.Count);
        Assert.Equal(4, transactions.Distinct().Count());
    }

    [Fact]
    public async Task TwoDeliveriesAtOnce_RunTheHandlerOnce_AndTheOtherWaitsForItsMarker()
    {
        await using var source = Source();
        var (entered, release) = (Signal(), Signal());
        Func<Job, TransactionContext, CancellationToken, ValueTask> handle = async (job, context, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            await WriteAsync(job, context, ct);
        };
        using var one = Processor(source, handle);
        using var other = Processor(source, handle);
        var first = Group(1);
        List<Delivery> copy = [new() { MessageId = first[0].MessageId, Route = first[0].Route, Body = first[0].Body }];
        var running = one.ProcessAsync(first, default).AsTask();
        await entered.Task.WaitAsync(Patience);
        var waiting = other.ProcessAsync(copy, default).AsTask();
        await Task.Delay(200);
        Assert.False(waiting.IsCompleted);
        release.SetResult();
        await Task.WhenAll(running, waiting).WaitAsync(Patience);
        AssertSettled(first, Settlement.Acknowledge);
        Assert.Equal((Settlement.Acknowledge, true), (copy[0].Settlement, copy[0].Duplicate));
        Assert.Single(_calls);
        await AssertStoredAsync(first, 1);
    }

    // PostgreSQL ends the transaction, because the handler never does. Until then a repeated delivery goes back uncounted.
    [Fact]
    public async Task HandlerThatIsLeftBehind_CountsItsMessage_AndItsTransactionEndsOnTheServer()
    {
        await using var source = Source();
        var (entered, release) = (Signal(), Signal());
        var limits = new GroupLimits { HandlerTimeout = TimeSpan.FromMilliseconds(500), HandlerAbort = TimeSpan.FromMilliseconds(500), MarkerWait = TimeSpan.FromMilliseconds(50) };
        var lost = Processor(source, async (job, context, _) =>
        {
            await WriteAsync(job, context, CancellationToken.None);
            entered.TrySetResult();
            if (_calls.Count == 1) await release.Task;
        }, limits);
        var group = Group(1);
        var running = lost.ProcessAsync(group, default).AsTask();
        await lost.LeftBehind.WaitAsync(Patience);
        using var next = Processor(source, WriteAsync, limits);
        await next.SettleLeftBehindAsync(lost, group, default);
        AssertSettled(group, Settlement.Reject);

        List<Delivery> again = [new() { MessageId = group[0].MessageId, Route = _route, Body = group[0].Body }];
        for (var wait = 0; again[0].Settlement != Settlement.Acknowledge; wait++)
        {
            Assert.True(wait < 100, "The marker stays locked.");
            await next.ProcessAsync(again, default);
            Assert.Contains(again[0].Settlement, new[] { Settlement.Return, Settlement.Acknowledge });
        }
        Assert.False(again[0].Duplicate);
        release.SetResult();
        Assert.False(await running.WaitAsync(Patience));
        await AssertStoredAsync(again, 1);
        lost.Dispose();
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("returns")]
    public async Task HandlerOverItsTime_IsCanceled_AndCounts_AndNothingOfItStays(string end)
    {
        await using var source = Source();
        using var processor = Processor(source, async (job, context, ct) =>
        {
            await WriteAsync(job, context, ct);
            if (end == "throws") await SqlAsync(context, "SELECT pg_sleep(30)", ct);
            // Stops in the middle, and the transaction could be committed.
            else await Task.Delay(Patience, ct).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }, new() { HandlerTimeout = TimeSpan.FromMilliseconds(300) });
        var group = Group(1);
        await processor.ProcessAsync(group, default).AsTask().WaitAsync(Patience);
        AssertSettled(group, Settlement.Reject);
        await AssertStoredAsync(group, 0);
    }

    [Fact]
    public async Task StopThatNoLongerWaits_ReturnsTheMessage()
    {
        await using var source = Source();
        using var stop = new CancellationTokenSource();
        using var processor = Processor(source, async (job, context, ct) =>
        {
            await WriteAsync(job, context, ct);
            await stop.CancelAsync();
            await Task.Delay(Patience, ct);
        });
        var group = Group(1);
        await processor.ProcessAsync(group, stop.Token);
        AssertSettled(group, Settlement.Return);
        await AssertStoredAsync(group, 0);
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("handler")]
    [InlineData("handler that catches it")]
    public async Task DatabaseAway_ReturnsTheMessage(string when)
    {
        await using var proxy = Proxy();
        if (when != "connect") proxy.RefuseNewConnections(TimeSpan.Zero);
        else proxy.RefuseNewConnections(TimeSpan.FromMinutes(1));
        await using var source = Source(port: proxy.Port);
        var cut = when != "connect";
        using var processor = Processor(source, async (job, context, ct) =>
        {
            await WriteAsync(job, context, ct);
            if (!cut) return;
            proxy.Cut();
            try { await SqlAsync(context, "SELECT 1", ct); }
            catch (NpgsqlException) when (when == "handler that catches it") { /* And returns. */ }
        }, new() { Outage = TimeSpan.Zero });
        var group = Group(1);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Return);
        await AssertStoredAsync(group, 0);

        cut = false;
        proxy.RefuseNewConnections(TimeSpan.Zero);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge);
        await AssertStoredAsync(group, 1);
    }

    // The commit is seen from another connection while its answer is held back.
    [Fact]
    public async Task AnswerOfTheCommitLost_ReturnsTheMessage_AndTheNextDeliveryFindsTheMarker()
    {
        await using var proxy = Proxy();
        proxy.RefuseNewConnections(TimeSpan.Zero);
        await using var source = Source(port: proxy.Port);
        var hold = false;
        // The deferred trigger runs at the COMMIT, after the last answer that must get through.
        await ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS tx_slow (id int);
            CREATE OR REPLACE FUNCTION tx_wait() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_sleep(1); RETURN NULL; END $$;
            DROP TRIGGER IF EXISTS tx_wait ON tx_slow;
            CREATE CONSTRAINT TRIGGER tx_wait AFTER INSERT ON tx_slow DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION tx_wait();
            """);
        using var processor = Processor(source, async (job, context, ct) =>
        {
            await WriteAsync(job, context, ct);
            if (hold) await SqlAsync(context, "INSERT INTO tx_slow VALUES (1)", ct);
        }, new() { Outage = TimeSpan.Zero });
        await processor.ProcessAsync(Group(1), default);
        var group = Group(1, 1);
        hold = true;
        var processing = processor.ProcessAsync(group, default).AsTask();
        await WaitAsync(async () => await ScalarAsync("SELECT count(*)::int FROM pg_stat_activity WHERE wait_event = 'PgSleep' AND query = 'COMMIT'") > 0);
        proxy.HoldAnswers();
        await WaitAsync(async () => (await StoredAsync(group[0])).Markers == 1);
        Assert.False(processing.IsCompleted);
        proxy.Cut();
        proxy.ReleaseAnswers();
        await processing.WaitAsync(Patience);
        AssertSettled(group, Settlement.Return);

        proxy.RefuseNewConnections(TimeSpan.Zero);
        await processor.ProcessAsync(group, default);
        Assert.Equal((Settlement.Acknowledge, true), (group[0].Settlement, group[0].Duplicate));
        Assert.Equal(2, _calls.Count);
        await AssertStoredAsync(group, 1);
    }

    [Theory]
    [InlineData("inbox")]
    [InlineData("outbox")]
    public async Task TableThatCannotBeWritten_ReturnsTheMessage_AndNothingIsLostOnceItCan(string table)
    {
        var role = "tx_consumer_" + Guid.NewGuid().ToString("N");
        var schema = TestSchema.Current;
        var missing = table == "inbox" ? TestSchema.In("outbox.inbox_messages") : TestLayout.Tables.FirstInsert;
        await ExecuteAsync($"""
            CREATE ROLE {role} LOGIN PASSWORD 'consumer';
            GRANT USAGE ON SCHEMA {schema}, public TO {role};
            GRANT SELECT, INSERT ON ALL TABLES IN SCHEMA {schema}, public TO {role};
            REVOKE INSERT ON {missing} FROM {role};
            """);
        await using (var source = Source(user: role))
        {
            using var processor = Processor(source, WriteAsync, new() { Outage = TimeSpan.FromMilliseconds(1) });
            var group = Group(1);
            for (var delivery = 0; delivery < 6; delivery++)
            {
                await processor.ProcessAsync(group, default);
                AssertSettled(group, Settlement.Return);
            }
            await AssertStoredAsync(group, 0);
            await ExecuteAsync($"GRANT INSERT ON {missing} TO {role}");
            await processor.ProcessAsync(group, default);
            AssertSettled(group, Settlement.Acknowledge);
            await AssertStoredAsync(group, 1);
        }
        await ExecuteAsync($"DROP OWNED BY {role}; DROP ROLE {role};");
    }

    [Fact]
    public async Task ScheduledMessage_IsStoredAndCancelledWithTheMessage()
    {
        await using var source = Source();
        var due = DateTimeOffset.UtcNow.AddDays(1);
        var (scheduled, correlation, answers) = (Guid.Empty, Guid.NewGuid(), new List<bool>());
        using var processor = Processor(source, async (job, context, ct) =>
        {
            await WriteAsync(job, context, ct);
            if (job.Number < 2) scheduled = await context.ScheduleAsync(new JobDone(context.MessageId), due, ct: ct);
            else answers.AddRange([await context.CancelScheduledAsync(scheduled, ct), await context.CancelScheduledAsync(scheduled, ct)]);
            if (job.Number is 0 or 2) throw new InvalidOperationException("After the statement.");
        });
        var group = Group(4);
        foreach (var delivery in group) delivery.CorrelationId = correlation;
        int[] left = [0, 1, 1, 0];
        for (var i = 0; i < group.Count; i++)
        {
            await processor.ProcessAsync([group[i]], default);
            Assert.Equal(i is 0 or 2 ? Settlement.Reject : Settlement.Acknowledge, group[i].Settlement);
            Assert.Equal(left[i], await ScalarAsync(TestSchema.In(
                $"SELECT count(*)::int FROM outbox.scheduled_messages WHERE id = '{scheduled}' AND correlation_id = '{correlation}'")));
        }
        Assert.Equal([true, false, true, false], answers);
    }

    [Theory]
    [InlineData("INSERT", false)]
    [InlineData("DELETE", false)]
    [InlineData("INSERT", true)]
    public async Task ScheduleTableThatCannotBeWritten_ReturnsTheMessage_ButAnErrorOfTheHandlerCounts(string right, bool caught)
    {
        var role = "tx_consumer_" + Guid.NewGuid().ToString("N");
        var (schema, table) = (TestSchema.Current, TestSchema.In("outbox.scheduled_messages"));
        await ExecuteAsync($"""
            CREATE ROLE {role} LOGIN PASSWORD 'consumer';
            GRANT USAGE ON SCHEMA {schema}, public TO {role};
            GRANT SELECT, INSERT, DELETE ON ALL TABLES IN SCHEMA {schema}, public TO {role};
            REVOKE {right} ON {table} FROM {role};
            """);
        await using (var source = Source(user: role))
        {
            using var processor = Processor(source, async (job, context, ct) =>
            {
                await WriteAsync(job, context, ct);
                if (job.Number == 1) await SqlAsync(context, "SELECT * FROM tx_missing", ct);
                try { await context.CancelScheduledAsync(await context.ScheduleAsync(new JobDone(context.MessageId), DateTimeOffset.MaxValue, ct: ct), ct); }
                catch (PostgresException) when (caught) { }
            }, new() { Outage = TimeSpan.FromMilliseconds(1) });
            var group = Group(1);
            for (var delivery = 0; delivery < 6; delivery++)
            {
                await processor.ProcessAsync(group, default);
                AssertSettled(group, Settlement.Return);
            }
            await AssertStoredAsync(group, 0);
            // The same kind of error, from a statement of the handler, also right after one of ours.
            var wrong = Group(1, 1);
            await processor.ProcessAsync(wrong, default);
            AssertSettled(wrong, Settlement.Reject);

            if (right == "INSERT" && caught)
            {
                PostgresException? schedulingFailure = null;
                bool? cancelled = null;
                using var recovered = Processor(source, async (job, context, ct) =>
                {
                    await WriteAsync(job, context, ct);
                    await context.Transaction.SaveAsync("before_schedule", ct);
                    try { await context.ScheduleAsync(new JobDone(context.MessageId), DateTimeOffset.MaxValue, ct: ct); }
                    catch (PostgresException error)
                    {
                        schedulingFailure = error;
                        await context.Transaction.RollbackAsync("before_schedule", ct);
                    }
                    cancelled = await context.CancelScheduledAsync(Guid.NewGuid(), ct);
                    try { await SqlAsync(context, "SELECT 1 / 0", ct); }
                    catch (PostgresException) { }
                }, new() { Outage = TimeSpan.FromMilliseconds(1) });
                var recoveredGroup = Group(1);
                await recovered.ProcessAsync(recoveredGroup, default);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, schedulingFailure?.SqlState);
                Assert.False(cancelled);
                AssertSettled(recoveredGroup, Settlement.Reject);
                await AssertStoredAsync(recoveredGroup, 0);
            }

            await ExecuteAsync($"GRANT {right} ON {table} TO {role}");
            await processor.ProcessAsync(group, default);
            AssertSettled(group, Settlement.Acknowledge);
            await AssertStoredAsync(group, 1);
        }
        await ExecuteAsync($"DROP OWNED BY {role}; DROP ROLE {role};");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduleAfterAnSqlErrorThatTheHandlerCaught_IsAFailureOfTheMessage(bool cancel)
    {
        await using var source = Source();
        using var processor = Processor(source, async (_, context, ct) =>
        {
            try { await SqlAsync(context, "SELECT 1 / 0", ct); }
            catch (PostgresException) { }
            if (cancel) await context.CancelScheduledAsync(Guid.NewGuid(), ct);
            else await context.ScheduleAsync(new JobDone(context.MessageId), DateTimeOffset.MaxValue, ct: ct);
        }, new() { Outage = TimeSpan.FromMilliseconds(1) });
        var group = Group(1);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Reject);
    }

    [Fact]
    public async Task ContextUsedAfterItsHandler_Throws()
    {
        await using var source = Source();
        TransactionContext? kept = null;
        using var processor = Processor(source, (job, context, ct) =>
        {
            kept = context;
            return WriteAsync(job, context, ct);
        });
        await processor.ProcessAsync(Group(1), default);
        Assert.Throws<InvalidOperationException>(() => kept!.Connection);
        Assert.Throws<InvalidOperationException>(() => kept!.Transaction);
        Assert.Throws<InvalidOperationException>(() => kept!.MessageId);
        Assert.Throws<InvalidOperationException>(() => kept!.Publish(new JobDone(Guid.NewGuid())));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await kept!.ScheduleAsync(new JobDone(Guid.NewGuid()), DateTimeOffset.UtcNow));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await kept!.CancelScheduledAsync(Guid.NewGuid()));
    }

    // The limits of the claim are for its own transaction, and the connection goes back to the pool.
    [Fact]
    public async Task LimitsOfTheClaim_DoNotReachTheHandlerOrTheNextUser()
    {
        await using var source = Source();
        string? locks = null, idle = null;
        using var processor = Processor(source, async (job, context, ct) =>
        {
            locks = (string?)await SqlAsync(context, "SHOW lock_timeout", ct);
            idle = (string?)await SqlAsync(context, "SHOW idle_in_transaction_session_timeout", ct);
        });
        await processor.ProcessAsync(Group(1), default);
        Assert.Equal(("0", "35s"), (locks, idle));
        await using var command = source.CreateCommand("SHOW idle_in_transaction_session_timeout");
        Assert.Equal("0", await command.ExecuteScalarAsync());
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        for (var wait = 0; !await condition(); wait++)
        {
            Assert.True(wait < 800, "It did not happen in time.");
            await Task.Delay(10);
        }
    }

    private PausableTcpProxy Proxy()
    {
        var database = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString);
        return PausableTcpProxy.Start(database.Host!, database.Port);
    }

    private sealed class Handler(Func<Job, TransactionContext, CancellationToken, ValueTask> handle) : IHandleInTransaction<Job>
    {
        public ValueTask HandleAsync(Job message, TransactionContext context, CancellationToken ct) => handle(message, context, ct);
    }

    private HandlerRoute _route = null!;

    private GroupProcessor Processor(NpgsqlDataSource source, Func<Job, TransactionContext, CancellationToken, ValueTask> handle,
        GroupLimits? limits = null, IsolationLevel level = IsolationLevel.ReadCommitted, KeyWaitLog? keys = null, ILogger? logger = null, TimeProvider? time = null)
    {
        _route = new TransactionRoute<Job>(new Handler((job, context, ct) =>
        {
            _calls.Enqueue(job.Number);
            return handle(job, context, ct);
        }), (JsonTypeInfo<Job>)JsonSerializerOptions.Default.GetTypeInfo(typeof(Job)), level);
        return new(source, new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, TestLayout.Current,
            schema: TestSchema.Current), ConsumerId, limits, time ?? TimeProvider.System, logger ?? NullLogger.Instance, keyWaits: keys);
    }

    private List<Delivery> Group(int count, int first = 0) => [.. Enumerable.Range(first, count).Select(number => new Delivery
    {
        MessageId = OutboxMessageIds.New(), Route = _route, Body = JsonSerializer.SerializeToUtf8Bytes(new Job(number)),
    })];

    private static void AssertSettled(List<Delivery> group, params Settlement[] expected) =>
        Assert.Equal(expected, group.Select(delivery => delivery.Settlement));

    /// <summary>Each message has <paramref name="times"/> rows, markers and events.</summary>
    private async Task AssertStoredAsync(List<Delivery> group, int times)
    {
        foreach (var delivery in group) Assert.Equal((times, times, times), await StoredAsync(delivery));
    }

    private async Task<(int Rows, int Markers, int Events)> StoredAsync(Delivery delivery)
    {
        var id = delivery.MessageId;
        return (await ScalarAsync($"SELECT count(*)::int FROM tx_effects WHERE message_id = '{id}'"),
            await ScalarAsync(TestSchema.In($"SELECT count(*)::int FROM outbox.inbox_messages WHERE message_id = '{id}' AND consumer_id = {ConsumerId}")),
            await ScalarAsync($"SELECT count(*)::int FROM {TestLayout.Tables.FirstInsert} WHERE type_id = {JobDoneTypeId} AND convert_from(content, 'UTF8') LIKE '%{id}%'"));
    }

    private NpgsqlDataSource Source(int maxAutoPrepare = 0, int? port = null, string? user = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString)
        {
            IncludeFailedBatchedCommand = true, MaxAutoPrepare = maxAutoPrepare, AutoPrepareMinUsages = 1,
        };
        if (user is not null) (builder.Username, builder.Password) = (user, "consumer");
        if (port is { } other) (builder.Host, builder.Port) = ("127.0.0.1", other);
        return NpgsqlDataSource.Create(builder.ConnectionString);
    }

    private async Task<int> ScalarAsync(string sql)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(sql);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
