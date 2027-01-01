using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Xunit.Abstractions;
using CountingNotifier = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.CountingNotifier;
using WriterEvent = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.WriterEvent;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// Scheduled messages on a real server, in both layouts: <c>ScheduleAsync</c> and <c>CancelScheduledAsync</c> in the caller's
/// transaction, and the move into the outbox when a message is due.
/// </summary>
public sealed class ScheduledMessagesTests(LayoutDatabases databases, ITestOutputHelper output) : IClassFixture<LayoutDatabases>
{
    private const int StockTakenId = 9961;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly string Scheduled = TestSchema.In("outbox.scheduled_messages");

    static ScheduledMessagesTests()
    {
        MessageTypeHelper.Add(StockTakenId, typeof(StockTaken));
        MessageTypeHelper.Add(9962, typeof(InvoiceIssued));
        MessageTypeHelper.Add(9871, typeof(WriterEvent));
    }

    public static TheoryData<OutboxStorageLayout> Layouts() => [OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split];

    /// <summary>A clock that is wrong by a fixed time.</summary>
    private sealed class ShiftedTime(TimeSpan by) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + by;
    }

    private sealed record Sent(Guid Id, Guid WireId, int TypeId, string Content, OutboxContentFormat Format, OutboxContentEncoding Encoding,
        string TraceParent, Guid? CorrelationId, string Headers, DateTime At);

    /// <summary>Keeps what the consumer would get, in the order of the sends.</summary>
    private sealed class Capture(TimeSpan delay = default) : IOutboxPublisher
    {
        private readonly ConcurrentQueue<Sent> _sent = new();
        public int Count => _sent.Count;
        public Sent[] All => [.. _sent];

        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            _sent.Enqueue(new(message.Id, message.WireId, message.TypeId, Convert.ToHexString(message.Content.Span), message.Format, message.Encoding,
                Encoding.UTF8.GetString(message.TraceParent.Span), message.CorrelationId,
                string.Join(';', message.ReadHeaders().Select(static h => $"{h.Key}={h.Value}:{h.Value.GetType().Name}")), DateTime.UtcNow));
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            return OutboxPublishResult.Published;
        }
    }

    // ------------------------------------------------------------------ sending

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ADueMessage_IsSentOnce_AfterItsTime_AndNeverBefore(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        var sent = new Capture();
        await using var host = await StartAsync(source, layout, sent);
        var dueAt = DateTimeOffset.UtcNow.AddSeconds(3);

        var later = await ScheduleAsync(source, layout, new InvoiceIssued("later"), DateTimeOffset.UtcNow.AddHours(1));
        var id = await ScheduleAsync(source, layout, new InvoiceIssued("A-1"), dueAt);

        await Polling.WaitUntil(() => sent.Count > 0, "the message is sent");
        await Task.Delay(1_500);
        var message = Assert.Single(sent.All);
        Assert.True(message.At >= dueAt.UtcDateTime, $"Sent {dueAt.UtcDateTime - message.At} before its time.");
        Assert.Equal(id, message.WireId);
        // The row id carries the time of the move, because claims, retention and partitions go by it.
        Assert.NotEqual(id, message.Id);
        Assert.Equal([later], await ScheduledAsync(source));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AMessageOverdueByAWeek_IsSent_AndItsRowIdIsOfNow(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        var id = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddDays(-30));
        await ExecuteAsync(source, $"INSERT INTO {Scheduled} (id, due_at, type_id, content_format, content_encoding, content, metadata) "
            + $"VALUES ('{id}', now() - interval '7 days', {StockTakenId}, 1, 0, '{{}}', '{OutboxMetadata.Format(id)}')");
        var sent = new Capture();
        await using var host = await StartAsync(source, layout, sent);

        await Polling.WaitUntil(() => sent.Count > 0, "the overdue message is sent");
        var message = Assert.Single(sent.All);
        Assert.Equal(id, message.WireId);
        Assert.InRange(OutboxMessageIds.GetTimestamp(message.Id), DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ARolledBackTransaction_SchedulesNothing_AndCancelsNothing(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        var kept = await ScheduleAsync(source, layout, new InvoiceIssued("kept"), DateTimeOffset.UtcNow.AddHours(1));
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var handle = Outbox(layout).For(connection, transaction);
            await handle.ScheduleAsync(new InvoiceIssued("lost"), DateTimeOffset.UtcNow.AddHours(1));
            Assert.True(await handle.CancelScheduledAsync(kept));
            await transaction.RollbackAsync();
        }
        Assert.Equal([kept], await ScheduledAsync(source));
    }

    /// <summary>A scheduled message and the same one sent at once reach the consumer alike, also with a compressed body.</summary>
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true)]
    [InlineData(OutboxStorageLayout.Split, false)]
    [InlineData(OutboxStorageLayout.Split, true)]
    public async Task EverythingThatGoesWithAMessage_ReachesTheConsumerUnchanged(OutboxStorageLayout layout, bool compressed)
    {
        await using var source = await CleanAsync(layout);
        IOutboxSerializer serializer = compressed ? JsonZstd.Serializer(JsonZstd.Current) : NpgsqlOutboxWriterTests.Serializer;
        var outbox = Outbox(layout, serializer: serializer);
        var message = new InvoiceIssued(string.Concat(Enumerable.Repeat("delivery order customer ", 200)));
        var outside = Guid.NewGuid();
        var options = new OutboxPublishOptions
        {
            MessageId = outside, CorrelationId = Guid.NewGuid(),
            Headers = [new("tenant", "north \"1\" ű"), new("attempt", 7L), new("ratio", 0.5), new("test", true)],
        };
        var noId = new OutboxPublishOptions { Headers = options.Headers };
        Guid scheduled;
        string trace;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            using var activity = new Activity("schedule").SetIdFormat(ActivityIdFormat.W3C);
            activity.ActivityTraceFlags = ActivityTraceFlags.Recorded;
            activity.Start();
            trace = activity.Id!;
            var handle = outbox.For(connection, transaction);
            await handle.InsertAsync(message, options);
            await handle.ScheduleAsync(message, DateTimeOffset.UtcNow.AddSeconds(-1), options);
            scheduled = await handle.ScheduleAsync(message, DateTimeOffset.UtcNow.AddSeconds(-1), noId);
            await transaction.CommitAsync();
        }
        var sent = new Capture();
        await using var host = await StartAsync(source, layout, sent);
        await Polling.WaitUntil(() => sent.Count == 3, "all three are sent");

        var pair = sent.All.Where(m => m.WireId == outside).Select(static m => m with { Id = default, At = default }).ToArray();
        Assert.Equal(2, pair.Length);
        Assert.Equal(pair[0], pair[1]);
        Assert.Equal(compressed ? OutboxContentEncoding.ZstdDictionary : OutboxContentEncoding.None, pair[0].Encoding);
        Assert.Equal(trace, pair[0].TraceParent);
        Assert.Equal(options.CorrelationId, pair[0].CorrelationId);
        // In the order of the names, as the library stores them.
        Assert.Equal("attempt=7:Int64;ratio=0.5:Double;tenant=north \"1\" ű:String;test=True:Boolean", pair[0].Headers);
        // Without an id of its own it goes out under the id that the call returned, and keeps its headers.
        var own = Assert.Single(sent.All, m => m.WireId == scheduled);
        Assert.Equal(pair[0].Headers, own.Headers);
    }

    // ------------------------------------------------------------------ the move

    /// <summary>The clock of a process may be wrong; the database decides, for every process alike.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheClockOfTheDatabase_DecidesWhatIsDue(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        using var fast = Store(source, layout, new ShiftedTime(TimeSpan.FromHours(1)));
        using var slow = Store(source, layout, new ShiftedTime(TimeSpan.FromHours(-1)));
        await SeedAsync(source, 1, "interval '30 minutes'");

        var wait = await new OutboxScheduleMover(fast).NextDueAsync(TimeSpan.FromHours(2), default);
        Assert.InRange(wait, TimeSpan.FromMinutes(29), TimeSpan.FromMinutes(30));
        Assert.Equal((0, false), await new OutboxScheduleMover(fast).MoveAsync(true, default));

        await SeedAsync(source, 1, "interval '-1 second'");
        Assert.Equal(TimeSpan.Zero, await new OutboxScheduleMover(slow).NextDueAsync(TimeSpan.FromHours(2), default));
        Assert.Equal((1, false), await new OutboxScheduleMover(slow).MoveAsync(true, default));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheNextTime_IsAtMostTheLimit_AlsoForInfiniteTimesAndAnEmptyTable(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        using var store = Store(source, layout);
        var mover = new OutboxScheduleMover(store);
        var limit = TimeSpan.FromSeconds(1);
        Assert.Equal(limit, await mover.NextDueAsync(limit, default));
        // What DateTimeOffset.MaxValue becomes.
        await ScheduleAsync(source, layout, new InvoiceIssued("never"), DateTimeOffset.MaxValue);
        Assert.Equal(limit, await mover.NextDueAsync(limit, default));
        var first = await ScheduleAsync(source, layout, new InvoiceIssued("first"), DateTimeOffset.MinValue);
        Assert.Equal(TimeSpan.Zero, await mover.NextDueAsync(limit, default));
        Assert.Equal((1, false), await mover.MoveAsync(true, default));
        Assert.Equal([first], await DrainAsync(source, layout));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TwoMovers_MoveEachOfTenThousandMessagesOnce_InTwentyRuns(OutboxStorageLayout layout)
    {
        const int messages = 10_000, runs = 20;
        await using var source = await CleanAsync(layout);
        using var first = Store(source, layout);
        using var second = Store(source, layout);
        for (var run = 0; run < runs; run++)
        {
            await SeedAsync(source, messages, "interval '-1 minute'");
            var expected = await ScheduledAsync(source);
            Assert.Equal(messages, expected.Count);
            var drained = new List<Guid>(messages);
            var movers = new[] { first, second }.Select(store => Task.Run(async () =>
            {
                var mover = new OutboxScheduleMover(store);
                var moved = 0;
                while (await CountAsync(source, Scheduled) > 0) moved += (await mover.MoveAsync(true, default)).Moved;
                return moved;
            })).ToArray();
            while (!movers.All(static m => m.IsCompleted)) drained.AddRange(await DrainAsync(source, layout));
            var moved = await Task.WhenAll(movers);
            drained.AddRange(await DrainAsync(source, layout));

            Assert.Equal(messages, moved.Sum());
            Assert.Equal(messages, drained.Count);
            Assert.Equal(expected.Order(), drained.Order());
        }
    }

    /// <summary>Without the lock, as with a lock that fails: the statement alone moves every message once.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TwoMovesAtOnce_WithoutTheLock_TakeDifferentMessages(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        using var store = Store(source, layout);
        var mover = new OutboxScheduleMover(store);
        await SeedAsync(source, 100, "interval '-1 minute'");
        var expected = await ScheduledAsync(source);
        await using var one = await source.OpenConnectionAsync();
        await using var other = await source.OpenConnectionAsync();
        await using var oneMoves = await one.BeginTransactionAsync();
        await using var otherMoves = await other.BeginTransactionAsync();

        await using (var move = mover.CreateMove(one, oneMoves, 60)) Assert.Equal(60, await move.ExecuteNonQueryAsync());
        await using (var move = mover.CreateMove(other, otherMoves, 60)) Assert.Equal(40, await move.ExecuteNonQueryAsync());
        await otherMoves.CommitAsync();
        await oneMoves.CommitAsync();

        Assert.Equal(expected.Order(), (await DrainAsync(source, layout)).Order());
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task OneMoverAtATime_ButEachSchemaHasItsOwnLock(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        using var store = Store(source, layout);
        await SeedAsync(source, 1, "interval '-1 minute'");
        await using var holder = await source.OpenConnectionAsync();
        await using var holds = await holder.BeginTransactionAsync();
        await ExecuteAsync(holder, $"SELECT pg_advisory_xact_lock({OutboxSchemaName.ScheduleLockKey(TestSchema.Current)})");
        Assert.Equal((0, false), await new OutboxScheduleMover(store).MoveAsync(true, default));

        const string neighbour = "neighbour";
        await ExecuteAsync(source, $"DROP SCHEMA IF EXISTS {neighbour} CASCADE");
        await ExecuteAsync(source, OutboxSchema.CreateSql(layout, neighbour));
        await ExecuteAsync(source, Seed($"{neighbour}.scheduled_messages", 1, "interval '-1 minute'"));
        using (var other = new NpgsqlPooledOutboxStore(source) { Schema = neighbour, Layout = layout })
            Assert.Equal((1, false), await new OutboxScheduleMover(other).MoveAsync(true, default));
        await ExecuteAsync(source, $"DROP SCHEMA {neighbour} CASCADE");

        await holds.RollbackAsync();
        Assert.Equal((1, false), await new OutboxScheduleMover(store).MoveAsync(true, default));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AMove_OnlyFillsTheRoom_AndTheFirstDueGetsTheLowestId(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        using var store = Store(source, layout);
        var mover = new OutboxScheduleMover(store);
        await SeedAsync(source, 2_000, "interval '-1 minute' + i * interval '1 millisecond'");
        var expected = await ScheduledAsync(source);

        Assert.Equal((OutboxScheduleMover.Cap, true), await mover.MoveAsync(false, default));
        Assert.Equal((0, true), await mover.MoveAsync(false, default));
        Assert.Equal((OutboxScheduleMover.Floor, true), await mover.MoveAsync(true, default));
        var drained = await DrainAsync(source, layout, 100);
        Assert.Equal((OutboxScheduleMover.Floor, true), await mover.MoveAsync(false, default));
        drained.AddRange(await DrainAsync(source, layout));
        Assert.Equal(expected.Take(OutboxScheduleMover.Cap + 2 * OutboxScheduleMover.Floor), drained);
    }

    /// <summary>The counts show how far scheduled messages hold up the others; the delay of the sends makes the outbox fill up.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task NormalMessages_StillGoOut_WhileAHundredThousandAreDue(OutboxStorageLayout layout)
    {
        const int due = 100_000, normal = 20;
        await using var source = await CleanAsync(layout);
        await SeedAsync(source, due, "interval '-1 minute'");
        var sent = new Capture(TimeSpan.FromMilliseconds(5));
        await using var host = await StartAsync(source, layout, sent);
        await Polling.WaitUntil(() => sent.Count >= 1_000, "the scheduled messages are on their way");
        var ahead = new List<int>();
        for (var i = 0; i < normal; i++)
        {
            Guid id;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                id = await Outbox(layout).For(connection, transaction).InsertAsync(new InvoiceIssued("N-" + i));
                await transaction.CommitAsync();
            }
            var before = sent.Count;
            await Polling.WaitUntil(() => sent.All.Any(m => m.WireId == id), "the normal message is sent");
            ahead.Add(Array.FindIndex(sent.All, m => m.WireId == id) - before);
        }
        var left = await CountAsync(source, Scheduled);
        output.WriteLine($"{layout}: scheduled messages sent between the commit of a normal message and its send: {string.Join(", ", ahead)}; still scheduled at the end: {left}");
        Assert.True(left > 0, "No scheduled message was left, so nothing was shown.");
        // What a move puts ahead of it, and a move that commits while the normal one does.
        Assert.All(ahead, static count => Assert.InRange(count, 0, 2 * OutboxScheduleMover.Cap));
    }

    /// <summary>The time of a move must not grow with what has left the table. Without vacuum, which is the worst case.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheLastMoveOfAHundredThousand_ReadsAtMostTwiceTheBuffersOfTheFirst(OutboxStorageLayout layout)
    {
        const int due = 100_000, size = OutboxScheduleMover.Cap;
        await using var source = await CleanAsync(layout);
        using var store = Store(source, layout);
        var mover = new OutboxScheduleMover(store);
        await ExecuteAsync(source, $"ALTER TABLE {Scheduled} SET (autovacuum_enabled = false)");
        try
        {
            await SeedAsync(source, due, "interval '-1 minute' + i * interval '1 microsecond'");
            await ExecuteAsync(source, "ANALYZE " + Scheduled);
            var buffers = new List<long>();
            var plans = new List<string>();
            for (var moved = 0; moved < due; moved += size)
            {
                await using var connection = await source.OpenConnectionAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await using var move = mover.CreateMove(connection, transaction, size);
                move.CommandText = "EXPLAIN (ANALYZE, BUFFERS) " + move.CommandText;
                var plan = new StringBuilder();
                await using (var reader = await move.ExecuteReaderAsync())
                    while (await reader.ReadAsync()) plan.AppendLine(reader.GetString(0));
                await transaction.CommitAsync();
                plans.Add(plan.ToString());
                buffers.Add(Buffers(plan.ToString()));
            }
            Assert.Equal(0L, await CountAsync(source, Scheduled));
            Assert.Equal(due, await CountAsync(source, OutboxTestTables.For(layout).State));
            output.WriteLine($"{layout}: buffers of each move of {size}: first {buffers[0]}, highest {buffers.Max()}, last {buffers[^1]}");
            output.WriteLine("FIRST\n" + plans[0]);
            output.WriteLine("LAST\n" + plans[^1]);
            Assert.InRange(buffers[^1], 1, 2 * buffers[0]);
        }
        finally { await ExecuteAsync(source, $"ALTER TABLE {Scheduled} RESET (autovacuum_enabled)"); }
    }

    // ------------------------------------------------------------------ cancelling

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ACancelledMessage_IsNeverSent_AndASecondCancelSaysNo(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        using var store = Store(source, layout);
        // Also one that is due already, as long as no move has taken it.
        var id = await ScheduleAsync(source, layout, new InvoiceIssued("A-1"), DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.True(await CancelAsync(source, layout, id));
        Assert.False(await CancelAsync(source, layout, id));
        Assert.False(await CancelAsync(source, layout, OutboxMessageIds.New()));
        Assert.Equal((0, false), await new OutboxScheduleMover(store).MoveAsync(true, default));
    }

    /// <summary>The answer waits for the move that holds the row: too late when it commits, in time when it does not.</summary>
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, true)]
    [InlineData(OutboxStorageLayout.SingleTable, false)]
    [InlineData(OutboxStorageLayout.Split, true)]
    [InlineData(OutboxStorageLayout.Split, false)]
    public async Task ACancelDuringAMove_WaitsForItsEnd_AndThenTellsTheTruth(OutboxStorageLayout layout, bool commits)
    {
        await using var source = await CleanAsync(layout);
        using var store = Store(source, layout);
        var id = await ScheduleAsync(source, layout, new InvoiceIssued("A-1"), DateTimeOffset.UtcNow.AddMinutes(-1));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var move = new OutboxScheduleMover(store).CreateMove(connection, transaction, 50)) Assert.Equal(1, await move.ExecuteNonQueryAsync());

        var cancel = CancelAsync(source, layout, id);
        await WaitForBlockedAsync(source, "DELETE FROM");
        Assert.False(cancel.IsCompleted);
        if (commits) await transaction.CommitAsync();
        else await transaction.RollbackAsync();

        Assert.Equal(!commits, await cancel.WaitAsync(Patience));
        Assert.Equal(commits ? [id] : [], await DrainAsync(source, layout));
        Assert.Empty(await ScheduledAsync(source));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task CancelsThatRaceWithMoves_EitherCancelOrSayThatItWasTooLate(OutboxStorageLayout layout)
    {
        const int messages = 2_000;
        await using var source = await CleanAsync(layout);
        using var store = Store(source, layout);
        await SeedAsync(source, messages, "interval '-1 minute'");
        var ids = await ScheduledAsync(source);
        var mover = new OutboxScheduleMover(store);
        var moving = Task.Run(async () =>
        {
            var moved = new List<Guid>();
            while (await CountAsync(source, Scheduled) > 0)
            {
                await mover.MoveAsync(true, default);
                moved.AddRange(await DrainAsync(source, layout));
            }
            return moved;
        });
        var cancelled = new ConcurrentBag<Guid>();
        // From the last one, so that the two meet in the middle.
        await Parallel.ForEachAsync(Enumerable.Reverse(ids), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (id, _) =>
        {
            if (await CancelAsync(source, layout, id)) cancelled.Add(id);
        });
        var sent = await moving.WaitAsync(Patience);

        output.WriteLine($"{layout}: {cancelled.Count} cancelled, {sent.Count} sent");
        Assert.NotEmpty(cancelled);
        Assert.NotEmpty(sent);
        Assert.Equal(ids.Order(), cancelled.Concat(sent).Order());
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AMove_PassesOverAMessageThatIsBeingCancelled_AndTakesItAfterARollback(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        using var store = Store(source, layout);
        var mover = new OutboxScheduleMover(store);
        var held = await ScheduleAsync(source, layout, new InvoiceIssued("held"), DateTimeOffset.UtcNow.AddMinutes(-2));
        var free = await ScheduleAsync(source, layout, new InvoiceIssued("free"), DateTimeOffset.UtcNow.AddMinutes(-1));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.True(await Outbox(layout).For(connection, transaction).CancelScheduledAsync(held));

        Assert.Equal((1, false), await mover.MoveAsync(true, default).AsTask().WaitAsync(Patience));
        Assert.Equal([free], await DrainAsync(source, layout));
        await transaction.RollbackAsync();
        Assert.Equal((1, false), await mover.MoveAsync(true, default));
        Assert.Equal([held], await DrainAsync(source, layout));
    }

    // ------------------------------------------------------------------ failures

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AMoverKilledBeforeItsCommit_LosesNothing_AndDoublesNothing(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        using var store = Store(source, layout);
        var mover = new OutboxScheduleMover(store);
        await SeedAsync(source, 100, "interval '-1 minute'");
        var expected = await ScheduledAsync(source);
        await using (var holder = await source.OpenConnectionAsync())
        await using (var holds = await holder.BeginTransactionAsync())
        {
            // The rows are deleted by then and the insert waits.
            await ExecuteAsync(holder, $"LOCK TABLE {OutboxTestTables.For(layout).FirstInsert} IN SHARE MODE");
            var move = mover.MoveAsync(true, default).AsTask();
            var process = await WaitForBlockedAsync(source, "WITH picked");
            await ExecuteAsync(source, $"SELECT pg_terminate_backend({process})");
            await Assert.ThrowsAnyAsync<NpgsqlException>(() => move.WaitAsync(Patience));
            await holds.RollbackAsync();
        }
        Assert.Equal(expected, await ScheduledAsync(source));
        Assert.Empty(await DrainAsync(source, layout));

        Assert.Equal((100, false), await mover.MoveAsync(true, default));
        Assert.Equal(expected.Order(), (await DrainAsync(source, layout)).Order());
    }

    /// <summary>The wake-up after the commit never happens; polling finds the messages, and no later move repeats them.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AMoverKilledAfterItsCommit_LosesNothing_AndDoublesNothing(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        await SeedAsync(source, 100, "interval '-1 minute'");
        var expected = await ScheduledAsync(source);
        using (var store = Store(source, layout)) Assert.Equal((100, false), await new OutboxScheduleMover(store).MoveAsync(true, default));

        var sent = new Capture();
        await using var host = await StartAsync(source, layout, sent);
        await Polling.WaitUntil(() => sent.Count >= 100, "all are sent");
        await Task.Delay(1_500);
        Assert.Equal(expected.Order(), sent.All.Select(static m => m.WireId).Order());
    }

    /// <summary>The dispatcher polls once an hour here, so only the wake-up after the move can send the message in time.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AMove_WakesTheDispatcher(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        var sent = new Capture();
        await using var host = await StartAsync(source, layout, sent, static o => o.PollInterval = TimeSpan.FromHours(1));
        await Task.Delay(500);
        await ScheduleAsync(source, layout, new InvoiceIssued("A-1"), DateTimeOffset.UtcNow.AddSeconds(1));
        await Polling.WaitUntil(() => sent.Count > 0, "the message is sent without a poll", 10);
    }

    /// <summary>The service asks once an hour here, so it must look for the next message also after a move that ended at its limit.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AMoveAtItsLimit_DoesNotHideTheNextMessage(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        await SeedAsync(source, OutboxScheduleMover.Cap, "interval '-1 minute'");
        await SeedAsync(source, 1, "interval '5 seconds'");
        var sent = new Capture();
        await using var host = await StartAsync(source, layout, sent, static o => o.RetryPollInterval = TimeSpan.FromHours(1));
        await Polling.WaitUntil(() => sent.Count > OutboxScheduleMover.Cap, "the message after the full move", 20);
    }

    /// <summary>A full outbox, as while the broker is away: each look costs a transaction, so the looks become rare.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AFullOutbox_IsAskedLessAndLessOften(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        using var store = Store(source, layout);
        var time = new RecordingTime();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(time).AddSingleton<IOutboxStore>(store).AddOutboxScheduleService();
        // Nothing dispatches, so the first move fills the outbox for good.
        await SeedAsync(source, 2 * OutboxScheduleMover.Cap, "interval '-1 minute'");
        await using var host = await StartAsync(services);
        await Polling.WaitUntil(() => time.Waits.Count >= 6, "the waits of a full outbox", 20);
        Assert.Equal([20, 40, 80, 160, 320, 320], time.Waits.Take(6).Select(static w => w.TotalMilliseconds));
        // A little moves all the same.
        await Polling.WaitUntil(() => time.Waits.Skip(1).Contains(TimeSpan.FromMilliseconds(20)), "the small move of a full outbox", 20);
    }

    private sealed class RecordingTime : TimeProvider
    {
        public System.Collections.Concurrent.ConcurrentQueue<TimeSpan> Waits { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero) Waits.Enqueue(dueTime);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    /// <summary>The host of an application with EF Core: the store takes its connections from the context.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AHostWithEfCore_MovesAndSendsToo(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        var sent = new Capture();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxPublisher>(sent).AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(databases.Factory(layout));
        services.AddOutboxServices<FirstMicroserviceDbContext>();
        services.AddOutboxProcessorBackgroundService();
        services.AddOutboxScheduleService();
        await using var host = await StartAsync(services);
        var id = await ScheduleAsync(source, layout, new InvoiceIssued("A-1"), DateTimeOffset.UtcNow.AddSeconds(1));
        await Polling.WaitUntil(() => sent.Count > 0, "the message is sent");
        Assert.Equal(id, Assert.Single(sent.All).WireId);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ANotifierThatFails_AndAnErrorOfTheDatabase_DoNotStopTheService(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        var notifier = new CountingNotifier { Throw = true };
        using var store = Store(source, layout);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxStore>(store).AddSingleton<IOutboxNotifier>(notifier).AddOutboxScheduleService();
        await using var provider = services.BuildServiceProvider();
        var service = provider.GetServices<IHostedService>().OfType<OutboxScheduleService>().Single();
        await ExecuteAsync(source, $"ALTER TABLE {Scheduled} RENAME TO scheduled_away");
        try
        {
            await service.StartAsync(default);
            await Task.Delay(500);
        }
        finally { await ExecuteAsync(source, TestSchema.In("ALTER TABLE outbox.scheduled_away RENAME TO scheduled_messages")); }
        for (var i = 1; i <= 2; i++)
        {
            await SeedAsync(source, 1, "interval '-1 minute'");
            var calls = i;
            await Polling.WaitUntil(() => notifier.Calls >= calls, "a move after the errors", 15);
        }
        Assert.False(service.ExecuteTask!.IsCompleted);
        await service.StopAsync(default);
        Assert.Equal(2, (await DrainAsync(source, layout)).Count);
    }

    // ------------------------------------------------------------------ the calls

    [Fact]
    public async Task Mistakes_AreThrownBeforeThereIsATask_AndLeaveTheTransactionUsable()
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        await using var source = await CleanAsync(layout);
        await using var connection = await source.OpenConnectionAsync();
        await using var other = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var handle = Outbox(layout).For(connection, transaction);
        var due = DateTimeOffset.UtcNow.AddHours(1);

        Assert.Throws<ArgumentNullException>(() => { _ = handle.ScheduleAsync<InvoiceIssued>(null!, due); });
        Assert.Throws<ArgumentNullException>(() => { _ = handle.ScheduleAsync(new InvoiceIssued("x"), due, null!); });
        Assert.Throws<InvalidOperationException>(() => { _ = handle.ScheduleAsync(new Version(1, 0), due); });
        Assert.Throws<ArgumentException>(() => { _ = handle.ScheduleAsync(new InvoiceIssued("x"), due, new OutboxPublishOptions { EventId = Guid.Empty }); });
        Assert.Throws<InvalidOperationException>(() => { _ = default(TransactionOutbox).ScheduleAsync(new InvoiceIssued("x"), due); });
        Assert.Throws<InvalidOperationException>(() => { _ = default(TransactionOutbox).CancelScheduledAsync(Guid.NewGuid()); });
        Assert.ThrowsAny<ArgumentException>(() => { _ = Outbox(layout).For(other, transaction).CancelScheduledAsync(Guid.NewGuid()); });

        var chosen = OutboxMessageIds.New();
        Assert.Equal(chosen, await handle.ScheduleAsync(new InvoiceIssued("x"), due, new OutboxPublishOptions { EventId = chosen, MessageId = Guid.NewGuid() }));
        await transaction.CommitAsync();
        Assert.Equal([chosen], await ScheduledAsync(source));
        // The event id cancels it, whatever id the message has on the wire.
        Assert.True(await CancelAsync(source, layout, chosen));
    }

    // ------------------------------------------------------------------ helpers

    private async Task<NpgsqlDataSource> CleanAsync(OutboxStorageLayout layout)
    {
        var source = NpgsqlDataSource.Create(databases.Factory(layout).ConnectionString);
        await ExecuteAsync(source, $"{OutboxTestTables.For(layout).Truncate}, {Scheduled}");
        return source;
    }

    private static NpgsqlPooledOutboxStore Store(NpgsqlDataSource source, OutboxStorageLayout layout, TimeProvider? time = null) =>
        new(source) { Schema = TestSchema.Current, Layout = layout, TimeProvider = time ?? TimeProvider.System };

    private static IOutbox Outbox(OutboxStorageLayout layout, IOutboxSerializer? serializer = null) => new OutboxService(
        new NpgsqlOutboxWriter(serializer ?? NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, layout, schema: TestSchema.Current));

    private static async Task<Guid> ScheduleAsync<T>(NpgsqlDataSource source, OutboxStorageLayout layout, T message, DateTimeOffset dueAt) where T : notnull
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await Outbox(layout).For(connection, transaction).ScheduleAsync(message, dueAt);
        await transaction.CommitAsync();
        return id;
    }

    private static async Task<bool> CancelAsync(NpgsqlDataSource source, OutboxStorageLayout layout, Guid id)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var cancelled = await Outbox(layout).For(connection, transaction).CancelScheduledAsync(id);
        await transaction.CommitAsync();
        return cancelled;
    }

    private sealed class Host(ServiceProvider provider) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            foreach (var service in provider.GetServices<IHostedService>().Reverse()) await service.StopAsync(default);
            await provider.DisposeAsync();
        }
    }

    /// <summary>A process that dispatches and moves, as an application registers it.</summary>
    private static async Task<Host> StartAsync(NpgsqlDataSource source, OutboxStorageLayout layout, IOutboxPublisher publisher, Action<OutboxOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(publisher).AddSingleton(NpgsqlOutboxWriterTests.Serializer);
        services.AddTestSchema().AddOutboxStorageLayout(layout).AddNpgsqlOutboxServices(source).AddOutboxProcessorBackgroundService().AddOutboxScheduleService();
        services.Configure<OutboxOptions>(static o => o.PollInterval = TimeSpan.FromMilliseconds(200));
        if (configure is not null) services.Configure(configure);
        return await StartAsync(services);
    }

    private static async Task<Host> StartAsync(ServiceCollection services)
    {
        var provider = services.BuildServiceProvider();
        foreach (var service in provider.GetServices<IHostedService>()) await service.StartAsync(default);
        return new(provider);
    }

    /// <summary>Scheduled messages with ids in the order of i. <paramref name="due"/> is added to the time of the database.</summary>
    private static string Seed(string table, int count, string due) => $$"""
        INSERT INTO {{table}} (id, due_at, type_id, content_format, content_encoding, content, metadata)
        SELECT id, now() + {{due}}, {{StockTakenId}}, 1, 0, '{}', '{"v":1,"messageId":"' || id || '"}'
        FROM (SELECT i, gen_random_uuid() AS id FROM generate_series(1, {{count}}) i) ids
        """;

    private static Task SeedAsync(NpgsqlDataSource source, int count, string due) => ExecuteAsync(source, Seed(Scheduled, count, due));

    private static async Task ExecuteAsync(NpgsqlDataSource source, string sql)
    {
        await using var connection = await source.OpenConnectionAsync();
        await ExecuteAsync(connection, sql);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountAsync(NpgsqlDataSource source, string table)
    {
        await using var command = source.CreateCommand("SELECT count(*) FROM " + table);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>The ids that wait, the first due first.</summary>
    private static async Task<List<Guid>> ScheduledAsync(NpgsqlDataSource source)
    {
        var ids = new List<Guid>();
        await using var command = source.CreateCommand($"SELECT id FROM {Scheduled} ORDER BY due_at, id");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) ids.Add(reader.GetGuid(0));
        return ids;
    }

    /// <summary>Takes the messages out of the outbox as a dispatcher does; their wire ids in the order of their row ids.</summary>
    private static async Task<List<Guid>> DrainAsync(NpgsqlDataSource source, OutboxStorageLayout layout, int limit = int.MaxValue)
    {
        var tables = OutboxTestTables.For(layout);
        var sql = layout == OutboxStorageLayout.Split
            ? $"""
               WITH s AS (DELETE FROM {tables.State} WHERE id IN (SELECT id FROM {tables.State} ORDER BY id LIMIT {limit}) RETURNING id),
                    r AS (DELETE FROM {tables.FirstInsert} WHERE id IN (SELECT id FROM s) RETURNING id, metadata)
               SELECT (metadata::jsonb ->> 'messageId')::uuid FROM r ORDER BY id
               """
            : $"""
               WITH r AS (DELETE FROM {tables.State} WHERE id IN (SELECT id FROM {tables.State} ORDER BY id LIMIT {limit}) RETURNING id, metadata)
               SELECT (metadata::jsonb ->> 'messageId')::uuid FROM r ORDER BY id
               """;
        var ids = new List<Guid>();
        await using var command = source.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) ids.Add(reader.GetGuid(0));
        return ids;
    }

    /// <summary>Waits until a statement that starts like this waits for a lock; its process id.</summary>
    private static async Task<int> WaitForBlockedAsync(NpgsqlDataSource source, string start)
    {
        var until = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < until)
        {
            await using var command = source.CreateCommand(
                "SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE $1 || '%'");
            command.Parameters.AddWithValue(start);
            if (await command.ExecuteScalarAsync() is int process) return process;
            await Task.Delay(20);
        }
        throw new Xunit.Sdk.XunitException($"No statement \"{start}\" waited for a lock.");
    }

    /// <summary>The buffers of the whole statement: the first line with them belongs to the topmost node and includes all others.</summary>
    private static long Buffers(string plan) => System.Text.RegularExpressions.Regex
        .Matches(plan.Split('\n').First(static l => l.Contains("Buffers: shared", StringComparison.Ordinal)), "(?:hit|read)=([0-9]+)")
        .Sum(static m => long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
}
